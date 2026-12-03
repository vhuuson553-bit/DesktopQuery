using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace DesktopSearch;

internal sealed class WindowsSqlite : IDisposable
{
    private static readonly Native.Collation CompareOrdinalIgnoreCase =
        (_, leftBytes, left, rightBytes, right) => StringComparer.OrdinalIgnoreCase.Compare(
            Marshal.PtrToStringUni(left, leftBytes / sizeof(char)),
            Marshal.PtrToStringUni(right, rightBytes / sizeof(char)));
    private IntPtr handle;

    public WindowsSqlite(string path, bool readOnly = false)
    {
        var result = Native.Open(path, out handle, readOnly ? 1 : 6, IntPtr.Zero);
        if (result != 0)
        {
            var message = ErrorMessage;
            Dispose();
            throw new IOException($"无法打开本地索引（{result}）：{message}");
        }
        Native.BusyTimeout(handle, 5000);
    }

    internal string ErrorMessage => handle == IntPtr.Zero ? "" : Marshal.PtrToStringUTF8(Native.Error(handle)) ?? "";
    internal void Check(int code)
    {
        if (code != 0)
            throw new IOException($"本地索引错误（{code}）：{ErrorMessage}");
    }

    public void Execute(string sql)
    {
        Check(Native.Exec(handle, sql, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero));
    }

    public Statement Prepare(string sql)
    {
        Check(Native.Prepare(handle, sql, -1, out var statement, IntPtr.Zero));
        return new Statement(this, statement);
    }

    public void Interrupt() => Native.Interrupt(handle);

    internal void RegisterOrdinalIgnoreCaseCollation() =>
        Check(Native.CreateCollation(handle, "ORDINAL_NOCASE", Native.Utf16, IntPtr.Zero, CompareOrdinalIgnoreCase));

    // 最近一条 INSERT/UPDATE/DELETE 影响的行数，用来维护内存里的记录计数。
    public int Changes() => Native.Changes(handle);

    public void Dispose()
    {
        if (handle != IntPtr.Zero)
        {
            Native.Close(handle);
            handle = IntPtr.Zero;
        }
    }

    internal sealed class Statement(WindowsSqlite db, IntPtr statementHandle) : IDisposable
    {
        private static readonly IntPtr Transient = new(-1);
        private IntPtr handle = statementHandle;
        // 每条 statement 复用自己的绑定缓冲；SQLITE_TRANSIENT 让 SQLite 立即拷贝，缓冲可以下一轮复用。
        private byte[] bindBuffer = new byte[256];

        public void Bind(int index, string? value)
        {
            if (value is null)
            {
                db.Check(Native.BindNull(handle, index));
                return;
            }
            var needed = Encoding.UTF8.GetByteCount(value);
            if (bindBuffer.Length < needed)
                bindBuffer = new byte[Math.Max(needed, bindBuffer.Length * 2)];
            Encoding.UTF8.GetBytes(value, bindBuffer);
            db.Check(Native.BindText(handle, index, bindBuffer, needed, Transient));
        }

        public void Bind(int index, long value) => db.Check(Native.BindInteger(handle, index, value));
        public string? Text(int column)
        {
            var value = Native.ColumnText(handle, column);
            return value == IntPtr.Zero ? null : Marshal.PtrToStringUTF8(value, Native.ColumnBytes(handle, column));
        }
        public long Integer(int column) => Native.ColumnInteger(handle, column);

        public bool Step()
        {
            switch (Native.Step(handle))
            {
                case 100: return true;
                case 101: return false;
                case var code: db.Check(code); return false;
            }
        }

        public void Reset()
        {
            Native.Reset(handle);
            db.Check(Native.ClearBindings(handle));
        }

        public void Run()
        {
            Step();
            Reset();
        }

        public void Dispose()
        {
            var h = Interlocked.Exchange(ref handle, IntPtr.Zero);
            if (h != IntPtr.Zero)
                Native.Finalize(h);
        }
    }

    private static class Native
    {
        private const string Library = "winsqlite3.dll";
        internal const int Utf16 = 4;

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        internal delegate int Collation(IntPtr argument, int leftBytes, IntPtr left, int rightBytes, IntPtr right);

        [DllImport(Library, EntryPoint = "sqlite3_open_v2", CallingConvention = CallingConvention.Cdecl)]
        internal static extern int Open([MarshalAs(UnmanagedType.LPUTF8Str)] string path, out IntPtr db, int flags, IntPtr vfs);
        [DllImport(Library, EntryPoint = "sqlite3_create_collation", CallingConvention = CallingConvention.Cdecl)]
        internal static extern int CreateCollation(IntPtr db, [MarshalAs(UnmanagedType.LPUTF8Str)] string name,
            int encoding, IntPtr argument, Collation compare);
        [DllImport(Library, EntryPoint = "sqlite3_close_v2", CallingConvention = CallingConvention.Cdecl)]
        internal static extern int Close(IntPtr db);
        [DllImport(Library, EntryPoint = "sqlite3_busy_timeout", CallingConvention = CallingConvention.Cdecl)]
        internal static extern int BusyTimeout(IntPtr db, int milliseconds);
        [DllImport(Library, EntryPoint = "sqlite3_errmsg", CallingConvention = CallingConvention.Cdecl)]
        internal static extern IntPtr Error(IntPtr db);
        [DllImport(Library, EntryPoint = "sqlite3_exec", CallingConvention = CallingConvention.Cdecl)]
        internal static extern int Exec(IntPtr db, [MarshalAs(UnmanagedType.LPUTF8Str)] string sql, IntPtr callback, IntPtr argument, IntPtr error);
        [DllImport(Library, EntryPoint = "sqlite3_prepare_v2", CallingConvention = CallingConvention.Cdecl)]
        internal static extern int Prepare(IntPtr db, [MarshalAs(UnmanagedType.LPUTF8Str)] string sql, int length, out IntPtr statement, IntPtr tail);
        [DllImport(Library, EntryPoint = "sqlite3_step", CallingConvention = CallingConvention.Cdecl)]
        internal static extern int Step(IntPtr statement);
        [DllImport(Library, EntryPoint = "sqlite3_reset", CallingConvention = CallingConvention.Cdecl)]
        internal static extern int Reset(IntPtr statement);
        [DllImport(Library, EntryPoint = "sqlite3_clear_bindings", CallingConvention = CallingConvention.Cdecl)]
        internal static extern int ClearBindings(IntPtr statement);
        [DllImport(Library, EntryPoint = "sqlite3_finalize", CallingConvention = CallingConvention.Cdecl)]
        internal static extern int Finalize(IntPtr statement);
        [DllImport(Library, EntryPoint = "sqlite3_bind_text", CallingConvention = CallingConvention.Cdecl)]
        internal static extern int BindText(IntPtr statement, int index, byte[] value, int bytes, IntPtr destructor);
        [DllImport(Library, EntryPoint = "sqlite3_bind_int64", CallingConvention = CallingConvention.Cdecl)]
        internal static extern int BindInteger(IntPtr statement, int index, long value);
        [DllImport(Library, EntryPoint = "sqlite3_bind_null", CallingConvention = CallingConvention.Cdecl)]
        internal static extern int BindNull(IntPtr statement, int index);
        [DllImport(Library, EntryPoint = "sqlite3_column_text", CallingConvention = CallingConvention.Cdecl)]
        internal static extern IntPtr ColumnText(IntPtr statement, int index);
        [DllImport(Library, EntryPoint = "sqlite3_column_bytes", CallingConvention = CallingConvention.Cdecl)]
        internal static extern int ColumnBytes(IntPtr statement, int index);
        [DllImport(Library, EntryPoint = "sqlite3_column_int64", CallingConvention = CallingConvention.Cdecl)]
        internal static extern long ColumnInteger(IntPtr statement, int index);
        [DllImport(Library, EntryPoint = "sqlite3_interrupt", CallingConvention = CallingConvention.Cdecl)]
        internal static extern void Interrupt(IntPtr db);
        [DllImport(Library, EntryPoint = "sqlite3_changes", CallingConvention = CallingConvention.Cdecl)]
        internal static extern int Changes(IntPtr db);
    }
}
