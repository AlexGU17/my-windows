using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace HOrchestra.Core
{
    public sealed class SecretHit { public string Kind; public int Index; public int Length; public int Line; }

    /// <summary>Детерминированный поиск и вымарывание секретов. Применяется до отправки модели, до записи в журнал и перед экспортом.</summary>
    public static class Sanitizer
    {
        private const RegexOptions O = RegexOptions.CultureInvariant | RegexOptions.Compiled;
        private static readonly TimeSpan T = TimeSpan.FromSeconds(2);

        // Группа "s", если есть, — вымарываемая часть; иначе всё совпадение.
        private static readonly KeyValuePair<string, Regex>[] Rules =
        {
            R("private-key", @"-----BEGIN [A-Z ]*PRIVATE KEY-----[\s\S]*?(-----END [A-Z ]*PRIVATE KEY-----|\z)"),
            R("aws-key", @"\b(AKIA|ASIA)[0-9A-Z]{16}\b"),
            R("github-token", @"\b(gh[pousr]_[A-Za-z0-9]{30,}|github_pat_[A-Za-z0-9_]{40,})\b"),
            R("gitlab-token", @"\bglpat-[A-Za-z0-9_\-]{18,}"),
            R("slack-token", @"\bxox[abprs]-[A-Za-z0-9\-]{10,}"),
            R("yandex-key", @"\bAQVN[A-Za-z0-9_\-]{30,}"),
            R("yandex-token", @"\b(t1\.[A-Za-z0-9_\-]{20,}|y0_[A-Za-z0-9_\-]{30,})"),
            R("sk-key", @"\bsk-[A-Za-z0-9_\-]{16,}"),
            R("jwt", @"\beyJ[A-Za-z0-9_\-]{10,}\.[A-Za-z0-9_\-]{10,}\.[A-Za-z0-9_\-]{5,}"),
            R("auth-header", @"(?i)\b(bearer|basic|api-key)\s+(?<s>[A-Za-z0-9_\-\.=+/]{16,})"),
            R("url-credentials", @"(?i)\b[a-z][a-z0-9+\-]{0,20}://[^\s:/@]{1,200}:(?<s>[^\s@/]{3,})@"),
            R("connection-string", @"(?i)\b(password|pwd)\s*=\s*(?<s>[^;\s""']{3,})"),
            R("assignment", @"(?i)(password|passwd|secret|api[_\-]?key|apikey|access[_\-]?token|auth[_\-]?token|client[_\-]?secret|private[_\-]?key)[A-Za-z0-9_\-]{0,40}[""']?\s{0,20}[:=]\s{0,20}[""'](?<s>[^""'\r\n]{6,})[""']"),
            R("env-assignment", @"(?im)^[ \t]*(export[ \t]+)?[A-Z0-9_]{0,60}(PASSWORD|SECRET|TOKEN|API_?KEY|PRIVATE_KEY)[A-Z0-9_]{0,40}[ \t]*=[ \t]*(?<s>[^\s""'#]{6,})[ \t\r]*$")
        };

        private static KeyValuePair<string, Regex> R(string k, string p) => new KeyValuePair<string, Regex>(k, new Regex(p, O, T));

        public static List<SecretHit> Scan(string text)
        {
            var hits = new List<SecretHit>();
            if (string.IsNullOrEmpty(text)) return hits;
            foreach (var r in Rules)
                foreach (Match m in r.Value.Matches(text))
                {
                    var g = m.Groups["s"].Success ? (Capture)m.Groups["s"] : m;
                    if (g.Value.StartsWith("[скрыто", StringComparison.Ordinal)) continue;
                    if (hits.Any(h => g.Index < h.Index + h.Length && h.Index < g.Index + g.Length)) continue;
                    hits.Add(new SecretHit { Kind = r.Key, Index = g.Index, Length = g.Length, Line = 1 + text.Take(g.Index).Count(c => c == '\n') });
                }
            return hits.OrderBy(h => h.Index).ToList();
        }

        public static string Redact(string text)
        {
            if (string.IsNullOrEmpty(text)) return text;
            List<SecretHit> hits;
            try { hits = Scan(text); }
            catch (RegexMatchTimeoutException) { return "[скрыто: текст не удалось проверить на секреты]"; }
            for (int i = hits.Count - 1; i >= 0; i--)
                text = text.Substring(0, hits[i].Index) + "[скрыто:" + hits[i].Kind + "]" + text.Substring(hits[i].Index + hits[i].Length);
            return text;
        }

        private static readonly HashSet<string> ContentKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            { "prompt", "response", "content", "source_code", "diff", "messages", "stdout", "stderr" };
        private static readonly Regex SecretKey = new Regex("(?i)(password|secret|token$|api_?key|credential|authorization)", O);

        /// <summary>Очистка атрибутов журнала: содержимое не пишется, секретные поля скрываются (LOG-02).</summary>
        public static object CleanAttributes(object v)
        {
            if (v is JObj o)
            {
                var r = new JObj();
                foreach (var kv in o)
                    r[kv.Key] = ContentKeys.Contains(kv.Key) ? "[содержимое не журналируется]" : SecretKey.IsMatch(kv.Key) && kv.Value is string ? "[скрыто]" : CleanAttributes(kv.Value);
                return r;
            }
            if (v is string s) { s = Redact(s); return s.Length > 2000 ? s.Substring(0, 2000) + "…" : s; }
            if (v is System.Collections.IEnumerable e) return e.Cast<object>().Select(CleanAttributes).ToList();
            return v;
        }
    }
}
