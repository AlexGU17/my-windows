using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using HOrchestra.Core;

namespace HOrchestra.Hods
{
    public sealed class WorkspaceViolationException : Exception { public WorkspaceViolationException(string m) : base(m) { } }

    /// <summary>
    /// Файловая граница workspace (SANDBOX-02): канонический путь, запрет обхода, точек повторного анализа (symlink, junction),
    /// потоков NTFS, имён устройств и коротких имён 8.3. Все операции агентов с файлами проходят через этот класс.
    /// </summary>
    public sealed class WorkspaceGuard
    {
        private static readonly Regex Device = new Regex(@"\A(CON|PRN|AUX|NUL|COM\d|LPT\d|CONIN\$|CONOUT\$)(\..*)?\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        private static readonly Regex ShortName = new Regex(@"~\d", RegexOptions.CultureInvariant);
        private static readonly Regex Secret = new Regex(
            @"\A(\.env(\..+)?|.*\.(pem|pfx|p12|key|ppk|kdbx|jks|keystore|snk)|id_(rsa|dsa|ecdsa|ed25519)|\.netrc|_netrc|\.npmrc|\.pypirc|\.git-credentials|credentials(\.json)?|secrets?\.(json|ya?ml|toml)|service-account.*\.json)\z",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        public string Root { get; }

        public WorkspaceGuard(string root)
        {
            Root = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (Root.Length < 3 || Path.GetPathRoot(Root).TrimEnd('\\', '/') == Root) throw new WorkspaceViolationException("Корень диска нельзя использовать как workspace");
        }

        /// <summary>Файлы с ключами и паролями: не читаются агентами, не индексируются и не отправляются моделям.</summary>
        public static bool IsSecretFile(string rel)
        {
            var name = rel.Substring(rel.LastIndexOfAny(new[] { '/', '\\' }) + 1);
            return Secret.IsMatch(name) && !name.EndsWith(".example", StringComparison.OrdinalIgnoreCase) && !name.EndsWith(".sample", StringComparison.OrdinalIgnoreCase);
        }

        public string Normalize(string rel)
        {
            if (string.IsNullOrWhiteSpace(rel)) throw new WorkspaceViolationException("Пустой путь");
            var p = rel.Replace('\\', '/');
            if (p.StartsWith("/") || Regex.IsMatch(p, @"\A[A-Za-z]:")) throw new WorkspaceViolationException("Разрешены только относительные пути внутри workspace: " + rel);
            var parts = p.Split('/').Where(x => x.Length > 0 && x != ".").ToList();
            if (parts.Count == 0) throw new WorkspaceViolationException("Путь указывает на сам workspace");
            foreach (var s in parts)
            {
                if (s == "..") throw new WorkspaceViolationException("Обход каталога запрещён: " + rel);
                if (s.IndexOfAny(new[] { ':', '*', '?', '"', '<', '>', '|' }) >= 0 || s.Any(c => c < 32)) throw new WorkspaceViolationException("Недопустимые символы в пути: " + rel);
                if (s.EndsWith(".") || s.EndsWith(" ")) throw new WorkspaceViolationException("Имя не может заканчиваться точкой или пробелом: " + rel);
                if (Device.IsMatch(s)) throw new WorkspaceViolationException("Зарезервированное имя устройства: " + rel);
                if (ShortName.IsMatch(s)) throw new WorkspaceViolationException("Короткие имена 8.3 запрещены: " + rel);
            }
            return string.Join("/", parts);
        }

        /// <summary>Полный путь для чтения.</summary>
        public string Resolve(string rel)
        {
            var n = Normalize(rel);
            var full = Path.GetFullPath(Path.Combine(Root, n.Replace('/', Path.DirectorySeparatorChar)));
            if (!full.StartsWith(Root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) throw new WorkspaceViolationException("Путь вне workspace: " + rel);
            var cur = Root;
            foreach (var s in n.Split('/'))
            {
                cur = Path.Combine(cur, s);
                FileAttributes a;
                try { a = File.GetAttributes(cur); } catch (FileNotFoundException) { break; } catch (DirectoryNotFoundException) { break; }
                if ((a & FileAttributes.ReparsePoint) != 0) throw new WorkspaceViolationException("Путь проходит через ссылку или junction: " + rel);
            }
            return full;
        }

        public string ResolveForAgentRead(string rel)
        {
            var full = Resolve(rel); var n = Normalize(rel);
            if (IsSecretFile(n)) throw new WorkspaceViolationException("Файл с секретами недоступен агентам: " + rel);
            if (InGit(n)) throw new WorkspaceViolationException("Каталог .git недоступен агентам");
            return full;
        }

        public string ResolveForWrite(string rel, IReadOnlyList<string> scope)
        {
            var full = ResolveForAgentRead(rel); var n = Normalize(rel);
            if (n.StartsWith(".hcs/", StringComparison.OrdinalIgnoreCase)) throw new WorkspaceViolationException("Правила и hooks проекта меняет только пользователь: " + rel);
            if (scope != null && scope.Count > 0 && !scope.Any(s => Covers(s, n))) throw new WorkspaceViolationException("Файл вне разрешённого scope задачи: " + rel);
            return full;
        }

        private static bool InGit(string n) => n.Equals(".git", StringComparison.OrdinalIgnoreCase) || n.StartsWith(".git/", StringComparison.OrdinalIgnoreCase) || n.IndexOf("/.git/", StringComparison.OrdinalIgnoreCase) >= 0;

        private bool Covers(string scope, string path)
        {
            string s; try { s = Normalize(scope.TrimEnd('/', '\\', '*')); } catch (WorkspaceViolationException) { return false; }
            return path.Equals(s, StringComparison.OrdinalIgnoreCase) || path.StartsWith(s + "/", StringComparison.OrdinalIgnoreCase);
        }
    }

    /// <summary>Подмножество .gitignore: комментарии, отрицание, каталоги, *, **, ?, якорь '/'.</summary>
    public sealed class IgnoreRules
    {
        private sealed class Rule { public Regex Re; public bool Negate, DirOnly; }
        private static readonly HashSet<string> AlwaysDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            { ".git", ".hg", ".svn", ".vs", ".idea", "node_modules", "bin", "obj", "__pycache__", ".venv", "venv", ".gradle", ".mypy_cache", ".pytest_cache" };
        private readonly List<Rule> _rules = new List<Rule>();

        public static IgnoreRules Load(string root, IEnumerable<string> extra = null)
        {
            var r = new IgnoreRules();
            foreach (var f in new[] { ".gitignore", ".ignore", ".hcs/ignore" })
            {
                var p = Path.Combine(root, f);
                if (File.Exists(p)) foreach (var l in File.ReadAllLines(p)) r.Add(l);
            }
            if (extra != null) foreach (var l in extra) r.Add(l);
            return r;
        }

        public void Add(string line)
        {
            line = line.TrimEnd();
            if (line.Length == 0 || line[0] == '#') return;
            var r = new Rule();
            if (line[0] == '!') { r.Negate = true; line = line.Substring(1); }
            if (line.EndsWith("/")) { r.DirOnly = true; line = line.TrimEnd('/'); }
            bool anchored = line.IndexOf('/') >= 0; line = line.TrimStart('/');
            if (line.Length == 0) return;
            var sb = new StringBuilder(anchored ? @"\A" : @"\A(?:.*/)?");
            for (int i = 0; i < line.Length; i++)
            {
                char c = line[i];
                if (c == '*' && i + 1 < line.Length && line[i + 1] == '*') { i++; if (i + 1 < line.Length && line[i + 1] == '/') { i++; sb.Append("(?:.*/)?"); } else sb.Append(".*"); }
                else if (c == '*') sb.Append("[^/]*");
                else if (c == '?') sb.Append("[^/]");
                else if (c == '[')
                {
                    int e = line.IndexOf(']', i + 2);
                    if (e < 0) { sb.Append(@"\["); continue; }
                    var set = line.Substring(i + 1, e - i - 1).Replace("\\", "\\\\").Replace("[", "\\[");
                    sb.Append('[').Append(set[0] == '!' ? "^" + set.Substring(1) : set).Append(']'); i = e;
                }
                else sb.Append(Regex.Escape(c.ToString()));
            }
            try { r.Re = new Regex(sb + @"\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1)); _rules.Add(r); }
            catch (ArgumentException) { /* некорректный шаблон пропускается, как в git */ }
        }

        public bool Ignored(string rel, bool dir)
        {
            if (dir && AlwaysDirs.Contains(rel.Substring(rel.LastIndexOf('/') + 1))) return true;
            bool ig = false;
            foreach (var r in _rules) if ((!r.DirOnly || dir) && r.Re.IsMatch(rel)) ig = !r.Negate;
            return ig;
        }

        /// <summary>Файлы workspace с учётом исключений. Ссылки и junction не обходятся.</summary>
        public IEnumerable<string> Enumerate(string root)
        {
            var stack = new Stack<string>(); stack.Push("");
            while (stack.Count > 0)
            {
                var rel = stack.Pop();
                var full = rel.Length == 0 ? root : Path.Combine(root, rel.Replace('/', Path.DirectorySeparatorChar));
                FileSystemInfo[] items;
                try { items = new DirectoryInfo(full).GetFileSystemInfos(); }
                catch (UnauthorizedAccessException) { continue; }
                catch (DirectoryNotFoundException) { continue; }
                foreach (var it in items.OrderBy(x => x.Name, StringComparer.Ordinal))
                {
                    if ((it.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                    var r = rel.Length == 0 ? it.Name : rel + "/" + it.Name;
                    bool dir = (it.Attributes & FileAttributes.Directory) != 0;
                    if (Ignored(r, dir)) continue;
                    if (dir) stack.Push(r); else yield return r;
                }
            }
        }
    }

    /// <summary>Текст с исходной кодировкой, BOM и переводами строк — при записи они сохраняются.</summary>
    public sealed class TextFile
    {
        public string Text; public Encoding Encoding; public bool Bom; public string Eol = "\n";

        private static readonly Encoding Strict = new UTF8Encoding(false, true);

        /// <returns>null для двоичного файла.</returns>
        public static TextFile Decode(byte[] b)
        {
            var t = new TextFile(); int skip = 0;
            if (b.Length >= 3 && b[0] == 0xEF && b[1] == 0xBB && b[2] == 0xBF) { t.Encoding = new UTF8Encoding(true); t.Bom = true; skip = 3; }
            else if (b.Length >= 2 && b[0] == 0xFF && b[1] == 0xFE) { t.Encoding = Encoding.Unicode; t.Bom = true; skip = 2; }
            else if (b.Length >= 2 && b[0] == 0xFE && b[1] == 0xFF) { t.Encoding = Encoding.BigEndianUnicode; t.Bom = true; skip = 2; }
            else if (Array.IndexOf(b, (byte)0, 0, Math.Min(b.Length, 8000)) >= 0) return null;
            else
            {
                try { Strict.GetString(b); t.Encoding = new UTF8Encoding(false); }
                catch (DecoderFallbackException) { t.Encoding = Encoding.GetEncoding(1251); }
            }
            t.Text = t.Encoding.GetString(b, skip, b.Length - skip);
            int crlf = Count(t.Text, "\r\n"), lf = t.Text.Count(c => c == '\n') - crlf;
            t.Eol = crlf > lf ? "\r\n" : "\n";
            return t;
        }

        private static int Count(string s, string x) { int n = 0; for (int i = s.IndexOf(x, StringComparison.Ordinal); i >= 0; i = s.IndexOf(x, i + x.Length, StringComparison.Ordinal)) n++; return n; }

        public static TextFile Load(string path) => Decode(File.ReadAllBytes(path));
        public static string Lf(string s) => s.Replace("\r\n", "\n");

        /// <summary>Кодирует новый текст в формате исходного файла; строки, пришедшие с LF, получают его перевод строки.</summary>
        public byte[] Encode(string text)
        {
            var body = Lf(text); if (Eol == "\r\n") body = body.Replace("\n", "\r\n");
            var enc = Encoding;
            if (enc.CodePage == 1251 && enc.GetString(enc.GetBytes(body)) != body) enc = new UTF8Encoding(false);
            var pre = Bom ? enc.GetPreamble() : new byte[0];
            return pre.Concat(enc.GetBytes(body)).ToArray();
        }

        public static TextFile Default(string path)
        {
            bool win = Regex.IsMatch(path, @"(?i)\.(ps1|psm1|bat|cmd)\z");
            // Windows PowerShell 5.1 без BOM читает кириллицу неправильно.
            bool bom = Regex.IsMatch(path, @"(?i)\.psm?1\z");
            return new TextFile { Encoding = new UTF8Encoding(bom), Bom = bom, Eol = win ? "\r\n" : "\n" };
        }
    }
}
