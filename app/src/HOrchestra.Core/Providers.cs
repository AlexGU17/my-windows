using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace HOrchestra.Core
{
    /// <summary>Состояния запроса (ТЗ 23.2).</summary>
    public enum CallState { CREATED, CONNECTING, STREAMING, COMPLETED, FAILED, CANCELLED, INTERRUPTED }

    public enum StreamEventKind { START, DELTA, COMPLETED, FAILED, CANCELLED, INTERRUPTED }

    public sealed class StreamEvent { public StreamEventKind Kind; public string Delta; public string RequestId; }

    public sealed class ChatMessage
    {
        public string Role; public string Content;
        public ChatMessage(string role, string content) { Role = role; Content = content; }
    }

    public sealed class LlmRequest
    {
        public string RequestId = Ids.New("req");
        public OperationContext Context;
        public string Role;
        public string ModelId;
        public string System;
        public List<ChatMessage> Messages = new List<ChatMessage>();
        public double? Temperature;
        public double? TopP;
        public int? MaxTokens;
        public List<string> Stop = new List<string>();
        public bool JsonMode;
        public TimeSpan? Timeout;

        /// <summary>AI-PROV-05: параметры проверяются до сетевого вызова.</summary>
        public void Validate()
        {
            if (Context == null) throw new ArgumentException("Запрос без OperationContext запрещён");
            if (string.IsNullOrEmpty(Role)) throw new ArgumentException("Не указана роль модели");
            if (Messages.Count == 0) throw new ArgumentException("Пустой запрос к модели");
            if (Temperature is double t && (t < 0 || t > 2 || double.IsNaN(t))) throw new ArgumentException("temperature вне диапазона 0–2");
            if (TopP is double p && (p <= 0 || p > 1 || double.IsNaN(p))) throw new ArgumentException("top_p вне диапазона (0;1]");
            if (MaxTokens is int m && m < 1) throw new ArgumentException("max_tokens должен быть положительным");
            if (Stop.Count > 4) throw new ArgumentException("Не более 4 stop-последовательностей");
        }

        public LlmRequest CloneFor(string modelId)
        {
            var c = (LlmRequest)MemberwiseClone();
            c.RequestId = Ids.New("req"); c.ModelId = modelId; c.Messages = Messages.ToList(); c.Stop = Stop.ToList();
            return c;
        }
    }

    public sealed class LlmResult
    {
        public CallState State;
        public string ProviderId, ModelId;
        /// <summary>Заполнен только при COMPLETED.</summary>
        public string Text;
        /// <summary>Незавершённый текст. Никогда не выдаётся за итоговый ответ (CORE-02).</summary>
        public string PartialText;
        public string ErrorCode, ErrorMessage;
        /// <summary>null — провайдер не сообщил данные.</summary>
        public long? TokensIn, TokensOut;
        public long DurationMs;
        public int Attempts;
        public bool Ok => State == CallState.COMPLETED;
        public string TokensLabel => TokensIn == null && TokensOut == null ? "не предоставлено" : (TokensIn ?? 0) + " + " + (TokensOut ?? 0);
    }

    /// <summary>Возможность null — не проверена и считается неподдерживаемой (AI-PROV-04).</summary>
    public sealed class CapabilityProfile
    {
        public string ProviderId, ModelId, ModelVersion, ApiVersion, AuthType, VerifiedAt, LastResult = "NOT TESTED";
        public bool? Streaming, JsonMode;
        public int? ContextTokens, MaxOutputTokens;

        public JObj ToJson() => new JObj
        {
            ["provider_id"] = ProviderId, ["model_id"] = ModelId, ["model_version"] = ModelVersion, ["api_version"] = ApiVersion, ["auth_type"] = AuthType, ["verified_at"] = VerifiedAt,
            ["last_result"] = LastResult, ["streaming"] = Streaming, ["json_mode"] = JsonMode, ["context_tokens"] = ContextTokens, ["max_output_tokens"] = MaxOutputTokens
        };

        public static CapabilityProfile From(JObj j) => new CapabilityProfile
        {
            ProviderId = j.Str("provider_id"), ModelId = j.Str("model_id"), ModelVersion = j.Str("model_version"), ApiVersion = j.Str("api_version"), AuthType = j.Str("auth_type"),
            VerifiedAt = j.Str("verified_at"), LastResult = j.Str("last_result", "NOT TESTED"),
            Streaming = j.TryGetValue("streaming", out var s) ? s as bool? : null, JsonMode = j.TryGetValue("json_mode", out var m) ? m as bool? : null,
            ContextTokens = (int?)j.NullableLong("context_tokens"), MaxOutputTokens = (int?)j.NullableLong("max_output_tokens")
        };
    }

    /// <summary>Единый контракт провайдера (AI-PROV-01).</summary>
    public interface ILlmProvider
    {
        ProviderConfig Config { get; }
        bool IsConfigured { get; }
        Task<List<string>> GetModelsAsync(CancellationToken token);
        CapabilityProfile GetCapabilities(string modelId);
        Task<CapabilityProfile> TestConnectionAsync(OperationContext ctx);
        Task<LlmResult> SendAsync(LlmRequest request);
        Task<LlmResult> StreamAsync(LlmRequest request, Action<StreamEvent> onEvent);
        bool Cancel(string requestId);
    }

    public sealed class ProviderConfig
    {
        public string Id, Name, Country, BaseUrl, Model;
        /// <summary>bearer | api-key | gigachat-oauth</summary>
        public string Auth = "bearer";
        /// <summary>Каталог Yandex Cloud; подставляется вместо {folder} и передаётся заголовком OpenAI-Project.</summary>
        public string Folder = "";
        public string OAuthUrl = "", Scope = "";
        /// <summary>PEM/CER дополнительного доверенного корня (например, НУЦ Минцифры для GigaChat). Проверка сертификата при этом не отключается.</summary>
        public string ExtraCaFile = "";
        public int TimeoutSeconds = 180, MaxRetries = 2, ContextTokens = 32000;
        public bool Enabled = true;

        public string SecretName => "provider-" + Id;
        public string ResolvedModel => Model.Replace("{folder}", Folder ?? "");
        public bool NeedsFolder => Model.Contains("{folder}");

        public JObj ToJson() => new JObj
        {
            ["id"] = Id, ["name"] = Name, ["country"] = Country, ["base_url"] = BaseUrl, ["model"] = Model, ["auth"] = Auth, ["folder"] = Folder, ["oauth_url"] = OAuthUrl, ["scope"] = Scope,
            ["extra_ca_file"] = ExtraCaFile, ["timeout_seconds"] = TimeoutSeconds, ["max_retries"] = MaxRetries, ["context_tokens"] = ContextTokens, ["enabled"] = Enabled
        };

        public static ProviderConfig From(JObj j, ProviderConfig d) => new ProviderConfig
        {
            Id = d.Id, Name = j.Str("name", d.Name), Country = d.Country, BaseUrl = j.Str("base_url", d.BaseUrl), Model = j.Str("model", d.Model), Auth = j.Str("auth", d.Auth), Folder = j.Str("folder", d.Folder),
            OAuthUrl = j.Str("oauth_url", d.OAuthUrl), Scope = j.Str("scope", d.Scope), ExtraCaFile = j.Str("extra_ca_file", d.ExtraCaFile), TimeoutSeconds = j.Int("timeout_seconds", d.TimeoutSeconds),
            MaxRetries = j.Int("max_retries", d.MaxRetries), ContextTokens = j.Int("context_tokens", d.ContextTokens), Enabled = j.Bool("enabled", d.Enabled)
        };

        /// <summary>Начальные значения. Адреса и модели меняются в настройках без пересборки; сверены с документацией провайдеров 24.12.2026.</summary>
        public static List<ProviderConfig> Defaults() => new List<ProviderConfig>
        {
            new ProviderConfig { Id = "yandexgpt", Name = "YandexGPT", Country = "Россия", BaseUrl = "https://ai.api.cloud.yandex.net/v1", Model = "gpt://{folder}/yandexgpt/latest", Auth = "api-key" },
            new ProviderConfig { Id = "gigachat", Name = "GigaChat", Country = "Россия", BaseUrl = "https://api.giga.chat/v1", Model = "GigaChat-2-Max", Auth = "gigachat-oauth",
                OAuthUrl = "https://ngw.devices.sberbank.ru:9443/api/v2/oauth", Scope = "GIGACHAT_API_PERS" },
            new ProviderConfig { Id = "deepseek", Name = "DeepSeek", Country = "Китай", BaseUrl = "https://api.deepseek.com", Model = "deepseek-flash" },
            new ProviderConfig { Id = "qwen", Name = "Qwen", Country = "Китай", BaseUrl = "https://dashscope-intl.aliyuncs.com/compatible-mode/v1", Model = "qwen3-coder-next" }
        };
    }

    /// <summary>Настройки приложения без секретов.</summary>
    public sealed class StudioConfig
    {
        public List<ProviderConfig> Providers = ProviderConfig.Defaults();
        /// <summary>роль → упорядоченный список провайдеров</summary>
        public Dictionary<string, List<string>> Roles = DefaultRoles();
        public int DebugIterations = 3;
        public int LogRetentionRows = 200000;

        /// <summary>Приложение A ТЗ: первый — основной, остальные — резерв в порядке предпочтения.</summary>
        public static Dictionary<string, List<string>> DefaultRoles() => new Dictionary<string, List<string>>
        {
            ["planner"] = L("yandexgpt", "deepseek", "qwen", "gigachat"),
            ["plan-critic"] = L("gigachat", "deepseek", "qwen", "yandexgpt"),
            ["coder"] = L("deepseek", "qwen", "gigachat", "yandexgpt"),
            ["tester"] = L("qwen", "deepseek", "yandexgpt", "gigachat"),
            ["debugger"] = L("qwen", "deepseek", "gigachat", "yandexgpt"),
            ["reviewer"] = L("gigachat", "qwen", "yandexgpt", "deepseek"),
            ["security"] = L("gigachat", "yandexgpt", "qwen", "deepseek"),
            ["documenter"] = L("yandexgpt", "gigachat", "qwen", "deepseek")
        };
        private static List<string> L(params string[] s) => s.ToList();

        public static StudioConfig Load(string path)
        {
            var c = new StudioConfig();
            if (!File.Exists(path)) return c;
            var j = Json.ParseObj(File.ReadAllText(path));
            var saved = j.Objs("providers");
            c.Providers = ProviderConfig.Defaults().Select(d => ProviderConfig.From(saved.FirstOrDefault(x => x.Str("id") == d.Id) ?? new JObj(), d)).ToList();
            var roles = j.Obj("roles");
            if (roles != null) foreach (var k in c.Roles.Keys.ToList()) { var l = roles.Strs(k).Where(x => c.Providers.Any(p => p.Id == x)).ToList(); if (l.Count > 0) c.Roles[k] = l; }
            c.DebugIterations = Math.Max(1, Math.Min(10, j.Int("debug_iterations", 3)));
            c.LogRetentionRows = Math.Max(1000, j.Int("log_retention_rows", 200000));
            return c;
        }

        public void Save(string path)
        {
            var roles = new JObj(); foreach (var r in Roles) roles[r.Key] = r.Value;
            AtomicFile.Write(path, Json.Write(new JObj
            {
                ["schema"] = 1, ["providers"] = Providers.Select(p => p.ToJson()).ToList(), ["roles"] = roles, ["debug_iterations"] = DebugIterations, ["log_retention_rows"] = LogRetentionRows
            }, true));
        }
    }
}
