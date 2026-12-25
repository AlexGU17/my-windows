using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using HOrchestra.Core;

namespace HOrchestra.Hods
{
    public sealed class PlanStep
    {
        public string Id, Title, Role = "coder", Description = "", Expected = "", TestPlan = "", Acceptance = ""; public List<string> Files = new List<string>(), DependsOn = new List<string>();
        public JObj ToJson() => new JObj { ["id"] = Id, ["title"] = Title, ["role"] = Role, ["description"] = Description, ["expected_output"] = Expected, ["test_plan"] = TestPlan, ["acceptance"] = Acceptance, ["files"] = Files, ["depends_on"] = DependsOn };
        public static PlanStep From(JObj j) => new PlanStep { Id = j.Str("id"), Title = j.Str("title", ""), Role = j.Str("role", "coder"), Description = j.Str("description", ""), Expected = j.Str("expected_output", ""), TestPlan = j.Str("test_plan", ""), Acceptance = j.Str("acceptance", ""), Files = j.Strs("files"), DependsOn = j.Strs("depends_on") };
    }

    public sealed class Plan
    {
        public string Id, TaskId, Author, Status = "DRAFT", Goal = "", CurrentState = "", Rollback = "", ApprovedBy, CreatedAt; public int Version = 1;
        public List<string> Assumptions = new List<string>(), Risks = new List<string>(), Tests = new List<string>(), Acceptance = new List<string>(), Remarks = new List<string>(); public List<PlanStep> Steps = new List<PlanStep>(); public JObj Impact;

        public JObj Body() => new JObj { ["goal"] = Goal, ["current_state"] = CurrentState, ["assumptions"] = Assumptions, ["steps"] = Steps.Select(s => s.ToJson()).ToList(), ["risks"] = Risks, ["tests"] = Tests, ["acceptance"] = Acceptance, ["rollback"] = Rollback, ["remarks"] = Remarks, ["impact"] = Impact };
        public static Plan FromBody(JObj j) => new Plan { Goal = j.Str("goal", ""), CurrentState = j.Str("current_state", ""), Assumptions = j.Strs("assumptions"), Steps = j.Objs("steps").Select(PlanStep.From).ToList(), Risks = j.Strs("risks"), Tests = j.Strs("tests"), Acceptance = j.Strs("acceptance"), Rollback = j.Str("rollback", ""), Remarks = j.Strs("remarks"), Impact = j.Obj("impact") };

        /// <summary>Уровни исполнения: шаги одного уровня независимы и не пересекаются по файлам.</summary>
        public List<List<PlanStep>> Levels()
        {
            var left = Steps.ToList(); var done = new HashSet<string>(); var res = new List<List<PlanStep>>();
            while (left.Count > 0)
            {
                var ready = left.Where(s => s.DependsOn.All(done.Contains)).ToList(); if (ready.Count == 0) throw new InvalidDataException("Циклическая зависимость шагов плана: " + string.Join(", ", left.Select(s => s.Id)));
                var level = new List<PlanStep>(); var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var s in ready) { if (level.Count > 0 && (s.Files.Count == 0 || s.Files.Any(used.Contains) || level.Any(x => x.Files.Count == 0))) continue; level.Add(s); foreach (var f in s.Files) used.Add(f); }
                foreach (var s in level) { left.Remove(s); done.Add(s.Id); } res.Add(level);
            }
            return res;
        }

        public void Validate(string root)
        {
            if (string.IsNullOrWhiteSpace(Goal)) throw new InvalidDataException("В плане нет цели");
            if (Steps.Count == 0) throw new InvalidDataException("В плане нет шагов"); if (Steps.Count > 60) throw new InvalidDataException("Слишком много шагов: " + Steps.Count);
            if (Steps.Any(s => string.IsNullOrWhiteSpace(s.Id)) || Steps.GroupBy(s => s.Id).Any(g => g.Count() > 1)) throw new InvalidDataException("Идентификаторы шагов должны быть заполнены и уникальны");
            var ids = new HashSet<string>(Steps.Select(s => s.Id)); var g1 = new WorkspaceGuard(root);
            foreach (var s in Steps)
            {
                var bad = s.DependsOn.FirstOrDefault(d => !ids.Contains(d)); if (bad != null) throw new InvalidDataException("Шаг " + s.Id + " зависит от несуществующего шага " + bad);
                s.Files = s.Files.Select(f => { g1.ResolveForWrite(f.TrimEnd('/'), null); return g1.Normalize(f); }).ToList();
                if (s.Role != "coder" && s.Role != "tester" && s.Role != "documenter") s.Role = "coder";
            }
            Levels();
        }

        public string ToText()
        {
            var sb = new StringBuilder("Цель: " + Goal + "\n"); void L(string h, IEnumerable<string> x) { var a = x.ToList(); if (a.Count > 0) sb.Append("\n" + h + ":\n" + string.Join("\n", a.Select(i => "• " + i)) + "\n"); }
            if (CurrentState.Length > 0) sb.Append("\nТекущее состояние: " + CurrentState + "\n"); L("Предпосылки", Assumptions); sb.Append("\nШаги:\n");
            foreach (var s in Steps) sb.Append(s.Id + ". " + s.Title + " [" + s.Role + "]" + (s.DependsOn.Count > 0 ? " после " + string.Join(", ", s.DependsOn) : "") + "\n   " + s.Description + (s.Files.Count > 0 ? "\n   Файлы: " + string.Join(", ", s.Files) : "") + (s.Acceptance.Length > 0 ? "\n   Готово, когда: " + s.Acceptance : "") + "\n");
            L("Риски", Risks); L("Тесты", Tests); L("Критерии готовности", Acceptance); if (Rollback.Length > 0) sb.Append("\nОткат: " + Rollback + "\n"); L("Замечания моделей (без сокращений)", Remarks);
            return sb.ToString();
        }
    }

    public sealed class PlanManager
    {
        private readonly Database _db; private readonly LogManager _log; private readonly Gateway _gw; private readonly ProjectIndexer _ix; private readonly MemoryManager _mem;
        public PlanManager(Database db, LogManager log, Gateway gw, ProjectIndexer ix, MemoryManager mem) { _db = db; _log = log; _gw = gw; _ix = ix; _mem = mem; }

        private const string Schema = "Верни только JSON: {\"goal\":\"\",\"current_state\":\"\",\"assumptions\":[\"\"],\"steps\":[{\"id\":\"1\",\"title\":\"\",\"role\":\"coder|tester|documenter\",\"description\":\"\",\"files\":[\"относительный/путь\"],\"depends_on\":[],\"expected_output\":\"\",\"test_plan\":\"\",\"acceptance\":\"\"}],\"risks\":[\"\"],\"tests\":[\"\"],\"acceptance\":[\"\"],\"rollback\":\"\"}. " +
            "Каждый изменяемый или создаваемый файл укажи в files. Шаги, меняющие один файл, свяжи через depends_on. Не планируй установку программ, push и merge.";

        /// <summary>Сохраняет план новой версией; прежние версии не меняются (PLAN-03).</summary>
        public Plan Save(Plan p, string root)
        {
            p.Validate(root); p.CreatedAt = Time.Now();
            _db.Tx(() =>
            {
                if (p.Id == null) { p.Id = Ids.New("plan"); p.Version = 1; } else { p.Version = (int)_db.Scalar("SELECT COALESCE(MAX(version),0) FROM plans WHERE plan_id=?", p.Id) + 1; _db.Exec("UPDATE plans SET status='SUPERSEDED' WHERE plan_id=? AND status IN ('DRAFT','APPROVED')", p.Id); }
                p.Status = "DRAFT"; p.ApprovedBy = null; _db.Exec("INSERT INTO plans(plan_id,version,task_id,author,status,body,created_at) VALUES(?,?,?,?,?,?,?)", p.Id, p.Version, p.TaskId, p.Author, p.Status, Json.Write(p.Body()), p.CreatedAt);
            });
            return p;
        }

        public Plan Get(string id, int? version = null) { var r = version == null ? _db.One("SELECT * FROM plans WHERE plan_id=? ORDER BY version DESC LIMIT 1", id) : _db.One("SELECT * FROM plans WHERE plan_id=? AND version=?", id, version); return r == null ? null : Read(r); }
        public Plan ForTask(string taskId) { var r = _db.One("SELECT * FROM plans WHERE task_id=? ORDER BY created_at DESC, version DESC LIMIT 1", taskId); return r == null ? null : Read(r); }
        private static Plan Read(JObj r) { var p = Plan.FromBody(Json.ParseObj(r.Str("body"))); p.Id = r.Str("plan_id"); p.Version = r.Int("version"); p.TaskId = r.Str("task_id"); p.Author = r.Str("author"); p.Status = r.Str("status"); p.ApprovedBy = r.Str("approved_by"); p.CreatedAt = r.Str("created_at"); return p; }

        public void Approve(OperationContext c, Plan p, string user) => Decide(c, p, "APPROVED", user);
        public void Reject(OperationContext c, Plan p, string user) => Decide(c, p, "REJECTED", user);
        private void Decide(OperationContext c, Plan p, string status, string user)
        {
            if (_db.Exec("UPDATE plans SET status=?,approved_by=? WHERE plan_id=? AND version=? AND status='DRAFT' AND version=(SELECT MAX(version) FROM plans WHERE plan_id=?)", status, user, p.Id, p.Version, p.Id) != 1) throw new InvalidOperationException("Решение возможно только по последней неутверждённой версии плана");
            p.Status = status; p.ApprovedBy = user; _log.Audit("plan." + status.ToLowerInvariant(), c, new JObj { ["plan_id"] = p.Id, ["version"] = p.Version, ["approver"] = user });
        }

        /// <summary>
        /// Plan Mode: основной план, независимые замечания остальных моделей, итоговый вариант. Ни один файл проекта не меняется —
        /// контекст принудительно ограничен режимом Plan.
        /// </summary>
        public async Task<Plan> GenerateAsync(OperationContext ctx, Project project, string taskId, string request, Action<string> progress = null)
        {
            var c = ctx.Mode == AutonomyMode.Plan ? ctx.ForTask(taskId) : ctx.Restrict(AutonomyMode.Plan).ForTask(taskId); void Say(string s) => progress?.Invoke(s);
            Say("Изучаю проект"); var ix = await Task.Run(() => _ix.Get(project.Path, c.Token)).ConfigureAwait(false); var fr = Overview(ix, request, project, _mem, taskId);
            Say("Составляю план"); var main = await _gw.AskAsync(c, "planner", "Составь план изменения программного проекта. " + Schema, "Задача пользователя:\n" + request, fr, project.Policy, true).ConfigureAwait(false);
            var first = Parse(main, "план"); first.TaskId = taskId; first.Author = main.Result.ProviderId; first.Validate(project.Path);
            if (main.UsedFallback) first.Remarks.Add("Исполнитель: " + main.Explanation);
            Say("Собираю независимые замечания"); var draft = Json.Write(first.Body());
            var crit = await _gw.AskManyAsync(c, "plan-critic", "Независимо проверь план: полнота, ошибки архитектуры, пропущенные шаги, риски, тесты. Верни только JSON {\"issues\":[{\"severity\":\"HIGH|MEDIUM|LOW\",\"text\":\"\"}]}. Если замечаний нет — пустой список.",
                "Задача пользователя:\n" + request, fr.Concat(new[] { new Fragment { Source = "план", Text = draft, Priority = 9 } }).ToList(), project.Policy, true, 3, new HashSet<string> { main.Result.ProviderId }).ConfigureAwait(false);
            var remarks = new List<string>();
            foreach (var r in crit)
            {
                var j = r.Ok ? Json.ExtractObj(r.Text) : null;
                if (j == null) { remarks.Add(r.ProviderId + ": замечания не получены (" + (r.ErrorCode ?? "ответ не в формате JSON") + ")"); continue; }
                var iss = j.Objs("issues"); if (iss.Count == 0) remarks.Add(r.ProviderId + ": замечаний нет");
                remarks.AddRange(iss.Select(i => r.ProviderId + " [" + i.Str("severity", "MEDIUM") + "]: " + i.Str("text", "")));
            }
            if (crit.Count == 0) remarks.Add("Независимая проверка плана не выполнена: нет других доступных моделей");
            var final = first;
            if (crit.Any(r => r.Ok) && remarks.Any(r => r.Contains("[")))
            {
                Say("Учитываю замечания");
                var fin = await _gw.AskAsync(c, "planner", "Уточни план с учётом замечаний. Несогласие с замечанием объясни в risks или assumptions. " + Schema, "Задача пользователя:\n" + request, fr.Concat(new[] { new Fragment { Source = "план", Text = draft, Priority = 9 }, new Fragment { Source = "замечания", Text = string.Join("\n", remarks), Priority = 9 } }).ToList(), project.Policy, true).ConfigureAwait(false);
                try { var f = Parse(fin, "итоговый план"); f.TaskId = taskId; f.Author = fin.Result.ProviderId; f.Remarks.AddRange(first.Remarks); f.Validate(project.Path); final = f; }
                catch (Exception e) when (e is InvalidDataException || e is InvalidOperationException || e is WorkspaceViolationException) { remarks.Add("Итоговая редакция не получена, показан первичный план: " + e.Message); }
            }
            final.Remarks.AddRange(remarks); var files = final.Steps.SelectMany(s => s.Files).Distinct().ToList(); var imp = ImpactAnalyzer.Analyze(ix, files); final.Impact = imp.ToJson(); final.Risks.Add("Влияние: " + imp.Category + "; зависимых файлов: " + imp.Dependents.Count + (imp.Incomplete ? " (карта зависимостей неполна)" : ""));
            if (final.Rollback.Length == 0) final.Rollback = "Перед каждым применением создаётся checkpoint; откат доступен по файлу, patch или всей операции.";
            Save(final, project.Path); _log.Audit("plan.generated", c, new JObj { ["plan_id"] = final.Id, ["version"] = final.Version, ["provider_id"] = final.Author, ["status"] = final.Status });
            return final;
        }

        private static Plan Parse(RoutedResult r, string what)
        {
            if (!r.Ok) throw new InvalidOperationException("Не получен " + what + ". " + r.Explanation);
            var j = Json.ExtractObj(r.Result.Text); if (j == null || j.Objs("steps").Count == 0) throw new InvalidDataException("Модель " + r.Result.ProviderId + " вернула " + what + " не в том формате");
            return Plan.FromBody(j);
        }

        /// <summary>Обзор проекта для модели: структура, инструкции, память и файлы, релевантные запросу. Репозиторий целиком не отправляется.</summary>
        public static List<Fragment> Overview(ProjectIndex ix, string request, Project p, MemoryManager mem, string taskId, IEnumerable<string> extraFiles = null, int maxFiles = 8)
        {
            var words = new HashSet<string>(System.Text.RegularExpressions.Regex.Matches(request, @"[A-Za-z_][\w.]{2,}|[А-Яа-яЁё]{4,}").Cast<System.Text.RegularExpressions.Match>().Select(m => m.Value.ToLowerInvariant()));
            var scored = ix.Files.Values.Where(f => f.Language != null || f.IsConfig || f.Path.EndsWith(".md", StringComparison.OrdinalIgnoreCase)).Select(f => new { f, s = words.Count(w => f.Path.ToLowerInvariant().Contains(w)) * 5 + f.Symbols.Count(s => words.Contains(s.Name.ToLowerInvariant())) * 8 + (f.IsEntry ? 2 : 0) + (f.IsConfig ? 2 : 0) }).Where(x => x.s > 0).OrderByDescending(x => x.s).Select(x => x.f.Path);
            var pick = (extraFiles ?? new string[0]).Concat(scored).Distinct(StringComparer.OrdinalIgnoreCase).Take(maxFiles).ToList();
            var tree = string.Join("\n", ix.Files.Values.Take(1500).Select(f => f.Path + (f.Symbols.Count > 0 ? " — " + string.Join(", ", f.Symbols.Where(s => s.Kind != "method").Select(s => s.Name).Distinct().Take(6)) : "")));
            if (tree.Length > 24000) tree = tree.Substring(0, 24000) + "\n… список сокращён";
            var fr = new List<Fragment> { new Fragment { Source = "структура проекта", Text = "Файлов: " + ix.Files.Count + ", языки: " + string.Join(", ", ix.Languages) + ", сборка: " + string.Join(", ", ix.BuildFiles.Take(20)) + "\n" + tree, Priority = 5 } };
            foreach (var i in MemoryManager.Instructions(p.Path, pick)) fr.Add(new Fragment { Source = i.Key, Text = i.Value, Priority = 8 });
            foreach (var m in mem.ForContext(p.Id, pick, taskId)) fr.Add(new Fragment { Source = "память:" + m.Scope, Text = m.Content, Priority = 8, Trusted = m.Source.Bool("imported") == false && m.Source.Str("type") == "user" });
            var g = new WorkspaceGuard(p.Path);
            foreach (var f in pick) try { var full = g.ResolveForAgentRead(f); if (File.Exists(full) && new FileInfo(full).Length < 200000) { var t = TextFile.Load(full); if (t != null) fr.Add(new Fragment { Source = f, Text = t.Text, Priority = 4 }); } } catch (WorkspaceViolationException) { }
            return fr;
        }
    }
}
