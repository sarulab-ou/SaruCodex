using System.Runtime.InteropServices;
using System.Text;

namespace SaruCodex.Core.History;

// The production wrapper deliberately exposes no writable connection or SQL execution API.
internal sealed class NativeSqlite : IDisposable
{
    private IntPtr _database;
    private const int Ok = 0, Row = 100, Done = 101;

    public NativeSqlite(string path)
    {
        // READONLY | FULLMUTEX. Do not use immutable: an active Codex database can contain WAL data.
        int result = Open(Utf8(path), out _database, 0x00000001 | 0x00010000, IntPtr.Zero);
        if (result != Ok)
        {
            Dispose();
            throw new IntegrationException("保存履歴を読み取り専用で開けません。Codexのデータ保存先とアクセス権を確認してください。");
        }
        BusyTimeout(_database, 1000);
    }

    public IReadOnlyList<string?[]> Query(string sql, IReadOnlyList<object?> parameters, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        // The connection is used only on the calling worker. Interrupt is safe from another thread.
        using var registration = token.Register(() => Interrupt(_database));
        int result = Prepare(_database, Utf8(sql), -1, out var statement, IntPtr.Zero);
        if (result != Ok) throw Failure(token);
        try
        {
            for (int i = 0; i < parameters.Count; i++)
            {
                result = parameters[i] switch
                {
                    null => BindNull(statement, i + 1),
                    long number => BindInt64(statement, i + 1, number),
                    int number => BindInt64(statement, i + 1, number),
                    double number => BindDouble(statement, i + 1, number),
                    string text => BindText(statement, i + 1, Utf8(text), -1, new IntPtr(-1)),
                    _ => throw new ArgumentException("Unsupported SQLite parameter type.")
                };
                if (result != Ok) throw Failure(token);
            }
            var rows = new List<string?[]>();
            int count = ColumnCount(statement);
            while ((result = Step(statement)) == Row)
            {
                token.ThrowIfCancellationRequested();
                var row = new string?[count];
                for (int i = 0; i < count; i++)
                {
                    if (ColumnType(statement, i) == 5) continue;
                    var value = ColumnText(statement, i);
                    row[i] = Marshal.PtrToStringUTF8(value, ColumnBytes(statement, i));
                }
                rows.Add(row);
            }
            if (result != Done) throw Failure(token);
            token.ThrowIfCancellationRequested();
            return rows;
        }
        finally { FinalizeStatement(statement); }
    }

    private static Exception Failure(CancellationToken token) => token.IsCancellationRequested
        ? new OperationCanceledException(token)
        : new IntegrationException("保存履歴の読み取りに失敗しました。使用中または現在のデータ形式が未対応です。しばらくして更新してください。");

    public void Dispose()
    {
        if (_database == IntPtr.Zero) return;
        Close(_database);
        _database = IntPtr.Zero;
    }

    private static byte[] Utf8(string value) => Encoding.UTF8.GetBytes(value + '\0');

    private const string Library = "winsqlite3.dll";
    [DllImport(Library, EntryPoint = "sqlite3_open_v2", CallingConvention = CallingConvention.Cdecl)]
    private static extern int Open(byte[] name, out IntPtr database, int flags, IntPtr vfs);
    [DllImport(Library, EntryPoint = "sqlite3_close_v2", CallingConvention = CallingConvention.Cdecl)]
    private static extern int Close(IntPtr database);
    [DllImport(Library, EntryPoint = "sqlite3_busy_timeout", CallingConvention = CallingConvention.Cdecl)]
    private static extern int BusyTimeout(IntPtr database, int milliseconds);
    [DllImport(Library, EntryPoint = "sqlite3_interrupt", CallingConvention = CallingConvention.Cdecl)]
    private static extern void Interrupt(IntPtr database);
    [DllImport(Library, EntryPoint = "sqlite3_prepare_v2", CallingConvention = CallingConvention.Cdecl)]
    private static extern int Prepare(IntPtr database, byte[] sql, int bytes, out IntPtr statement, IntPtr tail);
    [DllImport(Library, EntryPoint = "sqlite3_step", CallingConvention = CallingConvention.Cdecl)]
    private static extern int Step(IntPtr statement);
    [DllImport(Library, EntryPoint = "sqlite3_finalize", CallingConvention = CallingConvention.Cdecl)]
    private static extern int FinalizeStatement(IntPtr statement);
    [DllImport(Library, EntryPoint = "sqlite3_bind_text", CallingConvention = CallingConvention.Cdecl)]
    private static extern int BindText(IntPtr statement, int index, byte[] value, int bytes, IntPtr destructor);
    [DllImport(Library, EntryPoint = "sqlite3_bind_int64", CallingConvention = CallingConvention.Cdecl)]
    private static extern int BindInt64(IntPtr statement, int index, long value);
    [DllImport(Library, EntryPoint = "sqlite3_bind_double", CallingConvention = CallingConvention.Cdecl)]
    private static extern int BindDouble(IntPtr statement, int index, double value);
    [DllImport(Library, EntryPoint = "sqlite3_bind_null", CallingConvention = CallingConvention.Cdecl)]
    private static extern int BindNull(IntPtr statement, int index);
    [DllImport(Library, EntryPoint = "sqlite3_column_count", CallingConvention = CallingConvention.Cdecl)]
    private static extern int ColumnCount(IntPtr statement);
    [DllImport(Library, EntryPoint = "sqlite3_column_type", CallingConvention = CallingConvention.Cdecl)]
    private static extern int ColumnType(IntPtr statement, int index);
    [DllImport(Library, EntryPoint = "sqlite3_column_text", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr ColumnText(IntPtr statement, int index);
    [DllImport(Library, EntryPoint = "sqlite3_column_bytes", CallingConvention = CallingConvention.Cdecl)]
    private static extern int ColumnBytes(IntPtr statement, int index);
}
