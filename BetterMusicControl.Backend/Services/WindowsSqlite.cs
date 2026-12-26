using System.Runtime.InteropServices;
using System.Text;

namespace BetterMusicControl.Services;

/// <summary>
/// Minimal read-only access to the SQLite engine shipped with Windows
/// (winsqlite3.dll). Used only on temporary decoded snapshots; player
/// databases are never modified or locked in place.
/// </summary>
internal static class WindowsSqlite
{
    private const int OpenReadOnly = 0x00000001;
    private const int OpenUri = 0x00000040;
    private const int SqliteError = 1;
    private const int Row = 100;
    private const int Done = 101;

    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int sqlite3_open_v2(byte[] filename, out nint database, int flags, nint vfs);

    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int sqlite3_close(nint database);

    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int sqlite3_prepare_v2(
        nint database, byte[] sql, int byteCount, out nint statement, out nint tail);

    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int sqlite3_step(nint statement);

    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int sqlite3_finalize(nint statement);

    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern nint sqlite3_column_text(nint statement, int column);

    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int sqlite3_column_bytes(nint statement, int column);

    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int sqlite3_column_count(nint statement);

    internal static string BuildImmutableSqliteUri(string databasePath)
    {
        var uri = new Uri(databasePath, UriKind.Absolute);
        var abs = uri.AbsoluteUri;
        if (uri.IsUnc
            && abs.StartsWith("file://", StringComparison.OrdinalIgnoreCase)
            && !abs.StartsWith("file:////", StringComparison.OrdinalIgnoreCase))
        {
            abs = "file:////" + abs["file://".Length..];
        }

        return abs + "?immutable=1";
    }

    public static List<string[]> ReadRows(string databasePath, string sql)
    {
        var rows = new List<string[]>();
        var uri = BuildImmutableSqliteUri(databasePath);
        var result = sqlite3_open_v2(ToUtf8Z(uri), out var database, OpenReadOnly | OpenUri, nint.Zero);
        if (result != 0 || database == nint.Zero)
        {
            if (database != nint.Zero)
            {
                sqlite3_close(database);
            }

            throw new InvalidDataException($"SQLite open failed ({result}).");
        }

        try
        {
            var sqlBytes = ToUtf8Z(sql);
            result = sqlite3_prepare_v2(
                database, sqlBytes, sqlBytes.Length - 1, out var statement, out _);
            if (result != 0 || statement == nint.Zero)
            {
                if (statement != nint.Zero)
                {
                    sqlite3_finalize(statement);
                }

                if (result == SqliteError)
                {
                    return rows;
                }

                throw new InvalidDataException($"SQLite prepare failed ({result}).");
            }

            try
            {
                var columnCount = sqlite3_column_count(statement);
                int stepResult;
                while ((stepResult = sqlite3_step(statement)) == Row)
                {
                    var row = new string[Math.Max(0, columnCount)];
                    for (var column = 0; column < row.Length; column++)
                    {
                        var pointer = sqlite3_column_text(statement, column);
                        var length = sqlite3_column_bytes(statement, column);
                        if (pointer == nint.Zero || length <= 0)
                        {
                            row[column] = string.Empty;
                            continue;
                        }

                        var buffer = new byte[length];
                        Marshal.Copy(pointer, buffer, 0, length);
                        row[column] = Encoding.UTF8.GetString(buffer);
                    }

                    rows.Add(row);
                }

                if (stepResult != Done)
                {
                    throw new InvalidDataException($"SQLite step aborted ({stepResult}).");
                }
            }
            finally
            {
                sqlite3_finalize(statement);
            }
        }
        finally
        {
            sqlite3_close(database);
        }

        return rows;
    }

    private static byte[] ToUtf8Z(string text)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        var nulled = new byte[bytes.Length + 1];
        Buffer.BlockCopy(bytes, 0, nulled, 0, bytes.Length);
        return nulled;
    }
}
