using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace HOrchestra.Core
{
    /// <summary>Задание для Local Agent. Передаётся через stdin, чтобы аргументы не попадали в командную строку агента.</summary>
    public sealed class ProcessSpec
    {
        public string RunId = Ids.New("run");
        public string Executable; public List<string> Args = new List<string>(); public string WorkingDirectory; public string SandboxRoot;
        public bool Network;
        public Dictionary<string, string> Env = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        public int TimeoutSeconds = 600, MaxMemoryMb = 4096, MaxProcesses = 128, MaxOutputBytes = 8 * 1024 * 1024;

        public JObj ToJson()
        {
            var env = new JObj(); foreach (var e in Env) env[e.Key] = e.Value;
            return new JObj { ["run_id"] = RunId, ["exe"] = Executable, ["args"] = Args, ["cwd"] = WorkingDirectory, ["sandbox_root"] = SandboxRoot, ["network"] = Network, ["env"] = env, ["timeout"] = TimeoutSeconds, ["memory_mb"] = MaxMemoryMb, ["processes"] = MaxProcesses, ["output"] = MaxOutputBytes };
        }

        public static ProcessSpec From(JObj j)
        {
            var s = new ProcessSpec
            {
                RunId = j.Str("run_id"), Executable = j.Str("exe"), Args = j.Strs("args"), WorkingDirectory = j.Str("cwd"), SandboxRoot = j.Str("sandbox_root"), Network = j.Bool("network"),
                TimeoutSeconds = j.Int("timeout", 600), MaxMemoryMb = j.Int("memory_mb", 4096), MaxProcesses = j.Int("processes", 128), MaxOutputBytes = j.Int("output", 8 * 1024 * 1024)
            };
            foreach (var e in j.Obj("env") ?? new JObj()) s.Env[e.Key] = e.Value as string ?? "";
            return s;
        }
    }

    public static class CommandLine
    {
        /// <summary>Кавычки по правилам CommandLineToArgvW.</summary>
        public static string Quote(string a)
        {
            if (a.Length > 0 && a.IndexOfAny(new[] { ' ', '\t', '\n', '\v', '"', '\\' }) < 0) return a;
            var sb = new StringBuilder("\""); int bs = 0;
            foreach (char c in a)
            {
                if (c == '\\') { bs++; continue; }
                if (c == '"') sb.Append('\\', bs * 2 + 1).Append('"'); else sb.Append('\\', bs).Append(c);
                bs = 0;
            }
            return sb.Append('\\', bs * 2).Append('"').ToString();
        }

        public static string Join(IEnumerable<string> args) => string.Join(" ", args.Select(Quote));

        /// <summary>Разбор строки, введённой пользователем. Метасимволы оболочки не интерпретируются.</summary>
        public static List<string> Split(string s)
        {
            var res = new List<string>(); var sb = new StringBuilder(); bool q = false, any = false;
            foreach (char c in s)
            {
                if (c == '"') { q = !q; any = true; }
                else if (!q && char.IsWhiteSpace(c)) { if (any || sb.Length > 0) res.Add(sb.ToString()); sb.Clear(); any = false; }
                else sb.Append(c);
            }
            if (q) throw new FormatException("Незакрытая кавычка в команде");
            if (any || sb.Length > 0) res.Add(sb.ToString());
            return res;
        }
    }

    public static class ProcessEnvironment
    {
        private static readonly Regex SecretName = new Regex("(?i)(key|token|secret|passw|credential|auth|cookie|session)", RegexOptions.CultureInvariant);
        private static readonly HashSet<string> Keep = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "PATH", "PATHEXT", "SystemRoot", "SystemDrive", "windir", "ComSpec", "TEMP", "TMP", "TMPDIR", "USERPROFILE", "HOMEDRIVE", "HOMEPATH", "HOME", "APPDATA", "LOCALAPPDATA", "ProgramData", "ALLUSERSPROFILE",
            "ProgramFiles", "ProgramFiles(x86)", "ProgramW6432", "CommonProgramFiles", "CommonProgramFiles(x86)", "CommonProgramW6432", "PUBLIC", "USERNAME", "OS", "PROCESSOR_ARCHITECTURE", "NUMBER_OF_PROCESSORS",
            "JAVA_HOME", "GRADLE_HOME", "MAVEN_HOME", "M2_HOME", "ANDROID_HOME", "DOTNET_ROOT", "NUGET_PACKAGES", "PSModulePath", "LANG", "LC_ALL"
        };

        /// <summary>
        /// Процессы получают только известные безопасные переменные. Без разрешения сети прокси направлены в никуда:
        /// это отключает большинство инструментов, но не является полноценной сетевой изоляцией (см. docs/threat-model.md).
        /// </summary>
        public static Dictionary<string, string> Build(bool network, IDictionary<string, string> extra = null)
        {
            var env = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (System.Collections.DictionaryEntry e in Environment.GetEnvironmentVariables())
                if (Keep.Contains((string)e.Key)) env[(string)e.Key] = (string)e.Value;
            env["GIT_TERMINAL_PROMPT"] = "0"; env["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1"; env["DOTNET_NOLOGO"] = "1"; env["CI"] = "1"; env["PYTHONIOENCODING"] = "utf-8";
            env["PYTHONDONTWRITEBYTECODE"] = "1"; // иначе правка той же длины в ту же секунду могла бы выполнить старый байт-код
            env["MSBUILDDISABLENODEREUSE"] = "1";
            if (!network) foreach (var k in new[] { "HTTP_PROXY", "HTTPS_PROXY", "ALL_PROXY", "http_proxy", "https_proxy" }) env[k] = "http://127.0.0.1:9";
            if (extra != null) foreach (var e in extra)
            {
                if (SecretName.IsMatch(e.Key)) throw new ArgumentException("Секреты нельзя передавать процессам через окружение: " + e.Key);
                env[e.Key] = e.Value;
            }
            return env;
        }

        /// <summary>Поиск программы только в PATH. Текущий каталог и workspace пропускаются — защита от подмены исполняемого файла.</summary>
        public static string Find(string name, string workspace = null)
        {
            if (name.IndexOfAny(new[] { '/', '\\', ':' }) >= 0) return File.Exists(name) && Path.IsPathRooted(name) ? Path.GetFullPath(name) : null;
            bool win = Path.DirectorySeparatorChar == '\\';
            var exts = win ? (Path.HasExtension(name) ? new[] { "" } : new[] { ".exe", ".com", ".cmd", ".bat" }) : new[] { "" };
            foreach (var d in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
            {
                var dir = d.Trim().Trim('"'); string full;
                try { if (dir.Length == 0 || !Path.IsPathRooted(dir)) continue; full = Path.GetFullPath(dir); } catch (ArgumentException) { continue; }
                if (workspace != null && (full.TrimEnd('\\', '/') + Path.DirectorySeparatorChar).StartsWith(Path.GetFullPath(workspace).TrimEnd('\\', '/') + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) continue;
                foreach (var e in exts) { var p = Path.Combine(full, name + e); if (File.Exists(p)) return p; }
            }
            return null;
        }
    }
}
