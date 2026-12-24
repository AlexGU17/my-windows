using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using HOrchestra.Core;

namespace HOrchestra.Hods
{
    public sealed class Symbol { public string Name, Kind, File; public int Line; public bool Public; }
    public sealed class SourceRef { public string File; public int Line; public string Text; }

    public sealed class IndexedFile
    {
        public string Path, Language, Module; public long Size, Mtime; public bool IsTest, IsConfig, IsEntry;
        public List<Symbol> Symbols = new List<Symbol>(); public List<string> Imports = new List<string>();
        /// <summary>идентификатор → строки</summary>
        public Dictionary<string, List<int>> Words = new Dictionary<string, List<int>>(StringComparer.Ordinal);
        internal List<ulong> Chunks = new List<ulong>(); internal List<int> ChunkLines = new List<int>();
    }

    public sealed class ProjectIndex
    {
        public string Root, CreatedAt; public bool Stale;
        /// <summary>Способ получения данных. Регулярные выражения не равны компилятору — это показывается пользователю (PI-02, PI-05).</summary>
        public string Method = "текстовый анализ (без LSP)";
        public Dictionary<string, IndexedFile> Files = new Dictionary<string, IndexedFile>(StringComparer.OrdinalIgnoreCase);
        public List<string> BuildFiles = new List<string>(), Skipped = new List<string>();
        public ILookup<string, Symbol> Symbols;
        /// <summary>файл → файлы, от которых он зависит</summary>
        public Dictionary<string, HashSet<string>> Deps = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        public IEnumerable<string> Languages => Files.Values.Where(f => f.Language != null).GroupBy(f => f.Language).OrderByDescending(g => g.Count()).Select(g => g.Key);
    }

    /// <summary>Project Intelligence Engine: структура, символы, ссылки, зависимости, циклы, повторы (ТЗ 6.2).</summary>
    public sealed class ProjectIndexer
    {
        private const long MaxFile = 1024 * 1024; private const int MaxFiles = 30000;
        private readonly LogManager _log; private readonly ConcurrentDictionary<string, ProjectIndex> _cache = new ConcurrentDictionary<string, ProjectIndex>(StringComparer.OrdinalIgnoreCase);
        public ProjectIndexer(LogManager log) { _log = log; }

        private static readonly Dictionary<string, string> Lang = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            [".cs"] = "C#", [".java"] = "Java", [".kt"] = "Kotlin", [".kts"] = "Kotlin", [".py"] = "Python", [".js"] = "JavaScript", [".jsx"] = "JavaScript", [".mjs"] = "JavaScript", [".ts"] = "TypeScript", [".tsx"] = "TypeScript",
            [".c"] = "C/C++", [".h"] = "C/C++", [".cpp"] = "C/C++", [".hpp"] = "C/C++", [".cc"] = "C/C++", [".go"] = "Go", [".rs"] = "Rust", [".ps1"] = "PowerShell", [".psm1"] = "PowerShell", [".sql"] = "SQL", [".xaml"] = "XAML"
        };
        private static Regex X(string p) => new Regex(p, RegexOptions.Compiled | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
        private static readonly Dictionary<string, Regex[]> Sym = new Dictionary<string, Regex[]>
        {
            ["C#"] = new[] { X(@"^\s*(?<m>(?:(?:public|internal|private|protected|static|sealed|abstract|partial|readonly|unsafe|new)\s+)*)(?<k>class|interface|struct|enum|record|delegate)\s+(?:struct\s+|class\s+)?(?<n>[A-Za-z_]\w*)"),
                X(@"^\s*(?<m>(?:(?:public|internal|private|protected|static|virtual|override|abstract|async|sealed|extern|new|partial)\s+)+)(?!class|interface|struct|enum|record|return|using|namespace)[\w<>\[\],.?\s()]+?\s+(?<n>[A-Za-z_]\w*)\s*(?:<[\w,\s]+>)?\((?<k>)") },
            ["Java"] = new[] { X(@"^\s*(?<m>(?:(?:public|private|protected|static|final|abstract|sealed)\s+)*)(?<k>class|interface|enum|record|@interface)\s+(?<n>[A-Za-z_]\w*)"),
                X(@"^\s*(?<m>(?:(?:public|private|protected|static|final|abstract|synchronized|default)\s+)+)(?!class|interface|enum|return|new)[\w<>\[\],.?\s]+?\s+(?<n>[A-Za-z_]\w*)\s*\((?<k>)") },
            ["Kotlin"] = new[] { X(@"^\s*(?<m>(?:(?:public|private|internal|protected|open|abstract|sealed|data|enum|suspend|override|inline|companion)\s+)*)(?<k>class|interface|object|fun)\s+(?:<[^>]+>\s*)?(?:[\w<>]+\.)?(?<n>[A-Za-z_]\w*)") },
            ["Python"] = new[] { X(@"^\s*(?<m>)(?:async\s+)?(?<k>def|class)\s+(?<n>[A-Za-z_]\w*)") },
            ["JavaScript"] = Js(), ["TypeScript"] = Js(),
            ["C/C++"] = new[] { X(@"^\s*(?<m>)(?:typedef\s+)?(?<k>class|struct|enum|namespace)\s+(?:class\s+)?(?<n>[A-Za-z_]\w*)\s*[:{]?"), X(@"^(?<m>)(?!\s|return|else|if|for|while|switch|#)[\w:<>,*&\s]+?[\s*&](?:[A-Za-z_]\w*::)*(?<n>~?[A-Za-z_]\w*)\s*\([^;]*$(?<k>)") },
            ["Go"] = new[] { X(@"^(?<m>)func\s+(?:\([^)]*\)\s*)?(?<n>[A-Za-z_]\w*)(?<k>)"), X(@"^(?<m>)(?<k>type)\s+(?<n>[A-Za-z_]\w*)") },
            ["Rust"] = new[] { X(@"^\s*(?<m>(?:pub(?:\([^)]*\))?\s+)?)(?:async\s+|unsafe\s+)*(?<k>fn|struct|enum|trait|mod)\s+(?<n>[A-Za-z_]\w*)") },
            ["PowerShell"] = new[] { X(@"^\s*(?<m>)(?<k>function|filter|class)\s+(?<n>[A-Za-z_][\w\-]*)") }
        };
        private static Regex[] Js() => new[] { X(@"^\s*(?<m>(?:export\s+)?(?:default\s+)?)(?:declare\s+)?(?:abstract\s+)?(?:async\s+)?(?<k>class|interface|function\*?|enum|type)\s+(?<n>[A-Za-z_$][\w$]*)"), X(@"^\s*(?<m>(?:export\s+)?)(?:const|let|var)\s+(?<n>[A-Za-z_$][\w$]*)\s*(?::[^=]+)?=\s*(?:async\s*)?(?:function|\([^)]*\)\s*(?::[^=]+)?=>|[\w$]+\s*=>)(?<k>)") };
        private static readonly Regex Import = X(@"^\s*(?:using\s+(?:static\s+)?(?<i>[\w.]+)\s*;|import\s+(?:static\s+)?(?<i>[\w.*]+)|from\s+(?<i>[\w.]+)\s+import|#include\s*[""<](?<i>[^"">]+)|use\s+(?<i>[\w:]+)|.*?(?:from|require\(|import\()\s*['""](?<i>[^'""]+)['""])"),
            Ident = X(@"[A-Za-z_$][\w$]*"), Test = X(@"(?i)(\A|/)(tests?|specs?|__tests__)/|tests?\.\w+\z|(\A|/)test_|_test\.\w+\z|\.(test|spec)\.\w+\z"),
            BuildF = X(@"(?i)(\A|/)([^/]+\.(sln|csproj|vbproj|fsproj|vcxproj)|package\.json|pom\.xml|build\.gradle(\.kts)?|settings\.gradle(\.kts)?|CMakeLists\.txt|build\.ninja|pyproject\.toml|setup\.py|requirements\.txt|go\.mod|Cargo\.toml|Makefile)\z"),
            Entry = X(@"(?i)(static\s+(async\s+)?(int|void|Task(<int>)?)\s+Main\s*\(|public\s+static\s+void\s+main\s*\(|if\s+__name__\s*==\s*['""]__main__|^\s*int\s+main\s*\(|^\s*func\s+main\s*\(|^\s*fn\s+main\s*\(|fun\s+main\s*\()");

        public ProjectIndex Get(string root, CancellationToken token = default) => _cache.TryGetValue(Path.GetFullPath(root), out var i) && !i.Stale ? i : Build(root, token);
        public void Invalidate(string root) { if (_cache.TryGetValue(Path.GetFullPath(root), out var i)) i.Stale = true; }

        /// <summary>Полная или инкрементальная индексация: неизменившиеся файлы не разбираются повторно.</summary>
        public ProjectIndex Build(string root, CancellationToken token = default)
        {
            root = Path.GetFullPath(root); _cache.TryGetValue(root, out var old); var sw = System.Diagnostics.Stopwatch.StartNew(); var ix = new ProjectIndex { Root = root, CreatedAt = Time.Now() };
            foreach (var rel in IgnoreRules.Load(root).Enumerate(root))
            {
                token.ThrowIfCancellationRequested();
                if (WorkspaceGuard.IsSecretFile(rel)) { ix.Skipped.Add(rel + " — файл с секретами"); continue; }
                if (ix.Files.Count >= MaxFiles) { ix.Skipped.Add("Достигнут предел " + MaxFiles + " файлов"); break; }
                var fi = new FileInfo(Path.Combine(root, rel.Replace('/', Path.DirectorySeparatorChar))); long mt;
                try { mt = fi.LastWriteTimeUtc.Ticks; if (old != null && old.Files.TryGetValue(rel, out var o) && o.Mtime == mt && o.Size == fi.Length && mt < DateTime.UtcNow.AddSeconds(-3).Ticks) { ix.Files[rel] = o; if (o.IsConfig) ix.BuildFiles.Add(rel); continue; } }
                catch (IOException) { continue; }
                var f = new IndexedFile { Path = rel, Size = fi.Length, Mtime = mt, Module = rel.IndexOf('/') < 0 ? "." : rel.Substring(0, rel.LastIndexOf('/')), IsTest = Test.IsMatch(rel), IsConfig = BuildF.IsMatch(rel) };
                if (Lang.TryGetValue(Path.GetExtension(rel), out var lang)) f.Language = lang;
                if (f.IsConfig) ix.BuildFiles.Add(rel);
                if (lang != null)
                {
                    if (fi.Length > MaxFile) ix.Skipped.Add(rel + " — больше 1 МБ");
                    else try { Parse(f, TextFile.Load(fi.FullName)?.Text); } catch (IOException e) { ix.Skipped.Add(rel + " — " + e.Message); } catch (RegexMatchTimeoutException) { ix.Skipped.Add(rel + " — слишком сложен для текстового анализа"); }
                }
                ix.Files[rel] = f;
            }
            Link(ix); _cache[root] = ix;
            _log?.Info("hods", "intelligence", "index.completed", null, new JObj { ["files"] = ix.Files.Count, ["symbols"] = ix.Files.Values.Sum(f => f.Symbols.Count), ["skipped"] = ix.Skipped.Count, ["duration_ms"] = sw.ElapsedMilliseconds });
            return ix;
        }

        private static void Parse(IndexedFile f, string text)
        {
            if (text == null) return;
            var lines = TextFile.Lf(text).Split('\n'); Sym.TryGetValue(f.Language, out var rx); var norm = new List<KeyValuePair<int, string>>();
            for (int i = 0; i < lines.Length; i++)
            {
                var l = lines[i]; if (l.Length > 2000) continue; var t = l.Trim();
                if (t.Length == 0 || t.StartsWith("//") || t.StartsWith("*") || t.StartsWith("/*") || t.StartsWith("#") && f.Language != "C/C++") continue;
                if (t.Length > 3 && t[0] != '}' && !t.StartsWith("using ") && !t.StartsWith("import ")) norm.Add(new KeyValuePair<int, string>(i + 1, Regex.Replace(t, @"\s+", " ")));
                if (rx != null) foreach (var r in rx)
                {
                    var m = r.Match(l); if (!m.Success) continue; var n = m.Groups["n"].Value; var k = m.Groups["k"].Value;
                    if (n == "if" || n == "for" || n == "while" || n == "switch" || n == "catch" || n == "lock" || n == "return") continue;
                    var mod = m.Groups["m"].Value; bool pub = mod.Contains("public") || mod.Contains("export") || mod.StartsWith("pub") || f.Language == "Python" && !n.StartsWith("_") || f.Language == "Go" && char.IsUpper(n[0]) || f.Language == "Kotlin" && !mod.Contains("private") && !mod.Contains("internal");
                    f.Symbols.Add(new Symbol { Name = n, Kind = k.Length > 0 ? k : "method", File = f.Path, Line = i + 1, Public = pub }); break;
                }
                var im = Import.Match(l); if (im.Success) f.Imports.Add(im.Groups["i"].Value);
                if (!f.IsEntry && Entry.IsMatch(l)) f.IsEntry = true;
                foreach (Match m in Ident.Matches(l)) { if (m.Length < 3) continue; if (!f.Words.TryGetValue(m.Value, out var wl)) f.Words[m.Value] = wl = new List<int>(1); if (wl.Count == 0 || wl[wl.Count - 1] != i + 1) wl.Add(i + 1); }
            }
            const int W = 8;
            for (int i = 0; i + W <= norm.Count; i++) { ulong h = 14695981039346656037; for (int j = 0; j < W; j++) foreach (char c in norm[i + j].Value) h = (h ^ c) * 1099511628211; f.Chunks.Add(h); f.ChunkLines.Add(norm[i].Key); }
        }

        private static void Link(ProjectIndex ix)
        {
            ix.Symbols = ix.Files.Values.SelectMany(f => f.Symbols).ToLookup(s => s.Name, StringComparer.Ordinal);
            // Зависимость по типу/функции учитывается, только если имя объявлено не более чем в трёх файлах: иначе связь недостоверна.
            var decl = ix.Symbols.Select(g => new { g.Key, Files = g.Select(s => s.File).Distinct().ToList() }).Where(x => x.Files.Count <= 3 && x.Key.Length > 3).ToDictionary(x => x.Key, x => x.Files);
            foreach (var f in ix.Files.Values.Where(f => f.Language != null))
            {
                var d = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var w in f.Words.Keys) if (decl.TryGetValue(w, out var df)) foreach (var t in df) if (t != f.Path && ix.Files[t].Language == f.Language) d.Add(t);
                foreach (var i in f.Imports) { var t = Resolve(ix, f, i); if (t != null && t != f.Path) d.Add(t); }
                ix.Deps[f.Path] = d;
            }
        }

        private static string Resolve(ProjectIndex ix, IndexedFile f, string imp)
        {
            var dir = f.Module == "." ? "" : f.Module + "/"; string b;
            if (f.Language == "Python") b = imp.TrimStart('.').Replace('.', '/');
            else if (imp.StartsWith(".")) { var parts = new List<string>(dir.Split(new[] { '/' }, StringSplitOptions.RemoveEmptyEntries)); foreach (var s in imp.Split('/')) { if (s == "..") { if (parts.Count > 0) parts.RemoveAt(parts.Count - 1); } else if (s != "." && s.Length > 0) parts.Add(s); } b = string.Join("/", parts); dir = ""; }
            else if (f.Language == "C/C++") b = imp; else return null;
            foreach (var p in new[] { dir, "" }) foreach (var e in new[] { "", ".py", "/__init__.py", ".ts", ".tsx", ".js", ".jsx", "/index.ts", "/index.js" }) if (ix.Files.TryGetValue(p + b + e, out var t)) return t.Path;
            return null;
        }

        public static List<SourceRef> References(ProjectIndex ix, string symbol, int limit = 300)
        {
            var res = new List<SourceRef>(); var decl = new HashSet<string>(ix.Symbols[symbol].Select(s => s.File + ":" + s.Line));
            foreach (var f in ix.Files.Values) if (f.Words.TryGetValue(symbol, out var l)) foreach (var n in l) { if (decl.Contains(f.Path + ":" + n)) continue; res.Add(new SourceRef { File = f.Path, Line = n }); if (res.Count >= limit) return res; }
            return res;
        }

        public static List<SourceRef> Search(ProjectIndex ix, string text, int limit = 200)
        {
            var res = new List<SourceRef>();
            foreach (var f in ix.Files.Values.Where(x => x.Size <= MaxFile))
            {
                string t; try { t = TextFile.Load(Path.Combine(ix.Root, f.Path.Replace('/', Path.DirectorySeparatorChar)))?.Text; } catch (IOException) { continue; }
                if (t == null || t.IndexOf(text, StringComparison.OrdinalIgnoreCase) < 0) continue;
                var lines = t.Split('\n');
                for (int i = 0; i < lines.Length; i++) if (lines[i].IndexOf(text, StringComparison.OrdinalIgnoreCase) >= 0) { var s = lines[i].Trim(); res.Add(new SourceRef { File = f.Path, Line = i + 1, Text = s.Length > 200 ? s.Substring(0, 200) : s }); if (res.Count >= limit) return res; }
            }
            return res;
        }

        /// <summary>Циклы зависимостей между каталогами-модулями (алгоритм Тарьяна).</summary>
        public static List<List<string>> Cycles(ProjectIndex ix)
        {
            var g = new Dictionary<string, HashSet<string>>();
            foreach (var d in ix.Deps) { var m = ix.Files[d.Key].Module; if (!g.TryGetValue(m, out var s)) g[m] = s = new HashSet<string>(); foreach (var t in d.Value) if (ix.Files[t].Module != m) s.Add(ix.Files[t].Module); }
            int n = 0; var idx = new Dictionary<string, int>(); var low = new Dictionary<string, int>(); var st = new Stack<string>(); var on = new HashSet<string>(); var res = new List<List<string>>();
            void Visit(string v)
            {
                idx[v] = low[v] = n++; st.Push(v); on.Add(v);
                if (g.TryGetValue(v, out var next)) foreach (var w in next) { if (!idx.ContainsKey(w)) { Visit(w); low[v] = Math.Min(low[v], low[w]); } else if (on.Contains(w)) low[v] = Math.Min(low[v], idx[w]); }
                if (low[v] != idx[v]) return;
                var c = new List<string>(); string x; do { x = st.Pop(); on.Remove(x); c.Add(x); } while (x != v);
                if (c.Count > 1) res.Add(c);
            }
            foreach (var v in g.Keys.ToList()) if (!idx.ContainsKey(v)) Visit(v);
            return res;
        }

        /// <summary>Одинаковые блоки от 8 значимых строк — кандидаты, а не доказанные дубликаты.</summary>
        public static List<KeyValuePair<SourceRef, SourceRef>> Duplicates(ProjectIndex ix, int limit = 100)
        {
            var seen = new Dictionary<ulong, SourceRef>(); var res = new List<KeyValuePair<SourceRef, SourceRef>>(); var last = new Dictionary<string, int>();
            foreach (var f in ix.Files.Values)
                for (int i = 0; i < f.Chunks.Count; i++)
                {
                    if (!seen.TryGetValue(f.Chunks[i], out var a)) { seen[f.Chunks[i]] = new SourceRef { File = f.Path, Line = f.ChunkLines[i] }; continue; }
                    var key = a.File + "|" + f.Path;
                    if (a.File == f.Path && Math.Abs(a.Line - f.ChunkLines[i]) < 8 || last.TryGetValue(key, out var p) && i - p <= 8) { last[key] = i; continue; }
                    last[key] = i; res.Add(new KeyValuePair<SourceRef, SourceRef>(a, new SourceRef { File = f.Path, Line = f.ChunkLines[i] })); if (res.Count >= limit) return res;
                }
            return res;
        }
    }

    public sealed class ImpactReport
    {
        public string Category; public bool Incomplete; public string Note;
        public List<string> Files = new List<string>(), Dependents = new List<string>(), Tests = new List<string>(), BuildProjects = new List<string>(), PublicSymbols = new List<string>();
        public List<SourceRef> Callers = new List<SourceRef>();
        public JObj ToJson() => new JObj { ["category"] = Category, ["files"] = Files, ["dependents"] = Dependents, ["tests"] = Tests, ["build_projects"] = BuildProjects, ["public_symbols"] = PublicSymbols, ["callers"] = Callers.Select(c => c.File + ":" + c.Line).ToList(), ["incomplete"] = Incomplete, ["note"] = Note };
    }

    public static class ImpactAnalyzer
    {
        /// <summary>Что затронет изменение файлов или символа (PI-07…09).</summary>
        public static ImpactReport Analyze(ProjectIndex ix, IEnumerable<string> files, string symbol = null)
        {
            var r = new ImpactReport { Note = "Источник: " + ix.Method + ". Отсутствие найденных ссылок не доказывает отсутствие зависимости." };
            var set = new HashSet<string>((files ?? new string[0]).Select(f => f.Replace('\\', '/')), StringComparer.OrdinalIgnoreCase);
            if (symbol != null) foreach (var s in ix.Symbols[symbol]) set.Add(s.File);
            r.Files = set.OrderBy(x => x).ToList(); var seen = new HashSet<string>(set, StringComparer.OrdinalIgnoreCase); var q = new Queue<string>(set); var direct = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            while (q.Count > 0) { var x = q.Dequeue(); foreach (var d in ix.Deps.Where(e => e.Value.Contains(x)).Select(e => e.Key)) { if (set.Contains(x)) direct.Add(d); if (seen.Add(d)) q.Enqueue(d); } }
            direct.ExceptWith(set);
            r.Dependents = seen.Where(f => !set.Contains(f)).OrderByDescending(direct.Contains).ThenBy(x => x).ToList(); r.Tests = seen.Where(f => ix.Files.TryGetValue(f, out var i) && i.IsTest).ToList();
            r.BuildProjects = ix.BuildFiles.Where(b => { var dir = b.IndexOf('/') < 0 ? "" : b.Substring(0, b.LastIndexOf('/') + 1); return seen.Any(f => f.StartsWith(dir, StringComparison.OrdinalIgnoreCase)); }).ToList();
            var known = set.Where(ix.Files.ContainsKey).Select(f => ix.Files[f]).ToList(); var pub = known.SelectMany(f => f.Symbols).Where(s => s.Public && (symbol == null || s.Name == symbol)).Select(s => s.Name).Distinct().ToList(); r.PublicSymbols = pub;
            foreach (var s in symbol != null ? new List<string> { symbol } : pub.Take(50).ToList()) r.Callers.AddRange(ProjectIndexer.References(ix, s, 100).Where(c => !set.Contains(c.File)));
            r.Callers = r.Callers.GroupBy(c => c.File + ":" + c.Line).Select(g => g.First()).Take(500).ToList();
            r.Incomplete = ix.Stale || ix.Skipped.Count > 0 || set.Any(f => !ix.Files.TryGetValue(f, out var i) || i.Language == null);
            r.Category = set.Any(f => ix.BuildFiles.Contains(f, StringComparer.OrdinalIgnoreCase)) ? "изменение конфигурации сборки"
                : set.Any(f => Regex.IsMatch(f, @"(?i)(\.sql\z|(\A|/)migrations?/|schema|\.proto\z|openapi|swagger)")) ? "изменение схемы или контракта"
                : r.Callers.Count > 0 && r.Callers.Any(c => ix.Files[c.File].Module != (known.FirstOrDefault()?.Module)) ? (pub.Count > 0 ? "изменение публичного API" : "межмодульное изменение")
                : direct.Any(d => !known.Any(k => k.Module == ix.Files[d].Module)) ? "межмодульное изменение" : "локальное изменение";
            return r;
        }
    }
}
