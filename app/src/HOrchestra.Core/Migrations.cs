using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace HOrchestra.Core
{
    public sealed class Migration
    {
        public int Version; public string Name; public string[] Sql;
    }

    /// <summary>Версионированные миграции. Перед обновлением существующей базы создаётся копия, после — проверка целостности (DATA-01…05).</summary>
    public static class Migrations
    {
        public const int Current = 2;

        public static readonly IReadOnlyList<Migration> All = new[]
        {
            new Migration { Version = 1, Name = "platform", Sql = new[]
            {
                "CREATE TABLE schema_migrations(version INTEGER PRIMARY KEY, name TEXT NOT NULL, applied_at TEXT NOT NULL)",
                "CREATE TABLE projects(project_id TEXT PRIMARY KEY, name TEXT NOT NULL, path TEXT NOT NULL, archived INTEGER NOT NULL DEFAULT 0, settings TEXT NOT NULL DEFAULT '{}', created_at TEXT NOT NULL, opened_at TEXT)",
                "CREATE TABLE operations(operation_id TEXT PRIMARY KEY, project_id TEXT REFERENCES projects(project_id), actor_id TEXT NOT NULL, kind TEXT NOT NULL, status TEXT NOT NULL, summary TEXT, created_at TEXT NOT NULL, finished_at TEXT)",
                "CREATE TABLE tasks(task_id TEXT PRIMARY KEY, project_id TEXT NOT NULL REFERENCES projects(project_id), title TEXT NOT NULL, body TEXT NOT NULL DEFAULT '', status TEXT NOT NULL, created_at TEXT NOT NULL, updated_at TEXT NOT NULL)",
                "CREATE TABLE log_events(id INTEGER PRIMARY KEY, timestamp_utc TEXT NOT NULL, level TEXT NOT NULL, subsystem TEXT NOT NULL, component TEXT NOT NULL, event_name TEXT NOT NULL, operation_id TEXT, project_id TEXT, task_id TEXT, agent_id TEXT, model_id TEXT, json TEXT NOT NULL)",
                "CREATE INDEX ix_log_op ON log_events(operation_id)",
                "CREATE TABLE security_audit(id INTEGER PRIMARY KEY, timestamp_utc TEXT NOT NULL, event_name TEXT NOT NULL, operation_id TEXT, json TEXT NOT NULL, prev_hash TEXT NOT NULL, hash TEXT NOT NULL)",
                "CREATE TRIGGER audit_no_update BEFORE UPDATE ON security_audit BEGIN SELECT RAISE(ABORT,'security audit is append-only'); END",
                "CREATE TRIGGER audit_no_delete BEFORE DELETE ON security_audit BEGIN SELECT RAISE(ABORT,'security audit is append-only'); END",
                "CREATE TABLE approvals(approval_id TEXT PRIMARY KEY, operation_id TEXT, task_id TEXT, action TEXT NOT NULL, resource TEXT NOT NULL, risk TEXT, decision TEXT NOT NULL, actor_id TEXT NOT NULL, created_at TEXT NOT NULL)"
            }},
            new Migration { Version = 2, Name = "hods", Sql = new[]
            {
                "CREATE TABLE capabilities(provider_id TEXT NOT NULL, model_id TEXT NOT NULL, json TEXT NOT NULL, verified_at TEXT, PRIMARY KEY(provider_id,model_id))",
                "CREATE TABLE provider_calls(id INTEGER PRIMARY KEY, operation_id TEXT, task_id TEXT, provider_id TEXT NOT NULL, model_id TEXT, role TEXT, state TEXT NOT NULL, error_code TEXT, duration_ms INTEGER, tokens_in INTEGER, tokens_out INTEGER, created_at TEXT NOT NULL)",
                "CREATE TABLE plans(plan_id TEXT NOT NULL, version INTEGER NOT NULL, task_id TEXT NOT NULL REFERENCES tasks(task_id), author TEXT NOT NULL, status TEXT NOT NULL, body TEXT NOT NULL, approved_by TEXT, created_at TEXT NOT NULL, PRIMARY KEY(plan_id,version))",
                "CREATE TRIGGER plan_body_immutable BEFORE UPDATE OF body,author,version,plan_id ON plans WHEN OLD.status='APPROVED' BEGIN SELECT RAISE(ABORT,'approved plan is immutable'); END",
                "CREATE TRIGGER plan_no_delete_approved BEFORE DELETE ON plans WHEN OLD.status='APPROVED' BEGIN SELECT RAISE(ABORT,'approved plan is immutable'); END",
                "CREATE TABLE agents(agent_id TEXT PRIMARY KEY, operation_id TEXT NOT NULL, task_id TEXT, step_id TEXT, type TEXT NOT NULL, provider_id TEXT, model_id TEXT, state TEXT NOT NULL, workspace TEXT, detail TEXT, created_at TEXT NOT NULL, updated_at TEXT NOT NULL)",
                "CREATE TABLE task_messages(id INTEGER PRIMARY KEY, sender TEXT NOT NULL, receiver TEXT NOT NULL, operation_id TEXT NOT NULL, task_id TEXT, message_type TEXT NOT NULL, payload_ref TEXT, version INTEGER NOT NULL, timestamp TEXT NOT NULL)",
                "CREATE TABLE patches(patch_id TEXT PRIMARY KEY, project_id TEXT, task_id TEXT, operation_id TEXT, agent_id TEXT, author_provider TEXT, status TEXT NOT NULL, risk TEXT NOT NULL, checkpoint_id TEXT, body TEXT NOT NULL, created_at TEXT NOT NULL, updated_at TEXT NOT NULL)",
                "CREATE TABLE checkpoints(checkpoint_id TEXT PRIMARY KEY, project_id TEXT, workspace TEXT NOT NULL, known_mark INTEGER NOT NULL, operation_id TEXT, task_id TEXT, label TEXT NOT NULL, base_commit TEXT, manifest_hash TEXT NOT NULL, manifest TEXT NOT NULL, created_at TEXT NOT NULL)",
                "CREATE TABLE known_changes(id INTEGER PRIMARY KEY, workspace TEXT NOT NULL, operation_id TEXT, source TEXT NOT NULL, path TEXT NOT NULL, before_hash TEXT, after_hash TEXT, created_at TEXT NOT NULL)",
                "CREATE TABLE process_runs(process_run_id TEXT PRIMARY KEY, operation_id TEXT, task_id TEXT, agent_id TEXT, executable TEXT NOT NULL, args TEXT NOT NULL, working_directory TEXT NOT NULL, state TEXT NOT NULL, exit_code INTEGER, duration_ms INTEGER, stdout_ref TEXT, stderr_ref TEXT, created_at TEXT NOT NULL)",
                "CREATE TABLE build_results(run_id TEXT PRIMARY KEY, project_id TEXT, operation_id TEXT, task_id TEXT, kind TEXT NOT NULL, toolchain TEXT, commit_sha TEXT, exit_code INTEGER, status TEXT NOT NULL, body TEXT NOT NULL, created_at TEXT NOT NULL)",
                "CREATE TABLE review_findings(review_id TEXT PRIMARY KEY, patch_id TEXT NOT NULL REFERENCES patches(patch_id), reviewer TEXT NOT NULL, aspect TEXT NOT NULL, severity TEXT NOT NULL, status TEXT NOT NULL, body TEXT NOT NULL, created_at TEXT NOT NULL, updated_at TEXT NOT NULL)",
                "CREATE TABLE reviews(id INTEGER PRIMARY KEY, patch_id TEXT NOT NULL REFERENCES patches(patch_id), patch_hash TEXT NOT NULL, reviewer TEXT NOT NULL, aspect TEXT NOT NULL, state TEXT NOT NULL, created_at TEXT NOT NULL)",
                "CREATE TABLE gates(id INTEGER PRIMARY KEY, operation_id TEXT NOT NULL, gate TEXT NOT NULL, status TEXT NOT NULL, evidence TEXT NOT NULL, created_at TEXT NOT NULL)",
                "CREATE TABLE memory(memory_id TEXT NOT NULL, version INTEGER NOT NULL, scope TEXT NOT NULL, project_id TEXT, module_path TEXT, task_id TEXT, content TEXT NOT NULL, source TEXT NOT NULL, status TEXT NOT NULL, author TEXT NOT NULL, created_at TEXT NOT NULL, updated_at TEXT NOT NULL, PRIMARY KEY(memory_id,version))",
                "CREATE TABLE skill_runs(run_id TEXT PRIMARY KEY, skill_id TEXT NOT NULL, version TEXT NOT NULL, checksum TEXT NOT NULL, operation_id TEXT, status TEXT NOT NULL, report TEXT, created_at TEXT NOT NULL)",
                "CREATE TABLE hook_runs(id INTEGER PRIMARY KEY, event_id TEXT NOT NULL, event TEXT NOT NULL, hook_id TEXT NOT NULL, hook_version TEXT NOT NULL, operation_id TEXT, result TEXT NOT NULL, reason TEXT, duration_ms INTEGER, created_at TEXT NOT NULL)",
                "CREATE TABLE sessions(session_id TEXT PRIMARY KEY, parent_id TEXT REFERENCES sessions(session_id), project_id TEXT NOT NULL REFERENCES projects(project_id), task_id TEXT, operation_id TEXT, title TEXT NOT NULL, state TEXT NOT NULL, body TEXT NOT NULL, created_at TEXT NOT NULL, updated_at TEXT NOT NULL)",
                "CREATE TABLE session_messages(id INTEGER PRIMARY KEY, session_id TEXT NOT NULL REFERENCES sessions(session_id), author TEXT NOT NULL, state TEXT NOT NULL, content TEXT NOT NULL, created_at TEXT NOT NULL)"
            }}
        };

        public static int VersionOf(Database db) => (int)db.Scalar("PRAGMA user_version");

        /// <returns>Путь к резервной копии, если она понадобилась.</returns>
        public static string Apply(Database db, string backupDir, int target = Current)
        {
            int from = VersionOf(db);
            if (from > Current) throw new InvalidOperationException(
                "База создана более новой версией приложения (схема " + from + ", поддерживается " + Current + "). Данные не изменены: установите новую версию или восстановите копию из " + backupDir);
            if (from >= target) return null;
            string backup = null;
            if (from > 0)
            {
                Directory.CreateDirectory(backupDir);
                backup = Path.Combine(backupDir, "studio-schema" + from + "-" + DateTime.UtcNow.ToString("yyyyMMdd-HHmmssfff") + ".db");
                db.BackupTo(backup);
                using (var copy = new Database(backup))
                    if (copy.IntegrityCheck() != "ok") throw new InvalidOperationException("Копия базы перед миграцией повреждена, миграция отменена");
            }
            db.Tx(() =>
            {
                foreach (var m in All.Where(x => x.Version > from && x.Version <= target))
                {
                    foreach (var s in m.Sql) db.Exec(s);
                    db.Exec("INSERT INTO schema_migrations VALUES(?,?,?)", m.Version, m.Name, Time.Now());
                    db.Exec("PRAGMA user_version=" + m.Version);
                }
                var check = db.IntegrityCheck();
                if (check != "ok") throw new InvalidOperationException("Проверка базы после миграции не пройдена: " + check);
            });
            return backup;
        }
    }
}
