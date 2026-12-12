// Sqlite.cs — the smallest useful wrapper over winsqlite3.dll, the SQLite that ships inside Windows 10/11 (System32).
// No NuGet, no extra files. Values are only ever passed as bound parameters (never pasted into SQL text), strings
// travel as UTF-8 both ways. Not thread-safe by itself: the owner (Journal) serialises access with a lock.
//
// winsqlite3.dll exports use __stdcall on 32-bit Windows (that's how Microsoft builds it); on x64 there is only one
// calling convention, so StdCall is correct on both.
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;

namespace Milo
{
    public sealed class SqliteException : Exception
    {
        public readonly int Code;
        public SqliteException(int code, string message) : base("sqlite " + code + ": " + message) { Code = code; }
    }

    static class SqliteNative
    {
        const string Dll = "winsqlite3.dll";
        const CallingConvention CC = CallingConvention.StdCall;

        [DllImport(Dll, CallingConvention = CC)] public static extern int sqlite3_open_v2(byte[] filenameUtf8z, out IntPtr db, int flags, IntPtr vfs);
        [DllImport(Dll, CallingConvention = CC)] public static extern int sqlite3_close_v2(IntPtr db);
        [DllImport(Dll, CallingConvention = CC)] public static extern int sqlite3_busy_timeout(IntPtr db, int ms);
        [DllImport(Dll, CallingConvention = CC)] public static extern IntPtr sqlite3_errmsg(IntPtr db);
        [DllImport(Dll, CallingConvention = CC)] public static extern int sqlite3_changes(IntPtr db);
        [DllImport(Dll, CallingConvention = CC)] public static extern long sqlite3_last_insert_rowid(IntPtr db);
        [DllImport(Dll, CallingConvention = CC)] public static extern int sqlite3_prepare_v2(IntPtr db, byte[] sqlUtf8z, int nByte, out IntPtr stmt, IntPtr tail);
        [DllImport(Dll, CallingConvention = CC)] public static extern int sqlite3_bind_text(IntPtr stmt, int index, byte[] utf8, int nBytes, IntPtr destructor);
        [DllImport(Dll, CallingConvention = CC)] public static extern int sqlite3_bind_int64(IntPtr stmt, int index, long value);
        [DllImport(Dll, CallingConvention = CC)] public static extern int sqlite3_bind_null(IntPtr stmt, int index);
        [DllImport(Dll, CallingConvention = CC)] public static extern int sqlite3_step(IntPtr stmt);
        [DllImport(Dll, CallingConvention = CC)] public static extern int sqlite3_finalize(IntPtr stmt);
        [DllImport(Dll, CallingConvention = CC)] public static extern int sqlite3_column_count(IntPtr stmt);
        [DllImport(Dll, CallingConvention = CC)] public static extern int sqlite3_column_type(IntPtr stmt, int col);
        [DllImport(Dll, CallingConvention = CC)] public static extern long sqlite3_column_int64(IntPtr stmt, int col);
        [DllImport(Dll, CallingConvention = CC)] public static extern IntPtr sqlite3_column_text(IntPtr stmt, int col);
        [DllImport(Dll, CallingConvention = CC)] public static extern int sqlite3_column_bytes(IntPtr stmt, int col);
        [DllImport(Dll, CallingConvention = CC)] public static extern IntPtr sqlite3_libversion();
    }

    /// <summary>One row of a result, valid only inside the Query callback.</summary>
    public sealed class SqliteRow
    {
        readonly IntPtr stmt;
        internal SqliteRow(IntPtr s) { stmt = s; }
        public int Count { get { return SqliteNative.sqlite3_column_count(stmt); } }
        public bool IsNull(int col) { return SqliteNative.sqlite3_column_type(stmt, col) == 5; }
        public long Int64(int col) { return SqliteNative.sqlite3_column_int64(stmt, col); }
        public string Text(int col)
        {
            if (IsNull(col)) return null;
            IntPtr p = SqliteNative.sqlite3_column_text(stmt, col);
            int n = SqliteNative.sqlite3_column_bytes(stmt, col);   // must come after column_text
            if (p == IntPtr.Zero || n <= 0) return "";
            var buf = new byte[n];
            Marshal.Copy(p, buf, 0, n);
            return Encoding.UTF8.GetString(buf);
        }
    }

    public sealed class SqliteDb : IDisposable
    {
        const int OK = 0, ROW = 100, DONE = 101;
        const int OPEN_READONLY = 0x1, OPEN_READWRITE = 0x2, OPEN_CREATE = 0x4, OPEN_FULLMUTEX = 0x10000;
        static readonly IntPtr Transient = new IntPtr(-1);   // SQLITE_TRANSIENT: SQLite copies the bound bytes
        static readonly byte[] EmptyText = new byte[1];      // a null pointer would bind NULL, so "" needs a real buffer

        IntPtr db;

        public SqliteDb(string path) : this(path, false) { }

        /// <summary>readOnly = SQLITE_OPEN_READONLY: never creates the file and refuses every write (a second process reading
        /// the journal while Milo writes it; WAL readers never block the writer).</summary>
        public SqliteDb(string path, bool readOnly)
        {
            IntPtr h;
            int flags = (readOnly ? OPEN_READONLY : OPEN_READWRITE | OPEN_CREATE) | OPEN_FULLMUTEX;
            int rc = SqliteNative.sqlite3_open_v2(Utf8z(path), out h, flags, IntPtr.Zero);
            if (rc != OK)
            {
                string msg = h != IntPtr.Zero ? ReadUtf8z(SqliteNative.sqlite3_errmsg(h)) : "cannot open database";
                if (h != IntPtr.Zero) SqliteNative.sqlite3_close_v2(h);
                throw new SqliteException(rc, msg);
            }
            db = h;
            SqliteNative.sqlite3_busy_timeout(db, 5000);
        }

        public static string Version { get { return ReadUtf8z(SqliteNative.sqlite3_libversion()); } }

        public void Dispose()
        {
            if (db == IntPtr.Zero) return;
            SqliteNative.sqlite3_close_v2(db);
            db = IntPtr.Zero;
        }

        public long LastInsertRowId { get { return SqliteNative.sqlite3_last_insert_rowid(Handle); } }

        IntPtr Handle { get { if (db == IntPtr.Zero) throw new ObjectDisposedException("SqliteDb"); return db; } }

        /// <summary>Runs one statement (rows, if any, are discarded). Returns sqlite3_changes() for DML.</summary>
        public int Exec(string sql, params object[] args)
        {
            IntPtr st = Prepare(sql, args);
            try { while (Step(st)) { } }
            finally { SqliteNative.sqlite3_finalize(st); }
            return SqliteNative.sqlite3_changes(Handle);
        }

        public List<T> Query<T>(string sql, Func<SqliteRow, T> map, params object[] args)
        {
            var list = new List<T>();
            IntPtr st = Prepare(sql, args);
            try
            {
                var row = new SqliteRow(st);
                while (Step(st)) list.Add(map(row));
            }
            finally { SqliteNative.sqlite3_finalize(st); }
            return list;
        }

        /// <summary>First column of the first row as long (0 when there are no rows or it's NULL).</summary>
        public long ScalarInt64(string sql, params object[] args)
        {
            var r = Query(sql, row => row.IsNull(0) ? 0L : row.Int64(0), args);
            return r.Count > 0 ? r[0] : 0;
        }

        public string ScalarText(string sql, params object[] args)
        {
            var r = Query(sql, row => row.Text(0), args);
            return r.Count > 0 ? r[0] : null;
        }

        public void Transaction(Action body)
        {
            Exec("BEGIN IMMEDIATE");
            try { body(); Exec("COMMIT"); }
            catch
            {
                try { Exec("ROLLBACK"); } catch { }
                throw;
            }
        }

        IntPtr Prepare(string sql, object[] args)
        {
            IntPtr st;
            int rc = SqliteNative.sqlite3_prepare_v2(Handle, Utf8z(sql), -1, out st, IntPtr.Zero);
            if (rc != OK) { if (st != IntPtr.Zero) SqliteNative.sqlite3_finalize(st); throw Error(rc); }
            if (st == IntPtr.Zero) throw new SqliteException(rc, "empty statement");
            try
            {
                for (int i = 0; args != null && i < args.Length; i++)
                {
                    object v = args[i];
                    int idx = i + 1;
                    if (v == null || v is DBNull) rc = SqliteNative.sqlite3_bind_null(st, idx);
                    else if (v is string)
                    {
                        byte[] b = Encoding.UTF8.GetBytes((string)v);
                        rc = b.Length == 0 ? SqliteNative.sqlite3_bind_text(st, idx, EmptyText, 0, Transient)
                                           : SqliteNative.sqlite3_bind_text(st, idx, b, b.Length, Transient);
                    }
                    else if (v is long || v is int || v is short || v is byte || v is uint) rc = SqliteNative.sqlite3_bind_int64(st, idx, Convert.ToInt64(v));
                    else if (v is bool) rc = SqliteNative.sqlite3_bind_int64(st, idx, (bool)v ? 1 : 0);
                    else throw new ArgumentException("unsupported parameter type " + v.GetType().Name);
                    if (rc != OK) throw Error(rc);
                }
            }
            catch { SqliteNative.sqlite3_finalize(st); throw; }
            return st;
        }

        bool Step(IntPtr st)
        {
            int rc = SqliteNative.sqlite3_step(st);
            if (rc == ROW) return true;
            if (rc == DONE) return false;
            throw Error(rc);
        }

        SqliteException Error(int rc) { return new SqliteException(rc, ReadUtf8z(SqliteNative.sqlite3_errmsg(Handle))); }

        static byte[] Utf8z(string s)
        {
            byte[] b = Encoding.UTF8.GetBytes(s ?? "");
            var z = new byte[b.Length + 1];
            Buffer.BlockCopy(b, 0, z, 0, b.Length);
            return z;
        }

        static string ReadUtf8z(IntPtr p)
        {
            if (p == IntPtr.Zero) return "";
            int n = 0;
            while (Marshal.ReadByte(p, n) != 0) n++;
            var buf = new byte[n];
            Marshal.Copy(p, buf, 0, n);
            return Encoding.UTF8.GetString(buf);
        }
    }
}
