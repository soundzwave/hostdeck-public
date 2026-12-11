using System.Runtime.InteropServices;
using System.Text;

namespace Hostdeck.Import;

/// <summary>Minimal SQLite access through winsqlite3.dll, which ships with Windows 10 and 11: no package needed.</summary>
static class Sqlite
{
    const string Dll = "winsqlite3.dll";
    const int Ok = 0, Row = 100, Done = 101;
    const int OpenReadOnly = 0x1, OpenReadWrite = 0x2, OpenCreate = 0x4;

    /// <summary>Text of every column of every row; opens the file read-only, so the owner can keep it open.</summary>
    public static List<string?[]> Query(string path, string sql)
    {
        var rows = new List<string?[]>();
        Use(path, OpenReadOnly, db =>
        {
            Check(db, sqlite3_prepare16_v2(db, sql, -1, out var stmt, IntPtr.Zero));
            try
            {
                int rc;
                while ((rc = sqlite3_step(stmt)) == Row)
                {
                    var row = new string?[sqlite3_column_count(stmt)];
                    for (var i = 0; i < row.Length; i++)
                        row[i] = sqlite3_column_text16(stmt, i) is var p && p != IntPtr.Zero ? Marshal.PtrToStringUni(p) : null;
                    rows.Add(row);
                }
                if (rc != Done) Check(db, rc);
            }
            finally
            {
                sqlite3_finalize(stmt);
            }
        });
        return rows;
    }

    /// <summary>Runs statements on a file, creating it if needed (tests build their databases with it).</summary>
    public static void Execute(string path, string sql) =>
        Use(path, OpenReadWrite | OpenCreate, db => Check(db, sqlite3_exec(db, Utf8(sql), IntPtr.Zero, IntPtr.Zero, out _)));

    static void Use(string path, int flags, Action<IntPtr> work)
    {
        var rc = sqlite3_open_v2(Utf8(path), out var db, flags, IntPtr.Zero);
        try
        {
            Check(db, rc);
            sqlite3_busy_timeout(db, 3000);
            work(db);
        }
        finally
        {
            sqlite3_close_v2(db);
        }
    }

    static void Check(IntPtr db, int rc)
    {
        if (rc == Ok) return;
        var message = db != IntPtr.Zero && sqlite3_errmsg16(db) is var p && p != IntPtr.Zero ? Marshal.PtrToStringUni(p) : null;
        throw new InvalidDataException("SQLite: " + (message ?? "error " + rc));
    }

    static byte[] Utf8(string text) => Encoding.UTF8.GetBytes(text + "\0");

    [DllImport(Dll, CallingConvention = CallingConvention.StdCall)]
    static extern int sqlite3_open_v2(byte[] filename, out IntPtr db, int flags, IntPtr vfs);
    [DllImport(Dll, CallingConvention = CallingConvention.StdCall)]
    static extern int sqlite3_close_v2(IntPtr db);
    [DllImport(Dll, CallingConvention = CallingConvention.StdCall)]
    static extern int sqlite3_busy_timeout(IntPtr db, int ms);
    [DllImport(Dll, CallingConvention = CallingConvention.StdCall, CharSet = CharSet.Unicode)]
    static extern int sqlite3_prepare16_v2(IntPtr db, string sql, int bytes, out IntPtr stmt, IntPtr tail);
    [DllImport(Dll, CallingConvention = CallingConvention.StdCall)]
    static extern int sqlite3_step(IntPtr stmt);
    [DllImport(Dll, CallingConvention = CallingConvention.StdCall)]
    static extern int sqlite3_column_count(IntPtr stmt);
    [DllImport(Dll, CallingConvention = CallingConvention.StdCall)]
    static extern IntPtr sqlite3_column_text16(IntPtr stmt, int column);
    [DllImport(Dll, CallingConvention = CallingConvention.StdCall)]
    static extern int sqlite3_finalize(IntPtr stmt);
    [DllImport(Dll, CallingConvention = CallingConvention.StdCall)]
    static extern IntPtr sqlite3_errmsg16(IntPtr db);
    [DllImport(Dll, CallingConvention = CallingConvention.StdCall)]
    static extern int sqlite3_exec(IntPtr db, byte[] sql, IntPtr callback, IntPtr arg, out IntPtr error);
}
