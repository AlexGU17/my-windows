using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using HOrchestra.Core;

namespace HOrchestra.Hods
{
    public sealed class HookResult
    {
        public bool Blocked; public string Reason; public string HookId;
        public static readonly HookResult Pass = new HookResult();
        public static HookResult Block(string reason) => new HookResult { Blocked = true, Reason = reason };
    }

    public sealed class Hook
    {
        public string Id, Version = "1.0", Event, Type = "validate", Description;
        /// <summary>true — сбой обработчика блокирует операцию (HOOK-03).</summary>
        public bool FailClosed;
        public bool Enabled = true;
        public TimeSpan Timeout = TimeSpan.FromSeconds(10);
        public Func<JObj, bool> Condition;
        public Func<OperationContext, JObj, Task<HookResult>> Action;
    }

    /// <summary>События жизненного цикла (ТЗ 12, приложение C). Hook может только запретить или зафиксировать действие, но не выдать право.</summary>
    public sealed class HookEngine
    {
        public static readonly string[] Events =
        {
            "operation.started", "task.started", "before.file.write", "after.file.write", "after.patch.batch", "before.command", "after.command", "before.build", "after.build",
            "before.git.commit", "before.git.push", "after.git.checkout", "before.task.complete", "agent.failed", "operation.interrupted", "operation.completed", "app.restarted"
        };
        private const int MaxDepth = 3;
        private static readonly AsyncLocal<int> Depth = new AsyncLocal<int>();
        private readonly Database _db; private readonly LogManager _log;
        private readonly List<Hook> _hooks = new List<Hook>();
        private readonly HashSet<string> _seen = new HashSet<string>(); private readonly Queue<string> _order = new Queue<string>();
        private readonly object _gate = new object();

        public HookEngine(Database db, LogManager log) { _db = db; _log = log; }

        public IReadOnlyList<Hook> All { get { lock (_gate) return _hooks.ToList(); } }

        public void Register(Hook h)
        {
            if (!Events.Contains(h.Event)) throw new ArgumentException("Неизвестное событие hook: " + h.Event);
            lock (_gate) { _hooks.RemoveAll(x => x.Id == h.Id); _hooks.Add(h); }
        }

        public void RemoveWhere(Predicate<Hook> p) { lock (_gate) _hooks.RemoveAll(p); }

        public async Task<HookResult> FireAsync(OperationContext c, string ev, JObj payload, string eventId = null)
        {
            eventId = eventId ?? Ids.New("evt");
            lock (_gate)
            {
                if (!_seen.Add(eventId)) return HookResult.Pass; // событие уже обработано
                _order.Enqueue(eventId); if (_order.Count > 5000) _seen.Remove(_order.Dequeue());
            }
            bool guards = ev.StartsWith("before.", StringComparison.Ordinal);
            if (Depth.Value >= MaxDepth)
            {
                Record(c, eventId, ev, "engine", "1.0", "RECURSION", "Превышена глубина вложенности hooks", 0);
                return guards ? new HookResult { Blocked = true, Reason = "Рекурсивный запуск hooks остановлен", HookId = "engine" } : HookResult.Pass;
            }
            Depth.Value++;
            try
            {
                foreach (var h in All.Where(x => x.Enabled && x.Event == ev))
                {
                    var sw = Stopwatch.StartNew(); HookResult r; string state;
                    try
                    {
                        if (h.Condition != null && !h.Condition(payload)) continue;
                        var t = h.Action(c, payload);
                        if (await Task.WhenAny(t, Task.Delay(h.Timeout)).ConfigureAwait(false) != t) throw new TimeoutException("Hook не ответил за " + h.Timeout.TotalSeconds + " с");
                        r = await t.ConfigureAwait(false) ?? HookResult.Pass; state = r.Blocked ? "BLOCKED" : "PASS";
                    }
                    catch (Exception e)
                    {
                        state = h.FailClosed ? "ERROR_BLOCKED" : "ERROR_IGNORED";
                        r = h.FailClosed ? HookResult.Block("Сбой защитного hook: " + e.Message) : new HookResult { Reason = e.Message };
                    }
                    Record(c, eventId, ev, h.Id, h.Version, state, r.Reason, sw.ElapsedMilliseconds);
                    if (r.Blocked && guards) { r.HookId = h.Id; return r; }
                }
                return HookResult.Pass;
            }
            finally { Depth.Value--; }
        }

        private void Record(OperationContext c, string eventId, string ev, string hook, string ver, string state, string reason, long ms)
        {
            try { _db.Exec("INSERT INTO hook_runs(event_id,event,hook_id,hook_version,operation_id,result,reason,duration_ms,created_at) VALUES(?,?,?,?,?,?,?,?,?)", eventId, ev, hook, ver, c?.OperationId, state, Sanitizer.Redact(reason), ms, Time.Now()); }
            catch (SqliteException e) { _log.Error("hods", "hooks", "hook.record_failed", c, e); }
            var a = new JObj { ["hook_id"] = hook, ["version"] = ver, ["event"] = ev, ["status"] = state, ["reason"] = reason, ["duration_ms"] = ms };
            if (state.Contains("BLOCKED")) _log.Audit("hook.blocked", c, a); else _log.Info("hods", "hooks", "hook.triggered", c, a);
        }

        /// <summary>
        /// Пользовательские hooks из .hcs/hooks.json: {"hooks":[{"id","event","path":"glob","action":"deny|notify","reason"}]}.
        /// Файл хранится в репозитории, поэтому он может только ужесточать правила: запуск команд из него не поддерживается.
        /// </summary>
        public int LoadProjectHooks(string root)
        {
            RemoveWhere(h => h.Id.StartsWith("project:", StringComparison.Ordinal));
            var f = Path.Combine(root, ".hcs", "hooks.json");
            if (!File.Exists(f)) return 0;
            int n = 0;
            foreach (var j in Json.ParseObj(File.ReadAllText(f)).Objs("hooks"))
            {
                var action = j.Str("action", "notify"); var reason = j.Str("reason", "Запрещено правилами проекта");
                if (action != "deny" && action != "notify") throw new InvalidDataException("Hook проекта поддерживает только deny и notify: " + action);
                IgnoreRules glob = null; var path = j.Str("path");
                if (path != null) { glob = new IgnoreRules(); glob.Add(path); }
                Register(new Hook
                {
                    Id = "project:" + j.Str("id", "hook" + n), Version = j.Str("version", "1.0"), Event = j.Str("event"), Type = action == "deny" ? "validate" : "notify", FailClosed = action == "deny",
                    Description = reason, Condition = p => glob == null || (p.Str("path") is string x && glob.Ignored(x, false)),
                    Action = (c, p) => Task.FromResult(action == "deny" ? HookResult.Block(reason) : new HookResult { Reason = reason })
                });
                n++;
            }
            return n;
        }
    }
}
