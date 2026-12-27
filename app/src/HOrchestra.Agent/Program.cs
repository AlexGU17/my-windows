using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using HOrchestra.Core;

namespace HOrchestra.Agent
{
    /// <summary>
    /// Local Agent: отдельный процесс, который запускает ровно одну команду. Получает задание первой строкой stdin,
    /// отвечает строками JSON в stdout. Команда "cancel" или закрытие stdin (аварийное завершение Studio) останавливает всё дерево процессов.
    /// </summary>
    internal static class Program
    {
        private static readonly object Gate = new object();
        private static Stream _out;

        private static void Send(JObj o)
        {
            var b = Encoding.UTF8.GetBytes(Json.Write(o) + "\n");
            lock (Gate) { try { _out.Write(b, 0, b.Length); _out.Flush(); } catch (IOException) { } }
        }

        private static int Main()
        {
            _out = Console.OpenStandardOutput();
            var input = new StreamReader(Console.OpenStandardInput(), new UTF8Encoding(false, true));
            ProcessSpec spec;
            try { spec = ProcessSpec.From(Json.ParseObj(input.ReadLine() ?? "")); }
            catch (Exception e) { Send(new JObj { ["t"] = "error", ["message"] = "Некорректное задание: " + e.Message }); return 2; }

            IProcessTree tree;
            try { tree = Path.DirectorySeparatorChar == '\\' ? (IProcessTree)new JobTree(spec) : new DevTree(); }
            catch (Exception e) { Send(new JObj { ["t"] = "error", ["message"] = "Не удалось создать Job Object: " + e.Message }); return 3; }

            var sw = Stopwatch.StartNew(); Process p; Stream processOut, processErr; IDisposable processOwner; AppContainerProcess appContainer = null;
            try
            {
                if (Path.DirectorySeparatorChar == '\\')
                {
                    Send(new JObj { ["t"] = "stage", ["stage"] = "Agent entering AppContainer setup" });
                    appContainer = AppContainerProcess.Start(spec, stage =>
                        Send(new JObj { ["t"] = "stage", ["stage"] = stage }));
                    p = appContainer.Process; processOut = appContainer.StandardOutput; processErr = appContainer.StandardError; processOwner = appContainer;
                }
                else
                {
                    var psi = new ProcessStartInfo(spec.Executable, CommandLine.Join(spec.Args))
                        { WorkingDirectory = spec.WorkingDirectory, UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true };
                    psi.EnvironmentVariables.Clear();
                    foreach (var e in spec.Env) psi.EnvironmentVariables[e.Key] = e.Value;
                    p = Process.Start(psi); p.StandardInput.Close(); processOut = p.StandardOutput.BaseStream; processErr = p.StandardError.BaseStream; processOwner = p;
                }
            }
            catch (Exception e)
            {
                Send(new JObj { ["t"] = "error", ["message"] = "Не удалось безопасно запустить " + Path.GetFileName(spec.Executable) + ": " + e.Message });
                return 4;
            }
            using (processOwner)
            {
            Send(new JObj { ["t"] = "started", ["pid"] = p.Id, ["containment"] = appContainer == null ? tree.Name : "appcontainer+job-object",
                ["appcontainer_verified"] = appContainer != null && appContainer.AppContainerVerified,
                ["network_capability_granted"] = appContainer != null && appContainer.NetworkCapabilityGranted });

            bool cancelled = false; var stop = new ManualResetEventSlim();
            new Thread(() =>
            {
                string l; while ((l = input.ReadLine()) != null && l.Trim() != "cancel") { }
                cancelled = true; stop.Set();
            }) { IsBackground = true }.Start();

            int budget = spec.MaxOutputBytes; bool truncated = false;
            Thread Pump(Stream s, string kind)
            {
                var t = new Thread(() =>
                {
                    var buf = new byte[16384]; var line = new MemoryStream(); int n;
                    void Flush() { if (line.Length > 0) Send(new JObj { ["t"] = kind, ["d"] = Decode(line.ToArray()) }); line.SetLength(0); }
                    try
                    {
                        while ((n = s.Read(buf, 0, buf.Length)) > 0)
                        {
                            if (Interlocked.Add(ref budget, -n) < 0) { truncated = true; continue; }
                            for (int i = 0; i < n; i++) { line.WriteByte(buf[i]); if (buf[i] == '\n' || line.Length > 32768) Flush(); }
                        }
                    }
                    catch (IOException) { } catch (ObjectDisposedException) { }
                    Flush();
                }) { IsBackground = true };
                t.Start(); return t;
            }
            var a = Pump(processOut, "out"); var b = Pump(processErr, "err");

            bool timedOut = false;
            var limit = TimeSpan.FromSeconds(Math.Max(1, spec.TimeoutSeconds));
            bool WaitForExit(int milliseconds) => appContainer != null ? appContainer.WaitForExit(milliseconds) : p.WaitForExit(milliseconds);
            bool HasExited() => appContainer != null ? appContainer.HasExited : p.HasExited;
            int ExitCode() => appContainer != null ? appContainer.ExitCode : p.ExitCode;
            while (!WaitForExit(50))
            {
                if (sw.Elapsed > limit) timedOut = true;
                if (timedOut || stop.IsSet) { tree.KillAll(p); WaitForExit(5000); break; }
            }
            bool exited = HasExited(); int code = exited ? ExitCode() : -1;
            int orphans = tree.KillAll(p); // дочерние процессы не должны пережить команду
            a.Join(3000); b.Join(3000);
            Send(new JObj
            {
                ["t"] = "exit", ["code"] = code, ["exited"] = exited, ["timed_out"] = timedOut, ["cancelled"] = cancelled && !timedOut, ["duration_ms"] = sw.ElapsedMilliseconds,
                ["orphans_killed"] = orphans, ["alive"] = tree.Alive(p), ["truncated"] = truncated,
                ["containment"] = appContainer == null ? tree.Name : "appcontainer+job-object",
                ["appcontainer_verified"] = appContainer != null && appContainer.AppContainerVerified,
                ["network_capability_granted"] = appContainer != null && appContainer.NetworkCapabilityGranted
            });
            }
            return 0;
        }

        private static string Decode(byte[] b)
        {
            try { return new UTF8Encoding(false, true).GetString(b); }
            catch (DecoderFallbackException)
            {
                try { return Encoding.GetEncoding(CultureInfo.CurrentCulture.TextInfo.OEMCodePage).GetString(b); } catch (Exception) { return Encoding.UTF8.GetString(b); }
            }
        }
    }

    internal interface IProcessTree { string Name { get; } int KillAll(Process root); int Alive(Process root); }

    /// <summary>
    /// Агент сам входит в Job Object до запуска команды, поэтому потомки попадают в него с первой инструкции.
    /// KILL_ON_JOB_CLOSE гарантирует остановку дерева, даже если агент аварийно завершён.
    /// </summary>
    internal sealed class JobTree : IProcessTree
    {
        private readonly IntPtr _job; private readonly int _self = Process.GetCurrentProcess().Id;
        public string Name => "job-object";

        public JobTree(ProcessSpec s)
        {
            _job = CreateJobObject(IntPtr.Zero, null);
            if (_job == IntPtr.Zero) throw new System.ComponentModel.Win32Exception();
            var i = new ExtLimit();
            i.Basic.LimitFlags = 0x2000 | 0x8 | 0x200 | 0x400; // KILL_ON_JOB_CLOSE | ACTIVE_PROCESS | JOB_MEMORY | DIE_ON_UNHANDLED_EXCEPTION
            i.Basic.ActiveProcessLimit = (uint)Math.Max(2, s.MaxProcesses + 1);
            i.JobMemoryLimit = new UIntPtr((ulong)Math.Max(64, s.MaxMemoryMb) * 1024 * 1024);
            if (!SetInformationJobObject(_job, 9, ref i, Marshal.SizeOf(typeof(ExtLimit)))) throw new System.ComponentModel.Win32Exception();
            var ui = 0xFFu; // запрет доступа к буферу обмена, рабочему столу, параметрам системы и завершению сеанса
            SetInformationJobObject(_job, 4, ref ui, 4);
            if (!AssignProcessToJobObject(_job, GetCurrentProcess())) throw new System.ComponentModel.Win32Exception();
        }

        private List<int> Members()
        {
            int cap = 1024, size = 8 + cap * IntPtr.Size; var p = Marshal.AllocHGlobal(size);
            try
            {
                if (!QueryInformationJobObject(_job, 3, p, size, IntPtr.Zero)) return new List<int>();
                int n = Marshal.ReadInt32(p, 4);
                return Enumerable.Range(0, n).Select(i => (int)Marshal.ReadIntPtr(p, 8 + i * IntPtr.Size).ToInt64()).Where(x => x != _self).ToList();
            }
            finally { Marshal.FreeHGlobal(p); }
        }

        public int KillAll(Process root)
        {
            var killed = new HashSet<int>();
            for (int i = 0; i < 100; i++)
            {
                var m = Members(); if (m.Count == 0) break;
                foreach (var id in m)
                    try { using (var x = Process.GetProcessById(id)) { x.Kill(); killed.Add(id); } } catch (ArgumentException) { } catch (InvalidOperationException) { } catch (System.ComponentModel.Win32Exception) { }
                Thread.Sleep(20);
            }
            return killed.Count;
        }

        public int Alive(Process root) => Members().Count;

        [StructLayout(LayoutKind.Sequential)] private struct BasicLimit { public long PerProcessUserTime, PerJobUserTime; public uint LimitFlags; public UIntPtr MinWs, MaxWs; public uint ActiveProcessLimit; public UIntPtr Affinity; public uint PriorityClass, SchedulingClass; }
        [StructLayout(LayoutKind.Sequential)] private struct Io { public ulong A, B, C, D, E, F; }
        [StructLayout(LayoutKind.Sequential)] private struct ExtLimit { public BasicLimit Basic; public Io IoInfo; public UIntPtr ProcessMemoryLimit, JobMemoryLimit, PeakProcess, PeakJob; }
        [DllImport("kernel32", SetLastError = true, CharSet = CharSet.Unicode), DefaultDllImportSearchPaths(DllImportSearchPath.System32)] private static extern IntPtr CreateJobObject(IntPtr sa, string name);
        [DllImport("kernel32", SetLastError = true), DefaultDllImportSearchPaths(DllImportSearchPath.System32)] private static extern bool SetInformationJobObject(IntPtr job, int cls, ref ExtLimit info, int len);
        [DllImport("kernel32", SetLastError = true), DefaultDllImportSearchPaths(DllImportSearchPath.System32)] private static extern bool SetInformationJobObject(IntPtr job, int cls, ref uint info, int len);
        [DllImport("kernel32", SetLastError = true), DefaultDllImportSearchPaths(DllImportSearchPath.System32)] private static extern bool QueryInformationJobObject(IntPtr job, int cls, IntPtr info, int len, IntPtr ret);
        [DllImport("kernel32", SetLastError = true), DefaultDllImportSearchPaths(DllImportSearchPath.System32)] private static extern bool AssignProcessToJobObject(IntPtr job, IntPtr proc);
        [DllImport("kernel32"), DefaultDllImportSearchPaths(DllImportSearchPath.System32)] private static extern IntPtr GetCurrentProcess();
    }

    /// <summary>Замена для среды разработки без Windows. В поставку сценарий не входит.</summary>
    internal sealed class DevTree : IProcessTree
    {
        private readonly int _self = Process.GetCurrentProcess().Id;
        public string Name => "dev-proc-scan";
        private List<int> Descendants()
        {
            var parent = new Dictionary<int, int>();
            foreach (var d in Directory.GetDirectories("/proc"))
                if (int.TryParse(Path.GetFileName(d), out var pid))
                    try { var s = File.ReadAllText(d + "/stat"); var f = s.Substring(s.LastIndexOf(')') + 2).Split(' '); if (f[0] != "Z") parent[pid] = int.Parse(f[1]); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            var res = new List<int>(); var q = new Queue<int>(); q.Enqueue(_self);
            while (q.Count > 0) { var x = q.Dequeue(); foreach (var k in parent.Where(e => e.Value == x).Select(e => e.Key)) { res.Add(k); q.Enqueue(k); } }
            return res;
        }
        public int KillAll(Process root)
        {
            int n = 0;
            foreach (var id in Descendants()) try { Process.GetProcessById(id).Kill(); n++; } catch (Exception) { }
            return n;
        }
        public int Alive(Process root) => Descendants().Count;
    }
}
