using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace HOrchestra.Core
{
    /// <summary>Подтверждённые возможности моделей и фактическая статистика вызовов.</summary>
    public sealed class CapabilityRegistry
    {
        private readonly Database _db;
        public CapabilityRegistry(Database db) { _db = db; }

        public CapabilityProfile Get(ProviderConfig c, string model)
        {
            var r = _db.One("SELECT json FROM capabilities WHERE provider_id=? AND model_id=?", c.Id, model);
            return r != null ? CapabilityProfile.From(Json.ParseObj(r.Str("json")))
                : new CapabilityProfile { ProviderId = c.Id, ModelId = model, AuthType = c.Auth, ApiVersion = "chat/completions", ContextTokens = c.ContextTokens };
        }

        public void Save(CapabilityProfile p) =>
            _db.Exec("INSERT INTO capabilities VALUES(?,?,?,?) ON CONFLICT(provider_id,model_id) DO UPDATE SET json=excluded.json, verified_at=excluded.verified_at", p.ProviderId, p.ModelId, Json.Write(p.ToJson()), p.VerifiedAt);

        internal void RecordCall(LlmRequest q, LlmResult r) =>
            _db.Exec("INSERT INTO provider_calls(operation_id,task_id,provider_id,model_id,role,state,error_code,duration_ms,tokens_in,tokens_out,created_at) VALUES(?,?,?,?,?,?,?,?,?,?,?)",
                q.Context.OperationId, q.Context.TaskId, r.ProviderId, r.ModelId, q.Role, r.State.ToString(), r.ErrorCode, r.DurationMs, r.TokensIn, r.TokensOut, Time.Now());

        /// <summary>Доля неудач среди последних 10 вызовов; отменённые пользователем не учитываются.</summary>
        public double RecentFailureRate(string providerId)
        {
            var rows = _db.Query("SELECT state FROM provider_calls WHERE provider_id=? AND state<>'CANCELLED' ORDER BY id DESC LIMIT 10", providerId);
            return rows.Count < 3 ? 0 : rows.Count(r => r.Str("state") != "COMPLETED") / (double)rows.Count;
        }

        /// <summary>Расход токенов по провайдерам и ролям — только по фактическим данным API.</summary>
        public List<JObj> Usage() => _db.Query("SELECT provider_id, role, COUNT(*) calls, SUM(CASE WHEN state='COMPLETED' THEN 1 ELSE 0 END) completed, SUM(tokens_in) tokens_in, SUM(tokens_out) tokens_out, CAST(AVG(duration_ms) AS INTEGER) avg_ms FROM provider_calls GROUP BY provider_id, role ORDER BY provider_id, role");
    }

    /// <summary>Единственный реестр провайдеров для Core и HODS.</summary>
    public sealed class ProviderRegistry
    {
        private readonly Dictionary<string, ILlmProvider> _p = new Dictionary<string, ILlmProvider>();
        public IEnumerable<ILlmProvider> All => _p.Values;
        public void Register(ILlmProvider p) { _p[p.Config.Id] = p; }
        public ILlmProvider Get(string id) => _p.TryGetValue(id, out var p) ? p : null;
    }

    public sealed class RoutedResult
    {
        public LlmResult Result;
        /// <summary>Почему выбран исполнитель и что произошло с предыдущими кандидатами (ТЗ 8.5).</summary>
        public string Explanation;
        public bool UsedFallback;
        public List<LlmResult> Failed = new List<LlmResult>();
        public bool Ok => Result != null && Result.Ok;
    }

    public sealed class Orchestrator
    {
        private readonly ProviderRegistry _reg; private readonly CapabilityRegistry _caps; private readonly LogManager _log;
        private readonly Func<Dictionary<string, List<string>>> _roles;

        public Orchestrator(ProviderRegistry reg, CapabilityRegistry caps, LogManager log, Func<Dictionary<string, List<string>>> roles) { _reg = reg; _caps = caps; _log = log; _roles = roles; }

        /// <summary>Порядок кандидатов: сначала матрица ролей, затем провайдеры с частыми отказами.</summary>
        public List<ILlmProvider> Candidates(string role, ISet<string> exclude = null)
        {
            var order = _roles().TryGetValue(role, out var l) ? l : _reg.All.Select(p => p.Config.Id).ToList();
            return order.Select(_reg.Get).Where(p => p != null && p.IsConfigured && (exclude == null || !exclude.Contains(p.Config.Id)))
                .Select((p, i) => new { p, i, bad = _caps.RecentFailureRate(p.Config.Id) >= 0.7 }).OrderBy(x => x.bad).ThenBy(x => x.i).Select(x => x.p).ToList();
        }

        /// <summary>Вызов по роли с переходом к следующему кандидату. Подмена исполнителя всегда видна в Explanation.</summary>
        public async Task<RoutedResult> AskAsync(string role, LlmRequest rq, ISet<string> exclude = null, Action<StreamEvent> onEvent = null)
        {
            rq.Role = role;
            var res = new RoutedResult();
            var cands = Candidates(role, exclude);
            if (cands.Count == 0)
            {
                res.Explanation = "Для роли «" + role + "» нет настроенного провайдера" + (exclude != null && exclude.Count > 0 ? " (исключены: " + string.Join(", ", exclude) + ")" : "");
                res.Result = new LlmResult { State = CallState.FAILED, ErrorCode = "no_provider", ErrorMessage = res.Explanation };
                return res;
            }
            foreach (var p in cands)
            {
                var r = await p.StreamAsync(rq.CloneFor(p.Config.ResolvedModel), onEvent).ConfigureAwait(false);
                res.Result = r;
                if (r.Ok || r.State == CallState.CANCELLED) break;
                res.Failed.Add(r);
            }
            res.UsedFallback = res.Failed.Count > 0 && res.Ok;
            var prefix = res.Failed.Count == 0 ? "" : string.Join("; ", res.Failed.Select(f => f.ProviderId + " — " + f.ErrorCode)) + ". ";
            res.Explanation = prefix + (res.Ok ? (res.UsedFallback ? "Резервный" : "Основной") + " исполнитель роли «" + role + "»: " + res.Result.ProviderId : "Ни один исполнитель роли «" + role + "» не ответил");
            _log?.Info("core", "orchestrator", "route.selected", rq.Context, new JObj { ["role"] = role, ["provider_id"] = res.Result.ProviderId, ["status"] = res.Result.State.ToString(), ["fallback"] = res.UsedFallback, ["reason"] = res.Explanation });
            return res;
        }

        /// <summary>Независимые параллельные вызовы: отказ одного не отменяет остальные (CORE-04).</summary>
        public async Task<List<LlmResult>> AskAllAsync(string role, LlmRequest rq, IEnumerable<ILlmProvider> providers)
        {
            rq.Role = role;
            var tasks = providers.Select(async p =>
            {
                try { return await p.SendAsync(rq.CloneFor(p.Config.ResolvedModel)).ConfigureAwait(false); }
                catch (Exception e) when (!(e is OutOfMemoryException))
                {
                    _log?.Error("core", "orchestrator", "provider.crashed", rq.Context, e);
                    return new LlmResult { ProviderId = p.Config.Id, State = CallState.FAILED, ErrorCode = "internal", ErrorMessage = Sanitizer.Redact(e.Message) };
                }
            }).ToList();
            return (await Task.WhenAll(tasks).ConfigureAwait(false)).ToList();
        }

        public static string Aggregate(ICollection<LlmResult> r) => r.Count > 0 && r.All(x => x.Ok) ? "COMPLETED" : r.Any(x => x.Ok) ? "PARTIAL" : "FAILED";
    }
}
