using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using HOrchestra.Core;

namespace HOrchestra.Hods
{
    public sealed class Finding
    {
        public string Id, PatchId, Reviewer, Aspect, Severity, Status = "OPEN", File, Category, Rationale, Evidence, Reproduction, Fix, Resolution; public int LineFrom, LineTo;
        public bool Blocking => (Severity == "BLOCKER" || Severity == "CRITICAL") && Status != "VERIFIED" && Status != "WAIVED";
        public JObj Body() => new JObj { ["file"] = File, ["line_from"] = LineFrom, ["line_to"] = LineTo, ["category"] = Category, ["rationale"] = Rationale, ["evidence"] = Evidence, ["reproduction"] = Reproduction, ["suggested_fix"] = Fix, ["resolution"] = Resolution };
    }

    /// <summary>Один завершённый или сорванный проход ревью.</summary>
    public sealed class ReviewPass { public string PatchId, PatchHash, Reviewer, Aspect, State; public List<Finding> Findings = new List<Finding>(); public string Error; }

    /// <summary>Независимое ревью (ТЗ 16): автор patch исключён, рецензенты не видят выводов друг друга, версия diff фиксирована хешем.</summary>
    public sealed class ReviewManager
    {
        public static readonly string[] Severities = { "BLOCKER", "CRITICAL", "HIGH", "MEDIUM", "LOW", "INFO" };
        private readonly Database _db; private readonly LogManager _log; private readonly Gateway _gw; private readonly PatchManager _patches; private readonly Orchestrator _orc;
        public ReviewManager(Database db, LogManager log, Gateway gw, PatchManager patches, Orchestrator orc) { _db = db; _log = log; _gw = gw; _orc = orc; _patches = patches; }

        private const string Format = "Верни только JSON {\"findings\":[{\"file\":\"путь\",\"line_from\":1,\"line_to\":1,\"severity\":\"BLOCKER|CRITICAL|HIGH|MEDIUM|LOW|INFO\",\"category\":\"requirements|architecture|correctness|tests|security|regression\",\"rationale\":\"\",\"evidence\":\"\",\"reproduction\":\"\",\"suggested_fix\":\"\"}]}. Номера строк — по новой версии файла. Нет замечаний — пустой список. Не выдумывай результаты запусков.";
        private static readonly string[] Aspects = { "корректность, соответствие требованиям, тесты и регрессии", "безопасность и архитектура" };

        private static HashSet<string> Authors(Patch p) => new HashSet<string>((p.AuthorProvider ?? "").Split(',').Select(x => x.Trim()).Where(x => x.Length > 0));

        public async Task<List<ReviewPass>> ReviewAsync(OperationContext c, Project project, Patch patch, string requirements)
        {
            // Объединённый patch проверяется по частям, чтобы для каждой части нашёлся рецензент, который её не писал.
            var parts = patch.Sources.Count > 0 ? patch.Sources.Select(_patches.Get).Where(p => p != null).ToList() : new List<Patch> { patch }; var res = new List<ReviewPass>();
            foreach (var p in parts)
            {
                int need = patch.Risk == "HIGH" ? 2 : 1; var used = Authors(p); var text = _patches.SelectedUnifiedDiff(p); var diff = new List<Fragment> { new Fragment { Source = "diff", Text = text, Priority = 10 } };
                var tasks = new List<Task<ReviewPass>>();
                for (int i = 0; i < need; i++)
                {
                    // Рецензенты выбираются до начала проверок и не пересекаются.
                    var id = _orc.Candidates(i == 0 ? "reviewer" : "security", used).FirstOrDefault()?.Config.Id;
                    if (id == null) { res.Add(Store(c, p, new ReviewPass { Reviewer = "—", Aspect = Aspects[i], State = "NOT TESTED", Error = "Нет доступного рецензента, который не участвовал в подготовке изменения" })); continue; }
                    used.Add(id); var only = new HashSet<string>(_orc.Candidates(i == 0 ? "reviewer" : "security").Select(x => x.Config.Id).Where(x => x != id)); int k = i; tasks.Add(OneAsync(c, project, p, requirements, diff, k, id, only));
                }
                foreach (var t in tasks) res.Add(Store(c, p, await t.ConfigureAwait(false)));
            }
            return res;
        }


        private async Task<ReviewPass> OneAsync(OperationContext c, Project project, Patch p, string requirements, List<Fragment> diff, int aspect, string reviewer, HashSet<string> exclude)
        {
            var pass = new ReviewPass { Reviewer = reviewer, Aspect = Aspects[aspect] };
            var r = await _gw.AskAsync(c, aspect == 0 ? "reviewer" : "security", "Ты независимый рецензент. Аспект: " + Aspects[aspect] + ". " + Format, "Требования:\n" + requirements + "\n\nПроверь изменение.", diff, project.Policy, true, exclude).ConfigureAwait(false);
            if (!r.Ok) { pass.State = "FAILED"; pass.Error = r.Explanation; return pass; }
            // Diff, который не поместился в контекст, не считается проверенным.
            var rep = _gw.Reports.LastOrDefault(x => x.OperationId == c.OperationId && x.Providers == reviewer && x.Dropped.Any(d => d.StartsWith("diff", StringComparison.Ordinal))); if (rep != null) { pass.State = "FAILED"; pass.Error = "Изменение слишком велико для контекста рецензента"; return pass; }
            var j = Json.ExtractObj(r.Result.Text); if (j == null || !j.ContainsKey("findings")) { pass.State = "FAILED"; pass.Error = "Ответ рецензента не в формате JSON"; return pass; }
            pass.State = "COMPLETED"; var paths = new HashSet<string>(p.Files.SelectMany(f => new[] { f.Path, f.Target }), StringComparer.OrdinalIgnoreCase);
            foreach (var f in j.Objs("findings").Take(200))
            {
                var sev = (f.Str("severity") ?? "").ToUpperInvariant(); var path = (f.Str("file") ?? "").Replace('\\', '/').TrimStart('/');
                pass.Findings.Add(new Finding
                {
                    Id = Ids.New("rev"), PatchId = p.Id, Reviewer = reviewer, Aspect = pass.Aspect, Severity = Severities.Contains(sev) ? sev : "MEDIUM", File = paths.Contains(path) ? path : null, LineFrom = f.Int("line_from"), LineTo = f.Int("line_to"),
                    Category = f.Str("category", "correctness"), Rationale = Sanitizer.Redact((paths.Contains(path) ? "" : "[файл «" + path + "» не входит в изменение] ") + f.Str("rationale", "")), Evidence = Sanitizer.Redact(f.Str("evidence", "")), Reproduction = Sanitizer.Redact(f.Str("reproduction", "")), Fix = Sanitizer.Redact(f.Str("suggested_fix", ""))
                });
            }
            return pass;
        }

        private ReviewPass Store(OperationContext c, Patch p, ReviewPass r)
        {
            r.PatchId = p.Id; r.PatchHash = p.ContentHash;
            _db.Tx(() =>
            {
                _db.Exec("INSERT INTO reviews(patch_id,patch_hash,reviewer,aspect,state,created_at) VALUES(?,?,?,?,?,?)", p.Id, r.PatchHash, r.Reviewer, r.Aspect, r.State, Time.Now());
                foreach (var f in r.Findings) _db.Exec("INSERT INTO review_findings VALUES(?,?,?,?,?,?,?,?,?)", f.Id, f.PatchId, f.Reviewer, f.Aspect, f.Severity, f.Status, Json.Write(f.Body()), Time.Now(), Time.Now());
            });
            _log.Audit("review.completed", c, new JObj { ["patch_id"] = p.Id, ["provider_id"] = r.Reviewer, ["status"] = r.State, ["finding_count"] = r.Findings.Count, ["blocking"] = r.Findings.Count(f => f.Blocking) });
            return r;
        }

        public List<ReviewPass> Passes(string patchId) =>
            _db.Query("SELECT patch_id,patch_hash,reviewer,aspect,state FROM reviews WHERE patch_id=? ORDER BY created_at", patchId)
                .Select(r => new ReviewPass { PatchId = r.Str("patch_id"), PatchHash = r.Str("patch_hash"), Reviewer = r.Str("reviewer"), Aspect = r.Str("aspect"), State = r.Str("state") }).ToList();

        public List<Finding> Findings(string patchId) => _db.Query("SELECT * FROM review_findings WHERE patch_id=? ORDER BY created_at", patchId).Select(Read).ToList();
        public List<Finding> ForProject(string projectId) => _db.Query("SELECT f.* FROM review_findings f JOIN patches p ON p.patch_id=f.patch_id WHERE p.project_id=? ORDER BY f.created_at DESC LIMIT 500", projectId).Select(Read).ToList();
        private static Finding Read(JObj r)
        {
            var b = Json.ParseObj(r.Str("body"));
            return new Finding { Id = r.Str("review_id"), PatchId = r.Str("patch_id"), Reviewer = r.Str("reviewer"), Aspect = r.Str("aspect"), Severity = r.Str("severity"), Status = r.Str("status"), File = b.Str("file"), LineFrom = b.Int("line_from"), LineTo = b.Int("line_to"), Category = b.Str("category"), Rationale = b.Str("rationale"), Evidence = b.Str("evidence"), Reproduction = b.Str("reproduction"), Fix = b.Str("suggested_fix"), Resolution = b.Str("resolution") };
        }
        private void Save(Finding f) => _db.Exec("UPDATE review_findings SET status=?,body=?,updated_at=? WHERE review_id=?", f.Status, Json.Write(f.Body()), Time.Now(), f.Id);

        /// <summary>Документированное решение пользователя оставить замечание без исправления (REVIEW-02).</summary>
        public void Waive(OperationContext c, Finding f, string user, string reason)
        {
            if (string.IsNullOrWhiteSpace(reason) || reason.Trim().Length < 10) throw new ArgumentException("Укажите причину (не менее 10 символов)");
            f.Status = "WAIVED"; f.Resolution = user + ": " + reason.Trim(); Save(f); _log.Audit("review.waived", c, new JObj { ["review_id"] = f.Id, ["severity"] = f.Severity, ["approver"] = user, ["reason"] = reason });
        }

        /// <summary>Повторная проверка замечания по исправляющему patch. Закрыть замечание без неё нельзя (REVIEW-03).</summary>
        public async Task<bool> RecheckAsync(OperationContext c, Project project, Finding f, Patch fix)
        {
            var ex = Authors(fix); var r = await _gw.AskAsync(c, "reviewer", "Ты независимый рецензент. Реши, устраняет ли изменение замечание. Верни только JSON {\"fixed\":true|false,\"reason\":\"\"}.", "Замечание [" + f.Severity + "] " + f.File + ":" + f.LineFrom + "\n" + f.Rationale, new List<Fragment> { new Fragment { Source = "diff", Text = _patches.SelectedUnifiedDiff(fix), Priority = 10 } }, project.Policy, true, ex).ConfigureAwait(false);
            var j = r.Ok ? Json.ExtractObj(r.Result.Text) : null; if (j == null) { f.Status = "NEEDS_RECHECK"; f.Resolution = "Повторная проверка не выполнена: " + r.Explanation; Save(f); return false; }
            f.Status = j.Bool("fixed") ? "VERIFIED" : "OPEN"; f.Resolution = r.Result.ProviderId + ", patch " + fix.Id + ": " + Sanitizer.Redact(j.Str("reason", "")); Save(f); _log.Audit("review.rechecked", c, new JObj { ["review_id"] = f.Id, ["status"] = f.Status, ["patch_id"] = fix.Id }); return f.Status == "VERIFIED";
        }
    }

    public sealed class Gate { public string Id, Name, Status = "NOT TESTED", Evidence = "Проверка не запускалась"; }

    public sealed class GateInput
    {
        public Plan Plan; public HashSet<string> DoneSteps = new HashSet<string>(); public List<Patch> Patches = new List<Patch>(); /// <summary>Последние результаты по профилям сборки: в проекте может быть несколько экосистем.</summary>
        public Dictionary<string, BuildResult> Baseline = new Dictionary<string, BuildResult>(), Build = new Dictionary<string, BuildResult>(), Tests = new Dictionary<string, BuildResult>(), Lint = new Dictionary<string, BuildResult>();
        public List<ReviewPass> Reviews = new List<ReviewPass>(); public List<Finding> Findings = new List<Finding>(); public bool? UserApproved;
    }

    /// <summary>Quality Gates G1–G9 (ТЗ 16.3). Незапущенная проверка всегда NOT TESTED и никогда не превращается в PASS.</summary>
    public sealed class QualityEngine
    {
        private readonly Database _db; private readonly LogManager _log; private readonly BlobStore _blobs;
        public QualityEngine(Database db, LogManager log, BlobStore blobs) { _db = db; _log = log; _blobs = blobs; }

        public List<Gate> Evaluate(OperationContext c, GateInput x)
        {
            var g = new List<Gate>(); void Add(string id, string name, string status, string ev) => g.Add(new Gate { Id = id, Name = name, Status = status, Evidence = ev });
            var files = x.Patches.SelectMany(p => p.Files.Where(f => f.Accepted)).ToList();
string Worst(IEnumerable<BuildResult> r) { var l = r.ToList(); return l.Any(i => i.Status == "FAIL") ? "FAIL" : l.Count == 0 || l.Any(i => i.Status != "PASS") ? "NOT TESTED" : "PASS"; }
            string Line(BuildResult r) => (r.Command ?? r.ProfileId) + " → " + (r.ExitCode == null ? r.Reason ?? "нет результата" : "код " + r.ExitCode + (r.Total != null ? ", тестов " + r.Total + ", не пройдено " + r.Failed : "") + (r.Reason != null ? "; " + r.Reason : "")) + " [" + r.RunId + "]";
            void FromRun(string id, string name, Dictionary<string, BuildResult> r, string none) => Add(id, name, Worst(r.Values), r.Count == 0 ? none : string.Join("; ", r.Values.Select(Line)));
            var testsOk = Worst(x.Tests.Values) == "PASS";

            if (x.Plan == null) Add("G1", "Требования", "NOT TESTED", "План отсутствует");
            else
            {
                var miss = x.Plan.Steps.Where(s => !x.DoneSteps.Contains(s.Id)).Select(s => s.Id).ToList(); bool traced = x.Plan.Steps.Where(s => x.DoneSteps.Contains(s.Id)).All(s => s.Files.Count == 0 || x.Patches.Any(p => p.Status == "APPLIED"));
                Add("G1", "Требования", miss.Count > 0 ? "FAIL" : traced && testsOk ? "PASS" : "NOT TESTED", miss.Count > 0 ? "Не выполнены шаги: " + string.Join(", ", miss) : "Шагов выполнено: " + x.DoneSteps.Count + "; файлов изменено: " + files.Count + (testsOk ? "; тесты пройдены" : "; тестами не подтверждено"));
            }
            if (x.Patches.Count == 0) Add("G2", "Целостность изменений", "NOT TESTED", "Изменений нет"); else { var bad = x.Patches.Where(p => p.Status != "APPLIED" || p.CheckpointId == null).ToList(); Add("G2", "Целостность изменений", bad.Count == 0 ? "PASS" : "FAIL", bad.Count == 0 ? "Хеши базы и результата сверены при записи; checkpoints: " + string.Join(", ", x.Patches.Select(p => p.CheckpointId)) : "Не применены: " + string.Join(", ", bad.Select(p => p.Id + " (" + p.Status + ")"))); }
            FromRun("G3", "Сборка", x.Build, "Команда сборки не определена или не запускалась"); FromRun("G4", "Тесты", x.Tests, "Команда тестов не определена или не запускалась"); FromRun("G5", "Статический анализ", x.Lint, "Анализатор не настроен");
            if (files.Count == 0) Add("G6", "Безопасность", "NOT TESTED", "Изменений нет");
            else
            {
                var leaks = files.Where(f => f.NewHash != null && !f.Binary).Where(f => { var old = f.BaseHash == null ? 0 : Sanitizer.Scan(TextFile.Decode(_blobs.Get(f.BaseHash))?.Text).Count; return Sanitizer.Scan(TextFile.Decode(_blobs.Get(f.NewHash))?.Text).Count > old; }).Select(f => f.Path).ToList(); bool deps = x.Patches.Any(p => p.RiskReasons.Any(r => r.StartsWith("Конфигурация сборки", StringComparison.Ordinal)));
                Add("G6", "Безопасность", leaks.Count > 0 ? "FAIL" : deps ? "NOT TESTED" : "PASS", leaks.Count > 0 ? "Новые секреты в файлах: " + string.Join(", ", leaks) : "Поиск секретов и границы workspace: нарушений нет" + (deps ? "; зависимости изменены, их аудит не выполнялся" : "; зависимости не менялись"));
            }
            var open = x.Findings.Where(f => f.Blocking).ToList(); var failed = x.Reviews.Where(r => r.State != "COMPLETED").ToList();
            Add("G7", "Независимое ревью", x.Reviews.Count == 0 ? "NOT TESTED" : open.Count > 0 ? "FAIL" : failed.Count > 0 ? "NOT TESTED" : "PASS", x.Reviews.Count == 0 ? "Ревью не выполнялось" : "Рецензенты: " + string.Join(", ", x.Reviews.Select(r => r.Reviewer + " — " + r.State)) + "; открытых блокирующих: " + open.Count + (failed.Count > 0 ? "; " + failed[0].Error : ""));
            var pairs = x.Tests.Select(t => new { Now = t.Value, Was = x.Baseline.TryGetValue(t.Key, out var w) ? w : null }).ToList();
            if (pairs.Count == 0 || pairs.Any(p => p.Was == null || p.Was.Status == "NOT TESTED" || p.Now.Status == "NOT TESTED")) Add("G8", "Регрессия", "NOT TESTED", "Нет сопоставимых прогонов тестов до и после изменения");
            else
            {
                var broke = pairs.SelectMany(p => p.Now.FailedTests.Except(p.Was.FailedTests)).ToList();
                bool worse = broke.Count > 0 || pairs.Any(p => (p.Now.Failed ?? 0) > (p.Was.Failed ?? 0) || p.Was.Status == "PASS" && p.Now.Status == "FAIL" || (p.Now.Passed ?? 0) < (p.Was.Passed ?? 0));
                Add("G8", "Регрессия", worse ? "FAIL" : "PASS", "До: пройдено " + pairs.Sum(p => p.Was.Passed ?? 0) + "; после: пройдено " + pairs.Sum(p => p.Now.Passed ?? 0) + (broke.Count > 0 ? "; сломаны: " + string.Join(", ", broke.Take(10)) : ""));
            }
            Add("G9", "Решение пользователя", x.UserApproved == null ? "PENDING" : x.UserApproved.Value ? "APPROVED" : "REJECTED", x.UserApproved == null ? "Ожидает решения" : "Решение записано");
            foreach (var q in g) { _db.Exec("INSERT INTO gates(operation_id,gate,status,evidence,created_at) VALUES(?,?,?,?,?)", c.OperationId, q.Id, q.Status, q.Evidence, Time.Now()); _log.Audit("quality_gate.completed", c, new JObj { ["gate"] = q.Id, ["status"] = q.Status, ["evidence"] = q.Evidence }); }
            return g;
        }

        /// <summary>QUAL-02: готовность требует PASS по всем обязательным проверкам и решения пользователя.</summary>
        public static bool ReleaseReady(IEnumerable<Gate> g) => g.All(x => x.Id == "G9" ? x.Status == "APPROVED" : x.Status == "PASS");
        public List<Gate> Last(string operationId) => _db.Query("SELECT gate,status,evidence FROM gates WHERE id IN (SELECT MAX(id) FROM gates WHERE operation_id=? GROUP BY gate) ORDER BY gate", operationId).Select(r => new Gate { Id = r.Str("gate"), Status = r.Str("status"), Evidence = r.Str("evidence") }).ToList();
    }

    /// <summary>Решение по patch вместе с результатом ревью.</summary>
    public interface IPatchApprover { Task<bool> ApproveAsync(OperationContext c, Patch p, string title, List<ReviewPass> reviews); }

    public sealed class DebugIteration { public int Number; public string PatchId, CheckpointId, Hypothesis, Outcome; public List<string> Before = new List<string>(), After = new List<string>(); }
    public sealed class DebugReport { public string Status; public string Reason = ""; public BuildResult Final; public List<DebugIteration> Iterations = new List<DebugIteration>(); public List<Patch> Patches = new List<Patch>(); public List<ReviewPass> Reviews = new List<ReviewPass>(); }

    /// <summary>Autonomous Debugging Loop (ТЗ 15.3): ограниченное число попыток, каждая со своим patch и checkpoint; успех — только после повторного запуска.</summary>
    public sealed class DebugLoop
    {
        private readonly AgentRuntime _agents; private readonly PatchManager _patches; private readonly BuildService _build; private readonly ReviewManager _review; private readonly CheckpointManager _cps; private readonly LogManager _log; private readonly Func<int> _limit;
        public DebugLoop(AgentRuntime a, PatchManager p, BuildService b, ReviewManager r, CheckpointManager cp, LogManager l, Func<int> limit) { _agents = a; _patches = p; _build = b; _review = r; _cps = cp; _log = l; _limit = limit; }

        private static HashSet<string> Signatures(BuildResult r) => new HashSet<string>(r.Diagnostics.Where(d => d.Severity == "error").Select(d => d.Signature).Concat(r.FailedTests.Select(t => "test:" + t)));

        public async Task<DebugReport> RunAsync(OperationContext c, Project project, BuildProfile profile, BuildResult failing, IPatchApprover approver, Action<string> progress = null)
        {
            var rep = new DebugReport { Final = failing }; int limit = _limit();
            if (failing.Status != "FAIL") { rep.Status = "NOT NEEDED"; rep.Reason = "Нет зафиксированной ошибки"; return rep; }
            for (int n = 1; n <= limit; n++)
            {
                c.Token.ThrowIfCancellationRequested(); progress?.Invoke("Диагностика, попытка " + n + " из " + limit); var cur = rep.Final; var before = Signatures(cur); var it = new DebugIteration { Number = n, Before = cur.Diagnostics.Select(d => d.ToString()).Take(50).ToList() }; rep.Iterations.Add(it);
                var groups = cur.Diagnostics.GroupBy(d => d.Signature).Select(g => (g.Count() > 1 ? "[×" + g.Count() + "] " : "") + g.First()).Take(40);
                var a = await _agents.RunAsync(c, project, new AgentJob
                {
                    Type = AgentType.Debug, Role = "debugger", Title = "Исправление ошибки, попытка " + n, Requirements = { "debug:" + failing.RunId },
                    Instructions = "Команда «" + cur.Command + "» завершилась ошибкой. Найди первопричину по фактическому выводу и исправь её минимальным изменением. Не отключай и не удаляй тесты, не ослабляй проверки. В finish.summary укажи первопричину, доказательства и степень уверенности."
                        + (n > 1 ? "\nПрошлые попытки: " + string.Join("; ", rep.Iterations.Take(n - 1).Select(i => i.Hypothesis + " → " + i.Outcome)) : ""),
                    Context = { new Fragment { Source = "группы ошибок", Text = string.Join("\n", groups) + (cur.FailedTests.Count > 0 ? "\nНе пройдены: " + string.Join(", ", cur.FailedTests.Take(40)) : ""), Priority = 50 }, new Fragment { Source = "вывод команды", Text = cur.OutputTail, Priority = 49 } }
                }).ConfigureAwait(false);
                it.Hypothesis = a.Summary.Length > 0 ? a.Summary : a.Error ?? "не сформулирована";
                if (a.Patch == null) { it.Outcome = "исправление не предложено"; return Stop(rep, c, "Агент не предложил исправление: " + (a.Error ?? a.Summary)); }
                it.PatchId = a.Patch.Id; var rv = await _review.ReviewAsync(c, project, a.Patch, "Исправить ошибку: " + string.Join("\n", it.Before.Take(10))).ConfigureAwait(false); rep.Reviews.AddRange(rv);
                if (!await approver.ApproveAsync(c, a.Patch, "Исправление ошибки, попытка " + n, rv).ConfigureAwait(false)) { it.Outcome = "отклонено пользователем"; return Stop(rep, c, "Исправление отклонено"); }
                await _patches.ApplyAsync(c, a.Patch, project.Policy).ConfigureAwait(false); it.CheckpointId = a.Patch.CheckpointId;
                progress?.Invoke("Повторный запуск: " + cur.Command); var next = await _build.RunAsync(c, profile, failing.Kind, project.Policy).ConfigureAwait(false); it.After = next.Diagnostics.Select(d => d.ToString()).Take(50).ToList();
                if (next.Status == "PASS") { it.Outcome = "ошибка устранена (" + next.RunId + ")"; rep.Final = next; rep.Patches.Add(a.Patch); rep.Status = "FIXED"; rep.Reason = "Подтверждено повторным запуском"; Log(rep, c); return rep; }
                if (next.Status == "NOT TESTED") { rep.Final = next; rep.Patches.Add(a.Patch); it.Outcome = "не проверено: " + next.Reason; return Stop(rep, c, "Повторная проверка не выполнена: " + next.Reason); }
                var after = Signatures(next); bool same = before.All(after.Contains), worse = after.Count > before.Count;
                if (same || worse)
                {
                    // Неудачная попытка отменяется, чтобы изменения не накапливались (DEBUG-03).
                    var back = _cps.Rollback(c, a.Patch.CheckpointId, a.Patch.Files.Select(f => f.Path).Concat(a.Patch.Files.Where(f => f.NewPath != null).Select(f => f.NewPath))); if (back.Verified && back.Skipped.Count == 0) _patches.MarkRolledBack(a.Patch.Id); else rep.Patches.Add(a.Patch);
                    it.Outcome = (worse ? "ошибок стало больше" : "та же ошибка повторилась") + (back.Verified && back.Skipped.Count == 0 ? ", изменение отменено" : ", откат выполнен не полностью"); return Stop(rep, c, "Попытка " + n + ": " + it.Outcome);
                }
                it.Outcome = "часть ошибок устранена, осталось групп: " + after.Count; rep.Patches.Add(a.Patch); rep.Final = next;
            }
            return Stop(rep, c, "Исчерпан лимит попыток (" + limit + ")");
        }

        private DebugReport Stop(DebugReport r, OperationContext c, string why) { r.Status = "NEEDS_HUMAN_REVIEW"; r.Reason = why; Log(r, c); return r; }
        private void Log(DebugReport r, OperationContext c) => _log.Info("hods", "debug", "debug.completed", c, new JObj { ["status"] = r.Status, ["reason"] = r.Reason, ["iterations"] = r.Iterations.Count });
    }
}
