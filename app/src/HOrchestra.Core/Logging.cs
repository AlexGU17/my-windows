using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;

namespace HOrchestra.Core
{
    public enum LogLevel { DEBUG, INFO, WARN, ERROR, FATAL }

    /// <summary>
    /// Единый журнал Core + HODS (ТЗ 27). Обычные события пишутся асинхронно и никогда не блокируют операцию;
    /// аудит безопасности пишется синхронно в отдельную таблицу с цепочкой хешей.
    /// </summary>
    public sealed class LogManager : IDisposable
    {
        public const string Schema = "1.0";
        private const string Genesis = "genesis";
        private readonly Database _db;
        private readonly BlockingCollection<JObj> _queue;
        private readonly Thread _worker;
        private readonly int _maxRows;
        private long _lost, _pending;
        private readonly object _auditGate = new object();

        /// <summary>Сколько событий потеряно из-за переполнения очереди или ошибки хранилища.</summary>
        public long Lost => Interlocked.Read(ref _lost);
        public event Action<JObj> Written;

        public LogManager(Database db, int queueSize = 10000, int maxRows = 200000)
        {
            _db = db; _maxRows = maxRows;
            _queue = new BlockingCollection<JObj>(queueSize);
            _worker = new Thread(Loop) { IsBackground = true, Name = "hcs-log" };
            _worker.Start();
        }

        public void Info(string subsystem, string component, string ev, OperationContext c = null, JObj attrs = null) => Write(LogLevel.INFO, subsystem, component, ev, c, attrs);
        public void Warn(string subsystem, string component, string ev, OperationContext c = null, JObj attrs = null) => Write(LogLevel.WARN, subsystem, component, ev, c, attrs);
        public void Error(string subsystem, string component, string ev, OperationContext c, Exception e) =>
            Write(LogLevel.ERROR, subsystem, component, ev, c, new JObj { ["error_code"] = e.GetType().Name, ["error"] = e.Message });

        public void Write(LogLevel level, string subsystem, string component, string ev, OperationContext c, JObj attrs)
        {
            var e = Build(level, subsystem, component, ev, c, attrs);
            Interlocked.Increment(ref _pending);
            bool added = false;
            try { added = _queue.TryAdd(e); } catch (InvalidOperationException) { }
            if (!added) { Interlocked.Increment(ref _lost); Interlocked.Decrement(ref _pending); }
        }

        private static readonly string[] TopLevel = { "status", "duration_ms", "error_code", "provider_id", "model_id", "parent_event_id", "agent_id", "task_id" };

        private static JObj Build(LogLevel level, string subsystem, string component, string ev, OperationContext c, JObj attrs)
        {
            var e = new JObj
            {
                ["schema_version"] = Schema, ["event_id"] = Ids.New("ev"), ["timestamp_utc"] = Time.Now(), ["level"] = level.ToString(),
                ["subsystem"] = subsystem, ["component"] = component, ["event_name"] = ev, ["operation_id"] = c?.OperationId ?? "system"
            };
            void Put(string k, string v) { if (v != null) e[k] = v; }
            Put("correlation_id", c?.CorrelationId); Put("project_id", c?.ProjectId); Put("task_id", c?.TaskId); Put("agent_id", c?.AgentId);
            if (attrs != null)
            {
                var clean = (JObj)Sanitizer.CleanAttributes(attrs);
                foreach (var k in TopLevel) if (clean.TryGetValue(k, out var v)) { if (v != null) e[k] = v; clean.Remove(k); }
                if (clean.Count > 0) e["attributes"] = clean;
            }
            return e;
        }

        private void Loop()
        {
            var batch = new List<JObj>();
            int sinceTrim = 0;
            foreach (var first in _queue.GetConsumingEnumerable())
            {
                batch.Clear(); batch.Add(first);
                while (batch.Count < 200 && _queue.TryTake(out var more)) batch.Add(more);
                try
                {
                    _db.Tx(() =>
                    {
                        foreach (var e in batch)
                            _db.Exec("INSERT INTO log_events(timestamp_utc,level,subsystem,component,event_name,operation_id,project_id,task_id,agent_id,model_id,json) VALUES(?,?,?,?,?,?,?,?,?,?,?)",
                                e.Str("timestamp_utc"), e.Str("level"), e.Str("subsystem"), e.Str("component"), e.Str("event_name"), e.Str("operation_id"),
                                e.Str("project_id"), e.Str("task_id"), e.Str("agent_id"), e.Str("model_id"), Json.Write(e));
                        if ((sinceTrim += batch.Count) > 1000)
                        {
                            sinceTrim = 0;
                            _db.Exec("DELETE FROM log_events WHERE id <= (SELECT MAX(id) FROM log_events) - ?", _maxRows);
                        }
                    });
                    foreach (var e in batch) { try { Written?.Invoke(e); } catch (Exception) { /* подписчик не должен ломать журнал */ } }
                }
                catch (Exception) { Interlocked.Add(ref _lost, batch.Count); }
                Interlocked.Add(ref _pending, -batch.Count);
            }
        }

        public void Flush(int timeoutMs = 5000)
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            while (Interlocked.Read(ref _pending) > 0 && sw.ElapsedMilliseconds < timeoutMs) Thread.Sleep(5);
        }

        /// <summary>Событие аудита безопасности. Ошибка записи пробрасывается: без аудита опасное действие не выполняется.</summary>
        public void Audit(string ev, OperationContext c, JObj attrs)
        {
            attrs = attrs ?? new JObj();
            if (c != null && !attrs.ContainsKey("actor_id")) attrs["actor_id"] = c.ActorId;
            var e = Build(LogLevel.INFO, "security", "audit", ev, c, attrs);
            lock (_auditGate)
                _db.Tx(() =>
                {
                    var prev = _db.One("SELECT hash FROM security_audit ORDER BY id DESC LIMIT 1")?.Str("hash") ?? Genesis;
                    var json = Json.Write(e);
                    _db.Exec("INSERT INTO security_audit(timestamp_utc,event_name,operation_id,json,prev_hash,hash) VALUES(?,?,?,?,?,?)",
                        e.Str("timestamp_utc"), ev, e.Str("operation_id"), json, prev, Hash.Of(prev + "\n" + json));
                });
            Write(LogLevel.INFO, "security", "audit", ev, c, attrs);
        }

        /// <returns>null, если цепочка цела; иначе номер первой повреждённой записи.</returns>
        public long? VerifyAuditChain()
        {
            var prev = Genesis;
            foreach (var r in _db.Query("SELECT id,json,prev_hash,hash FROM security_audit ORDER BY id"))
            {
                if (r.Str("prev_hash") != prev || r.Str("hash") != Hash.Of(prev + "\n" + r.Str("json"))) return r.Long("id");
                prev = r.Str("hash");
            }
            return null;
        }

        public List<JObj> Search(string operationId = null, string taskId = null, string projectId = null, string level = null, string text = null, int limit = 500)
        {
            var where = new List<string>(); var args = new List<object>();
            void W(string col, string v) { if (!string.IsNullOrEmpty(v)) { where.Add(col + "=?"); args.Add(v); } }
            W("operation_id", operationId); W("task_id", taskId); W("project_id", projectId); W("level", level);
            if (!string.IsNullOrEmpty(text)) { where.Add("instr(json,?)>0"); args.Add(text); }
            args.Add(limit);
            return _db.Query("SELECT json FROM log_events" + (where.Count > 0 ? " WHERE " + string.Join(" AND ", where) : "") + " ORDER BY id DESC LIMIT ?", args.ToArray())
                .Select(r => Json.ParseObj(r.Str("json"))).Reverse().ToList();
        }

        /// <summary>Экспорт в JSONL или TXT с повторной санитизацией. Исходные записи не изменяются.</summary>
        public void Export(string path, IEnumerable<JObj> events, bool json)
        {
            var sb = new StringBuilder();
            foreach (var e in events)
            {
                var c = (JObj)Sanitizer.CleanAttributes(e);
                sb.Append(json ? Json.Write(c) : c.Str("timestamp_utc") + " " + c.Str("level") + " " + c.Str("subsystem") + "/" + c.Str("component") + " " + c.Str("event_name") + " op=" + c.Str("operation_id") + " " + Json.Write(c.Obj("attributes"))).Append('\n');
            }
            File.WriteAllText(path, sb.ToString(), new UTF8Encoding(false));
        }

        public void Dispose() { Flush(); _queue.CompleteAdding(); _worker.Join(3000); }
    }
}
