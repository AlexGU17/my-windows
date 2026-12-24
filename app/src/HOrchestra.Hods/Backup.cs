using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using HOrchestra.Core;

namespace HOrchestra.Hods
{
    /// <summary>Backup/Restore (ТЗ 25.3): манифест с SHA-256, секреты не включаются, восстановление — только в новый каталог.</summary>
    public sealed class BackupService
    {
        private const long MaxEntry = 2L * 1024 * 1024 * 1024;
        private readonly Database _db; private readonly LogManager _log; private readonly AppPaths _paths;
        public BackupService(Database db, LogManager log, AppPaths paths) { _db = db; _log = log; _paths = paths; }

        public JObj Create(string zip, IEnumerable<Project> projects)
        {
            if (File.Exists(zip)) throw new IOException("Файл уже существует: " + zip);
            _log.Flush(); var tmp = Path.Combine(_paths.Backups, Ids.New("tmp") + ".db"); var files = new List<object>(); var part = zip + ".part";
            try
            {
                _db.BackupTo(tmp); var pl = projects.ToList();
                using (var fs = new FileStream(part, FileMode.Create)) using (var z = new ZipArchive(fs, ZipArchiveMode.Create, false, Encoding.UTF8))
                {
                    void Add(string name, string path)
                    {
                        using (var s = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete)) using (var d = z.CreateEntry(name, CompressionLevel.Optimal).Open()) using (var h = System.Security.Cryptography.SHA256.Create())
                        {
                            var buf = new byte[81920]; int n; long len = 0; while ((n = s.Read(buf, 0, buf.Length)) > 0) { d.Write(buf, 0, n); h.TransformBlock(buf, 0, n, null, 0); len += n; } h.TransformFinalBlock(buf, 0, 0);
                            files.Add(new JObj { ["name"] = name, ["size"] = len, ["sha256"] = string.Concat(h.Hash.Select(b => b.ToString("x2"))) });
                        }
                    }
                    Add("studio.db", tmp); if (File.Exists(_paths.Config)) Add("config.json", _paths.Config);
                    foreach (var f in Directory.GetFiles(_paths.Skills, "*", SearchOption.AllDirectories)) Add("skills/" + f.Substring(_paths.Skills.Length + 1).Replace('\\', '/'), f);
                    foreach (var f in Directory.GetFiles(_paths.Blobs, "*", SearchOption.AllDirectories).Where(x => !x.EndsWith(".hcs-tmp"))) Add("blobs/" + f.Substring(_paths.Blobs.Length + 1).Replace('\\', '/'), f);
                    foreach (var p in pl.Where(p => p.Available)) foreach (var rel in IgnoreRules.Load(p.Path).Enumerate(p.Path)) if (!WorkspaceGuard.IsSecretFile(rel)) Add("projects/" + p.Id + "/" + rel, Path.Combine(p.Path, rel.Replace('/', Path.DirectorySeparatorChar)));
                    var man = new JObj { ["format"] = 1, ["app_version"] = StudioHost.Version, ["schema_version"] = Migrations.VersionOf(_db), ["created_at"] = Time.Now(), ["secrets_included"] = false, ["note"] = "Файлы, похожие на секреты, и исключённые .gitignore не включены; история Git не включена", ["projects"] = pl.Select(p => new JObj { ["id"] = p.Id, ["name"] = p.Name }).ToList(), ["files"] = files };
                    var b = Encoding.UTF8.GetBytes(Json.Write(man, true)); using (var d = z.CreateEntry("manifest.json").Open()) d.Write(b, 0, b.Length);
                    _log.Audit("backup.created", null, new JObj { ["manifest_hash"] = Hash.Of(b), ["schema_version"] = man["schema_version"], ["files"] = files.Count }); File.Delete(tmp);
                    z.Dispose(); fs.Dispose(); File.Move(part, zip); return man;
                }
            }
            finally { if (File.Exists(tmp)) File.Delete(tmp); if (File.Exists(part)) File.Delete(part); }
        }

        /// <summary>Проверяет архив целиком и только затем распаковывает его в новый пустой каталог.</summary>
        public static JObj Restore(string zip, string target, LogManager log = null)
        {
            target = Path.GetFullPath(target); if (Directory.Exists(target) && Directory.EnumerateFileSystemEntries(target).Any()) throw new IOException("Каталог восстановления должен быть пустым: " + target);
            using (var z = ZipFile.OpenRead(zip))
            {
                var me = z.GetEntry("manifest.json") ?? throw new InvalidDataException("В архиве нет манифеста"); JObj man; using (var r = new StreamReader(me.Open(), Encoding.UTF8)) man = Json.ParseObj(r.ReadToEnd());
                if (man.Int("format") != 1) throw new InvalidDataException("Неизвестный формат резервной копии"); if (man.Int("schema_version") > Migrations.Current) throw new InvalidDataException("Копия создана более новой версией приложения (схема " + man.Int("schema_version") + ")");
                var list = man.Objs("files"); var names = new HashSet<string>(list.Select(f => f.Str("name"))); var extra = z.Entries.FirstOrDefault(e => e.FullName != "manifest.json" && !names.Contains(e.FullName)); if (extra != null) throw new InvalidDataException("Файл не описан в манифесте: " + extra.FullName);
                var guard = new WorkspaceGuard(target);
                foreach (var f in list)
                {
                    guard.Normalize(f.Str("name")); var e = z.GetEntry(f.Str("name")) ?? throw new InvalidDataException("В архиве нет файла " + f.Str("name")); if (e.Length != f.Long("size") || e.Length > MaxEntry) throw new InvalidDataException("Размер не совпал: " + f.Str("name"));
                    using (var s = e.Open()) using (var h = System.Security.Cryptography.SHA256.Create()) if (string.Concat(h.ComputeHash(s).Select(b => b.ToString("x2"))) != f.Str("sha256")) throw new InvalidDataException("Контрольная сумма не совпала: " + f.Str("name"));
                }
                Directory.CreateDirectory(target);
                foreach (var f in list) { var p = guard.Resolve(f.Str("name")); Directory.CreateDirectory(Path.GetDirectoryName(p)); z.GetEntry(f.Str("name")).ExtractToFile(p); if (Hash.OfFile(p) != f.Str("sha256")) throw new IOException("Файл повреждён при распаковке: " + f.Str("name")); }
                string check; int schema; using (var db = new Database(Path.Combine(target, "studio.db"))) { Migrations.Apply(db, Path.Combine(target, "backups")); check = db.IntegrityCheck(); schema = Migrations.VersionOf(db); }
                if (check != "ok") throw new InvalidDataException("Восстановленная база повреждена: " + check); man["restored_schema"] = schema; man["integrity"] = check; log?.Audit("restore.completed", null, new JObj { ["schema_version"] = schema, ["status"] = "VERIFIED", ["files"] = list.Count }); return man;
            }
        }
    }

    public sealed class Template { public string Id, Name, Version = "1.0", Toolchain, License = "Не задана"; public Dictionary<string, string> Files = new Dictionary<string, string>(); }

    /// <summary>Шаблоны новых проектов (ТЗ 21). Сеть для создания не нужна.</summary>
    public static class Scaffolding
    {
        private static Template T(string id, string name, string tool, params string[] f) { var t = new Template { Id = id, Name = name, Toolchain = tool }; for (int i = 0; i < f.Length; i += 2) t.Files[f[i]] = f[i + 1]; return t; }
        private const string Net = "bin/\nobj/\n.vs/\n*.user\n";
        public static readonly IReadOnlyList<Template> Templates = new[]
        {
            T("dotnet-console", ".NET — консольное приложение", ".NET SDK 8+", "{Name}.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\">\n  <PropertyGroup>\n    <OutputType>Exe</OutputType>\n    <TargetFramework>net8.0</TargetFramework>\n    <Nullable>enable</Nullable>\n    <ImplicitUsings>enable</ImplicitUsings>\n  </PropertyGroup>\n</Project>\n", "Program.cs", "Console.WriteLine(\"{Name}\");\n", ".gitignore", Net, "README.md", "# {Name}\n\nСборка: `dotnet build`\n"),
            T("dotnet-wpf", ".NET Framework 4.8.1 — WPF", ".NET SDK 8+ на Windows", "{Name}.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\">\n  <PropertyGroup>\n    <OutputType>WinExe</OutputType>\n    <TargetFramework>net481</TargetFramework>\n    <UseWPF>true</UseWPF>\n  </PropertyGroup>\n</Project>\n", "App.xaml", "<Application x:Class=\"{Name}.App\" xmlns=\"http://schemas.microsoft.com/winfx/2006/xaml/presentation\" xmlns:x=\"http://schemas.microsoft.com/winfx/2006/xaml\" StartupUri=\"MainWindow.xaml\" />\n", "App.xaml.cs", "namespace {Name}\n{\n    public partial class App : System.Windows.Application { }\n}\n",
                "MainWindow.xaml", "<Window x:Class=\"{Name}.MainWindow\" xmlns=\"http://schemas.microsoft.com/winfx/2006/xaml/presentation\" xmlns:x=\"http://schemas.microsoft.com/winfx/2006/xaml\" Title=\"{Name}\" Width=\"800\" Height=\"450\">\n    <TextBlock Text=\"{Name}\" HorizontalAlignment=\"Center\" VerticalAlignment=\"Center\" FontSize=\"24\" />\n</Window>\n", "MainWindow.xaml.cs", "namespace {Name}\n{\n    public partial class MainWindow : System.Windows.Window\n    {\n        public MainWindow() { InitializeComponent(); }\n    }\n}\n", ".gitignore", Net, "README.md", "# {Name}\n\nСборка: `dotnet build` (только Windows)\n"),
            T("python", "Python — библиотека с тестами", "Python 3.9+", "{name}/__init__.py", "\"\"\"{Name}.\"\"\"\n\n\ndef add(a, b):\n    return a + b\n", "tests/__init__.py", "", "tests/test_{name}.py", "import unittest\n\nfrom {name} import add\n\n\nclass AddTest(unittest.TestCase):\n    def test_add(self):\n        self.assertEqual(add(2, 3), 5)\n\n\nif __name__ == \"__main__\":\n    unittest.main()\n", "pyproject.toml", "[project]\nname = \"{name}\"\nversion = \"0.1.0\"\nrequires-python = \">=3.9\"\n", ".gitignore", "__pycache__/\n.venv/\n*.egg-info/\n", "README.md", "# {Name}\n\nТесты: `python -m unittest discover -v`\n"),
            T("node", "Node.js — модуль с тестами", "Node.js 20+", "package.json", "{\n  \"name\": \"{name}\",\n  \"version\": \"0.1.0\",\n  \"private\": true,\n  \"type\": \"module\",\n  \"main\": \"src/index.js\",\n  \"scripts\": { \"test\": \"node --test\" }\n}\n", "src/index.js", "export function add(a, b) {\n  return a + b;\n}\n", "test/index.test.js", "import assert from 'node:assert/strict';\nimport test from 'node:test';\nimport { add } from '../src/index.js';\n\ntest('add', () => assert.equal(add(2, 3), 5));\n", ".gitignore", "node_modules/\n", "README.md", "# {Name}\n\nТесты: `npm test`\n"),
            T("java-maven", "Java — Maven", "JDK 17+, Maven 3.9+", "pom.xml", "<project xmlns=\"http://maven.apache.org/POM/4.0.0\">\n  <modelVersion>4.0.0</modelVersion>\n  <groupId>local.{name}</groupId>\n  <artifactId>{name}</artifactId>\n  <version>0.1.0</version>\n  <properties>\n    <maven.compiler.release>17</maven.compiler.release>\n    <project.build.sourceEncoding>UTF-8</project.build.sourceEncoding>\n  </properties>\n</project>\n", "src/main/java/Main.java", "public class Main {\n    public static void main(String[] args) {\n        System.out.println(\"{Name}\");\n    }\n}\n", ".gitignore", "target/\n", "README.md", "# {Name}\n\nСборка: `mvn package`\n"),
            T("cmake", "C++ — CMake", "CMake 3.20+, компилятор C++17", "CMakeLists.txt", "cmake_minimum_required(VERSION 3.20)\nproject({name} CXX)\nset(CMAKE_CXX_STANDARD 17)\nset(CMAKE_CXX_STANDARD_REQUIRED ON)\nadd_executable({name} src/main.cpp)\nenable_testing()\nadd_test(NAME runs COMMAND {name})\n", "src/main.cpp", "#include <iostream>\n\nint main() {\n    std::cout << \"{Name}\\n\";\n    return 0;\n}\n", ".gitignore", "build/\n", "README.md", "# {Name}\n\nСборка: `cmake -S . -B build`, затем `cmake --build build`\n")
        };

        /// <summary>Создаёт проект только в отсутствующем или пустом каталоге.</summary>
        public static List<string> Create(Template t, string dir, string name)
        {
            if (!System.Text.RegularExpressions.Regex.IsMatch(name ?? "", @"\A[A-Za-z][A-Za-z0-9_]{0,63}\z")) throw new ArgumentException("Имя проекта: латинские буквы, цифры и _, начиная с буквы");
            if (Directory.Exists(dir) && Directory.EnumerateFileSystemEntries(dir).Any()) throw new IOException("Каталог не пуст: " + dir);
            Directory.CreateDirectory(dir); var g = new WorkspaceGuard(dir); string S(string s) => s.Replace("{Name}", name).Replace("{name}", name.ToLowerInvariant()); var res = new List<string>();
            foreach (var f in t.Files) { var p = S(f.Key); File.WriteAllBytes(Prepare(g.Resolve(p)), TextFile.Default(p).Encode(S(f.Value))); res.Add(p); }
            foreach (var p in res) if (!File.Exists(g.Resolve(p))) throw new IOException("Файл шаблона не создан: " + p); return res;
        }
        private static string Prepare(string p) { Directory.CreateDirectory(Path.GetDirectoryName(p)); return p; }
    }
}
