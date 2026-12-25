using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using HOrchestra.Core;

namespace HOrchestra.Hods
{
    /// <summary>Локальное хранилище содержимого по SHA-256: базы и результаты patch, файлы checkpoint.</summary>
    public sealed class BlobStore
    {
        private readonly string _dir;
        public BlobStore(string dir) { _dir = dir; }
        public string PathOf(string hash) => Path.Combine(_dir, hash.Substring(0, 2), hash);
        public bool Has(string hash) => File.Exists(PathOf(hash));
        public string Put(byte[] data) { var h = Hash.Of(data); if (!Has(h)) AtomicFile.Write(PathOf(h), data); return h; }
        public byte[] Get(string hash)
        {
            var b = File.ReadAllBytes(PathOf(hash));
            if (Hash.Of(b) != hash) throw new InvalidDataException("Повреждено сохранённое содержимое " + hash);
            return b;
        }
    }

    public sealed class FileChange
    {
        /// <summary>create | update | delete | rename</summary>
        public string Action; public string Path, NewPath;
        public string BaseHash, NewHash;
        public bool Accepted = true, Binary;
        public HashSet<int> RejectedHunks = new HashSet<int>();
        public string Target => NewPath ?? Path;

        public JObj ToJson() => new JObj { ["action"] = Action, ["path"] = Path, ["new_path"] = NewPath, ["base_hash"] = BaseHash, ["new_hash"] = NewHash, ["accepted"] = Accepted, ["binary"] = Binary, ["rejected_hunks"] = RejectedHunks.OrderBy(x => x).ToList() };
        public static FileChange From(JObj j) => new FileChange
        {
            Action = j.Str("action"), Path = j.Str("path"), NewPath = j.Str("new_path"), BaseHash = j.Str("base_hash"), NewHash = j.Str("new_hash"), Accepted = j.Bool("accepted", true), Binary = j.Bool("binary"),
            RejectedHunks = new HashSet<int>(j.Arr("rejected_hunks").OfType<long>().Select(x => (int)x))
        };
    }

    public sealed class Patch
    {
        public string Id, ProjectId, TaskId, OperationId, AgentId, AuthorProvider, Status = "PROPOSED", Risk = "NORMAL", CheckpointId, Rationale = "", ApprovedHash, StepId, CreatedAt;
        public List<string> RiskReasons = new List<string>(), Requirements = new List<string>(), Sources = new List<string>();
        public List<FileChange> Files = new List<FileChange>();

        /// <summary>Хеш содержимого: утверждение и ревью относятся ровно к этой версии.</summary>
        public string ContentHash => Hash.Of(Json.Write(Files.Select(f => f.ToJson()).ToList()));

        public JObj Body() => new JObj { ["rationale"] = Rationale, ["risk_reasons"] = RiskReasons, ["requirements"] = Requirements, ["sources"] = Sources, ["approved_hash"] = ApprovedHash, ["step_id"] = StepId, ["files"] = Files.Select(f => f.ToJson()).ToList() };
    }

    public sealed class PatchConflict { public string Path; public List<string> PatchIds = new List<string>(); public List<string> Diffs = new List<string>(); }

    /// <summary>Описание желаемого изменения до превращения в patch.</summary>
    public sealed class EditRequest
    {
        public string Path, Action, NewPath, Content;
        public List<KeyValuePair<string, string>> Edits = new List<KeyValuePair<string, string>>();
    }

    /// <summary>Единственный путь изменения исходников: предложение → утверждение → checkpoint → запись → проверка хешей.</summary>
    public sealed class PatchManager
    {
        private static readonly ConcurrentDictionary<string, SemaphoreSlim> Locks = new ConcurrentDictionary<string, SemaphoreSlim>(StringComparer.OrdinalIgnoreCase);
        private readonly Database _db; private readonly LogManager _log; private readonly BlobStore _blobs; private readonly CheckpointManager _cps; private readonly HookEngine _hooks; private readonly PermissionManager _perm;
        private readonly string _isolatedRoot;

        /// <summary>Корень и изменённые пути — для переиндексации.</summary>
        public event Action<string, IReadOnlyList<string>> Applied;

        public PatchManager(Database db, LogManager log, BlobStore blobs, CheckpointManager cps, HookEngine hooks, PermissionManager perm, string isolatedRoot)
        { _db = db; _log = log; _blobs = blobs; _cps = cps; _hooks = hooks; _perm = perm; _isolatedRoot = Path.GetFullPath(isolatedRoot) + Path.DirectorySeparatorChar; }

        /// <summary>Готовит patch, не трогая файлы. В режимах Read Only и Plan запрещено.</summary>
        public async Task<Patch> ProposeAsync(OperationContext c, IEnumerable<EditRequest> edits, string author, string rationale, IEnumerable<string> requirements = null, string stepId = null)
        {
            await _perm.DemandAsync(c, ActionKind.CreatePatch, c.WorkspaceRoot).ConfigureAwait(false);
            var guard = new WorkspaceGuard(c.WorkspaceRoot);
            var p = new Patch { Id = Ids.New("patch"), ProjectId = c.ProjectId, TaskId = c.TaskId, OperationId = c.OperationId, AgentId = c.AgentId, AuthorProvider = author, Rationale = rationale ?? "", StepId = stepId, CreatedAt = Time.Now() };
            if (requirements != null) p.Requirements.AddRange(requirements);
            foreach (var e in edits)
            {
                string full;
                try { full = guard.ResolveForWrite(e.Path, c.WriteScope); if (e.NewPath != null) guard.ResolveForWrite(e.NewPath, c.WriteScope); }
                catch (WorkspaceViolationException x) { _perm.Deny(c, ActionKind.WriteFile, e.Path, x.Message); throw; }
                var rel = guard.Normalize(e.Path);
                if (p.Files.Any(f => f.Path.Equals(rel, StringComparison.OrdinalIgnoreCase))) throw new InvalidDataException("Файл указан в patch дважды: " + rel);
                var f1 = Build(e, rel, full, guard);
                if (f1 != null) p.Files.Add(f1);
            }
            if (p.Files.Count == 0) throw new InvalidDataException("Patch не содержит изменений");
            Assess(p);
            Save(p, true);
            _log.Audit("patch.proposed", c, new JObj { ["patch_id"] = p.Id, ["risk"] = p.Risk, ["files"] = p.Files.Select(f => new JObj { ["path"] = f.Path, ["action"] = f.Action, ["base_hash"] = f.BaseHash, ["result_hash"] = f.NewHash }).ToList() });
            return p;
        }

        /// <summary>
        /// Оформляет результат изолированного агента как предложение для основного workspace. Файлы здесь ещё не меняются,
        /// поэтому право на запись проверяется позже — при утверждении и применении.
        /// </summary>
        public Patch FromAgent(OperationContext c, string root, IEnumerable<EditRequest> edits, string agentId, string author, string rationale, IEnumerable<string> requirements, string stepId)
        {
            var guard = new WorkspaceGuard(root);
            var p = new Patch { Id = Ids.New("patch"), ProjectId = c.ProjectId, TaskId = c.TaskId, OperationId = c.OperationId, AgentId = agentId, AuthorProvider = author, Rationale = rationale, StepId = stepId, CreatedAt = Time.Now(), Requirements = (requirements ?? new string[0]).ToList() };
            foreach (var e in edits) { var f = Build(e, guard.Normalize(e.Path), guard.ResolveForWrite(e.Path, null), guard, true); if (f != null) p.Files.Add(f); }
            if (p.Files.Count == 0) return null;
            Assess(p); Save(p, true);
            _log.Audit("patch.proposed", c, new JObj { ["patch_id"] = p.Id, ["agent_id"] = agentId, ["risk"] = p.Risk, ["files"] = p.Files.Select(f => new JObj { ["path"] = f.Path, ["action"] = f.Action, ["base_hash"] = f.BaseHash, ["result_hash"] = f.NewHash }).ToList() });
            return p;
        }

        private FileChange Build(EditRequest e, string rel, string full, WorkspaceGuard guard, bool verbatim = false)
        {
            bool exists = File.Exists(full); var act = (e.Action ?? (exists ? "update" : "create")).ToLowerInvariant();
            var ch = new FileChange { Action = act, Path = rel };
            byte[] old = exists ? File.ReadAllBytes(full) : null;
            if (old != null) ch.BaseHash = _blobs.Put(old);
            switch (act)
            {
                case "create":
                    if (exists) throw new InvalidDataException("Файл уже существует: " + rel);
                    ch.NewHash = _blobs.Put(TextFile.Default(rel).Encode(e.Content ?? "")); return ch;
                case "delete":
                    if (!exists) throw new InvalidDataException("Удаляемый файл не найден: " + rel);
                    ch.Binary = TextFile.Decode(old) == null; return ch;
                case "rename":
                    if (!exists) throw new InvalidDataException("Файл не найден: " + rel);
                    ch.NewPath = guard.Normalize(e.NewPath);
                    if (File.Exists(guard.Resolve(ch.NewPath))) throw new InvalidDataException("Файл назначения уже существует: " + ch.NewPath);
                    ch.NewHash = ch.BaseHash; ch.Binary = TextFile.Decode(old) == null; return ch;
                case "update":
                    if (!exists) throw new InvalidDataException("Изменяемый файл не найден: " + rel);
                    var t = TextFile.Decode(old) ?? throw new InvalidDataException("Двоичный файл нельзя изменить текстовым patch: " + rel);
                    var text = TextFile.Lf(t.Text);
                    if (e.Content != null)
                    {
                        if (!verbatim && Sanitizer.Scan(text).Count > 0) throw new InvalidDataException("В файле есть скрытые от модели секреты, поэтому полная замена запрещена. Используйте точечные правки: " + rel);
                        text = TextFile.Lf(e.Content);
                    }
                    foreach (var r in e.Edits)
                    {
                        var find = TextFile.Lf(r.Key); int i = find.Length == 0 ? -1 : text.IndexOf(find, StringComparison.Ordinal);
                        if (i < 0) throw new InvalidDataException("Фрагмент для замены не найден в " + rel);
                        if (text.IndexOf(find, i + 1, StringComparison.Ordinal) >= 0) throw new InvalidDataException("Фрагмент для замены встречается несколько раз в " + rel);
                        text = text.Substring(0, i) + TextFile.Lf(r.Value) + text.Substring(i + find.Length);
                    }
                    ch.NewHash = _blobs.Put(t.Encode(text));
                    return ch.NewHash == ch.BaseHash ? null : ch;
                default: throw new InvalidDataException("Неизвестное действие: " + act);
            }
        }

        private static readonly Regex SchemaFile = new Regex(@"(?i)(\.sql\z|(\A|/)migrations?/|schema)"), SecurityFile = new Regex(@"(?i)(auth|security|permission|crypt|secret|credential|policy)"),
            BuildFile = new Regex(@"(?i)(\.(cs|vcx|fs)proj|\.sln|\.props|\.targets|\.gradle(\.kts)?|pom\.xml|package(-lock)?\.json|CMakeLists\.txt|pyproject\.toml|requirements.*\.txt|\.ya?ml)\z");

        private static void Assess(Patch p)
        {
            void R(string s) { if (!p.RiskReasons.Contains(s)) p.RiskReasons.Add(s); p.Risk = "HIGH"; }
            if (p.Files.Any(f => f.Action == "delete")) R("Удаление файлов");
            if (p.Files.Any(f => f.Action == "rename")) R("Переименование файлов");
            if (p.Files.Any(f => SchemaFile.IsMatch(f.Path))) R("Схема или миграции БД");
            if (p.Files.Any(f => SecurityFile.IsMatch(f.Path))) R("Код или настройки безопасности");
            if (p.Files.Any(f => BuildFile.IsMatch(f.Path))) R("Конфигурация сборки или зависимости");
            if (p.Files.Count > 15) R("Массовое изменение: файлов " + p.Files.Count);
        }

        public void AddRisk(Patch p, string reason) { p.Risk = "HIGH"; if (!p.RiskReasons.Contains(reason)) p.RiskReasons.Add(reason); Save(p); }

        public List<Hunk> Hunks(FileChange f)
        {
            if (f.Binary || f.Action == "rename") return new List<Hunk>();
            var a = f.BaseHash == null ? "" : TextFile.Decode(_blobs.Get(f.BaseHash))?.Text ?? ""; var b = f.NewHash == null ? "" : TextFile.Decode(_blobs.Get(f.NewHash))?.Text ?? "";
            var h = Diff.Hunks(a, b);
            for (int i = 0; i < h.Count; i++) h[i].Accepted = f.Accepted && !f.RejectedHunks.Contains(i);
            return h;
        }

        public string UnifiedDiff(Patch p)
        {
            var sb = new StringBuilder();
            foreach (var f in p.Files)
                sb.Append(f.Action == "rename" ? "rename from " + f.Path + "\nrename to " + f.NewPath + "\n" : f.Binary ? "Двоичный файл " + f.Path + " (" + f.Action + ")\n"
                    : Diff.Unified(f.Action == "create" ? null : f.Path, f.Action == "delete" ? null : f.Path, Hunks(f)));
            return sb.ToString();
        }

        /// <summary>Diff ровно тех файлов и hunks, которые пользователь оставил для применения.</summary>
        public string SelectedUnifiedDiff(Patch p)
        {
            var sb = new StringBuilder();
            foreach (var f in p.Files.Where(HasAcceptedChanges))
            {
                if (f.Action == "rename") { sb.Append("rename from ").Append(f.Path).Append("\nrename to ").Append(f.NewPath).Append("\n"); continue; }
                if (f.Binary) { sb.Append("Двоичный файл ").Append(f.Path).Append(" (").Append(f.Action).Append(")\n"); continue; }
                var selected = Hunks(f).Where(h => h.Accepted).ToList();
                if (selected.Count > 0)
                    sb.Append(Diff.Unified(f.Action == "create" ? null : f.Path, f.Action == "delete" ? null : f.Path, selected));
                else if (f.Action == "delete")
                    sb.Append("delete file ").Append(f.Path).Append("\n");
            }
            return sb.ToString();
        }

        private bool HasAcceptedChanges(FileChange f)
        {
            if (f == null || !f.Accepted) return false;
            if (f.Action == "delete" || f.Action == "rename" || f.Binary) return true;
            return Hunks(f).Any(h => h.Accepted && h.Lines.Any(l => l.Kind == '+' || l.Kind == '-'));
        }
        
        public bool HasSelectedChanges(Patch p) => p != null && p.Files.Any(HasAcceptedChanges);

        /// <summary>Содержимое с учётом отклонённых фрагментов.</summary>
        private byte[] Result(FileChange f)
        {
            if (f.Action == "delete") return null;
            var target = _blobs.Get(f.NewHash);
            if (f.RejectedHunks.Count == 0 || f.Action != "update" && f.Action != "create") return target;
            if (f.Action == "create")
            {
                if (TextFile.Decode(target) == null) throw new InvalidDataException("Двоичный файл нельзя частично применить: " + f.Path);
                return TextFile.Default(f.Path).Encode(Diff.ApplyAccepted("", Hunks(f)));
            }
            var old = TextFile.Decode(_blobs.Get(f.BaseHash)) ?? throw new InvalidDataException("Двоичный файл нельзя частично применить: " + f.Path);
            return old.Encode(Diff.ApplyAccepted(old.Text, Hunks(f)));
        }

        public void SetSelection(Patch p, string path, bool? file, int? hunk = null, bool accept = true)
        {
            if (p.Status != "PROPOSED") throw new InvalidOperationException("Выбор фрагментов возможен только до утверждения");
            var f = p.Files.First(x => x.Path == path);
            if (file != null) f.Accepted = file.Value;
            if (hunk != null) { if (accept) f.RejectedHunks.Remove(hunk.Value); else f.RejectedHunks.Add(hunk.Value); }
            Save(p);
        }

        public void Approve(OperationContext c, Patch p, string approver)
        {
            if (p.Status != "PROPOSED") throw new InvalidOperationException("Patch в состоянии " + p.Status + " нельзя утвердить");
            if (!p.Files.Any(HasAcceptedChanges)) throw new InvalidOperationException("Не выбрано ни одного изменения для применения");
            p.ApprovedHash = p.ContentHash; p.Status = "APPROVED"; Save(p);
            _perm.Record(c, Ids.New("apr"), "ApplyPatch", p.Id, p.Risk, true);
            _log.Audit("patch.approved", c, new JObj { ["patch_id"] = p.Id, ["approver"] = approver, ["content_hash"] = p.ApprovedHash });
        }

        public void Reject(OperationContext c, Patch p, string approver)
        {
            if (p.Status == "APPLIED") throw new InvalidOperationException("Применённый patch отменяется откатом");
            p.Status = "REJECTED"; Save(p);
            _perm.Record(c, Ids.New("apr"), "ApplyPatch", p.Id, p.Risk, false);
            _log.Audit("patch.rejected", c, new JObj { ["patch_id"] = p.Id, ["approver"] = approver });
        }

        /// <summary>Применяет утверждённый patch. При любом расхождении ни один файл не меняется.</summary>
        public async Task ApplyAsync(OperationContext c, Patch p, ProjectPolicy policy = null)
        {
            var stored = Get(p.Id) ?? throw new InvalidOperationException("Patch не найден");
            if (stored.ContentHash != p.ContentHash) throw new InvalidOperationException("Содержимое patch отличается от сохранённого");
            bool isolated = c.Mode == AutonomyMode.IsolatedAgent && (Path.GetFullPath(c.WorkspaceRoot) + Path.DirectorySeparatorChar).StartsWith(_isolatedRoot, StringComparison.OrdinalIgnoreCase);
            if (PermissionManager.Evaluate(c.Mode, ActionKind.WriteFile, true) == Verdict.Deny || c.Mode == AutonomyMode.IsolatedAgent && !isolated)
            { _perm.Deny(c, ActionKind.WriteFile, p.Id, "Запись запрещена в режиме " + c.Mode); throw new DeniedException("Изменение файлов запрещено в режиме " + c.Mode); }
            if (stored.Status == "PROPOSED" && isolated) { p.Status = "APPROVED"; p.ApprovedHash = p.ContentHash; }
            else if (stored.Status == "PROPOSED" && c.Mode == AutonomyMode.ControlledAuto && policy != null && policy.AutoApplyPatches && p.Risk == "NORMAL") Approve(c, p, "policy:controlled-auto");
            else if (stored.Status != "APPROVED") { _perm.Deny(c, ActionKind.WriteFile, p.Id, "Patch не утверждён"); throw new DeniedException("Patch не утверждён: " + stored.Status); }
            else p.ApprovedHash = stored.ApprovedHash;
            if (p.ApprovedHash != p.ContentHash) throw new DeniedException("Patch изменён после утверждения");

            var guard = new WorkspaceGuard(c.WorkspaceRoot); var gate = Locks.GetOrAdd(guard.Root, _ => new SemaphoreSlim(1, 1));
            await gate.WaitAsync(c.Token).ConfigureAwait(false);
            try
            {
                var files = p.Files.Where(HasAcceptedChanges).ToList();
                if (files.Count == 0) throw new InvalidOperationException("После выбора hunks не осталось изменений для применения");
                foreach (var f in files)
                {
                    var full = guard.ResolveForWrite(f.Path, c.WriteScope); if (f.NewPath != null) guard.ResolveForWrite(f.NewPath, c.WriteScope);
                    var now = File.Exists(full) ? Hash.OfFile(full) : null;
                    if (now != f.BaseHash)
                    {
                        p.Status = "CONFLICT"; Save(p);
                        _log.Audit("patch.conflict", c, new JObj { ["patch_id"] = p.Id, ["path"] = f.Path, ["base_hash"] = f.BaseHash, ["current_hash"] = now });
                        throw new InvalidOperationException("Файл изменился после подготовки patch, применение остановлено: " + f.Path);
                    }
                    var h = await _hooks.FireAsync(c, "before.file.write", new JObj { ["path"] = f.Target, ["old_path"] = f.Path, ["action"] = f.Action, ["patch_id"] = p.Id, ["root"] = guard.Root, ["blob"] = f.NewHash }).ConfigureAwait(false);
                    if (h.Blocked) { _perm.Deny(c, ActionKind.WriteFile, f.Path, "Hook " + h.HookId + ": " + h.Reason); throw new DeniedException("Запись остановлена hook «" + h.HookId + "»: " + h.Reason); }
                }
                p.CheckpointId = _cps.Create(c, "Перед patch " + p.Id).Id; Save(p);
                var done = new List<FileChange>(); var written = new List<KeyValuePair<string, KeyValuePair<string, string>>>();
                try
                {
                    foreach (var f in files)
                    {
                        c.Token.ThrowIfCancellationRequested();
                        var full = guard.Resolve(f.Path); var res = Result(f);
                        done.Add(f);
                        if (f.Action == "delete") File.Delete(full);
                        else if (f.Action == "rename") { var to = guard.Resolve(f.NewPath); Directory.CreateDirectory(Path.GetDirectoryName(to)); File.Move(full, to); }
                        else AtomicFile.Write(full, res);
                        var expect = res == null ? null : Hash.Of(res); var tgt = guard.Resolve(f.Target); var actual = File.Exists(tgt) ? Hash.OfFile(tgt) : null;
                        if (actual != expect) throw new IOException("Хеш результата не совпал: " + f.Target);
                        if (f.NewPath != null) written.Add(Kv(f.Path, f.BaseHash, null));
                        written.Add(Kv(f.Target, f.NewPath != null ? null : f.BaseHash, expect));
                    }
                }
                catch
                {
                    foreach (var f in done.AsEnumerable().Reverse())
                    {
                        if (f.NewPath != null && File.Exists(guard.Resolve(f.NewPath))) File.Delete(guard.Resolve(f.NewPath));
                        var full = guard.Resolve(f.Path);
                        if (f.BaseHash != null) AtomicFile.Write(full, _blobs.Get(f.BaseHash)); else if (File.Exists(full)) File.Delete(full);
                    }
                    p.Status = "FAILED"; Save(p); throw;
                }
                foreach (var w in written) _cps.RecordKnown(c, "patch:" + p.Id, w.Key, w.Value.Key, w.Value.Value);
                p.Status = "APPLIED"; Save(p);
                _log.Audit("patch.applied", c, new JObj { ["patch_id"] = p.Id, ["checkpoint_id"] = p.CheckpointId, ["files"] = written.Select(w => new JObj { ["path"] = w.Key, ["before"] = w.Value.Key, ["after"] = w.Value.Value }).ToList() });
                Applied?.Invoke(guard.Root, written.Select(w => w.Key).ToList());
                foreach (var w in written) await _hooks.FireAsync(c, "after.file.write", new JObj { ["path"] = w.Key, ["patch_id"] = p.Id, ["root"] = guard.Root }).ConfigureAwait(false);
                await _hooks.FireAsync(c, "after.patch.batch", new JObj { ["patch_id"] = p.Id, ["root"] = guard.Root }).ConfigureAwait(false);
            }
            finally { gate.Release(); }
        }

        private static KeyValuePair<string, KeyValuePair<string, string>> Kv(string p, string a, string b) => new KeyValuePair<string, KeyValuePair<string, string>>(p, new KeyValuePair<string, string>(a, b));

        public void MarkRolledBack(string id) { var p = Get(id); if (p != null) { p.Status = "ROLLED_BACK"; Save(p); } }

        /// <summary>
        /// Patch Integration Manager (AGENT-ORCH-03/04): объединяет patch независимых агентов.
        /// Если один файл изменён дважды, автоматического слияния нет — возвращается список конфликтов с обоими diff.
        /// </summary>
        public Patch Integrate(OperationContext c, IReadOnlyList<Patch> patches, out List<PatchConflict> conflicts)
        {
            conflicts = new List<PatchConflict>();
            var touched = patches.SelectMany(p => p.Files.Where(HasAcceptedChanges).SelectMany(f => new[] { f.Path, f.NewPath }.Where(x => x != null).Select(path => new { path, p, f })))
                .GroupBy(x => x.path, StringComparer.OrdinalIgnoreCase);
            foreach (var g in touched.Where(x => x.Select(y => y.p.Id).Distinct().Count() > 1))
            {
                if (g.All(x => Json.Write(x.f.ToJson()) == Json.Write(g.First().f.ToJson()))) continue; // полностью совпадают файл и выбранные hunks
                conflicts.Add(new PatchConflict { Path = g.Key, PatchIds = g.Select(x => x.p.Id).Distinct().ToList(), Diffs = g.Select(x => (x.p.AuthorProvider ?? x.p.AgentId) + ":\n" + Diff.Unified(x.f.Path, x.f.Path, Hunks(x.f))).ToList() });
            }
            if (conflicts.Count > 0)
            {
                _log.Audit("patch.integration_conflict", c, new JObj { ["paths"] = conflicts.Select(x => x.Path).ToList(), ["patches"] = patches.Select(p => p.Id).ToList() });
                return null;
            }
            var m = new Patch
            {
                Id = Ids.New("patch"), ProjectId = c.ProjectId, TaskId = c.TaskId, OperationId = c.OperationId, AuthorProvider = string.Join(",", patches.Select(p => p.AuthorProvider).Where(x => x != null).Distinct()),
                Rationale = string.Join("\n", patches.Select(p => "• " + p.Rationale)), CreatedAt = Time.Now(), Sources = patches.Select(p => p.Id).ToList(), Requirements = patches.SelectMany(p => p.Requirements).Distinct().ToList(),
                Files = patches.SelectMany(p => p.Files.Where(HasAcceptedChanges)).GroupBy(f => f.Path, StringComparer.OrdinalIgnoreCase).Select(g => FileChange.From(Json.ParseObj(Json.Write(g.First().ToJson())))).ToList()
            };
            Assess(m); foreach (var r in patches.SelectMany(p => p.RiskReasons)) if (!m.RiskReasons.Contains(r)) { m.RiskReasons.Add(r); m.Risk = "HIGH"; }
            Save(m, true);
            _log.Audit("patch.integrated", c, new JObj { ["patch_id"] = m.Id, ["patches"] = m.Sources });
            return m;
        }

        private void Save(Patch p, bool insert = false)
        {
            var body = Json.Write(p.Body());
            if (insert) _db.Exec("INSERT INTO patches VALUES(?,?,?,?,?,?,?,?,?,?,?,?)", p.Id, p.ProjectId, p.TaskId, p.OperationId, p.AgentId, p.AuthorProvider, p.Status, p.Risk, p.CheckpointId, body, p.CreatedAt, Time.Now());
            else _db.Exec("UPDATE patches SET status=?,risk=?,checkpoint_id=?,body=?,updated_at=? WHERE patch_id=?", p.Status, p.Risk, p.CheckpointId, body, Time.Now(), p.Id);
        }

        public Patch Get(string id) { var r = _db.One("SELECT * FROM patches WHERE patch_id=?", id); return r == null ? null : Read(r); }
        public List<Patch> ForProject(string projectId, int limit = 200) => _db.Query("SELECT * FROM patches WHERE project_id=? ORDER BY created_at DESC LIMIT ?", projectId, limit).Select(Read).ToList();

        private static Patch Read(JObj r)
        {
            var b = Json.ParseObj(r.Str("body"));
            return new Patch
            {
                Id = r.Str("patch_id"), ProjectId = r.Str("project_id"), TaskId = r.Str("task_id"), OperationId = r.Str("operation_id"), AgentId = r.Str("agent_id"), AuthorProvider = r.Str("author_provider"), Status = r.Str("status"),
                Risk = r.Str("risk"), CheckpointId = r.Str("checkpoint_id"), CreatedAt = r.Str("created_at"), Rationale = b.Str("rationale", ""), ApprovedHash = b.Str("approved_hash"), StepId = b.Str("step_id"),
                RiskReasons = b.Strs("risk_reasons"), Requirements = b.Strs("requirements"), Sources = b.Strs("sources"), Files = b.Objs("files").Select(FileChange.From).ToList()
            };
        }
    }
}
