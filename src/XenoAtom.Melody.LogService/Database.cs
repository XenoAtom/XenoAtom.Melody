// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Runtime.InteropServices;
using System.Text;
using XenoAtom.Melody.Runtime;
using static XenoAtom.Interop.sqlite;

namespace XenoAtom.Melody.LogService;

/// <summary>An error of SQLite.</summary>
internal sealed class DatabaseException(int code, string message) : Exception($"SQLite error {code}: {message}")
{
    /// <summary>The primary result code, without its extension.</summary>
    public int Code { get; } = code & 0xFF;
}

/// <summary>The part of SQLite that the log needs: one connection, used by one thread at a time.</summary>
internal sealed unsafe class Database : IDisposable
{
    /// <summary>The SQLite library of the system image. Tests use the one of their host.</summary>
    internal static string LibraryName { get; set; } = "libsqlite3.so.0";

    private sqlite3 _handle;

    static Database() => SqliteDllImporterResolver = static (_, _, _) => NativeLibrary.Load(LibraryName);

    internal Database(string path)
    {
        int result = sqlite3_open_v2(HostPath.GetFullPath(path), out _handle, SQLITE_OPEN_READWRITE | SQLITE_OPEN_CREATE | SQLITE_OPEN_NOMUTEX | SQLITE_OPEN_NOFOLLOW, default(ReadOnlySpan<char>));
        if (result == SQLITE_OK) return;
        DatabaseException error = CreateError(result);
        Dispose();
        throw error;
    }

    internal long LastInsertedId => sqlite3_last_insert_rowid(_handle);

    internal bool InTransaction => sqlite3_get_autocommit(_handle) == 0;

    internal void Execute(string sql) => Check(sqlite3_exec(_handle, sql, null));

    internal Statement Prepare(string sql)
    {
        Check(sqlite3_prepare_v2(_handle, Encoding.UTF8.GetBytes(sql), out sqlite3_stmt statement));
        return new Statement(this, statement);
    }

    internal long GetInt64(string sql)
    {
        using Statement statement = Prepare(sql);
        return statement.Step() ? statement.GetInt64(0) : 0;
    }

    internal void Check(int result)
    {
        if (result != SQLITE_OK) throw CreateError(result);
    }

    internal DatabaseException CreateError(int result) => new(result, _handle == default ? "no connection" : sqlite3_errmsg(_handle) ?? string.Empty);

    /// <summary>Closes the connection. Statements that are still open keep it alive, so dispose them first.</summary>
    public void Dispose()
    {
        if (_handle == default) return;
        _ = sqlite3_close_v2(_handle);
        _handle = default;
    }
}

/// <summary>A prepared statement. Parameters start at 1, columns at 0.</summary>
internal sealed unsafe class Statement(Database database, sqlite3_stmt handle) : IDisposable
{
    private sqlite3_stmt _handle = handle;

    // In "using var s = db.Prepare(...).Bind(...)" disposal starts only after the last bind.
    // Leaving the native statement alive would keep even a closed connection and its locks alive.
    private void CheckBinding(int result)
    {
        if (result == SQLITE_OK) return;
        DatabaseException error = database.CreateError(result);
        Dispose();
        throw error;
    }

    internal Statement Bind(int index, long value)
    {
        CheckBinding(sqlite3_bind_int64(_handle, index, value));
        return this;
    }

    internal Statement Bind(int index, string? value) => value is null ? BindNull(index) : Bind(index, Encoding.UTF8.GetBytes(value));

    internal Statement Bind(int index, ReadOnlySpan<byte> utf8)
    {
        byte empty = 0;
        fixed (byte* text = utf8)
        {
            // A null pointer would be a NULL. -1 is SQLITE_TRANSIENT: SQLite copies the text.
            CheckBinding(sqlite3_bind_text(_handle, index, text is null ? &empty : text, utf8.Length, (delegate* unmanaged[Cdecl]<void*, void>)(nint)(-1)));
        }

        return this;
    }

    internal Statement BindNull(int index)
    {
        CheckBinding(sqlite3_bind_null(_handle, index));
        return this;
    }

    /// <summary>Goes to the next row.</summary>
    /// <returns><see langword="false"/> after the last one. The statement can then run again.</returns>
    internal bool Step()
    {
        int result = sqlite3_step(_handle);
        if (result == SQLITE_ROW) return true;
        DatabaseException? error = result == SQLITE_DONE ? null : database.CreateError(result);
        _ = sqlite3_reset(_handle);
        return error is null ? false : throw error;
    }

    /// <summary>Ends a run before its last row. Until then, it keeps the database from removing what it reads.</summary>
    internal void Reset() => _ = sqlite3_reset(_handle);

    /// <summary>Runs a statement of which only the first row matters.</summary>
    internal bool StepOnce(out long value)
    {
        bool found = Step();
        value = found ? GetInt64(0) : 0;
        if (found) Reset();
        return found;
    }

    internal long GetInt64(int column) => sqlite3_column_int64(_handle, column);

    internal string? GetText(int column)
    {
        byte* text = sqlite3_column_text(_handle, column);
        return text is null ? null : Encoding.UTF8.GetString(text, sqlite3_column_bytes(_handle, column));
    }

    public void Dispose()
    {
        if (_handle == default) return;
        _ = sqlite3_finalize(_handle);
        _handle = default;
    }
}
