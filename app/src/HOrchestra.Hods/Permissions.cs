using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using HOrchestra.Core;

namespace HOrchestra.Hods
{
    public enum ActionKind { ReadFile, SendContent, CreatePatch, WriteFile, DeleteOrRename, Shell, ProcessNetwork, GitCommit, GitPublish, SystemChange }
    public enum Verdict { Allow, Ask, Deny }

    public sealed class DeniedException : Exception { public DeniedException(string m) : base(m) { } }

    public sealed class ApprovalRequest
    {
        public string ApprovalId = Ids.New("apr");
        public OperationContext Context;
        public ActionKind Action;
        public string Title, Resource, Risk, Details;
    }

    /// <summary>Запрос решения у пользователя. Без интерфейса ответ всегда «нет».</summary>
    public interface IApprovalGate { Task<bool> AskAsync(ApprovalRequest r); }
    public sealed class DenyAllGate : IApprovalGate { public Task<bool> AskAsync(ApprovalRequest r) => Task.FromResult(false); }

    /// <summary>Заранее выданные разрешения проекта для Controlled Auto.</summary>
    public sealed class ProjectPolicy
    {
        /// <summary>Префиксы команд, например «dotnet build».</summary>
        public List<string> AllowedCommands = new List<string>();
        public bool AutoApplyPatches;
        /// <summary>Провайдеры, которым пользователь разрешил передавать содержимое проекта (SEC-07).</summary>
        public HashSet<string> ConsentProviders = new HashSet<string>();
        public List<string> ExcludedFromContext = new List<string>();
        /// <summary>Согласия до закрытия приложения; не сохраняются.</summary>
        public readonly HashSet<string> SessionConsent = new HashSet<string>();

        public bool IsExcluded(string path)
        {
            var g = new IgnoreRules(); foreach (var x in ExcludedFromContext) g.Add(x);
            var parts = path.Split('/'); for (int i = 1; i < parts.Length; i++) if (g.Ignored(string.Join("/", parts.Take(i)), true)) return true;
            return g.Ignored(path, false);
        }

        public JObj ToJson() => new JObj { ["allowed_commands"] = AllowedCommands, ["auto_apply_patches"] = AutoApplyPatches, ["consent_providers"] = ConsentProviders.ToList(), ["excluded_from_context"] = ExcludedFromContext };
        public static ProjectPolicy From(JObj j) => j == null ? new ProjectPolicy() : new ProjectPolicy
        {
            AllowedCommands = j.Strs("allowed_commands"), AutoApplyPatches = j.Bool("auto_apply_patches"),
            ConsentProviders = new HashSet<string>(j.Strs("consent_providers")), ExcludedFromContext = j.Strs("excluded_from_context")
        };
    }

    /// <summary>Матрица разрешений (приложение D ТЗ). Проверяется на границе инструментов, а не только в интерфейсе (SEC-04).</summary>
    public sealed class PermissionManager
    {
        private readonly Database _db; private readonly LogManager _log;
        public IApprovalGate Gate { get; set; }

        public PermissionManager(Database db, LogManager log, IApprovalGate gate = null) { _db = db; _log = log; Gate = gate ?? new DenyAllGate(); }

        public static Verdict Evaluate(AutonomyMode mode, ActionKind a, bool preapproved)
        {
            const Verdict A = Verdict.Allow, Q = Verdict.Ask, D = Verdict.Deny;
            if (a == ActionKind.ReadFile) return A;
            if (a == ActionKind.SendContent) return preapproved ? A : Q;
            switch (mode)
            {
                case AutonomyMode.ReadOnly:
                case AutonomyMode.Plan: return D;
                case AutonomyMode.Supervised:
                    return a == ActionKind.CreatePatch ? A : a == ActionKind.Shell && preapproved ? A : Q;
                case AutonomyMode.ControlledAuto:
                    switch (a)
                    {
                        case ActionKind.CreatePatch: return A;
                        case ActionKind.WriteFile: case ActionKind.Shell: return preapproved ? A : Q;
                        case ActionKind.DeleteOrRename: case ActionKind.ProcessNetwork: case ActionKind.GitCommit: return Q;
                        default: return D; // push/merge/release и системные изменения
                    }
                case AutonomyMode.IsolatedAgent:
                    return a == ActionKind.CreatePatch || a == ActionKind.WriteFile || a == ActionKind.DeleteOrRename ? A : a == ActionKind.Shell && preapproved ? A : D;
                default: return D;
            }
        }

        /// <summary>Проверяет право на действие; при необходимости спрашивает пользователя. Отказ — исключение, решение — в аудит.</summary>
        public async Task DemandAsync(OperationContext c, ActionKind a, string resource, bool preapproved = false, string risk = null, string details = null, string title = null)
        {
            var v = Evaluate(c.Mode, a, preapproved);
            if (v == Verdict.Allow) return;
            if (v == Verdict.Deny)
            {
                Deny(c, a, resource, "Запрещено в режиме " + c.Mode);
                throw new DeniedException("Действие «" + Label(a) + "» запрещено в режиме " + c.Mode + ": " + resource);
            }
            var rq = new ApprovalRequest { Context = c, Action = a, Title = title ?? Label(a), Resource = resource, Risk = risk ?? "обычный", Details = details };
            _log.Audit("approval.requested", c, new JObj { ["approval_id"] = rq.ApprovalId, ["action"] = a.ToString(), ["resource"] = resource, ["risk"] = rq.Risk });
            bool ok = await Gate.AskAsync(rq).ConfigureAwait(false);
            Record(c, rq.ApprovalId, a.ToString(), resource, rq.Risk, ok);
            if (!ok) throw new DeniedException("Не подтверждено пользователем: " + Label(a) + " — " + resource);
        }

        public void Record(OperationContext c, string id, string action, string resource, string risk, bool ok)
        {
            _db.Exec("INSERT INTO approvals VALUES(?,?,?,?,?,?,?,?,?)", id, c.OperationId, c.TaskId, action, Sanitizer.Redact(resource), risk, ok ? "APPROVED" : "REJECTED", c.ActorId, Time.Now());
            _log.Audit(ok ? "approval.granted" : "approval.rejected", c, new JObj { ["approval_id"] = id, ["action"] = action, ["resource"] = resource });
        }

        public void Deny(OperationContext c, ActionKind a, string resource, string reason) =>
            _log.Audit("security.denied", c, new JObj { ["action"] = a.ToString(), ["resource"] = resource, ["reason"] = reason, ["scope"] = c.WorkspaceRoot });

        public static string Label(ActionKind a)
        {
            switch (a)
            {
                case ActionKind.ReadFile: return "Чтение файла";
                case ActionKind.SendContent: return "Отправка содержимого внешней модели";
                case ActionKind.CreatePatch: return "Подготовка изменения";
                case ActionKind.WriteFile: return "Изменение файлов";
                case ActionKind.DeleteOrRename: return "Удаление или переименование";
                case ActionKind.Shell: return "Запуск команды";
                case ActionKind.ProcessNetwork: return "Команда с доступом в сеть";
                case ActionKind.GitCommit: return "Git commit";
                case ActionKind.GitPublish: return "Публикация в Git (push, merge, tag)";
                default: return "Изменение системы";
            }
        }
    }
}
