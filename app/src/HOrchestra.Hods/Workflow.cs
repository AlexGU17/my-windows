using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using HOrchestra.Core;

namespace HOrchestra.Hods
{
    public sealed class WorkflowReport
    {
        /// <summary>COMPLETED | PARTIAL | FAILED | CANCELLED | NEEDS_HUMAN_REVIEW</summary>
        public string Status = "FAILED"; public string OperationId, Reason = ""; public Plan Plan; public List<AgentHandle> Agents = new List<AgentHandle>(); public List<Patch> Patches = new List<Patch>(); public List<ReviewPass> Reviews = new List<ReviewPass>();
        public List<PatchConflict> Conflicts = new List<PatchConflict>(); public List<Gate> Gates = new List<Gate>(); public DebugReport Debug; public GateInput Input = new GateInput(); public bool Ready;

        public string ToText()
        {
            var sb = new StringBuilder("Операция " + OperationId + "\nИтог: " + Status + (Reason.Length > 0 ? " — " + Reason : "") + "\nГотовность к выпуску: " + (Ready ? "да" : "нет") + "\n\nПроверки:\n");
            foreach (var g in Gates) sb.Append(g.Id + " " + g.Name + ": " + g.Status + " — " + g.Evidence + "\n");
            if (Agents.Count > 0) { sb.Append("\nАгенты:\n"); foreach (var a in Agents) sb.Append("• " + a.Title + " [" + a.Provider + "]: " + a.State + (a.Error != null ? " — " + a.Error : "") + (a.Summary.Length > 0 ? "\n  Со слов агента: " + a.Summary : "") + "\n"); }
            if (Patches.Count > 0) { sb.Append("\nИзменения:\n"); foreach (var p in Patches) sb.Append("• " + p.Id + " " + p.Status + ": " + string.Join(", ", p.Files.Select(f => f.Action + " " + f.Target)) + "\n"); }
            var fs = Reviews.SelectMany(r => r.Findings).ToList(); if (fs.Count > 0) { sb.Append("\nЗамечания ревью:\n"); foreach (var f in fs) sb.Append("• [" + f.Severity + "/" + f.Status + "] " + (f.File ?? "—") + (f.LineFrom > 0 ? ":" + f.LineFrom : "") + " " + f.Rationale + " (" + f.Reviewer + ")\n"); }
            if (Conflicts.Count > 0) sb.Append("\nКонфликты: " + string.Join(", ", Conflicts.Select(x => x.Path)) + "\n");
            if (Debug != null) { sb.Append("\nОтладка: " + Debug.Status + " — " + Debug.Reason + "\n"); foreach (var i in Debug.Iterations) sb.Append("  " + i.Number + ". " + i.Hypothesis + " → " + i.Outcome + "\n"); }
            return sb.ToString();
        }
    }

    /// <summary>Полный цикл (ТЗ 1.3): утверждённый план → агенты → объединение → ревью → решение пользователя → применение → сборка → тесты → отладка → проверки → отчёт.</summary>
    public sealed class DevelopmentWorkflow
    {
        private readonly StudioHost _h; public DevelopmentWorkflow(StudioHost h) { _h = h; }

        public async Task<WorkflowReport> ExecuteAsync(OperationContext ctx, Project project, Plan plan, IPatchApprover approver, Action<string> progress = null)
        {
            var rep = new WorkflowReport { Plan = plan, OperationId = ctx.OperationId }; var c = ctx.ForTask(plan.TaskId); var x = rep.Input; x.Plan = plan; void Say(string s) => progress?.Invoke(s);
            var stored = _h.Plans.Get(plan.Id, plan.Version); if (stored == null || stored.Status != "APPROVED" || Json.Write(stored.Body()) != Json.Write(plan.Body())) { _h.Permissions.Deny(c, ActionKind.WriteFile, plan.Id ?? "—", "План не утверждён"); throw new DeniedException("Выполнять можно только утверждённую версию плана"); }
            if (PermissionManager.Evaluate(c.Mode, ActionKind.CreatePatch, false) == Verdict.Deny) throw new DeniedException("Режим " + c.Mode + " не допускает изменений");
            _h.Projects.StartOperation(c, "execute-plan"); _h.Projects.SetTaskStatus(plan.TaskId, "RUNNING");
            try
            {
                await _h.Hooks.FireAsync(c, "operation.started", new JObj { ["root"] = project.Path }).ConfigureAwait(false); _h.Checkpoints.Create(c, "Начало операции");
                var ix = await Task.Run(() => _h.Indexer.Build(project.Path, c.Token)).ConfigureAwait(false); var touched = plan.Steps.SelectMany(s => s.Files).ToList();
                foreach (var p in Affected(ix, touched).Where(p => p.Commands.ContainsKey(BuildKind.Test))) { Say("Тесты до изменений: " + p.Name); x.Baseline[p.Id] = await _h.Build.RunAsync(c, p, BuildKind.Test, project.Policy).ConfigureAwait(false); }
                bool stop = false;
                foreach (var level in plan.Levels())
                {
                    c.Token.ThrowIfCancellationRequested(); var ready = level.Where(s => s.DependsOn.All(x.DoneSteps.Contains)).ToList(); if (ready.Count == 0) continue;
                    Say("Агенты: " + string.Join("; ", ready.Select(s => s.Title))); ix = _h.Indexer.Get(project.Path, c.Token);
                    var run = await Task.WhenAll(ready.Select(s => _h.Agents.RunAsync(c, project, Job(s, plan, project, ix)))).ConfigureAwait(false); rep.Agents.AddRange(run);
                    if (run.Any(a => a.State == "cancelled") && c.Token.IsCancellationRequested) throw new OperationCanceledException();
                    foreach (var a in run.Where(a => a.State == "completed" && a.Patch == null)) x.DoneSteps.Add(a.StepId); // шаг без изменений файлов
                    var good = run.Where(a => a.Patch != null && a.State == "completed").ToList(); if (good.Count == 0) continue;
                    var conf = new List<PatchConflict>(); var patch = good.Count == 1 ? good[0].Patch : _h.Patches.Integrate(c, good.Select(a => a.Patch).ToList(), out conf);
                    if (patch == null) { rep.Conflicts.AddRange(conf); rep.Reason = "Изменения агентов конфликтуют; файлы проекта не тронуты"; stop = true; break; }
                    var imp = ImpactAnalyzer.Analyze(ix, patch.Files.Where(f => f.Action != "create").Select(f => f.Path)); if (imp.Category == "изменение публичного API" && imp.Callers.Count > 0) _h.Patches.AddRisk(patch, "Публичный API: внешних обращений " + imp.Callers.Count);
                    Say("Независимое ревью"); var rv = await _h.Reviews.ReviewAsync(c, project, patch, plan.ToText()).ConfigureAwait(false); rep.Reviews.AddRange(rv); x.Reviews.AddRange(rv);
                    Say("Ожидаю решения по изменениям"); rep.Patches.Add(patch); if (!await approver.ApproveAsync(c, patch, string.Join("; ", good.Select(a => a.Title)), rv).ConfigureAwait(false)) { rep.Reason = "Изменения отклонены"; x.UserApproved = false; stop = true; break; }
                    await _h.Patches.ApplyAsync(c, patch, project.Policy).ConfigureAwait(false); x.Patches.Add(patch); foreach (var a in good) x.DoneSteps.Add(a.StepId); ix = _h.Indexer.Get(project.Path, c.Token);
                }
                if (x.Patches.Count > 0)
                {
                    foreach (var p in Affected(ix, x.Patches.SelectMany(q => q.Files.Select(f => f.Target)).ToList()))
                    {
                        if (p.Commands.ContainsKey(BuildKind.Build)) { Say("Сборка: " + p.Name); x.Build[p.Id] = await CheckAsync(c, project, p, BuildKind.Build, approver, rep, Say).ConfigureAwait(false); }
                        if (p.Commands.ContainsKey(BuildKind.Test) && !(x.Build.TryGetValue(p.Id, out var b) && b.Status == "FAIL"))
                        {
                            Say("Тесты: " + p.Name); int n = x.Patches.Count; x.Tests[p.Id] = await CheckAsync(c, project, p, BuildKind.Test, approver, rep, Say).ConfigureAwait(false);
                            if (x.Patches.Count > n && x.Build.ContainsKey(p.Id)) x.Build[p.Id] = await _h.Build.RunAsync(c, p, BuildKind.Build, project.Policy).ConfigureAwait(false); // код изменён отладкой
                        }
                        if (p.Commands.ContainsKey(BuildKind.Lint)) { Say("Статический анализ: " + p.Name); x.Lint[p.Id] = await _h.Build.RunAsync(c, p, BuildKind.Lint, project.Policy).ConfigureAwait(false); }
                    }
                }
                x.Findings = rep.Reviews.SelectMany(r => r.Findings).ToList(); rep.Gates = _h.Quality.Evaluate(c, x);
                bool all = plan.Steps.All(s => x.DoneSteps.Contains(s.Id)); bool fail = rep.Gates.Any(g => g.Status == "FAIL");
                rep.Status = rep.Debug?.Status == "NEEDS_HUMAN_REVIEW" || rep.Conflicts.Count > 0 ? "NEEDS_HUMAN_REVIEW" : all && !fail && !stop ? "COMPLETED" : x.DoneSteps.Count > 0 ? "PARTIAL" : "FAILED";
                if (rep.Reason.Length == 0 && rep.Status != "COMPLETED") rep.Reason = rep.Debug?.Reason ?? (!all ? "Не все шаги выполнены: " + string.Join("; ", rep.Agents.Where(a => a.Error != null).Select(a => a.Title + " — " + a.Error)) : "Есть непройденные проверки");
                if (rep.Status == "COMPLETED") { var h = await _h.Hooks.FireAsync(c, "before.task.complete", new JObj { ["operation_id"] = c.OperationId, ["root"] = project.Path }).ConfigureAwait(false); if (h.Blocked) { rep.Status = "PARTIAL"; rep.Reason = h.Reason; } }
            }
            catch (OperationCanceledException) { rep.Status = "CANCELLED"; rep.Reason = "Отменено пользователем; уже применённые изменения сохранены"; }
            catch (Exception e) when (!(e is OutOfMemoryException)) { rep.Status = x.Patches.Count > 0 ? "PARTIAL" : "FAILED"; rep.Reason = Sanitizer.Redact(e.Message); _h.Log.Error("hods", "workflow", "workflow.failed", c, e); }
            _h.Projects.SetTaskStatus(plan.TaskId, rep.Status); _h.Projects.FinishOperation(c, rep.Status, rep.Reason);
            var dir = Path.Combine(_h.Paths.Artifacts, c.OperationId); Directory.CreateDirectory(dir); File.WriteAllText(Path.Combine(dir, "report.txt"), Sanitizer.Redact(rep.ToText()), new UTF8Encoding(true));
            await _h.Hooks.FireAsync(c.WithToken(default), "operation.completed", new JObj { ["status"] = rep.Status }).ConfigureAwait(false); return rep;
        }

        /// <summary>Профили сборки, в каталогах которых лежат затронутые файлы.</summary>
        private static List<BuildProfile> Affected(ProjectIndex ix, List<string> files) => BuildService.Detect(ix).Where(p => p.Directory.Length == 0 || files.Any(f => f.StartsWith(p.Directory + "/", StringComparison.OrdinalIgnoreCase))).ToList();

        /// <summary>Запуск с переходом в Debug Loop при ошибке. Возвращается результат последнего фактического запуска.</summary>
        private async Task<BuildResult> CheckAsync(OperationContext c, Project project, BuildProfile p, BuildKind kind, IPatchApprover approver, WorkflowReport rep, Action<string> say)
        {
            var r = await _h.Build.RunAsync(c, p, kind, project.Policy).ConfigureAwait(false); if (r.Status != "FAIL") return r;
            var d = await _h.Debug.RunAsync(c, project, p, r, approver, say).ConfigureAwait(false);
            if (rep.Debug != null) { d.Iterations.InsertRange(0, rep.Debug.Iterations); if (rep.Debug.Status == "NEEDS_HUMAN_REVIEW") { d.Status = rep.Debug.Status; d.Reason = rep.Debug.Reason; } }
            rep.Debug = d; rep.Patches.AddRange(d.Patches); rep.Input.Patches.AddRange(d.Patches);
            var rv = d.Reviews.Where(v => d.Patches.Any(q => q.Id == v.PatchId)).ToList(); rep.Reviews.AddRange(rv); rep.Input.Reviews.AddRange(rv);
            return d.Final;
        }

        /// <summary>Итоговое решение пользователя (G9). Разрешение на commit и push запрашивается отдельно.</summary>
        public void Decide(OperationContext c, WorkflowReport r, bool approve, string user) { r.Input.UserApproved = approve; r.Input.Findings = r.Reviews.SelectMany(v => v.Findings).ToList(); r.Gates = _h.Quality.Evaluate(c, r.Input); r.Ready = QualityEngine.ReleaseReady(r.Gates); _h.Permissions.Record(c, Ids.New("apr"), "AcceptResult", r.OperationId, "обычный", approve); }

        private AgentJob Job(PlanStep s, Plan plan, Project project, ProjectIndex ix) => new AgentJob
        {
            StepId = s.Id, Title = s.Title, Role = s.Role, Type = s.Role == "tester" ? AgentType.Test : s.Role == "documenter" ? AgentType.Documentation : AgentType.Code, WriteScope = s.Files, Requirements = { plan.Id + ":v" + plan.Version + ":" + s.Id },
            Instructions = "Цель всей работы: " + plan.Goal + "\nТвой шаг " + s.Id + ": " + s.Title + "\n" + s.Description + "\nОжидаемый результат: " + s.Expected + "\nПроверка: " + s.TestPlan + "\nГотово, когда: " + s.Acceptance + "\nВыполни только этот шаг.",
            Context = PlanManager.Overview(ix, s.Title + " " + s.Description, project, _h.Memory, plan.TaskId, s.Files, 6)
        };
    }

    /// <summary>Сборка приложения: создаёт и связывает все сервисы Core и HODS.</summary>
    public sealed class StudioHost : IDisposable
    {
        public const string Version = "0.1.0";
        public AppPaths Paths { get; } public Database Db { get; } public LogManager Log { get; } public StudioConfig Config { get; private set; } public ISecretStore Secrets { get; } public CapabilityRegistry Capabilities { get; } public ProviderRegistry Providers { get; } = new ProviderRegistry(); public Orchestrator Orchestrator { get; }
        public PermissionManager Permissions { get; } public HookEngine Hooks { get; } public BlobStore Blobs { get; } public CheckpointManager Checkpoints { get; } public PatchManager Patches { get; } public ToolBroker Tools { get; } public GitService Git { get; } public ProjectIndexer Indexer { get; } public ProjectManager Projects { get; } public MemoryManager Memory { get; } public Gateway Gateway { get; }
        public PlanManager Plans { get; } public AgentRuntime Agents { get; } public ReviewManager Reviews { get; } public QualityEngine Quality { get; } public BuildService Build { get; } public DebugLoop Debug { get; } public SkillManager Skills { get; } public SessionManager Sessions { get; } public BackupService Backup { get; } public DevelopmentWorkflow Workflow { get; }
        public string MigrationBackup { get; } public JObj Recovery { get; } public string ConfigError { get; }

        public StudioHost(AppPaths paths, ISecretStore secrets = null, IApprovalGate gate = null, string agentPath = null)
        {
            Paths = paths; Db = new Database(paths.Database); MigrationBackup = Migrations.Apply(Db, paths.Backups);
            try { Config = StudioConfig.Load(paths.Config); }
            catch (JsonException e)
            {
                // Повреждённые настройки сохраняются рядом, приложение запускается со значениями по умолчанию.
                var bad = paths.Config + ".invalid-" + DateTime.UtcNow.ToString("yyyyMMddHHmmss"); File.Move(paths.Config, bad); Config = new StudioConfig(); ConfigError = "Файл настроек повреждён (" + e.Message + "). Он сохранён как " + bad;
            }
            Log = new LogManager(Db, maxRows: Config.LogRetentionRows); Secrets = secrets ?? new DpapiSecretStore(paths.Secrets, Log); Capabilities = new CapabilityRegistry(Db); Orchestrator = new Orchestrator(Providers, Capabilities, Log, () => Config.Roles); RegisterProviders();
            Permissions = new PermissionManager(Db, Log, gate); Hooks = new HookEngine(Db, Log); Blobs = new BlobStore(paths.Blobs); Checkpoints = new CheckpointManager(Db, Log, Blobs); Patches = new PatchManager(Db, Log, Blobs, Checkpoints, Hooks, Permissions, paths.Workspaces);
            Tools = new ToolBroker(Db, Log, Permissions, Hooks, Checkpoints, paths, agentPath); Git = new GitService(Tools, Permissions, Hooks, Log); Indexer = new ProjectIndexer(Log); Projects = new ProjectManager(Db, Log); Memory = new MemoryManager(Db, Log); Gateway = new Gateway(Orchestrator, Permissions, Log);
            Plans = new PlanManager(Db, Log, Gateway, Indexer, Memory); Agents = new AgentRuntime(Db, Log, Gateway, Patches, Checkpoints, Tools, Hooks, Permissions, paths); Reviews = new ReviewManager(Db, Log, Gateway, Patches, Orchestrator); Quality = new QualityEngine(Db, Log, Blobs); Build = new BuildService(Db, Log, Tools, Hooks);
            Debug = new DebugLoop(Agents, Patches, Build, Reviews, Checkpoints, Log, () => Config.DebugIterations); Skills = new SkillManager(Db, Log, Agents, paths.Skills); Sessions = new SessionManager(Db, Log); Backup = new BackupService(Db, Log, paths); Workflow = new DevelopmentWorkflow(this);
            BuiltInHooks(); Patches.Applied += (root, files) => Indexer.Invalidate(root); Recovery = Sessions.Recover(Tools);
            foreach (var d in Directory.GetDirectories(paths.Workspaces)) try { Directory.Delete(d, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            Log.Info("system", "host", "app.started", null, new JObj { ["version"] = Version, ["os"] = Environment.OSVersion.VersionString, ["runtime"] = Environment.Version.ToString(), ["schema"] = Migrations.VersionOf(Db) });
        }

        private void RegisterProviders()
        {
            foreach (var p in Providers.All.OfType<IDisposable>().ToList()) p.Dispose();
            foreach (var p in Config.Providers) Providers.Register(new ChatCompletionsProvider(p, Secrets, Capabilities, Log));
        }

        /// <summary>Применяет настройки без перезапуска. Проверка адресов выполняется до сохранения.</summary>
        public void ApplyConfig(StudioConfig c)
        {
            foreach (var p in c.Providers) new ChatCompletionsProvider(p, Secrets, Capabilities, Log).Dispose();
            c.Save(Paths.Config); Config = c; RegisterProviders(); Log.Audit("config.changed", null, new JObj { ["providers"] = c.Providers.Select(p => p.Id + "=" + p.Model).ToList() });
        }

        private void BuiltInHooks()
        {
            Task<HookResult> R(string block = null, string note = null) => Task.FromResult(block != null ? HookResult.Block(block) : new HookResult { Reason = note });
            Hooks.Register(new Hook { Id = "core.workspace-boundary", Event = "before.file.write", FailClosed = true, Description = "Файл находится внутри workspace и не относится к защищённым", Action = (c, p) => { var g = new WorkspaceGuard(p.Str("root")); try { g.ResolveForWrite(p.Str("path"), c.WriteScope); g.ResolveForWrite(p.Str("old_path") ?? p.Str("path"), c.WriteScope); return R(); } catch (WorkspaceViolationException e) { return R(e.Message); } } });
            Hooks.Register(new Hook
            {
                Id = "core.secret-scan", Event = "before.file.write", FailClosed = true, Description = "Изменение не добавляет в проект секреты",
                Condition = p => p.Str("blob") != null && p.Str("action") != "delete" && p.Str("action") != "rename",
                Action = (c, p) => { var t = TextFile.Decode(Blobs.Get(p.Str("blob"))); if (t == null) return R(); var g = new WorkspaceGuard(p.Str("root")); var f = g.Resolve(p.Str("path")); int old = File.Exists(f) ? Sanitizer.Scan(TextFile.Load(f)?.Text).Count : 0; var now = Sanitizer.Scan(t.Text); return now.Count > old ? R("Изменение добавляет секрет (" + now.Last().Kind + ", строка " + now.Last().Line + ")") : R(); }
            });
            Hooks.Register(new Hook { Id = "core.json-syntax", Event = "after.file.write", Type = "collect", Description = "Синтаксис JSON после записи", Condition = p => (p.Str("path") ?? "").EndsWith(".json", StringComparison.OrdinalIgnoreCase), Action = (c, p) => { var f = new WorkspaceGuard(p.Str("root")).Resolve(p.Str("path")); if (!File.Exists(f)) return R(); try { Json.Parse(TextFile.Load(f)?.Text ?? ""); return R(); } catch (JsonException e) { return R(null, "Некорректный JSON: " + e.Message); } } });
            Hooks.Register(new Hook { Id = "core.reindex", Event = "after.command", Type = "collect", Description = "Индекс помечается устаревшим после команд", Action = (c, p) => { Indexer.Invalidate(p.Str("root")); return R(); } });
            Hooks.Register(new Hook { Id = "core.commit-findings", Event = "before.git.commit", FailClosed = true, Description = "Нет открытых блокирующих замечаний ревью", Action = (c, p) => { var n = Reviews.ForProject(c.ProjectId).Count(f => f.Blocking && Patches.Get(f.PatchId)?.Status == "APPLIED"); return n > 0 ? R("Открытых блокирующих замечаний: " + n) : R(); } });
            Hooks.Register(new Hook { Id = "core.no-running-processes", Event = "before.task.complete", FailClosed = true, Description = "Все процессы операции завершены", Action = (c, p) => Tools.Running.Any(r => r.OperationId == p.Str("operation_id")) ? R("Есть незавершённые процессы") : R() });
        }

        public OperationContext NewOperation(Project p, AutonomyMode mode, System.Threading.CancellationToken token = default) => OperationContext.Create(Environment.UserName, p.Id, p.Path, mode, token);
        public void Dispose() { Log.Info("system", "host", "app.stopped"); foreach (var p in Providers.All.OfType<IDisposable>()) p.Dispose(); Log.Dispose(); Db.Dispose(); }
    }
}
