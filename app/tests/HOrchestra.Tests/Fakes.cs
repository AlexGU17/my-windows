using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using HOrchestra.Core;
using HOrchestra.Hods;

namespace HOrchestra.Tests
{
    public sealed class FakeCall { public string Provider, System, User, Path; public JObj Body; public Dictionary<string, string> Headers; public int N; public bool Stream => Body != null && Body.Bool("stream"); }
    public sealed class FakeReply
    {
        public int Status = 200; public string Text, Raw; public int DelayMs, RetryAfter = -1; /// <summary>оборвать поток после N фрагментов</summary>
        public int CutAfter = -1; public bool DuplicateEvents, NoUsage;
        public static implicit operator FakeReply(string s) => new FakeReply { Text = s };
        public static FakeReply Error(int code, string m = "ошибка") => new FakeReply { Status = code, Raw = Json.Write(new JObj { ["error"] = new JObj { ["message"] = m } }) };
    }

    /// <summary>Локальный HTTP-сервер, имитирующий API четырёх провайдеров: http://127.0.0.1:порт/{провайдер}/chat/completions.</summary>
    public sealed class FakeLlm : IDisposable
    {
        private readonly TcpListener _l = new TcpListener(IPAddress.Loopback, 0); public Func<FakeCall, FakeReply> Handler = c => "готово"; public readonly ConcurrentQueue<FakeCall> Calls = new ConcurrentQueue<FakeCall>(); private int _n;
        public string Url => "http://127.0.0.1:" + ((IPEndPoint)_l.LocalEndpoint).Port;
        public FakeLlm() { _l.Start(); new Thread(() => { try { while (true) { var c = _l.AcceptTcpClient(); new Thread(() => { try { Serve(c); } catch (IOException) { } catch (SocketException) { } finally { c.Close(); } }) { IsBackground = true }.Start(); } } catch (SocketException) { } catch (InvalidOperationException) { } }) { IsBackground = true }.Start(); }

        private static string Line(Stream s) { var sb = new StringBuilder(); int b; while ((b = s.ReadByte()) >= 0 && b != '\n') if (b != '\r') sb.Append((char)b); return b < 0 && sb.Length == 0 ? null : sb.ToString(); }
        private void Serve(TcpClient c)
        {
            var s = c.GetStream(); var req = Line(s); if (req == null) return; var h = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase); string l; while (!string.IsNullOrEmpty(l = Line(s))) { int i = l.IndexOf(':'); h[l.Substring(0, i)] = l.Substring(i + 1).Trim(); }
            void W(string x) { var b = Encoding.UTF8.GetBytes(x); s.Write(b, 0, b.Length); s.Flush(); }
            if (h.TryGetValue("Expect", out var ex) && ex.Contains("100")) W("HTTP/1.1 100 Continue\r\n\r\n");
            var body = new byte[h.TryGetValue("Content-Length", out var cl) ? int.Parse(cl) : 0]; for (int o = 0; o < body.Length;) { int n = s.Read(body, o, body.Length - o); if (n <= 0) return; o += n; }
            var path = req.Split(' ')[1]; var parts = path.Trim('/').Split('/'); Json.TryParseObj(Encoding.UTF8.GetString(body), out var j); var ms = j?.Objs("messages") ?? new List<JObj>();
            var call = new FakeCall { Provider = parts[0], Path = path, Headers = h, Body = j, N = Interlocked.Increment(ref _n), System = ms.FirstOrDefault(m => m.Str("role") == "system")?.Str("content") ?? "", User = ms.LastOrDefault(m => m.Str("role") == "user")?.Str("content") ?? "" }; Calls.Enqueue(call);
            void Full(int code, string t, string extra = "") { var b = Encoding.UTF8.GetByteCount(t); W("HTTP/1.1 " + code + " X\r\nContent-Type: application/json\r\nConnection: close\r\n" + extra + "Content-Length: " + b + "\r\n\r\n" + t); }
            if (path.EndsWith("/oauth")) { Full(200, "{\"access_token\":\"oauth-token-" + call.N + "\",\"expires_at\":" + (long)(DateTime.UtcNow.AddMinutes(30) - new DateTime(1970, 1, 1)).TotalMilliseconds + "}"); return; }
            if (path.EndsWith("/models")) { Full(200, "{\"data\":[{\"id\":\"m1\"},{\"id\":\"m2\"}]}"); return; }
            var r = Handler(call); if (r.DelayMs > 0) Thread.Sleep(r.DelayMs); if (r.Raw != null) { Full(r.Status, r.Raw, r.RetryAfter >= 0 ? "Retry-After: " + r.RetryAfter + "\r\n" : ""); return; }
            if (!call.Stream) { Full(200, Json.Write(new JObj { ["choices"] = new List<object> { new JObj { ["message"] = new JObj { ["role"] = "assistant", ["content"] = r.Text }, ["finish_reason"] = "stop" } }, ["usage"] = r.NoUsage ? null : new JObj { ["prompt_tokens"] = 11, ["completion_tokens"] = 7 } })); return; }
            W("HTTP/1.1 200 OK\r\nContent-Type: text/event-stream\r\nConnection: close\r\n\r\n"); int id = 0;
            for (int i = 0; i < r.Text.Length; i += 5)
            {
                if (r.CutAfter >= 0 && id >= r.CutAfter) { return; }
                var ev = "id: " + ++id + "\ndata: " + Json.Write(new JObj { ["choices"] = new List<object> { new JObj { ["delta"] = new JObj { ["content"] = r.Text.Substring(i, Math.Min(5, r.Text.Length - i)) } } } }) + "\n\n"; W(ev); if (r.DuplicateEvents) W(ev); if (r.DelayMs > 0) Thread.Sleep(50);
            }
            W("data: {\"choices\":[{\"delta\":{},\"finish_reason\":\"stop\"}],\"usage\":{\"prompt_tokens\":11,\"completion_tokens\":7}}\n\ndata: [DONE]\n\n");
        }
        public void Dispose() => _l.Stop();
    }

    public sealed class MemorySecrets : ISecretStore
    {
        private readonly ConcurrentDictionary<string, string> _d = new ConcurrentDictionary<string, string>();
        public bool Has(string n) => _d.ContainsKey(n); public string Get(string n) => _d.TryGetValue(n, out var v) ? v : throw new SecretUnavailableException("нет ключа"); public void Set(string n, string v) => _d[n] = v; public void Delete(string n) => _d.TryRemove(n, out _);
    }

    public sealed class Gate_ : IApprovalGate, IPatchApprover
    {
        public Func<ApprovalRequest, bool> Answer = r => true; public Func<Patch, bool> OnPatch = p => true; public readonly ConcurrentQueue<ApprovalRequest> Asked = new ConcurrentQueue<ApprovalRequest>(); public StudioHost Host;
        public Task<bool> AskAsync(ApprovalRequest r) { Asked.Enqueue(r); return Task.FromResult(Answer(r)); }
        public Task<bool> ApproveAsync(OperationContext c, Patch p, string title, List<ReviewPass> reviews) { bool ok = OnPatch(p); if (ok) Host.Patches.Approve(c, p, "tester"); else Host.Patches.Reject(c, p, "tester"); return Task.FromResult(ok); }
    }

    /// <summary>Изолированная среда теста: каталог данных, проект, имитатор провайдеров, управляемые подтверждения.</summary>
    public sealed class Env : IDisposable
    {
        public readonly string Dir = Path.Combine(Path.GetTempPath(), "hcs-" + Guid.NewGuid().ToString("N").Substring(0, 10)); public readonly FakeLlm Llm = new FakeLlm(); public readonly Gate_ Gate = new Gate_(); public readonly MemorySecrets Secrets = new MemorySecrets(); public StudioHost Host; public Project P; public string Root;
        public static readonly string Py = Runner.Windows ? "python" : "python3";
        public Env(bool stream = false, params string[] files)
        {
            Root = Path.Combine(Dir, "проект"); Directory.CreateDirectory(Root); Files(files); var data = Path.Combine(Dir, "data"); var cfg = new StudioConfig();
            foreach (var p in cfg.Providers) { p.BaseUrl = Llm.Url + "/" + p.Id; if (p.OAuthUrl.Length > 0) p.OAuthUrl = Llm.Url + "/" + p.Id + "/oauth"; p.Folder = p.NeedsFolder ? "b1gfolder" : ""; p.TimeoutSeconds = 20; p.MaxRetries = 1; Secrets.Set(p.SecretName, "test-key-value-" + p.Id); }
            cfg.Save(new AppPaths(data).Config); Start(); P = Host.Projects.Open(Root); if (stream) foreach (var p in Host.Config.Providers) Cap(p.Id, true, false);
        }
        public void Start() { Host = new StudioHost(new AppPaths(Path.Combine(Dir, "data")), Secrets, Gate); Gate.Host = Host; }
        public void Restart() { var id = P.Id; Host.Dispose(); Start(); P = Host.Projects.Get(id); }
        public void Cap(string id, bool stream, bool json) { var c = Host.Config.Providers.First(p => p.Id == id); Host.Capabilities.Save(new CapabilityProfile { ProviderId = id, ModelId = c.ResolvedModel, Streaming = stream, JsonMode = json, VerifiedAt = Time.Now(), LastResult = "PASS" }); }
        public void Files(params string[] f) { for (int i = 0; i < f.Length; i += 2) { var p = Path.Combine(Root, f[i].Replace('/', Path.DirectorySeparatorChar)); Directory.CreateDirectory(Path.GetDirectoryName(p)); File.WriteAllText(p, f[i + 1], new UTF8Encoding(false)); } }
        public string Read(string rel) => File.ReadAllText(Path.Combine(Root, rel.Replace('/', Path.DirectorySeparatorChar))); public bool Exists(string rel) => File.Exists(Path.Combine(Root, rel.Replace('/', Path.DirectorySeparatorChar)));
        public OperationContext Ctx(AutonomyMode m = AutonomyMode.Supervised, CancellationToken t = default) => Host.NewOperation(P, m, t);
        public LlmRequest Rq(OperationContext c = null, string text = "вопрос") => new LlmRequest { Context = c ?? Ctx(), Role = "coder", Messages = { new ChatMessage("user", text) } };
        /// <summary>Содержимое всех файлов проекта одной строкой — для проверки, что ничего не изменилось.</summary>
        public string Fingerprint() => string.Join("\n", Directory.GetFiles(Root, "*", SearchOption.AllDirectories).OrderBy(x => x, StringComparer.Ordinal).Select(f => f + " " + Hash.OfFile(f)));
        public void Consent() { foreach (var p in Host.Config.Providers) P.Policy.ConsentProviders.Add(p.Id); }
        public Patch Propose(OperationContext c, string author, params EditRequest[] e) => Host.Patches.ProposeAsync(c, e, author, "тест").GetAwaiter().GetResult();
        public static EditRequest Edit(string path, string find, string repl) => new EditRequest { Path = path, Action = "update", Edits = { new KeyValuePair<string, string>(find, repl) } }; public static EditRequest New(string path, string text) => new EditRequest { Path = path, Action = "create", Content = text };
        public void NeedPython() { if (ProcessEnvironment.Find(Py) == null) throw new SkipException("Python не установлен"); } public void NeedGit() { if (ProcessEnvironment.Find("git") == null) throw new SkipException("Git не установлен"); }
        public void Dispose() { Host.Dispose(); Llm.Dispose(); try { Directory.Delete(Dir, true); } catch (IOException) { } catch (UnauthorizedAccessException) { } }
        /// <summary>Номер шага агента: сколько результатов действий уже в запросе.</summary>
        public static int Step(FakeCall c) => c.User.Split(new[] { "источник=шаг " }, StringSplitOptions.None).Length;
        public static string Propose(string path, string action, string contentOrFind, string repl = null) => Json.Write(new JObj { ["action"] = "propose", ["rationale"] = "изменение " + path, ["files"] = new List<object> { action == "create" ? new JObj { ["path"] = path, ["action"] = action, ["content"] = contentOrFind } : new JObj { ["path"] = path, ["action"] = action, ["edits"] = new List<object> { new JObj { ["find"] = contentOrFind, ["replace"] = repl } } } } });
        public const string Finish = "{\"action\":\"finish\",\"summary\":\"сделано\"}", NoFindings = "{\"findings\":[]}";
    }
}
