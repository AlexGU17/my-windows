using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace HOrchestra.Core
{
    public static class Time
    {
        public static string Now() => Iso(DateTime.UtcNow);
        public static string Iso(DateTime t) => t.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture);
    }

    public static class Ids
    {
        public static string New(string prefix) => prefix + "_" + Guid.NewGuid().ToString("N");
    }

    public static class Hash
    {
        public static string Of(byte[] data) { using (var h = SHA256.Create()) return Hex(h.ComputeHash(data)); }
        public static string Of(string text) => Of(Encoding.UTF8.GetBytes(text));
        public static string OfFile(string path)
        {
            using (var h = SHA256.Create())
            using (var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                return Hex(h.ComputeHash(f));
        }
        private static string Hex(byte[] b)
        {
            var sb = new StringBuilder(b.Length * 2);
            foreach (var x in b) sb.Append(x.ToString("x2"));
            return sb.ToString();
        }
    }

    /// <summary>Режимы автономности (ТЗ 13.3, приложение D).</summary>
    public enum AutonomyMode { ReadOnly, Plan, Supervised, ControlledAuto, IsolatedAgent }

    /// <summary>Сквозной контекст операции. Создаётся один раз; подсистемы получают только производные с тем же operation_id.</summary>
    public sealed class OperationContext
    {
        public string OperationId { get; private set; }
        public string CorrelationId { get; private set; }
        public string ActorId { get; private set; }
        public string ProjectId { get; private set; }
        public string TaskId { get; private set; }
        public string AgentId { get; private set; }
        public string WorkspaceRoot { get; private set; }
        public AutonomyMode Mode { get; private set; }
        /// <summary>Относительные пути (файлы или каталоги), разрешённые для записи; пусто — весь workspace.</summary>
        public IReadOnlyList<string> WriteScope { get; private set; } = new string[0];
        public CancellationToken Token { get; private set; }

        private OperationContext() { }

        public static OperationContext Create(string actorId, string projectId, string workspaceRoot, AutonomyMode mode, CancellationToken token = default) =>
            new OperationContext
            {
                OperationId = Ids.New("op"), CorrelationId = Ids.New("cor"), ActorId = actorId, ProjectId = projectId,
                WorkspaceRoot = workspaceRoot, Mode = mode, Token = token
            };

        private OperationContext Copy() => (OperationContext)MemberwiseClone();

        public OperationContext ForTask(string taskId) { var c = Copy(); c.TaskId = taskId; c.CorrelationId = Ids.New("cor"); return c; }

        /// <summary>Производный контекст не может иметь больше прав, чем родительский.</summary>
        public OperationContext Restrict(AutonomyMode mode)
        {
            bool ok = mode == Mode || mode <= AutonomyMode.Plan && mode <= Mode || Mode == AutonomyMode.ControlledAuto && mode == AutonomyMode.Supervised
                || mode == AutonomyMode.IsolatedAgent && Mode >= AutonomyMode.Supervised;
            if (!ok) throw new InvalidOperationException("Производный контекст не может расширять права: " + Mode + " → " + mode);
            var c = Copy(); c.Mode = mode; return c;
        }

        public OperationContext ForAgent(string agentId, string isolatedRoot, IReadOnlyList<string> writeScope, CancellationToken token)
        {
            var c = Restrict(AutonomyMode.IsolatedAgent);
            c.AgentId = agentId; c.WorkspaceRoot = isolatedRoot; c.WriteScope = writeScope ?? new string[0]; c.Token = token; c.CorrelationId = Ids.New("cor");
            return c;
        }

        public OperationContext WithToken(CancellationToken token) { var c = Copy(); c.Token = token; return c; }
    }

    /// <summary>Каталоги данных приложения. Исходники пользователя здесь не хранятся.</summary>
    public sealed class AppPaths
    {
        public string Root { get; }
        public string Database => Path.Combine(Root, "studio.db");
        public string Secrets => Path.Combine(Root, "secrets");
        public string Blobs => Path.Combine(Root, "blobs");
        public string Artifacts => Path.Combine(Root, "artifacts");
        public string Workspaces => Path.Combine(Root, "workspaces");
        public string Backups => Path.Combine(Root, "backups");
        public string Skills => Path.Combine(Root, "skills");
        public string Config => Path.Combine(Root, "config.json");

        public AppPaths(string root = null)
        {
            Root = root ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "H-Orchestra", "CodeStudio");
            foreach (var d in new[] { Root, Secrets, Blobs, Artifacts, Workspaces, Backups, Skills }) Directory.CreateDirectory(d);
        }
    }

    public static class AtomicFile
    {
        /// <summary>Записывает файл через временный, чтобы сбой не оставил половину содержимого.</summary>
        public static void Write(string path, byte[] data)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            var tmp = path + "." + Guid.NewGuid().ToString("N").Substring(0, 8) + ".hcs-tmp";
            try
            {
                using (var f = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None)) { f.Write(data, 0, data.Length); f.Flush(true); }
                if (File.Exists(path)) File.Replace(tmp, path, null); else File.Move(tmp, path);
            }
            finally { if (File.Exists(tmp)) File.Delete(tmp); }
        }
        public static void Write(string path, string text) => Write(path, new UTF8Encoding(false).GetBytes(text));
    }
}
