using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using HOrchestra.Core;

namespace HOrchestra.Hods
{
    public sealed class SnapshotEntry { public string Hash; public long Size, Mtime; public bool Captured; }

    public sealed class Checkpoint
    {
        public string Id, OperationId, TaskId, Label, BaseCommit, Workspace, ManifestHash, CreatedAt; public long KnownMark;
        public Dictionary<string, SnapshotEntry> Files = new Dictionary<string, SnapshotEntry>(StringComparer.Ordinal);
    }

    public sealed class RollbackItem
    {
        public string Path, TargetHash, CurrentHash;
        /// <summary>В файле есть изменения, сделанные не приложением: без отдельного согласия они не перезаписываются (CP-04).</summary>
        public bool External;
        /// <summary>Содержимое не сохранялось (секретный или слишком большой файл).</summary>
        public bool NotCaptured;
        public string Action => TargetHash == null ? "удалить" : CurrentHash == null ? "восстановить" : "вернуть";
    }

    public sealed class RollbackReport { public List<string> Restored = new List<string>(), Skipped = new List<string>(), Failed = new List<string>(); public string SafetyCheckpointId; public bool Verified; }

    /// <summary>Снимки workspace по содержимому (ТЗ 14.3). Учитываются и изменения внешних команд — через сверку снимков до и после.</summary>
    public sealed class CheckpointManager
    {
        private const long MaxCapture = 50L * 1024 * 1024;
        private readonly Database _db; private readonly LogManager _log; private readonly BlobStore _blobs;
        private readonly ConcurrentDictionary<string, Dictionary<string, SnapshotEntry>> _cache = new ConcurrentDictionary<string, Dictionary<string, SnapshotEntry>>(StringComparer.OrdinalIgnoreCase);

        public CheckpointManager(Database db, LogManager log, BlobStore blobs) { _db = db; _log = log; _blobs = blobs; }

        public Dictionary<string, SnapshotEntry> Snapshot(string root, bool capture)
        {
            root = Path.GetFullPath(root);
            _cache.TryGetValue(root, out var prev); var res = new Dictionary<string, SnapshotEntry>(StringComparer.Ordinal);
            // Файл, изменённый только что, мог поменяться дважды за один тик времени — такой хеш не кешируется.
            long fresh = DateTime.UtcNow.AddSeconds(-3).Ticks;
            foreach (var rel in IgnoreRules.Load(root).Enumerate(root))
            {
                var full = Path.Combine(root, rel.Replace('/', Path.DirectorySeparatorChar));
                try
                {
                    var fi = new FileInfo(full); var e = new SnapshotEntry { Size = fi.Length, Mtime = fi.LastWriteTimeUtc.Ticks };
                    bool store = fi.Length <= MaxCapture && !WorkspaceGuard.IsSecretFile(rel);
                    if (prev != null && prev.TryGetValue(rel, out var o) && o.Size == e.Size && o.Mtime == e.Mtime && o.Mtime < fresh && (!capture || !store || _blobs.Has(o.Hash))) { e.Hash = o.Hash; e.Captured = store && _blobs.Has(o.Hash); }
                    else if (capture && store) { e.Hash = _blobs.Put(File.ReadAllBytes(full)); e.Captured = true; }
                    else e.Hash = Hash.OfFile(full);
                    res[rel] = e;
                }
                catch (FileNotFoundException) { }
                catch (IOException x) { _log.Warn("hods", "checkpoint", "snapshot.file_locked", null, new JObj { ["path"] = rel, ["error"] = x.Message }); throw new IOException("Файл занят другой программой, снимок неполон: " + rel, x); }
            }
            _cache[root] = res;
            return res;
        }

        public Checkpoint Create(OperationContext c, string label)
        {
            var root = Path.GetFullPath(c.WorkspaceRoot);
            var cp = new Checkpoint { Id = Ids.New("cp"), OperationId = c.OperationId, TaskId = c.TaskId, Label = label, Workspace = root, BaseCommit = GitHead.Read(root), CreatedAt = Time.Now(), KnownMark = _db.Scalar("SELECT COALESCE(MAX(id),0) FROM known_changes"), Files = Snapshot(root, true) };
            var m = new JObj(); foreach (var f in cp.Files.OrderBy(x => x.Key, StringComparer.Ordinal)) m[f.Key] = new JObj { ["h"] = f.Value.Hash, ["s"] = f.Value.Size, ["c"] = f.Value.Captured };
            var json = Json.Write(m); cp.ManifestHash = Hash.Of(json);
            _db.Exec("INSERT INTO checkpoints(checkpoint_id,project_id,workspace,known_mark,operation_id,task_id,label,base_commit,manifest_hash,manifest,created_at) VALUES(?,?,?,?,?,?,?,?,?,?,?)",
                cp.Id, c.ProjectId, root, cp.KnownMark, c.OperationId, c.TaskId, label, cp.BaseCommit, cp.ManifestHash, json, cp.CreatedAt);
            _log.Audit("checkpoint.created", c, new JObj { ["checkpoint_id"] = cp.Id, ["manifest_hash"] = cp.ManifestHash, ["file_count"] = cp.Files.Count, ["base_commit"] = cp.BaseCommit });
            return cp;
        }

        public Checkpoint Get(string id)
        {
            var r = _db.One("SELECT * FROM checkpoints WHERE checkpoint_id=?", id); if (r == null) return null;
            if (Hash.Of(r.Str("manifest")) != r.Str("manifest_hash")) throw new InvalidDataException("Манифест checkpoint повреждён: " + id);
            var cp = new Checkpoint { Id = id, OperationId = r.Str("operation_id"), TaskId = r.Str("task_id"), Label = r.Str("label"), BaseCommit = r.Str("base_commit"), Workspace = r.Str("workspace"), KnownMark = r.Long("known_mark"), ManifestHash = r.Str("manifest_hash"), CreatedAt = r.Str("created_at") };
            foreach (var f in Json.ParseObj(r.Str("manifest"))) { var o = (JObj)f.Value; cp.Files[f.Key] = new SnapshotEntry { Hash = o.Str("h"), Size = o.Long("s"), Captured = o.Bool("c") }; }
            return cp;
        }

        public List<JObj> List(string root) => _db.Query("SELECT checkpoint_id,label,operation_id,task_id,base_commit,created_at FROM checkpoints WHERE workspace=? ORDER BY created_at DESC LIMIT 200", Path.GetFullPath(root));

        /// <summary>Первый checkpoint операции — точка полного отката.</summary>
        public string FirstOf(string operationId, string root) => _db.One("SELECT checkpoint_id FROM checkpoints WHERE operation_id=? AND workspace=? ORDER BY rowid LIMIT 1", operationId, Path.GetFullPath(root))?.Str("checkpoint_id");

        public void RecordKnown(OperationContext c, string source, string path, string before, string after) =>
            _db.Exec("INSERT INTO known_changes(workspace,operation_id,source,path,before_hash,after_hash,created_at) VALUES(?,?,?,?,?,?,?)", Path.GetFullPath(c.WorkspaceRoot), c.OperationId, source, path, before, after, Time.Now());

        /// <summary>CP-02: изменения, сделанные командой, регистрируются по разнице снимков.</summary>
        public List<string> Reconcile(OperationContext c, string source, Dictionary<string, SnapshotEntry> before)
        {
            var after = Snapshot(c.WorkspaceRoot, false); var changed = new List<string>();
            foreach (var p in before.Keys.Union(after.Keys).ToList())
            {
                string a = before.TryGetValue(p, out var x) ? x.Hash : null, b = after.TryGetValue(p, out var y) ? y.Hash : null;
                if (a == b) continue;
                RecordKnown(c, source, p, a, b); changed.Add(p);
            }
            if (changed.Count > 0) _log.Info("hods", "checkpoint", "workspace.changed_by_command", c, new JObj { ["source"] = source, ["paths"] = changed.Take(50).ToList(), ["count"] = changed.Count });
            return changed;
        }

        /// <summary>План отката без изменений на диске. only — ограничение отдельными файлами.</summary>
        public List<RollbackItem> Plan(string checkpointId, IEnumerable<string> only = null)
        {
            var cp = Get(checkpointId) ?? throw new InvalidOperationException("Checkpoint не найден");
            var now = Snapshot(cp.Workspace, false); var filter = only == null ? null : new HashSet<string>(only, StringComparer.OrdinalIgnoreCase); var res = new List<RollbackItem>();
            foreach (var p in cp.Files.Keys.Union(now.Keys).OrderBy(x => x, StringComparer.Ordinal))
            {
                if (filter != null && !filter.Contains(p)) continue;
                string t = cp.Files.TryGetValue(p, out var a) ? a.Hash : null, n = now.TryGetValue(p, out var b) ? b.Hash : null;
                if (t == n) continue;
                // Файл «наш», только если непрерывная цепочка известных изменений ведёт от checkpoint к текущему состоянию.
                var h = t; bool chain = true;
                foreach (var k in _db.Query("SELECT before_hash,after_hash FROM known_changes WHERE workspace=? AND path=? AND id>? ORDER BY id", cp.Workspace, p, cp.KnownMark)) { if (k.Str("before_hash") != h) { chain = false; break; } h = k.Str("after_hash"); }
                res.Add(new RollbackItem { Path = p, TargetHash = t, CurrentHash = n, External = !chain || h != n, NotCaptured = t != null && !a.Captured });
            }
            return res;
        }

        /// <summary>Выполняет откат. Перед ним создаётся страховочный checkpoint, после — сверяются хеши.</summary>
        public RollbackReport Rollback(OperationContext c, string checkpointId, IEnumerable<string> only = null, ISet<string> overwriteExternal = null)
        {
            var cp = Get(checkpointId) ?? throw new InvalidOperationException("Checkpoint не найден");
            if (!string.Equals(cp.Workspace, Path.GetFullPath(c.WorkspaceRoot), StringComparison.OrdinalIgnoreCase)) throw new DeniedException("Checkpoint относится к другому workspace");
            if (PermissionManager.Evaluate(c.Mode, ActionKind.WriteFile, true) == Verdict.Deny) throw new DeniedException("Откат запрещён в режиме " + c.Mode);
            var guard = new WorkspaceGuard(cp.Workspace); var plan = Plan(checkpointId, only);
            var rep = new RollbackReport { SafetyCheckpointId = Create(c, "Перед откатом к " + checkpointId).Id }; var done = new List<RollbackItem>();
            foreach (var i in plan)
            {
                if (i.NotCaptured || i.External && (overwriteExternal == null || !overwriteExternal.Contains(i.Path))) { rep.Skipped.Add(i.Path); continue; }
                try
                {
                    var full = guard.Resolve(i.Path);
                    var cur = File.Exists(full) ? Hash.OfFile(full) : null;
                    if (cur != i.CurrentHash) { rep.Skipped.Add(i.Path); continue; }
                    if (i.TargetHash == null) File.Delete(full); else AtomicFile.Write(full, _blobs.Get(i.TargetHash));
                    RecordKnown(c, "rollback:" + checkpointId, i.Path, i.CurrentHash, i.TargetHash); done.Add(i); rep.Restored.Add(i.Path);
                }
                catch (Exception e) when (e is IOException || e is UnauthorizedAccessException || e is WorkspaceViolationException) { rep.Failed.Add(i.Path + ": " + e.Message); }
            }
            rep.Verified = rep.Failed.Count == 0 && done.All(i => { var f = guard.Resolve(i.Path); return (File.Exists(f) ? Hash.OfFile(f) : null) == i.TargetHash; });
            _log.Audit("rollback.completed", c, new JObj { ["checkpoint_id"] = checkpointId, ["restored"] = rep.Restored, ["skipped"] = rep.Skipped, ["failed"] = rep.Failed, ["status"] = rep.Verified ? "VERIFIED" : "FAILED" });
            return rep;
        }
    }

    /// <summary>Чтение текущего commit и ветки прямо из .git — без запуска процессов.</summary>
    public static class GitHead
    {
        public static string Branch(string root)
        {
            var h = Path.Combine(root, ".git", "HEAD"); if (!File.Exists(h)) return null;
            var s = File.ReadAllText(h).Trim(); return s.StartsWith("ref: refs/heads/", StringComparison.Ordinal) ? s.Substring(16) : "(detached)";
        }

        public static string Read(string root)
        {
            try
            {
                var git = Path.Combine(root, ".git"); var h = Path.Combine(git, "HEAD"); if (!File.Exists(h)) return null;
                var s = File.ReadAllText(h).Trim(); if (!s.StartsWith("ref: ", StringComparison.Ordinal)) return s;
                var name = s.Substring(5); var f = Path.Combine(git, name.Replace('/', Path.DirectorySeparatorChar)); if (File.Exists(f)) return File.ReadAllText(f).Trim();
                var pk = Path.Combine(git, "packed-refs"); if (!File.Exists(pk)) return null;
                return File.ReadAllLines(pk).Where(l => l.EndsWith(" " + name, StringComparison.Ordinal)).Select(l => l.Split(' ')[0]).FirstOrDefault();
            }
            catch (IOException) { return null; }
        }
    }
}
