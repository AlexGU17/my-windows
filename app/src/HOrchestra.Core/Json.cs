using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace HOrchestra.Core
{
    /// <summary>JSON-объект с типизированным чтением. Сторонние пакеты не нужны, поэтому установка полностью автономна.</summary>
    public sealed class JObj : Dictionary<string, object>
    {
        public JObj() : base(StringComparer.Ordinal) { }

        public string Str(string key, string def = null) =>
            TryGetValue(key, out var v) && v != null ? (v as string ?? Json.Write(v)) : def;

        public long Long(string key, long def = 0) => NullableLong(key) ?? def;
        public int Int(string key, int def = 0)
        {
            var v = NullableLong(key);
            return v == null ? def : (int)Math.Max(int.MinValue, Math.Min(int.MaxValue, v.Value));
        }

        public long? NullableLong(string key)
        {
            if (!TryGetValue(key, out var v) || v == null) return null;
            if (v is long l) return l;
            if (v is int i) return i;
            if (v is double d && Math.Abs(d) < 9e15) return (long)d;
            if (v is string s && long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var p)) return p;
            return null;
        }

        public double? NullableDouble(string key)
        {
            if (!TryGetValue(key, out var v) || v == null) return null;
            if (v is double d) return d;
            if (v is long l) return l;
            if (v is int i) return i;
            return null;
        }

        public bool Bool(string key, bool def = false) => TryGetValue(key, out var v) && v is bool b ? b : def;
        public JObj Obj(string key) => TryGetValue(key, out var v) ? v as JObj : null;
        public List<object> Arr(string key) => !TryGetValue(key, out var v) || v is string || v is IDictionary ? new List<object>() : v is List<object> l ? l : v is IEnumerable e ? e.Cast<object>().ToList() : new List<object>();
        public List<JObj> Objs(string key) => Arr(key).OfType<JObj>().ToList();
        public List<string> Strs(string key) => Arr(key).Where(x => x != null).Select(x => x as string ?? Json.Write(x)).ToList();
        public JObj With(string key, object value) { this[key] = value; return this; }
    }

    public sealed class JsonException : Exception { public JsonException(string m) : base(m) { } }

    public static class Json
    {
        private const int MaxDepth = 128;

        public static JObj ParseObj(string s) => Parse(s) as JObj ?? throw new JsonException("Ожидался JSON-объект");

        public static bool TryParseObj(string s, out JObj obj)
        {
            try { obj = Parse(s) as JObj; return obj != null; }
            catch (JsonException) { obj = null; return false; }
        }

        public static object Parse(string s)
        {
            if (s == null) throw new JsonException("Пустой JSON");
            int i = 0;
            var v = ReadValue(s, ref i, 0);
            Skip(s, ref i);
            if (i != s.Length) throw new JsonException("Лишние данные после JSON, позиция " + i);
            return v;
        }

        /// <summary>Находит первый корректный JSON-объект в ответе модели (в том числе внутри ```json).</summary>
        public static JObj ExtractObj(string text)
        {
            if (string.IsNullOrEmpty(text)) return null;
            for (int start = text.IndexOf('{'); start >= 0; start = text.IndexOf('{', start + 1))
            {
                int i = start;
                try { if (ReadValue(text, ref i, 0) is JObj o && o.Count > 0) return o; }
                catch (JsonException) { }
            }
            return null;
        }

        private static void Skip(string s, ref int i)
        {
            while (i < s.Length && (s[i] == ' ' || s[i] == '\t' || s[i] == '\r' || s[i] == '\n' || s[i] == '\uFEFF')) i++;
        }

        private static object ReadValue(string s, ref int i, int depth)
        {
            if (depth > MaxDepth) throw new JsonException("Слишком глубокая вложенность JSON");
            Skip(s, ref i);
            if (i >= s.Length) throw new JsonException("Неожиданный конец JSON");
            char c = s[i];
            if (c == '{')
            {
                var o = new JObj(); i++; Skip(s, ref i);
                if (i < s.Length && s[i] == '}') { i++; return o; }
                while (true)
                {
                    Skip(s, ref i);
                    if (i >= s.Length || s[i] != '"') throw new JsonException("Ожидалось имя поля, позиция " + i);
                    var k = ReadString(s, ref i);
                    Skip(s, ref i);
                    if (i >= s.Length || s[i] != ':') throw new JsonException("Ожидалось ':', позиция " + i);
                    i++;
                    o[k] = ReadValue(s, ref i, depth + 1);
                    Skip(s, ref i);
                    if (i < s.Length && s[i] == ',') { i++; continue; }
                    if (i < s.Length && s[i] == '}') { i++; return o; }
                    throw new JsonException("Ожидалось ',' или '}', позиция " + i);
                }
            }
            if (c == '[')
            {
                var a = new List<object>(); i++; Skip(s, ref i);
                if (i < s.Length && s[i] == ']') { i++; return a; }
                while (true)
                {
                    a.Add(ReadValue(s, ref i, depth + 1));
                    Skip(s, ref i);
                    if (i < s.Length && s[i] == ',') { i++; continue; }
                    if (i < s.Length && s[i] == ']') { i++; return a; }
                    throw new JsonException("Ожидалось ',' или ']', позиция " + i);
                }
            }
            if (c == '"') return ReadString(s, ref i);
            if (Lit(s, ref i, "true")) return true;
            if (Lit(s, ref i, "false")) return false;
            if (Lit(s, ref i, "null")) return null;
            int st = i;
            while (i < s.Length && "+-0123456789.eE".IndexOf(s[i]) >= 0) i++;
            var n = s.Substring(st, i - st);
            if (n.Length > 0 && n.IndexOfAny(new[] { '.', 'e', 'E' }) < 0 && long.TryParse(n, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var l)) return l;
            if (double.TryParse(n, NumberStyles.Float, CultureInfo.InvariantCulture, out var d)) return d;
            throw new JsonException("Некорректное значение JSON, позиция " + st);
        }

        private static bool Lit(string s, ref int i, string lit)
        {
            if (string.CompareOrdinal(s, i, lit, 0, lit.Length) != 0) return false;
            i += lit.Length; return true;
        }

        private static string ReadString(string s, ref int i)
        {
            var sb = new StringBuilder(); i++;
            while (i < s.Length)
            {
                char c = s[i++];
                if (c == '"') return sb.ToString();
                if (c != '\\') { sb.Append(c); continue; }
                if (i >= s.Length) break;
                c = s[i++];
                switch (c)
                {
                    case 'n': sb.Append('\n'); break;
                    case 't': sb.Append('\t'); break;
                    case 'r': sb.Append('\r'); break;
                    case 'b': sb.Append('\b'); break;
                    case 'f': sb.Append('\f'); break;
                    case 'u':
                        if (i + 4 > s.Length || !ushort.TryParse(s.Substring(i, 4), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var u))
                            throw new JsonException("Некорректная последовательность \\u");
                        sb.Append((char)u); i += 4; break;
                    case '"': case '\\': case '/': sb.Append(c); break;
                    default: throw new JsonException("Некорректное экранирование \\" + c);
                }
            }
            throw new JsonException("Незакрытая строка JSON");
        }

        public static string Write(object v, bool indent = false)
        {
            var sb = new StringBuilder(); Write(sb, v, indent, 0); return sb.ToString();
        }

        private static void Write(StringBuilder sb, object v, bool ind, int lvl)
        {
            switch (v)
            {
                case null: sb.Append("null"); return;
                case string s: WriteStr(sb, s); return;
                case bool b: sb.Append(b ? "true" : "false"); return;
                case double d: sb.Append(double.IsNaN(d) || double.IsInfinity(d) ? "null" : d.ToString("R", CultureInfo.InvariantCulture)); return;
                case Enum e: WriteStr(sb, e.ToString()); return;
                case DateTime t: WriteStr(sb, Time.Iso(t)); return;
                case IDictionary map:
                    if (map.Count == 0) { sb.Append("{}"); return; }
                    sb.Append('{'); bool f = true;
                    foreach (DictionaryEntry e in map)
                    {
                        if (!f) sb.Append(','); f = false; Nl(sb, ind, lvl + 1);
                        WriteStr(sb, Convert.ToString(e.Key, CultureInfo.InvariantCulture)); sb.Append(ind ? ": " : ":"); Write(sb, e.Value, ind, lvl + 1);
                    }
                    Nl(sb, ind, lvl); sb.Append('}'); return;
                case IEnumerable en:
                    sb.Append('['); bool g = true;
                    foreach (var x in en) { if (!g) sb.Append(','); g = false; Nl(sb, ind, lvl + 1); Write(sb, x, ind, lvl + 1); }
                    if (!g) Nl(sb, ind, lvl); sb.Append(']'); return;
                case IFormattable n: sb.Append(n.ToString(null, CultureInfo.InvariantCulture)); return;
                default: WriteStr(sb, v.ToString()); return;
            }
        }

        private static void Nl(StringBuilder sb, bool ind, int lvl) { if (ind) sb.Append('\n').Append(' ', lvl * 2); }

        private static void WriteStr(StringBuilder sb, string s)
        {
            sb.Append('"');
            foreach (char c in s)
                switch (c)
                {
                    case '"': sb.Append("\\\""); break;
                    case '\\': sb.Append("\\\\"); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\r': sb.Append("\\r"); break;
                    case '\t': sb.Append("\\t"); break;
                    default: if (c < ' ' || c == '\u2028' || c == '\u2029' || char.IsSurrogate(c)) sb.Append("\\u").Append(((int)c).ToString("x4")); else sb.Append(c); break;
                }
            sb.Append('"');
        }
    }
}
