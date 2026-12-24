using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using HOrchestra.Core;
using HOrchestra.Hods;

namespace HOrchestra.Tests
{
    public static class A_Core
    {
        [Case("CORE", "JSON: разбор, запись, извлечение из ответа модели")]
        public static void JsonRoundtrip()
        {
            var j = Json.ParseObj("{\"a\":[1,2.5,\"\\u0416\\n\",null,true],\"b\":{\"c\":-3}}"); Check.Eq("Ж\n", (string)j.Arr("a")[2]); Check.Eq(-3L, j.Obj("b").Long("c")); Check.Eq(Json.Write(j), Json.Write(Json.Parse(Json.Write(j, true))));
            Check.Eq(5L, Json.ExtractObj("Вот ответ {не json} ```json\n{\"x\":5}\n```").Long("x")); foreach (var bad in new[] { "{", "[1,]", "{\"a\":1}x", "\"\\q\"", new string('[', 500) }) Check.Throws<JsonException>(() => Json.Parse(bad), bad);
        }

        [Case("DATA-01", "Миграция с предыдущей схемы: копия, целостность, сохранность данных")]
        public static void MigrationUpgrade()
        {
            using (var e = new Env())
            {
                var f = Path.Combine(e.Dir, "old.db"); var bk = Path.Combine(e.Dir, "bk");
                using (var db = new Database(f)) { Check.True(Migrations.Apply(db, bk, 1) == null, "новой базе копия не нужна"); db.Exec("INSERT INTO projects(project_id,name,path,created_at) VALUES('p1','Имя','/x','t')"); }
                using (var db = new Database(f)) { var b = Migrations.Apply(db, bk); Check.True(b != null && File.Exists(b), "копия до миграции"); Check.Eq(Migrations.Current, Migrations.VersionOf(db)); Check.Eq("Имя", db.One("SELECT name FROM projects").Str("name")); Check.Eq("ok", db.IntegrityCheck()); using (var old = new Database(b)) Check.Eq(1, Migrations.VersionOf(old)); db.Exec("PRAGMA user_version=99"); Check.Throws<InvalidOperationException>(() => Migrations.Apply(db, bk), "более новая схема"); }
                using (var db = new Database(f)) { Check.Throws<SqliteException>(() => db.Tx(() => { db.Exec("UPDATE projects SET name='x'"); db.Exec("INSERT INTO projects(project_id) VALUES('p1')"); }), "ошибка в транзакции"); Check.Eq("Имя", db.One("SELECT name FROM projects").Str("name"), "откат транзакции"); }
            }
        }

        [Case("SEC-01", "DPAPI: ключ не хранится открытым текстом, смена и удаление, чужой профиль")]
        public static void SecretStore()
        {
            using (var e = new Env())
            {
                var dir = Path.Combine(e.Dir, "sec"); var s = new DpapiSecretStore(dir, e.Host.Log); s.Set("provider-x", "sk-verysecretvalue123456"); Check.Eq("sk-verysecretvalue123456", s.Get("provider-x")); var f = Directory.GetFiles(dir).Single();
                foreach (var enc in new[] { Encoding.UTF8, Encoding.Unicode }) Check.True(!Encoding.GetEncoding("iso-8859-1").GetString(File.ReadAllBytes(f)).Contains(Encoding.GetEncoding("iso-8859-1").GetString(enc.GetBytes("verysecret"))), "открытый текст на диске");
                s.Set("provider-x", "new-value-123"); Check.Eq("new-value-123", s.Get("provider-x")); var b = File.ReadAllBytes(f); b[b.Length / 2] ^= 0xFF; File.WriteAllBytes(f, b); Check.Throws<SecretUnavailableException>(() => s.Get("provider-x"), "повреждённый или чужой ключ"); s.Delete("provider-x"); Check.True(!s.Has("provider-x"), "удаление"); Check.Throws<ArgumentException>(() => s.Get("../x"), "имя секрета");
            }
        }

        [Case("SEC-01,LOG-01", "Секреты не попадают в базу, журнал, экспорт и отчёты")]
        public static async Task SecretLeakScan()
        {
            const string sec = "ghp_ABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789";
            using (var e = new Env(false, "a.txt", "x"))
            {
                e.Llm.Handler = c => FakeReply.Error(400, "bad token " + sec); var r = await e.Host.Providers.Get("deepseek").SendAsync(e.Rq(text: "мой ключ " + sec)); Check.True(!r.ErrorMessage.Contains(sec), "в тексте ошибки");
                e.Host.Log.Info("test", "t", "ev", e.Ctx(), new JObj { ["note"] = "token=" + sec, ["password"] = "qwerty", ["prompt"] = "секретный промпт", ["nested"] = new JObj { ["api_key"] = "zzz", ["url"] = "https://u:pass123@host/" } });
                var sid = e.Host.Sessions.Create(e.P.Id, "s"); e.Host.Sessions.AddMessage(sid, "user", "вот " + sec); e.Host.Log.Flush(); var ex = Path.Combine(e.Dir, "x.jsonl"); e.Host.Log.Export(ex, e.Host.Log.Search(limit: 10000), true); var t = File.ReadAllText(ex); foreach (var bad in new[] { sec, "qwerty", "секретный промпт", "zzz", "pass123" }) Check.True(!t.Contains(bad), "утечка в экспорт: " + bad);
                e.Host.Dispose(); foreach (var f in Directory.GetFiles(Path.Combine(e.Dir, "data"), "*", SearchOption.AllDirectories)) { var raw = Encoding.UTF8.GetString(File.ReadAllBytes(f)); foreach (var bad in new[] { sec, "qwerty", "test-key-value", "pass123" }) Check.True(!raw.Contains(bad), "утечка " + bad + " в " + Path.GetFileName(f)); } e.Start();
            }
        }

        [Case("LOG-01", "Журнал: схема, аудит с цепочкой хешей, защита от изменения, потери учитываются")]
        public static void Logging()
        {
            using (var e = new Env())
            {
                var c = e.Ctx(); e.Host.Log.Audit("security.denied", c, new JObj { ["action"] = "x" }); e.Host.Log.Info("core", "a", "one", c); e.Host.Log.Info("hods", "b", "two", c); e.Host.Log.Flush(); var ev = e.Host.Log.Search(c.OperationId); Check.Eq(3, ev.Count);
                foreach (var x in ev) foreach (var k in new[] { "schema_version", "timestamp_utc", "level", "subsystem", "component", "event_name", "operation_id" }) Check.True(!string.IsNullOrEmpty(x.Str(k)), "нет поля " + k);
                Check.True(e.Host.Log.VerifyAuditChain() == null, "цепочка цела"); Check.Throws<SqliteException>(() => e.Host.Db.Exec("DELETE FROM security_audit"), "удаление аудита"); Check.Throws<SqliteException>(() => e.Host.Db.Exec("UPDATE security_audit SET json='{}'"), "изменение аудита");
                e.Host.Db.Exec("DROP TRIGGER audit_no_update"); e.Host.Db.Exec("UPDATE security_audit SET json='{}' WHERE id=1"); Check.Eq(1L, e.Host.Log.VerifyAuditChain() ?? -1, "подмена обнаружена");
                var db = new Database(Path.Combine(e.Dir, "l.db")); var log = new LogManager(db); log.Info("a", "b", "c"); log.Flush(); Check.Eq(1L, log.Lost, "сбой хранилища не бросает исключение, потеря учтена"); log.Dispose(); db.Dispose();
            }
        }

        [Case("AI-01", "Четыре провайдера: авторизация, модель, параметры, список моделей")]
        public static async Task FourProviders()
        {
            using (var e = new Env())
            {
                Check.Eq(4, e.Host.Providers.All.Count(p => p.IsConfigured)); foreach (var p in e.Host.Providers.All) { var rq = e.Rq(); rq.Temperature = 0.5; rq.MaxTokens = 10; rq.JsonMode = true; var r = await p.SendAsync(rq); Check.True(r.Ok, p.Config.Id + ": " + r.ErrorMessage); Check.Eq("готово", r.Text); Check.Eq(11L, r.TokensIn ?? 0); Check.Eq(2, (await p.GetModelsAsync(default)).Count); }
                FakeCall Of(string id) => e.Llm.Calls.First(c => c.Provider == id && c.Path.EndsWith("completions"));
                Check.Eq("Bearer test-key-value-deepseek", Of("deepseek").Headers["Authorization"]); Check.Eq("Api-Key test-key-value-yandexgpt", Of("yandexgpt").Headers["Authorization"]); Check.Eq("b1gfolder", Of("yandexgpt").Headers["OpenAI-Project"]); Check.Eq("gpt://b1gfolder/yandexgpt/latest", Of("yandexgpt").Body.Str("model"));
                var o = e.Llm.Calls.Where(c => c.Path.EndsWith("/oauth")).ToList(); Check.Eq(1, o.Count, "токен GigaChat кешируется"); Check.Eq("Basic test-key-value-gigachat", o[0].Headers["Authorization"]); Check.True(Guid.TryParse(o[0].Headers["RqUID"], out _), "RqUID"); Check.True(Of("gigachat").Headers["Authorization"].StartsWith("Bearer oauth-token-"), "токен доступа"); Check.True(!Of("qwen").Body.ContainsKey("response_format"), "непроверенный JSON-режим не отправляется");
            }
        }

        [Case("AI-01", "Ошибки: 401 без повтора, 503 с повтором, тайм-аут, некорректные параметры, HTTP запрещён")]
        public static async Task ProviderErrors()
        {
            using (var e = new Env())
            {
                var p = e.Host.Providers.Get("deepseek"); e.Llm.Handler = c => FakeReply.Error(401); var r = await p.SendAsync(e.Rq()); Check.Eq(CallState.FAILED, r.State); Check.Eq("http_401", r.ErrorCode); Check.Eq(1, r.Attempts);
                int n = 0; e.Llm.Handler = c => ++n == 1 ? FakeReply.Error(503) : (FakeReply)"ok"; r = await p.SendAsync(e.Rq()); Check.True(r.Ok && r.Attempts == 2, "повтор после 503"); e.Llm.Handler = c => FakeReply.Error(500); r = await p.SendAsync(e.Rq()); Check.Eq(2, r.Attempts, "бюджет повторов");
                e.Llm.Handler = c => new FakeReply { Text = "поздно", DelayMs = 1500 }; var rq = e.Rq(); rq.Timeout = TimeSpan.FromMilliseconds(300); r = await p.SendAsync(rq); Check.Eq("timeout", r.ErrorCode); e.Llm.Handler = c => new FakeReply { Raw = "<html>" }; Check.Eq("bad_response", (await p.SendAsync(e.Rq())).ErrorCode);
                rq = e.Rq(); rq.Temperature = 9; Check.Throws<ArgumentException>(() => p.SendAsync(rq).GetAwaiter().GetResult(), "temperature"); Check.Throws<ArgumentException>(() => new ChatCompletionsProvider(new ProviderConfig { Id = "x", BaseUrl = "http://example.com", Model = "m" }, e.Secrets, e.Host.Capabilities, null), "только HTTPS"); e.Llm.Handler = c => new FakeReply { Text = "x", NoUsage = true }; Check.Eq("не предоставлено", (await p.SendAsync(e.Rq())).TokensLabel);
            }
        }

        [Case("AI-02", "Streaming: START, DELTA, COMPLETED; дубли фрагментов; обрыв; отмена; переход к обычному запросу")]
        public static async Task Streaming()
        {
            using (var e = new Env(true))
            {
                var p = e.Host.Providers.Get("qwen"); const string text = "Длинный ответ модели по частям"; var ev = new List<StreamEvent>(); e.Llm.Handler = c => new FakeReply { Text = text, DuplicateEvents = true }; var r = await p.StreamAsync(e.Rq(), ev.Add); Check.Eq(text, r.Text, "дубли"); Check.Eq(StreamEventKind.START, ev[0].Kind); Check.Eq(StreamEventKind.COMPLETED, ev.Last().Kind); Check.Eq(text, string.Concat(ev.Where(x => x.Kind == StreamEventKind.DELTA).Select(x => x.Delta)));
                ev.Clear(); e.Llm.Handler = c => new FakeReply { Text = text, CutAfter = 2 }; r = await p.StreamAsync(e.Rq(), ev.Add); Check.Eq(CallState.INTERRUPTED, r.State); Check.True(r.Text == null, "частичный текст не выдан за ответ"); Check.Eq(text.Substring(0, 10), r.PartialText); Check.Eq(StreamEventKind.INTERRUPTED, ev.Last().Kind); Check.Eq(1, r.Attempts, "без повтора после фрагментов");
                using (var cts = new CancellationTokenSource()) { e.Llm.Handler = c => new FakeReply { Text = new string('я', 2000), DelayMs = 10 }; var t = p.StreamAsync(e.Rq(e.Ctx(t: cts.Token)), x => { if (x.Kind == StreamEventKind.DELTA) cts.Cancel(); }); r = await t; Check.Eq(CallState.CANCELLED, r.State); }
                e.Cap("qwen", false, false); e.Llm.Handler = c => text; r = await p.StreamAsync(e.Rq(), null); Check.True(r.Ok && !e.Llm.Calls.Last().Stream, "обычный запрос"); e.Llm.Handler = c => FakeReply.Error(400); ev.Clear(); await p.StreamAsync(e.Rq(), ev.Add); Check.Eq(StreamEventKind.FAILED, ev.Last().Kind);
            }
        }

        [Case("AI-02", "Capability Registry заполняется только фактической проверкой")]
        public static async Task Probe()
        {
            using (var e = new Env()) { var p = e.Host.Providers.Get("deepseek"); Check.True(p.GetCapabilities(null).Streaming == null, "до проверки неизвестно"); e.Llm.Handler = c => c.Body.ContainsKey("response_format") ? "{\"ok\":true}" : "готов"; var r = await p.TestConnectionAsync(e.Ctx()); Check.True(r.Streaming == true && r.JsonMode == true && r.VerifiedAt != null && r.LastResult == "PASS", "после проверки"); e.Restart(); Check.True(e.Host.Providers.Get("deepseek").GetCapabilities(null).JsonMode == true, "сохраняется"); }
        }

        [Case("AI-01,E2E-11", "Отказ одного провайдера: результаты остальных сохранены, резерв виден пользователю")]
        public static async Task Fallback()
        {
            using (var e = new Env())
            {
                e.Llm.Handler = c => c.Provider == "deepseek" ? FakeReply.Error(500) : (FakeReply)("от " + c.Provider); var all = await e.Host.Orchestrator.AskAllAsync("coder", e.Rq(), e.Host.Providers.All); Check.Eq(3, all.Count(r => r.Ok)); Check.Eq("PARTIAL", Orchestrator.Aggregate(all));
                var x = await e.Host.Orchestrator.AskAsync("coder", e.Rq()); Check.True(x.UsedFallback && x.Result.ProviderId == "qwen" && x.Explanation.Contains("deepseek") && x.Explanation.Contains("Резервный"), x.Explanation); for (int i = 0; i < 3; i++) await e.Host.Orchestrator.AskAsync("coder", e.Rq()); Check.Eq("deepseek", e.Host.Orchestrator.Candidates("coder").Last().Config.Id, "частые отказы понижают приоритет");
                foreach (var p in e.Host.Config.Providers) e.Secrets.Delete(p.SecretName); Check.Eq("no_provider", (await e.Host.Orchestrator.AskAsync("coder", e.Rq())).Result.ErrorCode);
            }
        }

        [Case("CORE", "Настройки: сохранение ролей, повреждённый файл не мешает запуску")]
        public static void Config()
        {
            using (var e = new Env())
            {
                var c = StudioConfig.Load(e.Host.Paths.Config); c.Roles["coder"] = new List<string> { "qwen" }; e.Host.ApplyConfig(c); Check.Eq("qwen", e.Host.Orchestrator.Candidates("coder").Single().Config.Id); c.Providers[0].BaseUrl = "http://evil.example"; Check.Throws<ArgumentException>(() => e.Host.ApplyConfig(c), "адрес без TLS");
                e.Host.Dispose(); File.WriteAllText(Path.Combine(e.Dir, "data", "config.json"), "{битый"); e.Start(); Check.True(e.Host.ConfigError != null && Directory.GetFiles(Path.Combine(e.Dir, "data"), "config.json.invalid-*").Length == 1, "файл сохранён");
            }
        }

        [Case("CORE", "OperationContext: единый operation_id, производный контекст не расширяет права")]
        public static void Context()
        {
            using (var e = new Env()) { var c = e.Ctx(AutonomyMode.Plan); Check.Eq(c.OperationId, c.ForTask("t").OperationId); foreach (var m in new[] { AutonomyMode.Supervised, AutonomyMode.ControlledAuto, AutonomyMode.IsolatedAgent }) Check.Throws<InvalidOperationException>(() => c.Restrict(m), "расширение до " + m); Check.Throws<InvalidOperationException>(() => e.Ctx().Restrict(AutonomyMode.ControlledAuto), "Supervised → Auto"); Check.Eq(AutonomyMode.ReadOnly, e.Ctx().Restrict(AutonomyMode.ReadOnly).Mode); }
        }
    }
}
