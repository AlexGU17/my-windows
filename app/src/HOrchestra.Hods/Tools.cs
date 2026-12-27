using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using HOrchestra.Core;

namespace HOrchestra.Hods
{
    public sealed class ToolCommand
    {
        public string Executable; public List<string> Args = new List<string>(); public string WorkingDirectory = "";
        public int TimeoutSeconds = 600; public bool Network;
        public Dictionary<string, string> Env;
        public override string ToString() => CommandLine.Join(new[] { Executable }.Concat(Args));
        public static ToolCommand Parse(string line, int timeout = 600)
        {
            var a = CommandLine.Split(line); if (a.Count == 0) throw new FormatException("Пустая команда");
            return new ToolCommand { Executable = a[0], Args = a.Skip(1).ToList(), TimeoutSeconds = timeout };
        }
    }

    public sealed class ToolResult
    {
        public string RunId, Stdout = "", Stderr = "", StdoutFile, StderrFile, Containment;
        /// <summary>null — процесс не завершился сам.</summary>
        public int? ExitCode; public bool TimedOut, Cancelled, Truncated, AppContainerVerified, NetworkCapabilityGranted; public long DurationMs; public int Alive, OrphansKilled;
        public List<string> ChangedFiles = new List<string>();
        public bool Ok => ExitCode == 0 && !TimedOut && !Cancelled;
        public string State => Cancelled ? "CANCELLED" : TimedOut ? "TIMEOUT" : ExitCode == null ? "FAILED" : "EXITED";
        public string Output => Stdout + (Stderr.Length > 0 ? "\n" + Stderr : "");
    }

    /// <summary>Классификация команд (ТЗ 13.5) до проверки прав.</summary>
    public static class CommandPolicy
    {
        private static readonly HashSet<string> System_ = S("reg regedit regsvr32 sc schtasks bcdedit netsh shutdown format diskpart dism wusa msiexec winget choco scoop takeown icacls cacls net net1 wmic vssadmin wevtutil bitsadmin certutil mshta rundll32 runas powercfg setx cipher fsutil mklink at");
        private static readonly HashSet<string> Interpreters = S("powershell pwsh cmd bash sh wsl cscript wscript python python3 py node perl ruby php");
        private static readonly HashSet<string> Net = S("curl wget ssh scp sftp ftp telnet nc ncat gh glab");
        private static HashSet<string> S(string s) => new HashSet<string>(s.Split(' '), StringComparer.OrdinalIgnoreCase);
        private static readonly Regex Danger = new Regex(@"(?i)(\biex\b|invoke-expression|downloadstring|downloadfile|frombase64string|set-executionpolicy|add-mppreference|start-process.*-verb\s+runas|new-service|set-itemproperty\s+hk|remove-item\s+.*[a-z]:\\\s*(-|$)|rm\s+-rf\s+/)", RegexOptions.CultureInvariant);

        public static string Name(string exe)
        {
            var n = exe.Substring(exe.LastIndexOfAny(new[] { '/', '\\' }) + 1);
            return Regex.Replace(n, @"(?i)\.(exe|cmd|bat|com)\z", "").ToLowerInvariant();
        }

        public static ActionKind Classify(ToolCommand c, out string deny)
        {
            deny = null; var n = Name(c.Executable); var a = c.Args; var first = (a.FirstOrDefault(x => !x.StartsWith("-")) ?? "").ToLowerInvariant();
            if (new[] { c.Executable }.Concat(a).Any(x => x.Any(ch => ch < 32 && ch != '\t' && ch != '\n' && ch != '\r'))) { deny = "Управляющие символы в аргументах"; return ActionKind.Shell; }
            if ((n == "powershell" || n == "pwsh") && a.Any(IsEncoded)) { deny = "Закодированные команды PowerShell запрещены: их содержимое нельзя проверить"; return ActionKind.Shell; }
            if (Interpreters.Contains(n) && Danger.IsMatch(string.Join(" ", a))) { deny = "Команда загружает и выполняет код либо меняет защиту системы"; return ActionKind.SystemChange; }
            if (System_.Contains(n)) return ActionKind.SystemChange;
            if (n == "git")
            {
                if (first == "push" || first == "merge" || first == "tag" || first == "rebase") return ActionKind.GitPublish;
                if (first == "commit") return ActionKind.GitCommit;
                if (first == "clone" || first == "fetch" || first == "pull" || first == "remote" || first == "submodule" || first == "ls-remote") return ActionKind.ProcessNetwork;
            }
            if (c.Network || Net.Contains(n)) return ActionKind.ProcessNetwork;
            if ((n == "npm" || n == "pnpm" || n == "yarn" || n == "pip" || n == "pip3" || n == "npx") && first != "test" && first != "run" && first != "list" && first != "start") return ActionKind.ProcessNetwork;
            if (n == "dotnet" && (first == "restore" || first == "add" || first == "tool" || first == "nuget" || first == "workload")) return ActionKind.ProcessNetwork;
            return ActionKind.Shell;
        }

        // PowerShell принимает любое сокращение -EncodedCommand и несколько видов тире.
        private static bool IsEncoded(string x)
        {
            if (x.Length < 2 || "-/–—―".IndexOf(x[0]) < 0) return false;
            var s = x.Substring(1).Split(':')[0].ToLowerInvariant();
            return s == "ec" || "encodedcommand".StartsWith(s, StringComparison.Ordinal);
        }

        /// <summary>Совпадение с заранее разрешённым префиксом. Одно имя интерпретатора разрешить нельзя: это разрешило бы любой код.</summary>
        public static bool Allowed(ToolCommand c, IEnumerable<string> allow)
        {
            var cmd = new[] { Name(c.Executable) }.Concat(c.Args).ToList();
            foreach (var rule in allow)
            {
                List<string> r; try { r = CommandLine.Split(rule); } catch (FormatException) { continue; }
                if (r.Count == 0 || r.Count > cmd.Count || r.Count == 1 && Interpreters.Contains(Name(r[0]))) continue;
                if (Name(r[0]) == cmd[0] && r.Skip(1).Select((x, i) => x.Equals(cmd[i + 1], StringComparison.OrdinalIgnoreCase)).All(x => x)) return true;
            }
            return false;
        }
    }

    public sealed class RunningProcess { public string RunId, Command, OperationId, TaskId, AgentId; public int Pid; public DateTime Started = DateTime.UtcNow; internal CancellationTokenSource Cts; }

    /// <summary>Граница инструментов: классификация → права → hooks → Local Agent → сверка файлов → журнал.</summary>
    public sealed class ToolBroker
    {
        private readonly Database _db; private readonly LogManager _log; private readonly PermissionManager _perm; private readonly HookEngine _hooks; private readonly CheckpointManager _cps; private readonly AppPaths _paths; private readonly string _agent;
        private readonly ConcurrentDictionary<string, RunningProcess> _running = new ConcurrentDictionary<string, RunningProcess>();

        public ToolBroker(Database db, LogManager log, PermissionManager perm, HookEngine hooks, CheckpointManager cps, AppPaths paths, string agentPath = null)
        { _db = db; _log = log; _perm = perm; _hooks = hooks; _cps = cps; _paths = paths; _agent = agentPath ?? Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "HOrchestra.Agent.exe"); }

        public ICollection<RunningProcess> Running => _running.Values;
        public bool Cancel(string runId) { if (!_running.TryGetValue(runId, out var r)) return false; try { r.Cts.Cancel(); return true; } catch (ObjectDisposedException) { return false; } }

        /// <param name="internalRead">Только для собственных команд чтения приложения (git status и т. п.) — не для команд агентов.</param>
        public async Task<ToolResult> RunAsync(OperationContext c, ToolCommand cmd, ProjectPolicy policy = null, Action<string, bool> onOutput = null, bool internalRead = false)
        {
            var guard = new WorkspaceGuard(c.WorkspaceRoot);
            var cwd = string.IsNullOrEmpty(cmd.WorkingDirectory) || cmd.WorkingDirectory == "." ? guard.Root : guard.Resolve(cmd.WorkingDirectory);
            var kind = CommandPolicy.Classify(cmd, out var deny);
            if (deny != null) { _perm.Deny(c, kind, cmd.ToString(), deny); throw new DeniedException(deny); }
            string exe; bool local = cmd.Executable.IndexOfAny(new[] { '/', '\\' }) >= 0 && !Path.IsPathRooted(cmd.Executable);
            if (local) { exe = guard.Resolve(cmd.Executable); if (!File.Exists(exe)) exe = null; } else exe = ProcessEnvironment.Find(cmd.Executable, guard.Root);
            if (exe == null) throw new FileNotFoundException("Программа не найдена: " + cmd.Executable);
            if (Regex.IsMatch(exe, @"(?i)\.(cmd|bat)\z") && cmd.Args.Any(a => a.IndexOfAny(new[] { '&', '|', '<', '>', '^', '%', '!', '"', '\n', '\r' }) >= 0))
            { const string m = "Метасимволы cmd.exe в аргументах пакетного файла запрещены"; _perm.Deny(c, kind, cmd.ToString(), m); throw new DeniedException(m); }

            if (!internalRead)
            {
                bool pre = kind == ActionKind.Shell && policy != null && CommandPolicy.Allowed(cmd, policy.AllowedCommands);
                await _perm.DemandAsync(c, kind, cmd.ToString(), pre, kind == ActionKind.Shell ? "обычный" : "высокий", "Каталог: " + cwd).ConfigureAwait(false);
                var h = await _hooks.FireAsync(c, "before.command", new JObj { ["command"] = cmd.ToString(), ["cwd"] = cwd, ["root"] = guard.Root }).ConfigureAwait(false);
                if (h.Blocked) { _perm.Deny(c, kind, cmd.ToString(), h.Reason); throw new DeniedException("Команда остановлена hook «" + h.HookId + "»: " + h.Reason); }
            }
            var before = internalRead ? null : _cps.Snapshot(guard.Root, false);
            var networkAccess = cmd.Network || kind == ActionKind.ProcessNetwork || kind == ActionKind.GitPublish;
            var spec = new ProcessSpec { Executable = exe, Args = cmd.Args, WorkingDirectory = cwd, SandboxRoot = guard.Root, Network = networkAccess, TimeoutSeconds = cmd.TimeoutSeconds, Env = ProcessEnvironment.Build(networkAccess, cmd.Env) };
            if (!internalRead)
            {
                _db.Exec("INSERT INTO process_runs(process_run_id,operation_id,task_id,agent_id,executable,args,working_directory,state,created_at) VALUES(?,?,?,?,?,?,?,?,?)", spec.RunId, c.OperationId, c.TaskId, c.AgentId, exe, Sanitizer.Redact(CommandLine.Join(cmd.Args)), cwd, "RUNNING", Time.Now());
                _log.Audit("tool.started", c, new JObj { ["process_run_id"] = spec.RunId, ["command"] = cmd.ToString(), ["permission_scope"] = c.Mode.ToString() });
            }
            ToolResult r;
            using (var cts = CancellationTokenSource.CreateLinkedTokenSource(c.Token))
            {
                var info = new RunningProcess { RunId = spec.RunId, Command = Sanitizer.Redact(cmd.ToString()), OperationId = c.OperationId, TaskId = c.TaskId, AgentId = c.AgentId, Cts = cts };
                _running[spec.RunId] = info;
                try { r = await Task.Run(() => Launch(spec, info, onOutput, cts.Token)).ConfigureAwait(false); }
                catch (Exception) when (!internalRead) { _db.Exec("UPDATE process_runs SET state='FAILED' WHERE process_run_id=?", spec.RunId); throw; }
                finally { _running.TryRemove(spec.RunId, out _); }
            }
            if (internalRead) return r;
            var dir = Path.Combine(_paths.Artifacts, spec.RunId); Directory.CreateDirectory(dir);
            r.StdoutFile = Path.Combine(dir, "stdout.txt"); r.StderrFile = Path.Combine(dir, "stderr.txt");
            r.Stdout = Sanitizer.Redact(r.Stdout); r.Stderr = Sanitizer.Redact(r.Stderr);
            File.WriteAllText(r.StdoutFile, r.Stdout); File.WriteAllText(r.StderrFile, r.Stderr);
            r.ChangedFiles = _cps.Reconcile(c, "command:" + spec.RunId, before);
            _db.Exec("UPDATE process_runs SET state=?,exit_code=?,duration_ms=?,stdout_ref=?,stderr_ref=? WHERE process_run_id=?", r.State, r.ExitCode, r.DurationMs, r.StdoutFile, r.StderrFile, spec.RunId);
            _log.Audit("tool.completed", c, new JObj { ["process_run_id"] = spec.RunId, ["exit_code"] = r.ExitCode, ["status"] = r.State, ["duration_ms"] = r.DurationMs, ["alive"] = r.Alive, ["containment"] = r.Containment, ["changed_files"] = r.ChangedFiles.Count });
            await _hooks.FireAsync(c, "after.command", new JObj { ["process_run_id"] = spec.RunId, ["exit_code"] = r.ExitCode, ["root"] = guard.Root }).ConfigureAwait(false);
            return r;
        }

        private ToolResult Launch(ProcessSpec spec, RunningProcess info, Action<string, bool> onOutput, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (!File.Exists(_agent)) throw new FileNotFoundException("Не найден Local Agent: " + _agent);
            bool win = Path.DirectorySeparatorChar == '\\';
            var psi = new ProcessStartInfo(win ? _agent : "mono", win ? "" : CommandLine.Quote(_agent)) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true, StandardOutputEncoding = new UTF8Encoding(false, true) };
            var launchWatch = Stopwatch.StartNew();
            var r = new ToolResult { RunId = spec.RunId }; var so = new StringBuilder(); var se = new StringBuilder(); string error = null; bool exit = false; bool watchdogExpired = false;
            using (var p = Process.Start(psi))
            {
                var input = p.StandardInput.BaseStream; var line = new UTF8Encoding(false).GetBytes(Json.Write(spec.ToJson()) + "\n");
                input.Write(line, 0, line.Length); input.Flush();

                // Agent starts the requested tool only after AppContainer setup completes.
                // Its internal command timeout cannot protect this setup phase. Bound the
                // entire broker/Agent exchange externally; killing Agent closes its Job
                // Object handle, which applies KILL_ON_JOB_CLOSE to its complete process tree.
                var watchdogSeconds = Math.Max(30, Math.Min(900, spec.TimeoutSeconds + 45));
                using (var watchdog = new Timer(_ =>
                {
                    try
                    {
                        if (!p.HasExited)
                        {
                            watchdogExpired = true;
                            p.Kill();
                        }
                    }
                    catch (InvalidOperationException) { }
                    catch (System.ComponentModel.Win32Exception) { }
                    catch (NotSupportedException) { }
                }, null, TimeSpan.FromSeconds(watchdogSeconds), Timeout.InfiniteTimeSpan))
                using (token.Register(() =>
                {
                    try
                    {
                        var b = Encoding.ASCII.GetBytes("cancel\n");
                        input.Write(b, 0, b.Length); input.Flush();
                    }
                    catch (IOException) { }
                    catch (ObjectDisposedException) { }
                    // If Local Agent is blocked before starting its stdin reader (for
                    // example during ACL setup), cancellation must still terminate the
                    // broker process and close its Job Object.
                    try { if (!p.HasExited) p.Kill(); }
                    catch (InvalidOperationException) { }
                    catch (System.ComponentModel.Win32Exception) { }
                    catch (NotSupportedException) { }
                }))
                {
                    string l;
                    while ((l = p.StandardOutput.ReadLine()) != null)
                    {
                        if (!Json.TryParseObj(l, out var j)) continue;
                        switch (j.Str("t"))
                        {
                            case "stage":
                                Out(onOutput, "[AppContainer stage] " + j.Str("stage") + "\n", true);
                                break;
                            case "started":
                                info.Pid = j.Int("pid");
                                r.Containment = j.Str("containment");
                                r.AppContainerVerified = j.Bool("appcontainer_verified");
                                r.NetworkCapabilityGranted = j.Bool("network_capability_granted");
                                break;
                            case "out": so.Append(j.Str("d")); Out(onOutput, j.Str("d"), false); break;
                            case "err": se.Append(j.Str("d")); Out(onOutput, j.Str("d"), true); break;
                            case "error": error = j.Str("message"); break;
                            case "exit":
                                exit = true; r.TimedOut = j.Bool("timed_out"); r.Cancelled = j.Bool("cancelled"); r.Truncated = j.Bool("truncated"); r.DurationMs = j.Long("duration_ms"); r.Alive = j.Int("alive"); r.OrphansKilled = j.Int("orphans_killed"); r.Containment = j.Str("containment");
                                r.AppContainerVerified = j.Bool("appcontainer_verified");
                                r.NetworkCapabilityGranted = j.Bool("network_capability_granted");
                                if (j.Bool("exited") && !r.TimedOut && !r.Cancelled) r.ExitCode = j.Int("code"); break;
                        }
                    }
                }
                try { input.Dispose(); } catch (IOException) { }
                if (!p.WaitForExit(10000)) p.Kill();
            }
            if (error != null) throw new InvalidOperationException(error);
            if (!exit && (watchdogExpired || token.IsCancellationRequested))
            {
                r.TimedOut = watchdogExpired;
                r.Cancelled = token.IsCancellationRequested;
                r.DurationMs = launchWatch.ElapsedMilliseconds;
                r.Stderr = watchdogExpired
                    ? "Local Agent watchdog terminated a process blocked during AppContainer setup after " + launchWatch.ElapsedMilliseconds + " ms."
                    : "Local Agent was terminated while cancellation was pending.";
                return r;
            }
            if (!exit) throw new InvalidOperationException("Local Agent завершился без отчёта; результат команды неизвестен");
            r.Stdout = so.ToString(); r.Stderr = se.ToString(); r.DurationMs = r.DurationMs > 0 ? r.DurationMs : launchWatch.ElapsedMilliseconds;
            return r;
        }

        private static void Out(Action<string, bool> f, string s, bool err) { if (f != null) try { f(Sanitizer.Redact(s), err); } catch (Exception) { /* ошибка отображения не влияет на процесс */ } }

        /// <summary>BG-02: после перезапуска процессы, числившиеся активными, признаются прерванными, а не завершёнными.</summary>
        public int RecoverInterrupted() => _db.Exec("UPDATE process_runs SET state='INTERRUPTED' WHERE state='RUNNING'");
    }

    public sealed class GitStatus { public string Branch; public List<KeyValuePair<string, string>> Changes = new List<KeyValuePair<string, string>>(); public bool Clean => Changes.Count == 0; }

    /// <summary>Локальный Git через CLI. Настройки репозитория, способные запускать программы, отключаются: репозиторий — недоверенный ввод.</summary>
    public sealed class GitService
    {
        private static readonly string[] Safe = { "--no-pager", "-c", "core.fsmonitor=false", "-c", "core.quotepath=false", "-c", "color.ui=false" };
        private readonly ToolBroker _tools; private readonly PermissionManager _perm; private readonly HookEngine _hooks; private readonly LogManager _log;
        public GitService(ToolBroker t, PermissionManager p, HookEngine h, LogManager l) { _tools = t; _perm = p; _hooks = h; _log = l; }

        public static bool IsRepo(string root) => Directory.Exists(Path.Combine(root, ".git")) || File.Exists(Path.Combine(root, ".git"));

        private async Task<string> Read(OperationContext c, params string[] args)
        {
            var r = await _tools.RunAsync(c, new ToolCommand { Executable = "git", Args = Safe.Concat(args).ToList(), TimeoutSeconds = 60 }, null, null, true).ConfigureAwait(false);
            if (!r.Ok) throw new InvalidOperationException("git " + args[0] + ": " + (r.Stderr.Trim().Length > 0 ? Sanitizer.Redact(r.Stderr.Trim()) : r.State));
            return r.Stdout;
        }

        public async Task<GitStatus> StatusAsync(OperationContext c)
        {
            var s = new GitStatus { Branch = GitHead.Branch(c.WorkspaceRoot) };
            var parts = (await Read(c, "status", "--porcelain=v1", "-z", "--untracked-files=all").ConfigureAwait(false)).Split('\0');
            for (int i = 0; i < parts.Length; i++)
            {
                if (parts[i].Length < 4) continue;
                s.Changes.Add(new KeyValuePair<string, string>(parts[i].Substring(0, 2), parts[i].Substring(3)));
                if (parts[i][0] == 'R' || parts[i][0] == 'C') i++;
            }
            return s;
        }

        public Task<string> DiffAsync(OperationContext c, bool staged = false) => staged ? Read(c, "diff", "--no-ext-diff", "--no-textconv", "--cached") : Read(c, "diff", "--no-ext-diff", "--no-textconv");
        public Task<string> LogAsync(OperationContext c, int n = 30) => Read(c, "log", "--no-ext-diff", "--no-textconv", "-n", n.ToString(), "--date=short", "--pretty=format:%h  %ad  %an  %s");
        public async Task<List<string>> BranchesAsync(OperationContext c) => (await Read(c, "branch", "--list", "--format=%(refname:short)").ConfigureAwait(false)).Split('\n').Select(x => x.Trim()).Where(x => x.Length > 0).ToList();
        public Task InitAsync(OperationContext c) => Write(c, ActionKind.Shell, "Создать репозиторий Git", "init", "--quiet");

        /// <summary>Commit только перечисленных файлов. Для main/master подтверждение помечается повышенным риском (GIT-02).</summary>
        public async Task<string> CommitAsync(OperationContext c, IReadOnlyList<string> files, string message)
        {
            if (files.Count == 0) throw new ArgumentException("Не выбраны файлы для commit");
            if (string.IsNullOrWhiteSpace(message)) throw new ArgumentException("Пустое сообщение commit");
            var guard = new WorkspaceGuard(c.WorkspaceRoot); var rel = files.Select(guard.Normalize).ToList();
            foreach (var f in rel)
            {
                if (WorkspaceGuard.IsSecretFile(f)) throw new DeniedException("Файл похож на секрет и не будет добавлен в commit: " + f);
                var full = guard.Resolve(f); if (File.Exists(full) && new FileInfo(full).Length < 2000000) { var t = TextFile.Load(full); if (t != null && Sanitizer.Scan(t.Text).Count > 0) throw new DeniedException("В файле найден секрет, commit остановлен: " + f); }
            }
            var branch = GitHead.Branch(c.WorkspaceRoot); bool main = branch == "main" || branch == "master";
            await _perm.DemandAsync(c, ActionKind.GitCommit, "ветка " + branch + ", файлов: " + rel.Count, false, main ? "высокий: основная ветка" : "обычный", message + "\n\n" + string.Join("\n", rel)).ConfigureAwait(false);
            var h = await _hooks.FireAsync(c, "before.git.commit", new JObj { ["branch"] = branch, ["root"] = guard.Root }).ConfigureAwait(false);
            if (h.Blocked) throw new DeniedException("Commit остановлен: " + h.Reason);
            await Read(c, new[] { "add", "--" }.Concat(rel).ToArray()).ConfigureAwait(false);
            await Read(c, new[] { "commit", "--quiet", "-m", message, "--" }.Concat(rel).ToArray()).ConfigureAwait(false);
            var sha = GitHead.Read(c.WorkspaceRoot);
            _log.Audit("git.operation", c, new JObj { ["type"] = "commit", ["branch"] = branch, ["commit_sha"] = sha, ["files"] = rel });
            return sha;
        }

        /// <summary>Push всегда требует отдельного подтверждения; --force не поддерживается.</summary>
        public Task PushAsync(OperationContext c, string remote, string branch)
        {
            if (!Regex.IsMatch(remote, @"\A[A-Za-z0-9_][\w.\-]*\z") || !Regex.IsMatch(branch, @"\A[A-Za-z0-9_][\w./\-]*\z")) throw new ArgumentException("Недопустимое имя удалённого репозитория или ветки");
            return Write(c, ActionKind.GitPublish, "Отправить ветку " + branch + " в " + remote, "push", remote, branch);
        }

        private async Task Write(OperationContext c, ActionKind kind, string title, params string[] args)
        {
            if (kind == ActionKind.GitPublish) { var h = await _hooks.FireAsync(c, "before.git.push", new JObj { ["command"] = string.Join(" ", args) }).ConfigureAwait(false); if (h.Blocked) throw new DeniedException("Push остановлен: " + h.Reason); }
            var r = await _tools.RunAsync(c, new ToolCommand { Executable = "git", Args = args.ToList(), TimeoutSeconds = 300, Network = kind == ActionKind.GitPublish }).ConfigureAwait(false);
            _log.Audit("git.operation", c, new JObj { ["type"] = args[0], ["exit_code"] = r.ExitCode, ["branch"] = GitHead.Branch(c.WorkspaceRoot) });
            if (!r.Ok) throw new InvalidOperationException(title + ": " + r.Output.Trim());
        }
    }
}
