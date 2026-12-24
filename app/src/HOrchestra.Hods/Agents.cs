using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using HOrchestra.Core;

namespace HOrchestra.Hods
{
    public enum AgentType { Planner, Code, Test, Debug, Review, Documentation, Build }

    public sealed class AgentHandle
    {
        public string Id, TaskId, OperationId, StepId, Title, Provider, Model, State = "queued", Workspace, Activity = ""; public AgentType Type; public DateTime Started = DateTime.UtcNow; public DateTime? Finished;
        public List<string> ChangedFiles = new List<string>(), Notes = new List<string>(); public Patch Patch; public string Summary = "", Error; public JObj Final;
        internal readonly ConcurrentQueue<string> Inbox = new ConcurrentQueue<string>(); internal CancellationTokenSource Cts; internal volatile TaskCompletionSource<bool> Paused;
        public bool IsFinished => State == "completed" || State == "partial" || State == "failed" || State == "cancelled" || State == "interrupted";
        public bool IsPaused => Paused != null;
        public TimeSpan Elapsed => (Finished ?? DateTime.UtcNow) - Started;
    }

    public sealed class AgentJob
    {
        public AgentType Type = AgentType.Code; public string Role = "coder", Title, Instructions, StepId; public List<string> WriteScope = new List<string>(); public List<Fragment> Context = new List<Fragment>();
        public ISet<string> Tools; public bool ReadOnly; public int MaxSteps = 24; public List<string> Requirements = new List<string>(); public ISet<string> ExcludeProviders;
    }

    /// <summary>
    /// Агент работает в изолированной копии проекта и возвращает patch; исходный workspace он не изменяет (ТЗ 8.3).
    /// Протокол действий — JSON в тексте, поэтому одинаково работает со всеми провайдерами и не зависит от tool calling.
    /// </summary>
    public sealed class AgentRuntime
    {
        public static readonly string[] AllTools = { "list_files", "read_file", "search", "symbol", "run", "propose" };
        private const string Protocol =
            "Работай по шагам. В каждом ответе верни ровно один JSON-объект без пояснений вокруг:\n" +
            "{\"action\":\"list_files\",\"path\":\"каталог или пусто\"}\n{\"action\":\"read_file\",\"path\":\"файл\",\"from\":1,\"to\":400}\n{\"action\":\"search\",\"text\":\"строка\"}\n{\"action\":\"symbol\",\"name\":\"Имя\"}\n{\"action\":\"run\",\"command\":\"команда из разрешённого списка\"}\n" +
            "{\"action\":\"propose\",\"rationale\":\"зачем\",\"files\":[{\"path\":\"файл\",\"action\":\"create|update|delete|rename\",\"content\":\"полный текст (для create)\",\"edits\":[{\"find\":\"точный уникальный фрагмент\",\"replace\":\"замена\"}],\"new_path\":\"для rename\"}]}\n" +
            "{\"action\":\"finish\",\"summary\":\"что сделано и что не проверено\"}\nДля update используй edits. Перед изменением прочитай файл. Файлы вне разрешённого списка менять нельзя.";

        private readonly Database _db; private readonly LogManager _log; private readonly Gateway _gw; private readonly PatchManager _patches; private readonly CheckpointManager _cps; private readonly ToolBroker _tools; private readonly HookEngine _hooks; private readonly PermissionManager _perm; private readonly AppPaths _paths;
        private readonly ConcurrentDictionary<string, AgentHandle> _agents = new ConcurrentDictionary<string, AgentHandle>();
        public event Action<AgentHandle> Changed;
        public IEnumerable<AgentHandle> Agents => _agents.Values.OrderByDescending(a => a.Started);

        public AgentRuntime(Database db, LogManager log, Gateway gw, PatchManager patches, CheckpointManager cps, ToolBroker tools, HookEngine hooks, PermissionManager perm, AppPaths paths) { _db = db; _log = log; _gw = gw; _patches = patches; _cps = cps; _tools = tools; _hooks = hooks; _perm = perm; _paths = paths; }

        public void Pause(string id) { if (_agents.TryGetValue(id, out var a) && !a.IsFinished && a.Paused == null) { a.Paused = new TaskCompletionSource<bool>(); Set(a, a.State, "Пауза после текущего шага"); } }
        public void Resume(string id) { if (_agents.TryGetValue(id, out var a)) { var p = a.Paused; a.Paused = null; p?.TrySetResult(true); Set(a, a.State, "Продолжение"); } }
        public void Cancel(string id) { if (_agents.TryGetValue(id, out var a) && !a.IsFinished) { try { a.Cts.Cancel(); } catch (ObjectDisposedException) { } Resume(id); } }
        /// <summary>Дополнительное указание пользователя, которое агент получит перед следующим шагом.</summary>
        public void Instruct(string id, string text) { if (_agents.TryGetValue(id, out var a) && !a.IsFinished) a.Inbox.Enqueue(text); }

        private void Set(AgentHandle a, string state, string activity)
        {
            a.State = state; a.Activity = activity;
            _db.Exec("UPDATE agents SET state=?,provider_id=?,model_id=?,detail=?,updated_at=? WHERE agent_id=?", state, a.Provider, a.Model, Sanitizer.Redact(activity), Time.Now(), a.Id);
            try { Changed?.Invoke(a); } catch (Exception) { /* интерфейс не влияет на агента */ }
        }

        private void Message(AgentHandle a, OperationContext c, string sender, string receiver, string type, string reference) =>
            _db.Exec("INSERT INTO task_messages(sender,receiver,operation_id,task_id,message_type,payload_ref,version,timestamp) VALUES(?,?,?,?,?,?,1,?)", sender, receiver, c.OperationId, c.TaskId, type, reference, Time.Now());

        public async Task<AgentHandle> RunAsync(OperationContext parent, Project project, AgentJob job)
        {
            var a = new AgentHandle { Id = Ids.New("agent"), Type = job.Type, TaskId = parent.TaskId, OperationId = parent.OperationId, StepId = job.StepId, Title = job.Title, Cts = CancellationTokenSource.CreateLinkedTokenSource(parent.Token) };
            a.Workspace = job.ReadOnly ? project.Path : Path.Combine(_paths.Workspaces, a.Id); _agents[a.Id] = a;
            _db.Exec("INSERT INTO agents(agent_id,operation_id,task_id,step_id,type,state,workspace,detail,created_at,updated_at) VALUES(?,?,?,?,?,?,?,?,?,?)", a.Id, a.OperationId, a.TaskId, a.StepId, a.Type.ToString(), a.State, a.Workspace, a.Title, Time.Now(), Time.Now());
            _log.Audit("agent.started", parent, new JObj { ["agent_id"] = a.Id, ["type"] = a.Type.ToString(), ["permission_scope"] = job.ReadOnly ? "read-only" : "isolated", ["write_scope"] = job.WriteScope }); Message(a, parent, "orchestrator", a.Id, "task.assigned", job.StepId);
            OperationContext c = null; Dictionary<string, SnapshotEntry> start = null;
            try
            {
                if (job.ReadOnly) c = parent.Restrict(AutonomyMode.ReadOnly).WithToken(a.Cts.Token);
                else { Set(a, "queued", "Создаю изолированную копию"); start = await Task.Run(() => CopyWorkspace(project.Path, a.Workspace, a.Cts.Token)).ConfigureAwait(false); c = parent.ForAgent(a.Id, a.Workspace, job.WriteScope, a.Cts.Token); }
                await LoopAsync(a, c, project, job).ConfigureAwait(false);
                if (!job.ReadOnly) a.Patch = Collect(a, parent, project, job, start);
                if (!a.IsFinished) { a.Finished = DateTime.UtcNow; Set(a, a.Error == null ? "completed" : a.Patch != null ? "partial" : "failed", a.Error ?? "Готово"); }
            }
            catch (OperationCanceledException) { a.Finished = DateTime.UtcNow; Set(a, "cancelled", "Отменён"); }
            catch (Exception e) when (!(e is OutOfMemoryException))
            {
                a.Error = Sanitizer.Redact(e.Message); if (a.Patch == null && start != null) try { a.Patch = Collect(a, parent, project, job, start); } catch (Exception) { /* частичный результат недоступен */ }
                a.Finished = DateTime.UtcNow; Set(a, a.Patch != null ? "partial" : "failed", a.Error); _log.Error("hods", "agent", "agent.failed", c ?? parent, e);
            }
            finally
            {
                if (!job.ReadOnly) TryDelete(a.Workspace);
                a.Cts.Dispose();
            }
            if (a.State == "failed" || a.State == "partial") await _hooks.FireAsync(parent, "agent.failed", new JObj { ["agent_id"] = a.Id, ["error"] = a.Error }).ConfigureAwait(false);
            Message(a, parent, a.Id, "orchestrator", "task." + a.State, a.Patch?.Id);
            _log.Audit("agent.completed", parent, new JObj { ["agent_id"] = a.Id, ["status"] = a.State, ["patch_id"] = a.Patch?.Id, ["provider_id"] = a.Provider });
            return a;
        }

        private static void TryDelete(string dir) { try { if (Directory.Exists(dir)) Directory.Delete(dir, true); } catch (IOException) { } catch (UnauthorizedAccessException) { } }

        private Dictionary<string, SnapshotEntry> CopyWorkspace(string from, string to, CancellationToken token)
        {
            Directory.CreateDirectory(to);
            foreach (var rel in IgnoreRules.Load(from).Enumerate(from))
            {
                token.ThrowIfCancellationRequested(); if (WorkspaceGuard.IsSecretFile(rel)) continue;
                var d = Path.Combine(to, rel.Replace('/', Path.DirectorySeparatorChar)); Directory.CreateDirectory(Path.GetDirectoryName(d)); File.Copy(Path.Combine(from, rel.Replace('/', Path.DirectorySeparatorChar)), d, true); File.SetAttributes(d, FileAttributes.Normal);
            }
            return _cps.Snapshot(to, false);
        }

        /// <summary>Итоговый patch: разница изолированной копии и основы, только по файлам, которые агент менял через propose.</summary>
        private Patch Collect(AgentHandle a, OperationContext parent, Project project, AgentJob job, Dictionary<string, SnapshotEntry> start)
        {
            var edits = new List<EditRequest>(); var guard = new WorkspaceGuard(a.Workspace);
            foreach (var f in a.ChangedFiles.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                var iso = guard.Resolve(f); var had = start.ContainsKey(f); var now = File.Exists(iso);
                if (had && !now) edits.Add(new EditRequest { Path = f, Action = "delete" });
                else if (now && (!had || Hash.OfFile(iso) != start[f].Hash)) edits.Add(new EditRequest { Path = f, Action = had ? "update" : "create", Content = TextFile.Load(iso).Text });
            }
            if (edits.Count == 0) return null;
            var main = new WorkspaceGuard(project.Path);
            foreach (var e in edits.Where(e => start.ContainsKey(e.Path))) { var m = main.Resolve(e.Path); if (!File.Exists(m) || Hash.OfFile(m) != start[e.Path].Hash) throw new InvalidOperationException("Файл изменён во время работы агента: " + e.Path); }
            return _patches.FromAgent(parent, project.Path, edits, a.Id, a.Provider, a.Summary.Length > 0 ? a.Summary : job.Title, job.Requirements, job.StepId);
        }

        private async Task LoopAsync(AgentHandle a, OperationContext c, Project project, AgentJob job)
        {
            var tools = new HashSet<string>(job.Tools ?? new HashSet<string>(AllTools)); if (job.ReadOnly) { tools.Remove("propose"); tools.Remove("run"); }
            var history = new List<Fragment>(); int bad = 0; var authors = new HashSet<string>(); var ix = new ProjectIndexer(null); string lastAction = null; int repeats = 0;
            var sys = "Роль: " + job.Role + ". " + Protocol + "\nДоступные действия: " + string.Join(", ", tools) + ", finish." + (job.WriteScope.Count > 0 ? "\nРазрешено менять: " + string.Join(", ", job.WriteScope) : "") + (tools.Contains("run") ? "\nРазрешённые команды: " + (project.Policy.AllowedCommands.Count > 0 ? string.Join("; ", project.Policy.AllowedCommands) : "нет") : "");
            for (int step = 1; step <= job.MaxSteps; step++)
            {
                c.Token.ThrowIfCancellationRequested(); var pause = a.Paused; if (pause != null) { Set(a, a.State, "На паузе"); await pause.Task.ConfigureAwait(false); c.Token.ThrowIfCancellationRequested(); }
                var task = job.Instructions; while (a.Inbox.TryDequeue(out var extra)) { a.Notes.Add(extra); } if (a.Notes.Count > 0) task += "\n\nДополнительные указания пользователя:\n" + string.Join("\n", a.Notes);
                Set(a, job.Type == AgentType.Test ? "testing" : job.Type == AgentType.Review ? "reviewing" : step == 1 ? "analyzing" : "generating", "Шаг " + step + " из " + job.MaxSteps + ": ответ модели");
                // Последние результаты важнее старых: при нехватке места старые отбрасываются, и модель об этом узнаёт.
                for (int i = 0; i < history.Count; i++) history[i].Priority = 100 + i;
                var r = await _gw.AskAsync(c, job.Role, sys, task + "\n\nШаг " + step + " из " + job.MaxSteps + ".", job.Context.Concat(history).ToList(), project.Policy, true, job.ExcludeProviders).ConfigureAwait(false);
                if (r.Result.State == CallState.CANCELLED) throw new OperationCanceledException(); if (!r.Ok) { a.Error = r.Explanation; return; }
                authors.Add(r.Result.ProviderId); a.Provider = string.Join(",", authors); a.Model = r.Result.ModelId; var j = Json.ExtractObj(r.Result.Text); var act = j?.Str("action");
                if (act == null) { if (++bad >= 3) { a.Error = "Модель трижды ответила не в формате JSON"; return; } history.Add(new Fragment { Source = "ошибка шага " + step, Text = "Ответ не является JSON-объектом с полем action." }); continue; }
                if (act == "finish") { a.Final = j; a.Summary = Sanitizer.Redact(j.Str("summary", "")); return; }
                var sig = Json.Write(j); repeats = sig == lastAction ? repeats + 1 : 0; lastAction = sig; if (repeats >= 2) { a.Error = "Агент повторяет одно и то же действие"; return; }
                string res; Set(a, "tool-running", act + " " + (j.Str("path") ?? j.Str("command") ?? j.Str("text") ?? j.Str("name") ?? ""));
                try { res = !tools.Contains(act) ? "Действие недоступно: " + act : await ActAsync(a, c, project, job, act, j, ix).ConfigureAwait(false); }
                catch (Exception e) when (e is WorkspaceViolationException || e is DeniedException || e is InvalidDataException || e is IOException || e is FormatException || e is InvalidOperationException || e is ArgumentException || e is UnauthorizedAccessException) { res = "ОТКАЗ: " + e.Message; }
                _log.Info("hods", "agent", "tool.call", c, new JObj { ["tool_id"] = act, ["path"] = j.Str("path"), ["status"] = res.StartsWith("ОТКАЗ") ? "DENIED" : "OK" });
                if (act == "propose" && !res.StartsWith("ОТКАЗ")) j = new JObj { ["action"] = "propose", ["rationale"] = j.Str("rationale"), ["files"] = j.Objs("files").Select(f => f.Str("path")).ToList() };
                history.Add(new Fragment { Source = "шаг " + step + " — " + act, Text = "Действие: " + Json.Write(j) + "\nРезультат:\n" + (res.Length > 60000 ? res.Substring(0, 60000) + "\n… сокращено" : res) });
            }
            a.Error = "Исчерпан лимит шагов (" + job.MaxSteps + ")";
        }

        private async Task<string> ActAsync(AgentHandle a, OperationContext c, Project project, AgentJob job, string act, JObj j, ProjectIndexer ixr)
        {
            var guard = new WorkspaceGuard(c.WorkspaceRoot);
            switch (act)
            {
                case "list_files":
                {
                    var p = (j.Str("path") ?? "").Trim('/', '.', ' '); if (p.Length > 0) p = guard.Normalize(p) + "/";
                    var l = IgnoreRules.Load(guard.Root).Enumerate(guard.Root).Where(f => f.StartsWith(p, StringComparison.OrdinalIgnoreCase) && !WorkspaceGuard.IsSecretFile(f)).Take(1000).ToList(); return l.Count == 0 ? "Файлов нет" : string.Join("\n", l);
                }
                case "read_file":
                {
                    var full = guard.ResolveForAgentRead(j.Str("path")); if (project.Policy.IsExcluded(guard.Normalize(j.Str("path")))) return "ОТКАЗ: пользователь исключил файл из контекста"; if (!File.Exists(full)) return "ОТКАЗ: файл не найден"; if (new FileInfo(full).Length > 2000000) return "ОТКАЗ: файл больше 2 МБ, используйте search";
                    var t = TextFile.Load(full); if (t == null) return "Двоичный файл"; var lines = TextFile.Lf(t.Text).Split('\n'); int from = Math.Max(1, j.Int("from", 1)), to = Math.Min(lines.Length, j.Int("to", from + 599));
                    return "Строки " + from + "–" + to + " из " + lines.Length + "\n" + string.Join("\n", lines.Skip(from - 1).Take(Math.Max(0, to - from + 1)));
                }
                case "search": { var q = j.Str("text"); if (string.IsNullOrWhiteSpace(q)) return "ОТКАЗ: пустой запрос"; var r = ProjectIndexer.Search(ixr.Build(guard.Root, c.Token), q, 100).Where(x => !project.Policy.IsExcluded(x.File)).ToList(); return r.Count == 0 ? "Не найдено" : string.Join("\n", r.Select(x => x.File + ":" + x.Line + ": " + x.Text)); }
                case "symbol":
                {
                    var ix = ixr.Build(guard.Root, c.Token); var n = j.Str("name") ?? ""; var d = ix.Symbols[n].ToList(); var r = ProjectIndexer.References(ix, n, 100);
                    return "Метод: " + ix.Method + "\nОбъявления:\n" + string.Join("\n", d.Select(x => x.File + ":" + x.Line + " " + x.Kind)) + "\nУпоминания:\n" + string.Join("\n", r.Select(x => x.File + ":" + x.Line));
                }
                case "run": { var r = await _tools.RunAsync(c, ToolCommand.Parse(j.Str("command") ?? "", 600), project.Policy).ConfigureAwait(false); var o = r.Output; return "Состояние: " + r.State + ", код завершения: " + (r.ExitCode?.ToString() ?? "нет") + "\n" + (o.Length > 20000 ? "…" + o.Substring(o.Length - 20000) : o); }
                case "propose":
                {
                    var edits = ParseEdits(j); if (edits.Count == 0) return "ОТКАЗ: список files пуст";
                    var p = await _patches.ProposeAsync(c, edits, a.Provider, j.Str("rationale", ""), job.Requirements, job.StepId).ConfigureAwait(false); await _patches.ApplyAsync(c, p).ConfigureAwait(false);
                    foreach (var f in p.Files) { a.ChangedFiles.Add(f.Path); if (f.NewPath != null) a.ChangedFiles.Add(f.NewPath); }
                    return "Изменения записаны в изолированную копию (сборка и тесты не запускались): " + string.Join(", ", p.Files.Select(f => f.Action + " " + f.Target));
                }
                default: return "ОТКАЗ: неизвестное действие";
            }
        }

        public static List<EditRequest> ParseEdits(JObj j) => j.Objs("files").Select(f => new EditRequest
        { Path = f.Str("path"), Action = f.Str("action"), NewPath = f.Str("new_path"), Content = f.Objs("edits").Count > 0 ? null : f.Str("content"), Edits = f.Objs("edits").Select(e => new KeyValuePair<string, string>(e.Str("find", ""), e.Str("replace", ""))).ToList() }).ToList();
    }
}
