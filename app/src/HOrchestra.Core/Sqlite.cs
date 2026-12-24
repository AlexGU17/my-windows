using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;

// Нативные библиотеки загружаются только из System32: подмена DLL в каталоге проекта невозможна.
[assembly: DefaultDllImportSearchPaths(DllImportSearchPath.System32)]

namespace HOrchestra.Core
{
    public sealed class SqliteException : Exception
    {
        public int Code { get; }
        public SqliteException(int code, string m) : base("SQLite " + code + ": " + m) { Code = code; }
    }

    /// <summary>
    /// Тонкая обёртка над winsqlite3.dll — SQLite, который входит в Windows 10/11.
    /// Отдельная нативная библиотека не поставляется. В среде разработки на Linux имя сопоставляется через dllmap.
    /// </summary>
    public sealed class Database : IDisposable
    {
        private IntPtr _db;
        private readonly object _gate = new object();
        private int _txDepth;
        public string FilePath { get; }

        public Database(string path)
        {
            FilePath = path;
            Check(N.sqlite3_open_v2(Utf8(path), out _db, 0x2 | 0x4 | 0x10000, IntPtr.Zero));
            N.sqlite3_busy_timeout(_db, 5000);
            Exec("PRAGMA foreign_keys=ON");
            Query("PRAGMA journal_mode=WAL");
        }

        private static byte[] Utf8(string s) => Encoding.UTF8.GetBytes(s + "\0");

        private static string FromUtf8(IntPtr p, int len = -1)
        {
            if (p == IntPtr.Zero) return null;
            if (len < 0) { len = 0; while (Marshal.ReadByte(p, len) != 0) len++; }
            var b = new byte[len]; Marshal.Copy(p, b, 0, len);
            return Encoding.UTF8.GetString(b);
        }

        private void Check(int rc)
        {
            if (rc != 0 && rc != 100 && rc != 101) throw new SqliteException(rc, _db == IntPtr.Zero ? "не удалось открыть базу" : FromUtf8(N.sqlite3_errmsg(_db)));
        }

        private T Run<T>(string sql, object[] args, Func<IntPtr, T> body)
        {
            lock (_gate)
            {
                if (_db == IntPtr.Zero) throw new ObjectDisposedException(nameof(Database));
                var bytes = Utf8(sql);
                Check(N.sqlite3_prepare_v2(_db, bytes, bytes.Length, out var st, IntPtr.Zero));
                try
                {
                    for (int i = 0; i < args.Length; i++) Bind(st, i + 1, args[i]);
                    return body(st);
                }
                finally { N.sqlite3_finalize(st); }
            }
        }

        private void Bind(IntPtr st, int i, object v)
        {
            switch (v)
            {
                case null: Check(N.sqlite3_bind_null(st, i)); break;
                case bool b: Check(N.sqlite3_bind_int64(st, i, b ? 1 : 0)); break;
                case int n: Check(N.sqlite3_bind_int64(st, i, n)); break;
                case long l: Check(N.sqlite3_bind_int64(st, i, l)); break;
                case double d: Check(N.sqlite3_bind_double(st, i, d)); break;
                default:
                    var t = Encoding.UTF8.GetBytes(v.ToString());
                    Check(N.sqlite3_bind_text(st, i, t.Length == 0 ? new byte[1] : t, t.Length, new IntPtr(-1))); break;
            }
        }

        /// <summary>Выполняет один оператор и возвращает число изменённых строк.</summary>
        public int Exec(string sql, params object[] args) => Run(sql, args, st =>
        {
            int rc; while ((rc = N.sqlite3_step(st)) == 100) { }
            Check(rc);
            return N.sqlite3_changes(_db);
        });

        public List<JObj> Query(string sql, params object[] args) => Run(sql, args, st =>
        {
            var rows = new List<JObj>(); int rc, n = N.sqlite3_column_count(st);
            while ((rc = N.sqlite3_step(st)) == 100)
            {
                var r = new JObj();
                for (int i = 0; i < n; i++)
                {
                    object v;
                    switch (N.sqlite3_column_type(st, i))
                    {
                        case 1: v = N.sqlite3_column_int64(st, i); break;
                        case 2: v = N.sqlite3_column_double(st, i); break;
                        case 5: v = null; break;
                        default: var p = N.sqlite3_column_text(st, i); v = FromUtf8(p, N.sqlite3_column_bytes(st, i)) ?? ""; break;
                    }
                    r[FromUtf8(N.sqlite3_column_name(st, i))] = v;
                }
                rows.Add(r);
            }
            Check(rc);
            return rows;
        });

        public JObj One(string sql, params object[] args) { var r = Query(sql, args); return r.Count > 0 ? r[0] : null; }
        public long Scalar(string sql, params object[] args)
        {
            var r = One(sql, args); if (r == null) return 0;
            foreach (var v in r.Values) return v is long l ? l : 0;
            return 0;
        }

        /// <summary>Транзакция. Вложенный вызов присоединяется к внешней.</summary>
        public void Tx(Action body)
        {
            lock (_gate)
            {
                if (_txDepth == 0) Exec("BEGIN IMMEDIATE");
                _txDepth++;
                try { body(); }
                catch { _txDepth--; if (_txDepth == 0) { try { Exec("ROLLBACK"); } catch (SqliteException) { } } throw; }
                _txDepth--;
                if (_txDepth == 0) Exec("COMMIT");
            }
        }

        /// <summary>Согласованная копия открытой базы через SQLite Backup API.</summary>
        public void BackupTo(string path)
        {
            lock (_gate)
            {
                Check(N.sqlite3_open_v2(Utf8(path), out var dst, 0x2 | 0x4, IntPtr.Zero));
                try
                {
                    var b = N.sqlite3_backup_init(dst, Utf8("main"), _db, Utf8("main"));
                    if (b == IntPtr.Zero) throw new SqliteException(1, FromUtf8(N.sqlite3_errmsg(dst)));
                    N.sqlite3_backup_step(b, -1);
                    int rc = N.sqlite3_backup_finish(b);
                    if (rc != 0) throw new SqliteException(rc, "резервное копирование базы не завершено");
                }
                finally { N.sqlite3_close_v2(dst); }
            }
        }

        public string IntegrityCheck()
        {
            var r = Query("PRAGMA integrity_check"); var res = r.Count > 0 ? r[0].Str("integrity_check") : "нет ответа";
            if (res != "ok") return res;
            var fk = Query("PRAGMA foreign_key_check");
            return fk.Count == 0 ? "ok" : "foreign_key_check: нарушений " + fk.Count;
        }

        public void Dispose() { lock (_gate) { if (_db != IntPtr.Zero) { N.sqlite3_close_v2(_db); _db = IntPtr.Zero; } } }

        private static class N
        {
            private const string L = "winsqlite3";
            [DllImport(L)] public static extern int sqlite3_open_v2(byte[] file, out IntPtr db, int flags, IntPtr vfs);
            [DllImport(L)] public static extern int sqlite3_close_v2(IntPtr db);
            [DllImport(L)] public static extern int sqlite3_busy_timeout(IntPtr db, int ms);
            [DllImport(L)] public static extern IntPtr sqlite3_errmsg(IntPtr db);
            [DllImport(L)] public static extern int sqlite3_prepare_v2(IntPtr db, byte[] sql, int n, out IntPtr st, IntPtr tail);
            [DllImport(L)] public static extern int sqlite3_step(IntPtr st);
            [DllImport(L)] public static extern int sqlite3_finalize(IntPtr st);
            [DllImport(L)] public static extern int sqlite3_changes(IntPtr db);
            [DllImport(L)] public static extern int sqlite3_bind_null(IntPtr st, int i);
            [DllImport(L)] public static extern int sqlite3_bind_int64(IntPtr st, int i, long v);
            [DllImport(L)] public static extern int sqlite3_bind_double(IntPtr st, int i, double v);
            [DllImport(L)] public static extern int sqlite3_bind_text(IntPtr st, int i, byte[] v, int n, IntPtr free);
            [DllImport(L)] public static extern int sqlite3_column_count(IntPtr st);
            [DllImport(L)] public static extern int sqlite3_column_type(IntPtr st, int i);
            [DllImport(L)] public static extern IntPtr sqlite3_column_name(IntPtr st, int i);
            [DllImport(L)] public static extern long sqlite3_column_int64(IntPtr st, int i);
            [DllImport(L)] public static extern double sqlite3_column_double(IntPtr st, int i);
            [DllImport(L)] public static extern IntPtr sqlite3_column_text(IntPtr st, int i);
            [DllImport(L)] public static extern int sqlite3_column_bytes(IntPtr st, int i);
            [DllImport(L)] public static extern IntPtr sqlite3_backup_init(IntPtr dst, byte[] dn, IntPtr src, byte[] sn);
            [DllImport(L)] public static extern int sqlite3_backup_step(IntPtr b, int pages);
            [DllImport(L)] public static extern int sqlite3_backup_finish(IntPtr b);
        }
    }
}
