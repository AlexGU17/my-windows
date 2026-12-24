using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace HOrchestra.Core
{
    /// <summary>
    /// Адаптер API формата chat/completions — его поддерживают все четыре провайдера.
    /// Различия (авторизация, адрес, модель) вынесены в ProviderConfig, поэтому оркестратор о них не знает.
    /// </summary>
    public sealed class ChatCompletionsProvider : ILlmProvider, IDisposable
    {
        private const int MaxResponseChars = 8 * 1024 * 1024;
        private readonly HttpClient _http;
        private readonly ISecretStore _secrets;
        private readonly CapabilityRegistry _caps;
        private readonly LogManager _log;
        private readonly ConcurrentDictionary<string, CancellationTokenSource> _active = new ConcurrentDictionary<string, CancellationTokenSource>();
        private readonly SemaphoreSlim _tokenGate = new SemaphoreSlim(1, 1);
        private string _oauthToken; private DateTime _oauthExpires; private string _oauthKeyHash;

        public ProviderConfig Config { get; }
        public bool IsConfigured => Config.Enabled && _secrets.Has(Config.SecretName) && (!Config.NeedsFolder || !string.IsNullOrWhiteSpace(Config.Folder));

        static ChatCompletionsProvider()
        {
            // SEC-03: TLS 1.2 и выше. 12288 — Tls13, если его поддерживает система.
            try { ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12 | (SecurityProtocolType)12288; }
            catch (NotSupportedException) { ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12; }
            ServicePointManager.DefaultConnectionLimit = Math.Max(ServicePointManager.DefaultConnectionLimit, 16);
        }

        public ChatCompletionsProvider(ProviderConfig config, ISecretStore secrets, CapabilityRegistry caps, LogManager log)
        {
            Config = config; _secrets = secrets; _caps = caps; _log = log;
            RequireSecure(config.BaseUrl);
            if (!string.IsNullOrEmpty(config.OAuthUrl)) RequireSecure(config.OAuthUrl);
            var h = new HttpClientHandler { AllowAutoRedirect = false };
            if (!string.IsNullOrEmpty(config.ExtraCaFile)) h.ServerCertificateCustomValidationCallback = ExtraRoot(config.ExtraCaFile);
            _http = new HttpClient(h) { Timeout = Timeout.InfiniteTimeSpan };
        }

        private static void RequireSecure(string url)
        {
            var u = new Uri(url);
            if (u.Scheme != "https" && !(u.Scheme == "http" && u.IsLoopback)) throw new ArgumentException("Адрес провайдера должен использовать HTTPS: " + url);
        }

        /// <summary>Доверие дополнительному корню: имя узла и вся цепочка по-прежнему проверяются.</summary>
        private static Func<HttpRequestMessage, X509Certificate2, X509Chain, SslPolicyErrors, bool> ExtraRoot(string file)
        {
            var root = new X509Certificate2(file);
            return (m, cert, chain, errors) =>
            {
                if (errors == SslPolicyErrors.None) return true;
                if (errors != SslPolicyErrors.RemoteCertificateChainErrors || cert == null) return false;
                using (var c = new X509Chain())
                {
                    c.ChainPolicy.ExtraStore.Add(root);
                    if (chain != null) foreach (var e in chain.ChainElements) c.ChainPolicy.ExtraStore.Add(e.Certificate);
                    c.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
                    c.ChainPolicy.VerificationFlags = X509VerificationFlags.AllowUnknownCertificateAuthority;
                    if (!c.Build(cert)) return false;
                    var top = c.ChainElements[c.ChainElements.Count - 1].Certificate;
                    return c.ChainStatus.All(s => s.Status == X509ChainStatusFlags.UntrustedRoot || s.Status == X509ChainStatusFlags.NoError)
                        && top.RawData.SequenceEqual(root.RawData);
                }
            };
        }

        public CapabilityProfile GetCapabilities(string modelId) => _caps.Get(Config, modelId ?? Config.ResolvedModel);

        public bool Cancel(string requestId)
        {
            if (!_active.TryGetValue(requestId, out var c)) return false;
            try { c.Cancel(); return true; } catch (ObjectDisposedException) { return false; }
        }

        private async Task AuthorizeAsync(HttpRequestMessage m, CancellationToken token)
        {
            var key = _secrets.Get(Config.SecretName);
            switch (Config.Auth)
            {
                case "bearer": m.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key); break;
                case "api-key": m.Headers.Authorization = new AuthenticationHeaderValue("Api-Key", key); break;
                case "gigachat-oauth": m.Headers.Authorization = new AuthenticationHeaderValue("Bearer", await OAuthTokenAsync(key, token).ConfigureAwait(false)); break;
                default: throw new InvalidOperationException("Неизвестный тип авторизации: " + Config.Auth);
            }
            if (!string.IsNullOrEmpty(Config.Folder)) m.Headers.TryAddWithoutValidation("OpenAI-Project", Config.Folder);
        }

        private async Task<string> OAuthTokenAsync(string key, CancellationToken token)
        {
            await _tokenGate.WaitAsync(token).ConfigureAwait(false);
            try
            {
                var kh = Hash.Of(key);
                if (_oauthToken != null && _oauthKeyHash == kh && DateTime.UtcNow < _oauthExpires.AddMinutes(-1)) return _oauthToken;
                using (var m = new HttpRequestMessage(HttpMethod.Post, Config.OAuthUrl))
                {
                    m.Headers.Authorization = new AuthenticationHeaderValue("Basic", key);
                    m.Headers.TryAddWithoutValidation("RqUID", Guid.NewGuid().ToString());
                    m.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
                    m.Content = new FormUrlEncodedContent(new[] { new KeyValuePair<string, string>("scope", Config.Scope) });
                    using (var r = await _http.SendAsync(m, token).ConfigureAwait(false))
                    {
                        var body = await r.Content.ReadAsStringAsync().ConfigureAwait(false);
                        if (!r.IsSuccessStatusCode) throw HttpFailure.From(r, body);
                        var j = Json.ParseObj(body);
                        _oauthToken = j.Str("access_token") ?? throw new HttpFailure("bad_response", "Сервер авторизации не вернул токен", false);
                        _oauthExpires = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddMilliseconds(j.Long("expires_at"));
                        _oauthKeyHash = kh;
                        return _oauthToken;
                    }
                }
            }
            finally { _tokenGate.Release(); }
        }

        public async Task<List<string>> GetModelsAsync(CancellationToken token)
        {
            using (var m = new HttpRequestMessage(HttpMethod.Get, Config.BaseUrl.TrimEnd('/') + "/models"))
            {
                await AuthorizeAsync(m, token).ConfigureAwait(false);
                using (var r = await _http.SendAsync(m, token).ConfigureAwait(false))
                {
                    var body = await r.Content.ReadAsStringAsync().ConfigureAwait(false);
                    if (!r.IsSuccessStatusCode) throw HttpFailure.From(r, body);
                    return Json.ParseObj(body).Objs("data").Select(x => x.Str("id")).Where(x => x != null).ToList();
                }
            }
        }

        /// <summary>Фактическая проверка возможностей: обычный запрос, поток и JSON-режим.</summary>
        public async Task<CapabilityProfile> TestConnectionAsync(OperationContext ctx)
        {
            var p = GetCapabilities(null);
            LlmRequest Probe(string text) => new LlmRequest { Context = ctx, Role = "probe", MaxTokens = 200, Timeout = TimeSpan.FromSeconds(60), Messages = { new ChatMessage("user", text) } };
            var basic = await CallAsync(Probe("Ответь одним словом: готов"), false, false, null).ConfigureAwait(false);
            p.LastResult = basic.Ok ? "PASS" : "FAIL: " + basic.ErrorCode;
            if (basic.Ok)
            {
                p.Streaming = (await CallAsync(Probe("Ответь одним словом: готов"), true, false, null).ConfigureAwait(false)).Ok;
                var js = await CallAsync(Probe("Верни JSON-объект {\"ok\": true}"), false, true, null).ConfigureAwait(false);
                p.JsonMode = js.Ok && Json.TryParseObj((js.Text ?? "").Trim(), out _);
                p.ModelVersion = basic.ModelId;
            }
            p.VerifiedAt = Time.Now();
            _caps.Save(p);
            return p;
        }

        public Task<LlmResult> SendAsync(LlmRequest request) => CallAsync(request, false, JsonAllowed(request), null);

        /// <summary>Если поток не подтверждён проверкой, выполняется обычный запрос (CORE-03).</summary>
        public Task<LlmResult> StreamAsync(LlmRequest request, Action<StreamEvent> onEvent) =>
            CallAsync(request, GetCapabilities(request.ModelId).Streaming == true, JsonAllowed(request), onEvent);

        private bool JsonAllowed(LlmRequest r) => r.JsonMode && GetCapabilities(r.ModelId).JsonMode == true;

        private async Task<LlmResult> CallAsync(LlmRequest rq, bool stream, bool json, Action<StreamEvent> onEvent)
        {
            rq.Validate();
            var res = new LlmResult { ProviderId = Config.Id, ModelId = rq.ModelId ?? Config.ResolvedModel, State = CallState.CREATED };
            var sw = Stopwatch.StartNew();
            void Emit(StreamEventKind k, string d = null) => onEvent?.Invoke(new StreamEvent { Kind = k, Delta = d, RequestId = rq.RequestId });
            using (var user = CancellationTokenSource.CreateLinkedTokenSource(rq.Context.Token))
            {
                _active[rq.RequestId] = user;
                Emit(StreamEventKind.START);
                try
                {
                    for (res.Attempts = 1; ; res.Attempts++)
                    {
                        var partial = new StringBuilder();
                        TimeSpan wait;
                        using (var cts = CancellationTokenSource.CreateLinkedTokenSource(user.Token))
                        {
                            cts.CancelAfter(rq.Timeout ?? TimeSpan.FromSeconds(Config.TimeoutSeconds));
                            try
                            {
                                res.State = CallState.CONNECTING;
                                await AttemptAsync(rq, res, stream, json, partial, d => { partial.Append(d); Emit(StreamEventKind.DELTA, d); }, cts.Token).ConfigureAwait(false);
                                break;
                            }
                            catch (Exception e)
                            {
                                if (partial.Length > 0) res.PartialText = partial.ToString();
                                if (user.IsCancellationRequested) { res.State = CallState.CANCELLED; res.ErrorCode = "cancelled"; res.ErrorMessage = "Запрос отменён"; break; }
                                var f = e as HttpFailure ?? (cts.IsCancellationRequested ? new HttpFailure("timeout", "Истекло время ожидания ответа", true)
                                    : e is HttpRequestException || e is IOException || e is WebException ? new HttpFailure("network", "Ошибка сети: " + Root(e), true)
                                    : e is SecretUnavailableException ? new HttpFailure("no_credentials", e.Message, false)
                                    : e is JsonException ? new HttpFailure("bad_response", "Некорректный ответ API: " + e.Message, false) : null);
                                if (f == null) throw;
                                res.ErrorCode = f.Code; res.ErrorMessage = Sanitizer.Redact(f.Message);
                                if (f.Code == "http_401") _oauthToken = null;
                                // После первых фрагментов повтор мог бы продублировать текст: поток считается прерванным.
                                if (partial.Length > 0) { res.State = CallState.INTERRUPTED; break; }
                                res.State = CallState.FAILED;
                                if (!f.Transient || res.Attempts > Config.MaxRetries) break;
                                wait = f.RetryAfter ?? TimeSpan.FromMilliseconds(Math.Min(20000, 500 * Math.Pow(2, res.Attempts - 1)) + new Random().Next(250));
                                if (wait > TimeSpan.FromSeconds(60)) break;
                            }
                        }
                        try { await Task.Delay(wait, user.Token).ConfigureAwait(false); }
                        catch (OperationCanceledException) { res.State = CallState.CANCELLED; res.ErrorCode = "cancelled"; break; }
                    }
                }
                finally { _active.TryRemove(rq.RequestId, out _); }
            }
            res.DurationMs = sw.ElapsedMilliseconds;
            if (res.Ok) { res.ErrorCode = null; res.ErrorMessage = null; }
            _caps.RecordCall(rq, res);
            _log?.Write(res.Ok ? LogLevel.INFO : LogLevel.WARN, "core", "llm", "provider.request." + res.State.ToString().ToLowerInvariant(), rq.Context, new JObj
            {
                ["provider_id"] = Config.Id, ["model_id"] = res.ModelId, ["role"] = rq.Role, ["duration_ms"] = res.DurationMs, ["status"] = res.State.ToString(), ["error_code"] = res.ErrorCode,
                ["attempts"] = res.Attempts, ["tokens_in"] = res.TokensIn, ["tokens_out"] = res.TokensOut
            });
            Emit(res.State == CallState.COMPLETED ? StreamEventKind.COMPLETED : res.State == CallState.CANCELLED ? StreamEventKind.CANCELLED
                : res.State == CallState.INTERRUPTED ? StreamEventKind.INTERRUPTED : StreamEventKind.FAILED);
            return res;
        }

        private static string Root(Exception e) { while (e.InnerException != null) e = e.InnerException; return e.Message; }

        private async Task AttemptAsync(LlmRequest rq, LlmResult res, bool stream, bool json, StringBuilder partial, Action<string> delta, CancellationToken token)
        {
            var msgs = new List<object>();
            if (!string.IsNullOrEmpty(rq.System)) msgs.Add(new JObj { ["role"] = "system", ["content"] = rq.System });
            foreach (var m in rq.Messages) msgs.Add(new JObj { ["role"] = m.Role, ["content"] = m.Content });
            var body = new JObj { ["model"] = res.ModelId, ["messages"] = msgs, ["stream"] = stream };
            if (rq.Temperature != null) body["temperature"] = rq.Temperature;
            if (rq.TopP != null) body["top_p"] = rq.TopP;
            if (rq.MaxTokens != null) body["max_tokens"] = rq.MaxTokens;
            if (rq.Stop.Count > 0) body["stop"] = rq.Stop;
            if (json) body["response_format"] = new JObj { ["type"] = "json_object" };

            using (var m = new HttpRequestMessage(HttpMethod.Post, Config.BaseUrl.TrimEnd('/') + "/chat/completions"))
            {
                await AuthorizeAsync(m, token).ConfigureAwait(false);
                m.Content = new StringContent(Json.Write(body), new UTF8Encoding(false), "application/json");
                using (var r = await _http.SendAsync(m, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false))
                using (token.Register(() => r.Dispose())) // прерывает чтение тела: в .NET Framework оно не принимает токен
                {
                    if (!r.IsSuccessStatusCode) throw HttpFailure.From(r, await r.Content.ReadAsStringAsync().ConfigureAwait(false));
                    var type = r.Content.Headers.ContentType?.MediaType ?? "";
                    try
                    {
                        if (stream && type.IndexOf("json", StringComparison.OrdinalIgnoreCase) < 0)
                        {
                            res.State = CallState.STREAMING;
                            using (var rd = new StreamReader(await r.Content.ReadAsStreamAsync().ConfigureAwait(false), Encoding.UTF8))
                                await ReadSseAsync(rd, res, partial, delta).ConfigureAwait(false);
                        }
                        else
                        {
                            var j = Json.ParseObj(await r.Content.ReadAsStringAsync().ConfigureAwait(false));
                            var c = j.Objs("choices").FirstOrDefault() ?? throw new HttpFailure("bad_response", "Ответ без choices", false);
                            var text = c.Obj("message")?.Str("content");
                            if (string.IsNullOrEmpty(text)) throw new HttpFailure("empty_response", "Модель вернула пустой ответ", false);
                            Usage(j, res);
                            if (c.Str("finish_reason") == "length") { partial.Append(text); throw new HttpFailure("truncated", "Ответ обрезан лимитом токенов", false); }
                            res.Text = text;
                        }
                    }
                    catch (Exception e) when (e is ObjectDisposedException || e is NullReferenceException) { throw new IOException("Соединение закрыто", e); }
                    token.ThrowIfCancellationRequested();
                    res.State = CallState.COMPLETED;
                }
            }
        }

        /// <summary>COMPLETED только при явном признаке конца ([DONE] или finish_reason); простое закрытие соединения — обрыв.</summary>
        private static async Task ReadSseAsync(TextReader rd, LlmResult res, StringBuilder partial, Action<string> delta)
        {
            bool done = false; string finish = null, eventId = null; var seen = new HashSet<string>(); var data = new StringBuilder();
            while (true)
            {
                var line = await rd.ReadLineAsync().ConfigureAwait(false);
                if (line == null) { if (data.Length == 0) break; line = ""; }
                if (line.StartsWith("id:", StringComparison.Ordinal)) { eventId = line.Substring(3).Trim(); continue; }
                if (line.StartsWith("data:", StringComparison.Ordinal)) { if (data.Length > 0) data.Append('\n'); data.Append(line.Substring(5).TrimStart()); continue; }
                if (line.Length > 0 || data.Length == 0) continue;
                var payload = data.ToString(); data.Clear();
                var id = eventId; eventId = null;
                if (payload == "[DONE]") { done = true; break; }
                if (!string.IsNullOrEmpty(id) && !seen.Add(id)) continue; // повторно доставленный фрагмент
                var j = Json.ParseObj(payload);
                if (j.ContainsKey("error")) throw new HttpFailure("stream_error", "Ошибка в потоке: " + (j.Obj("error")?.Str("message") ?? j.Str("error")), false);
                Usage(j, res);
                var c = j.Objs("choices").FirstOrDefault();
                if (c == null) continue;
                var d = c.Obj("delta")?.Str("content");
                if (!string.IsNullOrEmpty(d))
                {
                    if (partial.Length + d.Length > MaxResponseChars) throw new HttpFailure("too_large", "Ответ модели превысил допустимый размер", false);
                    delta(d);
                }
                finish = c.Str("finish_reason") ?? finish;
            }
            if (!done && finish == null) throw new IOException("Поток оборвался без признака завершения");
            if (finish == "length") throw new HttpFailure("truncated", "Ответ обрезан лимитом токенов", false);
            if (partial.Length == 0) throw new HttpFailure("empty_response", "Модель вернула пустой ответ", false);
            res.Text = partial.ToString();
        }

        private static void Usage(JObj j, LlmResult res)
        {
            var u = j.Obj("usage"); if (u == null) return;
            res.TokensIn = u.NullableLong("prompt_tokens") ?? res.TokensIn; res.TokensOut = u.NullableLong("completion_tokens") ?? res.TokensOut;
        }

        public void Dispose() { _http.Dispose(); _tokenGate.Dispose(); }

        private sealed class HttpFailure : Exception
        {
            public string Code; public bool Transient; public TimeSpan? RetryAfter;
            public HttpFailure(string code, string m, bool transient) : base(m) { Code = code; Transient = transient; }
            /// <summary>Повторяются только 408, 429 и 5xx; 400/401/403/404 — нет (AI-PROV-06).</summary>
            public static HttpFailure From(HttpResponseMessage r, string body)
            {
                int s = (int)r.StatusCode;
                Json.TryParseObj(body, out var j);
                var msg = j?.Obj("error")?.Str("message") ?? j?.Str("message") ?? r.ReasonPhrase;
                if (msg != null && msg.Length > 300) msg = msg.Substring(0, 300);
                return new HttpFailure("http_" + s, "HTTP " + s + ": " + msg, s == 408 || s == 429 || s >= 500) { RetryAfter = r.Headers.RetryAfter?.Delta };
            }
        }
    }
}
