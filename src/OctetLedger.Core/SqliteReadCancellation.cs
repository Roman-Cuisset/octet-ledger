using Microsoft.Data.Sqlite;
using SQLitePCL;

namespace OctetLedger.Core;

internal static class SqliteReadCancellation
{
    internal const int Interrupted = 9;

    internal static IDisposable? Observe(SqliteCommand command, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!token.CanBeCanceled) return null;
        var handle = command.Connection?.Handle ?? throw new InvalidOperationException("A live SQLite connection is required.");
        // The ADO.NET Cancel method does not interrupt SQLite execution. Observe the
        // token inside long aggregates that may do work before yielding their first row.
        raw.sqlite3_progress_handler(handle, 8192, static state => ((CancellationToken)state).IsCancellationRequested ? 1 : 0, token);
        return new ProgressScope(handle);
    }

    private sealed class ProgressScope(sqlite3 handle) : IDisposable
    {
        public void Dispose() => raw.sqlite3_progress_handler(handle, 0, null, null);
    }
}
