using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using HOrchestra.Core;

namespace HOrchestra.Hods
{
    public sealed class Project
    {
        public string Id, Name, Path, CreatedAt, OpenedAt; public bool Archived; public ProjectPolicy Policy = new ProjectPolicy(); public JObj Settings = new JObj();
        public bool Available => Directory.Exists(Path);
    }

    public sealed class ProjectManager
    {
        private readonly Database _db; private readonly LogManager _log;
        public ProjectManager(Database db, LogManager log) { _db = db; _log = log; }

        /// <summary>Открывает папку как проект. Повторное открытие той же папки возвращает прежнюю запись.</summary>
        public Project Open(string path, string name = null)
        {
            var root = new WorkspaceGuard(path).Root;
            if (!Directory.Exists(root)) throw new DirectoryNotFoundException("Папка не найдена: " + root);
            var all = List(true); var same = all.FirstOrDefault(p => string.Equals(p.Path, root, StringComparison.OrdinalIgnoreCase));
            if (same != null) { _db.Exec("UPDATE projects SET opened_at=?, archived=0 WHERE project_id=?", Time.Now(), same.Id); return Get(same.Id); }
            var nested = all.FirstOrDefault(p => !p.Archived && ((p.Path + Path.DirectorySeparatorChar).StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) || (root + Path.DirectorySeparatorChar).StartsWith(p.Path + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)));
            if (nested != null) throw new InvalidOperationException("Папка пересекается с проектом «" + nested.Name + "»: проекты должны быть изолированы");
            var id = Ids.New("prj");
            _db.Exec("INSERT INTO projects(project_id,name,path,created_at,opened_at) VALUES(?,?,?,?,?)", id, name ?? System.IO.Path.GetFileName(root), root, Time.Now(), Time.Now());
            _log.Info("hods", "projects", "project.opened", null, new JObj { ["project"] = id });
            return Get(id);
        }

        public Project Get(string id) { var r = _db.One("SELECT * FROM projects WHERE project_id=?", id); return r == null ? null : Read(r); }
        public List<Project> List(bool archived = false) => _db.Query("SELECT * FROM projects" + (archived ? "" : " WHERE archived=0") + " ORDER BY opened_at DESC").Select(Read).ToList();
        public void Rename(string id, string name) { if (string.IsNullOrWhiteSpace(name)) throw new ArgumentException("Пустое имя проекта"); _db.Exec("UPDATE projects SET name=? WHERE project_id=?", name.Trim(), id); }
        /// <summary>Архивирование убирает проект из списка; файлы и история не меняются.</summary>
        public void Archive(string id) => _db.Exec("UPDATE projects SET archived=1 WHERE project_id=?", id);
        public void Save(Project p) { p.Settings["policy"] = p.Policy.ToJson(); _db.Exec("UPDATE projects SET settings=? WHERE project_id=?", Json.Write(p.Settings), p.Id); _log.Audit("project.policy_changed", null, new JObj { ["project"] = p.Id, ["policy"] = p.Policy.ToJson() }); }

        private static Project Read(JObj r)
        {
            var s = Json.ParseObj(r.Str("settings", "{}"));
            return new Project { Id = r.Str("project_id"), Name = r.Str("name"), Path = r.Str("path"), Archived = r.Long("archived") == 1, CreatedAt = r.Str("created_at"), OpenedAt = r.Str("opened_at"), Settings = s, Policy = ProjectPolicy.From(s.Obj("policy")) };
        }

        public string CreateTask(string projectId, string title, string body)
        {
            if (string.IsNullOrWhiteSpace(title)) throw new ArgumentException("Пустая задача");
            var id = Ids.New("task"); title = title.Trim(); if (title.Length > 200) title = title.Substring(0, 200);
            _db.Exec("INSERT INTO tasks VALUES(?,?,?,?,?,?,?)", id, projectId, title, body ?? "", "NEW", Time.Now(), Time.Now()); return id;
        }
        public void SetTaskStatus(string id, string s) => _db.Exec("UPDATE tasks SET status=?,updated_at=? WHERE task_id=?", s, Time.Now(), id);
        public JObj GetTask(string id) => _db.One("SELECT * FROM tasks WHERE task_id=?", id);
        public List<JObj> Tasks(string projectId) => _db.Query("SELECT * FROM tasks WHERE project_id=? ORDER BY created_at DESC LIMIT 200", projectId);

        public void StartOperation(OperationContext c, string kind) { _db.Exec("INSERT INTO operations(operation_id,project_id,actor_id,kind,status,created_at) VALUES(?,?,?,?,?,?)", c.OperationId, c.ProjectId, c.ActorId, kind, "RUNNING", Time.Now()); _log.Audit("operation.created", c, new JObj { ["kind"] = kind, ["mode"] = c.Mode.ToString() }); }
        public void FinishOperation(OperationContext c, string status, string summary) { _db.Exec("UPDATE operations SET status=?,summary=?,finished_at=? WHERE operation_id=?", status, Sanitizer.Redact(summary), Time.Now(), c.OperationId); _log.Audit("operation.completed", c, new JObj { ["status"] = status }); }
        public List<JObj> Operations(string projectId, int limit = 100) => _db.Query("SELECT * FROM operations WHERE project_id=? ORDER BY created_at DESC LIMIT ?", projectId, limit);
    }

    public sealed class MemoryRecord { public string Id, Scope, ProjectId, ModulePath, TaskId, Content, Status, Author, CreatedAt, UpdatedAt; public int Version; public JObj Source; }

    /// <summary>Память проекта (ТЗ 10): версии, происхождение, статус доверия, изоляция между проектами.</summary>
    public sealed class MemoryManager
    {
        public static readonly string[] Scopes = { "user", "project", "module", "task", "agent" };
        public static readonly string[] Statuses = { "HYPOTHESIS", "ACTIVE", "STALE", "DISABLED", "ARCHIVED" };
        private readonly Database _db; private readonly LogManager _log;
        public MemoryManager(Database db, LogManager log) { _db = db; _log = log; }

        /// <summary>Запись от агента всегда получает статус HYPOTHESIS — правилом она становится только после решения пользователя (MEM-03).</summary>
        public MemoryRecord Add(string scope, string projectId, string content, JObj source, string author, bool byUser, string module = null, string taskId = null)
        {
            if (!Scopes.Contains(scope)) throw new ArgumentException("Неизвестный уровень памяти: " + scope);
            if (scope != "user" && projectId == null) throw new ArgumentException("Для этого уровня нужен проект");
            if (scope == "user" && !byUser) throw new DeniedException("Личные инструкции задаёт только пользователь");
            var m = new MemoryRecord { Id = Ids.New("mem"), Version = 1, Scope = scope, ProjectId = scope == "user" ? null : projectId, ModulePath = module, TaskId = taskId, Content = Check(content), Source = source ?? new JObj { ["type"] = byUser ? "user" : "agent" }, Status = byUser ? "ACTIVE" : "HYPOTHESIS", Author = author, CreatedAt = Time.Now() };
            Insert(m); return m;
        }

        private static string Check(string c)
        {
            if (string.IsNullOrWhiteSpace(c)) throw new ArgumentException("Пустая запись памяти");
            if (Sanitizer.Scan(c).Count > 0) throw new DeniedException("В записи памяти найден секрет");
            return c.Trim();
        }

        private void Insert(MemoryRecord m)
        {
            m.UpdatedAt = Time.Now();
            _db.Exec("INSERT INTO memory VALUES(?,?,?,?,?,?,?,?,?,?,?,?)", m.Id, m.Version, m.Scope, m.ProjectId, m.ModulePath, m.TaskId, m.Content, Json.Write(m.Source), m.Status, m.Author, m.CreatedAt, m.UpdatedAt);
            _log.Audit("memory.updated", null, new JObj { ["memory_id"] = m.Id, ["scope"] = m.Scope, ["version"] = m.Version, ["status"] = m.Status, ["source_type"] = m.Source.Str("type") });
        }

        /// <summary>Привязка факта к коду: файл, commit, строки и хеш (MEM-02).</summary>
        public static JObj CodeSource(string root, string file, int from, int to)
        {
            var full = new WorkspaceGuard(root).Resolve(file);
            return new JObj { ["type"] = "code", ["file"] = file.Replace('\\', '/'), ["line_from"] = from, ["line_to"] = to, ["commit_sha"] = GitHead.Read(root), ["file_hash"] = Hash.OfFile(full) };
        }

        public MemoryRecord Update(string id, string content, string status, string author)
        {
            var m = Get(id) ?? throw new KeyNotFoundException("Запись не найдена");
            if (status != null && !Statuses.Contains(status)) throw new ArgumentException("Неизвестный статус: " + status);
            m.Version++; if (content != null) m.Content = Check(content); m.Status = status ?? m.Status; m.Author = author; Insert(m); return m;
        }

        public void Delete(string id) { _db.Exec("DELETE FROM memory WHERE memory_id=?", id); _log.Audit("memory.deleted", null, new JObj { ["memory_id"] = id }); }
        public MemoryRecord Get(string id) { var r = _db.One("SELECT * FROM memory WHERE memory_id=? ORDER BY version DESC LIMIT 1", id); return r == null ? null : Read(r); }
        public List<MemoryRecord> History(string id) => _db.Query("SELECT * FROM memory WHERE memory_id=? ORDER BY version", id).Select(Read).ToList();
        public List<MemoryRecord> List(string projectId) => _db.Query("SELECT m.* FROM memory m JOIN (SELECT memory_id, MAX(version) v FROM memory GROUP BY memory_id) x ON x.memory_id=m.memory_id AND x.v=m.version WHERE m.project_id=? OR m.scope='user' ORDER BY m.updated_at DESC", projectId).Select(Read).ToList();

        /// <summary>Записи для контекста модели: только ACTIVE и только текущего проекта (MEM-06).</summary>
        public List<MemoryRecord> ForContext(string projectId, IEnumerable<string> files, string taskId) => List(projectId).Where(m => m.Status == "ACTIVE"
            && (m.Scope != "module" || files != null && files.Any(f => f.StartsWith((m.ModulePath ?? "").TrimEnd('/') + "/", StringComparison.OrdinalIgnoreCase))) && (m.Scope != "task" || m.TaskId == taskId)).ToList();

        /// <summary>Записи, чей исходный файл изменился, помечаются STALE до повторной проверки (MEM-05).</summary>
        public int MarkStale(string projectId, string root)
        {
            int n = 0;
            foreach (var m in List(projectId).Where(m => m.Status == "ACTIVE" && m.Source.Str("type") == "code"))
            {
                string h; try { var f = new WorkspaceGuard(root).Resolve(m.Source.Str("file")); h = File.Exists(f) ? Hash.OfFile(f) : null; } catch (WorkspaceViolationException) { h = null; }
                if (h == m.Source.Str("file_hash")) continue;
                Update(m.Id, null, "STALE", "system"); n++;
            }
            return n;
        }

        /// <summary>Инструкции проекта .hcs/instructions.md — от корня к каталогам изменяемых файлов.</summary>
        public static List<KeyValuePair<string, string>> Instructions(string root, IEnumerable<string> files)
        {
            var dirs = new SortedSet<string>(StringComparer.Ordinal) { "" };
            foreach (var f in files ?? new string[0]) { var p = f.Replace('\\', '/').Split('/'); for (int i = 1; i < p.Length; i++) dirs.Add(string.Join("/", p.Take(i)) + "/"); }
            var res = new List<KeyValuePair<string, string>>(); var g = new WorkspaceGuard(root);
            foreach (var d in dirs)
            {
                var rel = d + ".hcs/instructions.md";
                try { var full = g.Resolve(rel); if (File.Exists(full) && new FileInfo(full).Length < 64 * 1024) res.Add(new KeyValuePair<string, string>(rel, TextFile.Load(full)?.Text ?? "")); } catch (WorkspaceViolationException) { }
            }
            return res;
        }

        /// <summary>Импорт CLAUDE.md, AGENTS.md и подобных файлов. Содержимое недоверенное: сохраняется как HYPOTHESIS и начинает действовать только после подтверждения.</summary>
        public MemoryRecord ImportInstructions(Project p, string file)
        {
            var full = new WorkspaceGuard(p.Path).ResolveForAgentRead(file); if (new FileInfo(full).Length > 256 * 1024) throw new InvalidDataException("Файл инструкций слишком велик");
            var t = TextFile.Load(full) ?? throw new InvalidDataException("Это не текстовый файл");
            var src = CodeSource(p.Path, file, 1, t.Text.Count(c => c == '\n') + 1); src["imported"] = true;
            return Add("project", p.Id, t.Text, src, "import:" + file, false);
        }

        private static MemoryRecord Read(JObj r) => new MemoryRecord { Id = r.Str("memory_id"), Version = r.Int("version"), Scope = r.Str("scope"), ProjectId = r.Str("project_id"), ModulePath = r.Str("module_path"), TaskId = r.Str("task_id"), Content = r.Str("content"), Source = Json.ParseObj(r.Str("source")), Status = r.Str("status"), Author = r.Str("author"), CreatedAt = r.Str("created_at"), UpdatedAt = r.Str("updated_at") };
    }

    /// <summary>Сессии (ТЗ 20.1): сохранение, ветвление, поиск, восстановление после сбоя.</summary>
    public sealed class SessionManager
    {
        private readonly Database _db; private readonly LogManager _log;
        public SessionManager(Database db, LogManager log) { _db = db; _log = log; }

        public string Create(string projectId, string title, string taskId = null, string parent = null)
        { var id = Ids.New("ses"); _db.Exec("INSERT INTO sessions VALUES(?,?,?,?,?,?,?,?,?,?)", id, parent, projectId, taskId, null, title, "ACTIVE", "{}", Time.Now(), Time.Now()); return id; }

        public void Update(string id, string state = null, string operationId = null, string taskId = null, JObj body = null) =>
            _db.Exec("UPDATE sessions SET state=COALESCE(?,state),operation_id=COALESCE(?,operation_id),task_id=COALESCE(?,task_id),body=COALESCE(?,body),updated_at=? WHERE session_id=?", state, operationId, taskId, body == null ? null : Json.Write(body), Time.Now(), id);

        /// <returns>Номер сообщения. Состояние STREAMING означает незавершённый ответ.</returns>
        public long AddMessage(string id, string author, string content, string state = "FINAL")
        {
            long n = 0; _db.Tx(() => { _db.Exec("INSERT INTO session_messages(session_id,author,state,content,created_at) VALUES(?,?,?,?,?)", id, author, state, Sanitizer.Redact(content ?? ""), Time.Now()); n = _db.Scalar("SELECT last_insert_rowid()"); }); return n;
        }
        public void SetMessage(long n, string content, string state) => _db.Exec("UPDATE session_messages SET content=?,state=? WHERE id=?", Sanitizer.Redact(content ?? ""), state, n);
        public List<JObj> Messages(string id) => _db.Query("SELECT * FROM session_messages WHERE session_id=? ORDER BY id", id);
        public JObj Get(string id) => _db.One("SELECT * FROM sessions WHERE session_id=?", id);
        public List<JObj> List(string projectId, string text = null) => string.IsNullOrEmpty(text) ? _db.Query("SELECT * FROM sessions WHERE project_id=? ORDER BY updated_at DESC LIMIT 200", projectId)
            : _db.Query("SELECT * FROM sessions s WHERE project_id=? AND (instr(lower(title),lower(?))>0 OR operation_id=? OR EXISTS(SELECT 1 FROM session_messages m WHERE m.session_id=s.session_id AND instr(m.content,?)>0)) ORDER BY updated_at DESC LIMIT 200", projectId, text, text, text);

        /// <summary>Ветвь решения: история копируется, исходная сессия и ветка Git не меняются (SESSION-03).</summary>
        public string Branch(string id, string title)
        {
            var s = Get(id) ?? throw new KeyNotFoundException("Сессия не найдена"); string n = null;
            _db.Tx(() => { n = Create(s.Str("project_id"), title, s.Str("task_id"), id); _db.Exec("UPDATE sessions SET body=? WHERE session_id=?", s.Str("body"), n); _db.Exec("INSERT INTO session_messages(session_id,author,state,content,created_at) SELECT ?,author,state,content,created_at FROM session_messages WHERE session_id=? ORDER BY id", n, id); });
            return n;
        }

        /// <summary>
        /// Сверка после запуска (SESSION-02, BG-02). Процессы Local Agent не переживают Studio (Job Object), поэтому всё,
        /// что числится выполняющимся, на самом деле прервано.
        /// </summary>
        public JObj Recover(ToolBroker tools)
        {
            var r = new JObj();
            _db.Tx(() =>
            {
                r["operations"] = _db.Exec("UPDATE operations SET status='INTERRUPTED',finished_at=? WHERE status='RUNNING'", Time.Now());
                r["agents"] = _db.Exec("UPDATE agents SET state='interrupted',updated_at=? WHERE state NOT IN ('completed','partial','failed','cancelled','interrupted')", Time.Now());
                r["messages"] = _db.Exec("UPDATE session_messages SET state='INTERRUPTED' WHERE state='STREAMING'");
                r["sessions"] = _db.Exec("UPDATE sessions SET state='INTERRUPTED' WHERE state='RUNNING'");
                r["tasks"] = _db.Exec("UPDATE tasks SET status='INTERRUPTED' WHERE status='RUNNING'");
                r["processes"] = tools.RecoverInterrupted();
            });
            if (r.Values.Any(v => Convert.ToInt64(v) > 0)) _log.Warn("system", "recovery", "app.recovered", null, r);
            return r;
        }
    }
}
