using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using HOrchestra.Core;

namespace HOrchestra.Hods
{
    public enum BuildKind { Build, Test, Lint, Clean }

    public sealed class BuildProfile
    {
        public string Id, Name, Directory = "";
        public Dictionary<BuildKind, string> Commands = new Dictionary<BuildKind, string>();
        /// <summary>Шаблон выборочного теста; {0} — имя.</summary>
        public string SingleTest; public string ArtifactGlob;
    }

    public sealed class Diagnostic
    {
        public string File, Code, Message, Severity = "error"; public int Line, Column;
        /// <summary>Группа одинаковых ошибок: без номеров строк, чтобы сдвиг кода не создавал «новую» ошибку.</summary>
        public string Signature => Hash.Of((Code ?? "") + "|" + Path.GetFileName(File ?? "") + "|" + Regex.Replace(Message ?? "", @"\d+", "#")).Substring(0, 16);
        public override string ToString() => (File != null ? File + (Line > 0 ? ":" + Line : "") + " " : "") + (Code != null ? Code + ": " : "") + Message;
    }

    public sealed class BuildResult
    {
        public string RunId, ProfileId, Command, Toolchain, CommitSha, CreatedAt; public BuildKind Kind;
        /// <summary>PASS | FAIL | NOT TESTED</summary>
        public string Status = "NOT TESTED"; public string Reason;
        public int? ExitCode, Total, Passed, Failed, SkippedTests; public long DurationMs; public string StdoutFile, StderrFile, OutputTail = "";
        public List<Diagnostic> Diagnostics = new List<Diagnostic>(); public List<string> FailedTests = new List<string>(); public Dictionary<string, string> Artifacts = new Dictionary<string, string>();
        public JObj ToJson()
        {
            var a = new JObj(); foreach (var x in Artifacts) a[x.Key] = x.Value;
            return new JObj { ["profile"] = ProfileId, ["command"] = Command, ["toolchain"] = Toolchain, ["reason"] = Reason, ["total"] = Total, ["passed"] = Passed, ["failed"] = Failed, ["skipped"] = SkippedTests, ["duration_ms"] = DurationMs, ["stdout_ref"] = StdoutFile, ["stderr_ref"] = StderrFile, ["failed_tests"] = FailedTests, ["artifacts"] = a, ["diagnostics"] = Diagnostics.Take(200).Select(d => d.ToString()).ToList() };
        }
    }

    public sealed class Toolchain { public string Name, Path, Version, Publisher, CheckedAt; }

    /// <summary>Build/Test Adapter (ТЗ 15). Статус PASS ставится только по фактическому коду завершения процесса.</summary>
    public sealed class BuildService
    {
        private readonly Database _db; private readonly LogManager _log; private readonly ToolBroker _tools; private readonly HookEngine _hooks;
        public BuildService(Database db, LogManager log, ToolBroker tools, HookEngine hooks) { _db = db; _log = log; _tools = tools; _hooks = hooks; }

        public static List<BuildProfile> Detect(ProjectIndex ix)
        {
            var res = new List<BuildProfile>();
            BuildProfile P(string id, string name, string file, string build, string test, string lint, string clean, string single = null, string art = null)
            {
                var dir = file.IndexOf('/') < 0 ? "" : file.Substring(0, file.LastIndexOf('/')); var p = new BuildProfile { Id = id + (dir.Length > 0 ? ":" + dir : ""), Name = name + (dir.Length > 0 ? " — " + dir : ""), Directory = dir, SingleTest = single, ArtifactGlob = art };
                if (build != null) p.Commands[BuildKind.Build] = build; if (test != null) p.Commands[BuildKind.Test] = test; if (lint != null) p.Commands[BuildKind.Lint] = lint; if (clean != null) p.Commands[BuildKind.Clean] = clean;
                res.Add(p); return p;
            }
            string Read(string f) { try { return File.ReadAllText(Path.Combine(ix.Root, f.Replace('/', Path.DirectorySeparatorChar))); } catch (IOException) { return ""; } }
            var bf = ix.BuildFiles.OrderBy(f => f.Count(c => c == '/')).ThenBy(f => f).ToList();
            string Leaf(string f) => f.Substring(f.LastIndexOf('/') + 1);
            var sln = bf.FirstOrDefault(f => f.EndsWith(".sln", StringComparison.OrdinalIgnoreCase)) ?? bf.FirstOrDefault(f => Regex.IsMatch(f, @"(?i)\.(cs|vb|fs)proj\z"));
            if (sln != null)
            {
                bool sdk = bf.Where(f => Regex.IsMatch(f, @"(?i)\.(cs|vb|fs)proj\z")).Any(f => Read(f).Contains("Sdk=")); var n = CommandLine.Quote(Leaf(sln));
                if (sdk) P("dotnet", ".NET SDK", sln, "dotnet build " + n + " --nologo", "dotnet test " + n + " --nologo", "dotnet format " + n + " --verify-no-changes", "dotnet clean " + n + " --nologo", "--filter FullyQualifiedName~{0}", @"(?i)/bin/.*\.(dll|exe)\z");
                else P("msbuild", "MSBuild", sln, "msbuild " + n + " /nologo /m /v:minimal", null, null, "msbuild " + n + " /nologo /t:Clean", null, @"(?i)/bin/.*\.(dll|exe)\z");
            }
            foreach (var f in bf.Where(f => Leaf(f) == "package.json").Take(5))
            {
                Json.TryParseObj(Read(f), out var j); var s = j?.Obj("scripts"); if (s == null) continue;
                P("npm", "Node.js / npm", f, s.ContainsKey("build") ? "npm run build" : null, s.ContainsKey("test") ? "npm test" : null, s.ContainsKey("lint") ? "npm run lint" : null, null, "-- {0}");
            }
            var mvn = bf.FirstOrDefault(f => Leaf(f) == "pom.xml"); if (mvn != null) P("maven", "Maven", mvn, "mvn -q -o compile", "mvn -o test", null, "mvn -q -o clean", "-Dtest={0}", @"(?i)/target/.*\.jar\z");
            var gr = bf.FirstOrDefault(f => Leaf(f).StartsWith("build.gradle") || Leaf(f).StartsWith("settings.gradle")); if (gr != null) P("gradle", "Gradle", gr, "gradle assemble --offline --no-daemon", "gradle test --offline --no-daemon", null, "gradle clean --offline --no-daemon", "--tests {0}", @"(?i)/build/libs/.*\.jar\z");
            var cm = bf.FirstOrDefault(f => Leaf(f) == "CMakeLists.txt"); if (cm != null) P("cmake", "CMake", cm, "cmake --build build", "ctest --test-dir build --output-on-failure", null, "cmake --build build --target clean", "-R {0}");
            var py = ix.Files.Values.Where(f => f.Language == "Python").ToList();
            if (py.Count > 0 && (bf.Any(f => Regex.IsMatch(Leaf(f), @"(?i)pyproject|setup\.py|requirements")) || py.Count * 2 >= ix.Files.Values.Count(f => f.Language != null)))
            {
                bool pytest = bf.Any(f => Regex.IsMatch(Leaf(f), @"(?i)pyproject|requirements") && Read(f).Contains("pytest")); var exe = Path.DirectorySeparatorChar == '\\' ? "python" : "python3";
                P("python", "Python", "x", exe + " -m compileall -q .", py.Any(f => f.IsTest) ? exe + (pytest ? " -m pytest -q" : " -m unittest discover -v") : null, null, null, pytest ? "-k {0}" : "-k {0}");
            }
            return res;
        }

        public async Task<BuildResult> RunAsync(OperationContext c, BuildProfile p, BuildKind kind, ProjectPolicy policy = null, Action<string, bool> onOutput = null, string onlyTest = null)
        {
            var r = new BuildResult { ProfileId = p.Id, Kind = kind, CommitSha = GitHead.Read(c.WorkspaceRoot), CreatedAt = Time.Now(), RunId = Ids.New("build") };
            if (!p.Commands.TryGetValue(kind, out var line)) { r.Reason = "Для профиля не задана команда"; Store(c, r); return r; }
            if (onlyTest != null && p.SingleTest != null)
            {
                if (!Regex.IsMatch(onlyTest, @"\A[\w.\-:/ ]{1,200}\z")) throw new ArgumentException("Недопустимое имя теста");
                line += " " + string.Format(CultureInfo.InvariantCulture, p.SingleTest, CommandLine.Quote(onlyTest));
            }
            r.Command = line; var cmd = ToolCommand.Parse(line, 1800); cmd.WorkingDirectory = p.Directory;
            if (kind == BuildKind.Build || kind == BuildKind.Test)
            {
                var h = await _hooks.FireAsync(c, "before.build", new JObj { ["command"] = line, ["root"] = c.WorkspaceRoot }).ConfigureAwait(false);
                if (h.Blocked) { r.Reason = "Остановлено hook: " + h.Reason; Store(c, r); return r; }
            }
            ToolResult t;
            try { t = await _tools.RunAsync(c, cmd, policy, onOutput).ConfigureAwait(false); }
            catch (FileNotFoundException e) { r.Reason = e.Message; Store(c, r); return r; }
            catch (DeniedException e) { r.Reason = e.Message; Store(c, r); return r; }
            r.ExitCode = t.ExitCode; r.DurationMs = t.DurationMs; r.StdoutFile = t.StdoutFile; r.StderrFile = t.StderrFile; r.Toolchain = cmd.Executable; var o = t.Output; r.OutputTail = o.Length > 6000 ? o.Substring(o.Length - 6000) : o;
            r.Diagnostics = DiagnosticParser.Parse(o, c.WorkspaceRoot); DiagnosticParser.Tests(o, r);
            if (t.Cancelled) r.Reason = "Отменено"; else { r.Status = t.Ok ? "PASS" : "FAIL"; if (t.TimedOut) r.Reason = "Превышено время выполнения"; }
            // Код 0 без единого запущенного теста не доказывает работоспособность (QUAL-01).
            if (kind == BuildKind.Test && r.Status == "PASS" && r.Total == 0) { r.Status = "NOT TESTED"; r.Reason = "Тесты не найдены"; }
            if (r.Status == "FAIL" && r.Diagnostics.Count == 0) r.Diagnostics.Add(new Diagnostic { Message = r.FailedTests.Count > 0 ? "Не пройдены тесты: " + string.Join(", ", r.FailedTests.Take(10)) : "Команда завершилась с кодом " + (r.ExitCode?.ToString() ?? "—") });
            if (kind == BuildKind.Build && r.Status == "PASS" && p.ArtifactGlob != null) Collect(c.WorkspaceRoot, p, r);
            Store(c, r); await _hooks.FireAsync(c, "after.build", new JObj { ["status"] = r.Status, ["root"] = c.WorkspaceRoot }).ConfigureAwait(false);
            return r;
        }

        private static void Collect(string root, BuildProfile p, BuildResult r)
        {
            var rx = new Regex(p.ArtifactGlob);
            foreach (var f in Directory.EnumerateFiles(Path.Combine(root, p.Directory), "*.*", SearchOption.AllDirectories))
            {
                var rel = f.Substring(root.Length).Replace('\\', '/'); if (!rx.IsMatch(rel) || rel.Contains("/node_modules/")) continue;
                r.Artifacts[rel.TrimStart('/')] = Hash.OfFile(f); if (r.Artifacts.Count >= 100) break;
            }
        }

        private void Store(OperationContext c, BuildResult r)
        {
            _db.Exec("INSERT INTO build_results VALUES(?,?,?,?,?,?,?,?,?,?,?)", r.RunId, c.ProjectId, c.OperationId, c.TaskId, r.Kind.ToString(), r.Toolchain, r.CommitSha, r.ExitCode, r.Status, Json.Write(r.ToJson()), r.CreatedAt);
            _log.Info("hods", "build", (r.Kind == BuildKind.Test ? "test" : "build") + ".completed", c, new JObj { ["status"] = r.Status, ["exit_code"] = r.ExitCode, ["toolchain"] = r.Toolchain, ["duration_ms"] = r.DurationMs, ["total"] = r.Total, ["failed"] = r.Failed, ["commit_sha"] = r.CommitSha, ["reason"] = r.Reason });
        }

        /// <summary>Обнаружение установленных инструментов без их установки (ТЗ 15.1).</summary>
        public async Task<List<Toolchain>> ToolchainsAsync(OperationContext c)
        {
            var res = new List<Toolchain>();
            foreach (var t in new[] { "git --version", "dotnet --version", "msbuild -version -nologo", "java -version", "mvn -version", "gradle --version", "python --version", "python3 --version", "node --version", "npm --version", "cmake --version", "ninja --version", "powershell -NoProfile -Command $PSVersionTable.PSVersion.ToString()", "pwsh --version" })
            {
                var cmd = ToolCommand.Parse(t, 30); var path = ProcessEnvironment.Find(cmd.Executable, c.WorkspaceRoot); if (path == null) continue;
                var x = new Toolchain { Name = cmd.Executable, Path = path, CheckedAt = Time.Now(), Publisher = "подпись не найдена" };
                try { x.Publisher = System.Security.Cryptography.X509Certificates.X509Certificate.CreateFromSignedFile(path).Subject; } catch (System.Security.Cryptography.CryptographicException) { } catch (NotSupportedException) { } catch (ArgumentException) { }
                try { var r = await _tools.RunAsync(c, cmd, null, null, true).ConfigureAwait(false); x.Version = Regex.Match(r.Output, @"\d+(\.\d+)+[\w.\-]*").Value; } catch (InvalidOperationException e) { x.Version = "ошибка: " + e.Message; } catch (DeniedException e) { x.Version = "ошибка: " + e.Message; }
                res.Add(x);
            }
            return res;
        }
    }

    public static class DiagnosticParser
    {
        private static Regex X(string p) => new Regex(p, RegexOptions.Multiline | RegexOptions.CultureInvariant | RegexOptions.Compiled, TimeSpan.FromSeconds(5));
        private static readonly Regex Ms = X(@"^\s*(?<f>[^\s(][^(\r\n]*)\((?<l>\d+)(,(?<c>\d+))?[^)]*\)\s*:\s*(?<s>error|warning)\s+(?<k>[A-Z]+\d+)\s*:\s*(?<m>[^\r\n]+?)(\s\[[^\]]+\])?\r?$"),
            Gcc = X(@"^(?<f>(?:[A-Za-z]:)?[^:\r\n]+):(?<l>\d+):(?:(?<c>\d+):)?\s*(?:fatal )?(?<s>error|warning):\s*(?<m>[^\r\n]+)"),
            Py = X(@"^\s*File ""(?<f>[^""]+)"", line (?<l>\d+)"), PyE = X(@"^(?<k>[A-Za-z_][\w.]*(Error|Exception|Warning))(: (?<m>[^\r\n]*))?\r?$"),
            PyFail = X(@"^(?:FAIL|ERROR): (?<n>\S+)"), PtFail = X(@"^FAILED (?<n>[^\s(]\S*)"), NetFail = X(@"^\s*(?:Failed|Не пройден|Сбой)\s+(?<n>[\w.]+)\s*\["), TapFail = X(@"^\s*not ok \d+ - (?<n>[^\r\n]+)");

        public static List<Diagnostic> Parse(string o, string root)
        {
            var res = new List<Diagnostic>();
            string Rel(string f) { f = f.Trim().Replace('\\', '/'); var r = Path.GetFullPath(root).Replace('\\', '/') + "/"; return f.StartsWith(r, StringComparison.OrdinalIgnoreCase) ? f.Substring(r.Length) : f; }
            try
            {
                foreach (var rx in new[] { Ms, Gcc }) foreach (Match m in rx.Matches(o))
                    res.Add(new Diagnostic { File = Rel(m.Groups["f"].Value), Line = int.Parse(m.Groups["l"].Value), Column = m.Groups["c"].Success ? int.Parse(m.Groups["c"].Value) : 0, Severity = m.Groups["s"].Value, Code = m.Groups["k"].Success ? m.Groups["k"].Value : null, Message = m.Groups["m"].Value.Trim() });
                foreach (Match m in PyE.Matches(o))
                {
                    var f = Py.Matches(o.Substring(0, m.Index)).Cast<Match>().Reverse().TakeWhile(x => m.Index - x.Index < 4000).FirstOrDefault(x => { var r = Rel(x.Groups["f"].Value); return !Path.IsPathRooted(r); });
                    res.Add(new Diagnostic { File = f == null ? null : Rel(f.Groups["f"].Value), Line = f == null ? 0 : int.Parse(f.Groups["l"].Value), Code = m.Groups["k"].Value, Message = m.Groups["m"].Success ? m.Groups["m"].Value : "" });
                }
            }
            catch (RegexMatchTimeoutException) { }
            return res.GroupBy(d => d.ToString()).Select(g => g.First()).OrderBy(d => d.Severity == "error" ? 0 : 1).ToList();
        }

        public static void Tests(string o, BuildResult r)
        {
            int N(Match m, string g) => m.Groups[g].Success ? int.Parse(m.Groups[g].Value) : 0;
            foreach (var rx in new[] { PyFail, PtFail, NetFail, TapFail }) foreach (Match m in rx.Matches(o)) r.FailedTests.Add(m.Groups["n"].Value.Trim());
            r.FailedTests = r.FailedTests.Distinct().ToList();
            var u = Regex.Match(o, @"(?m)^Ran (\d+) tests? in"); // unittest
            if (u.Success) { r.Total = int.Parse(u.Groups[1].Value); var f = Regex.Match(o, @"FAILED \((?:failures=(?<f>\d+))?(?:, )?(?:errors=(?<e>\d+))?"); r.Failed = N(f, "f") + N(f, "e"); var s = Regex.Match(o, @"skipped=(?<s>\d+)"); r.SkippedTests = N(s, "s"); r.Passed = r.Total - r.Failed - r.SkippedTests; return; }
            var d = Regex.Matches(o, @"(?m)(?:Failed|Не пройдено|С ошибкой):\s*(?<f>\d+),\s*(?:Passed|Пройдено|Успешно):\s*(?<p>\d+),\s*(?:Skipped|Пропущено):\s*(?<s>\d+),\s*(?:Total|Всего):\s*(?<t>\d+)").Cast<Match>().ToList(); // dotnet test: по строке на сборку
            if (d.Count > 0) { r.Failed = d.Sum(m => N(m, "f")); r.Passed = d.Sum(m => N(m, "p")); r.SkippedTests = d.Sum(m => N(m, "s")); r.Total = d.Sum(m => N(m, "t")); return; }
            var t = Regex.Match(o, @"(?m)^# tests (?<t>\d+)[\s\S]*?^# pass (?<p>\d+)\s*^# fail (?<f>\d+)"); // node --test (tap)
            if (!t.Success) t = Regex.Match(o, @"(?m)^ℹ tests (?<t>\d+)[\s\S]*?^ℹ pass (?<p>\d+)\s*^ℹ fail (?<f>\d+)");
            if (t.Success) { r.Total = N(t, "t"); r.Passed = N(t, "p"); r.Failed = N(t, "f"); return; }
            var v = Regex.Match(o, @"Tests run: (?<t>\d+), Failures: (?<f>\d+), Errors: (?<e>\d+), Skipped: (?<s>\d+)(?![\s\S]*Tests run:)"); // Maven
            if (v.Success) { r.Total = N(v, "t"); r.Failed = N(v, "f") + N(v, "e"); r.SkippedTests = N(v, "s"); r.Passed = r.Total - r.Failed - r.SkippedTests; return; }
            var y = Regex.Match(o, @"(?m)^=*\s*(?:(?<f>\d+) failed)?(?:, )?(?:(?<p>\d+) passed)?.* in [\d.]+s"); // pytest
            if (y.Success && (y.Groups["f"].Success || y.Groups["p"].Success)) { r.Failed = N(y, "f"); r.Passed = N(y, "p"); r.Total = r.Failed + r.Passed; }
        }
    }
}
