using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using HOrchestra.Core;

namespace HOrchestra.Tests
{
    [AttributeUsage(AttributeTargets.Method)]
    public sealed class CaseAttribute : Attribute { public string Ids, Title; public CaseAttribute(string ids, string title) { Ids = ids; Title = title; } }
    public sealed class SkipException : Exception { public SkipException(string m) : base(m) { } }

    public static class Check
    {
        public static void True(bool v, string m) { if (!v) throw new Exception(m); }
        public static void Eq<T>(T expected, T actual, string m = "") { if (!EqualityComparer<T>.Default.Equals(expected, actual)) throw new Exception(m + " ожидалось «" + expected + "», получено «" + actual + "»"); }
        public static T Throws<T>(Action a, string m) where T : Exception { try { a(); } catch (T e) { return e; } catch (AggregateException e) when (e.InnerException is T) { return (T)e.InnerException; } throw new Exception("Ожидалось исключение " + typeof(T).Name + ": " + m); }
    }

    public static class Runner
    {
        public static readonly bool Windows = Path.DirectorySeparatorChar == '\\';

        /// <summary>HOrchestra.Tests.exe [фильтр] [--report каталог]. Код завершения — число проваленных тестов.</summary>
        public static int Main(string[] args)
        {
            Console.OutputEncoding = new UTF8Encoding(false);
            var filter = args.FirstOrDefault(a => !a.StartsWith("--") && (Array.IndexOf(args, a) == 0 || args[Array.IndexOf(args, a) - 1] != "--report")); int ri = Array.IndexOf(args, "--report"); var dir = ri >= 0 ? args[ri + 1] : null;
            var cases = Assembly.GetExecutingAssembly().GetTypes().SelectMany(t => t.GetMethods(BindingFlags.Static | BindingFlags.Public)).Select(m => new { m, a = m.GetCustomAttribute<CaseAttribute>() }).Where(x => x.a != null && (filter == null || x.a.Ids.Contains(filter) || x.m.Name.Contains(filter))).OrderBy(x => x.m.DeclaringType.Name).ThenBy(x => x.m.MetadataToken).ToList();
            var xml = new StringBuilder(); var rows = new List<object>(); int fail = 0, skip = 0;
            foreach (var x in cases)
            {
                var sw = Stopwatch.StartNew(); string state = "PASS", msg = null;
                try { var t = Task.Run(() => { var r = x.m.Invoke(null, null); (r as Task)?.GetAwaiter().GetResult(); }); if (!t.Wait(TimeSpan.FromSeconds(180))) throw new TimeoutException("Тест не завершился за 180 с"); }
                catch (Exception e) { while ((e is AggregateException || e is TargetInvocationException) && e.InnerException != null) e = e.InnerException; msg = e is SkipException ? e.Message : e.ToString(); state = e is SkipException ? "NOT TESTED" : "FAIL"; }
                if (state == "FAIL") fail++; if (state == "NOT TESTED") skip++;
                Console.WriteLine(state.PadRight(10) + " " + x.a.Ids.PadRight(22) + " " + x.a.Title + " (" + sw.ElapsedMilliseconds + " мс)" + (msg == null ? "" : "\n           " + msg));
                rows.Add(new JObj { ["test"] = x.m.DeclaringType.Name + "." + x.m.Name, ["criteria"] = x.a.Ids, ["title"] = x.a.Title, ["status"] = state, ["duration_ms"] = sw.ElapsedMilliseconds, ["message"] = msg });
                xml.Append("<testcase classname=\"" + x.m.DeclaringType.Name + "\" name=\"" + SecurityElement.Escape(x.a.Ids + " " + x.a.Title) + "\" time=\"" + (sw.ElapsedMilliseconds / 1000.0).ToString("0.000", System.Globalization.CultureInfo.InvariantCulture) + "\">" + (state == "FAIL" ? "<failure>" + SecurityElement.Escape(msg) + "</failure>" : state == "NOT TESTED" ? "<skipped message=\"" + SecurityElement.Escape(msg) + "\"/>" : "") + "</testcase>\n");
            }
            Console.WriteLine("\nВсего: " + cases.Count + ", пройдено: " + (cases.Count - fail - skip) + ", не пройдено: " + fail + ", NOT TESTED: " + skip);
            if (dir != null)
            {
                Directory.CreateDirectory(dir); File.WriteAllText(Path.Combine(dir, "junit.xml"), "<?xml version=\"1.0\" encoding=\"utf-8\"?>\n<testsuite name=\"HOrchestra\" tests=\"" + cases.Count + "\" failures=\"" + fail + "\" skipped=\"" + skip + "\">\n" + xml + "</testsuite>\n");
                File.WriteAllText(Path.Combine(dir, "acceptance.json"), Json.Write(new JObj { ["commit_sha"] = Environment.GetEnvironmentVariable("GITHUB_SHA"), ["run_id"] = Environment.GetEnvironmentVariable("GITHUB_RUN_ID"), ["app_version"] = Hods.StudioHost.Version, ["os"] = Environment.OSVersion.VersionString, ["runtime"] = Environment.Version.ToString(), ["providers"] = "локальный имитатор API; реальные API не вызывались", ["created_at"] = Time.Now(), ["tests"] = rows }, true));
            }
            return fail;
        }
    }
}
