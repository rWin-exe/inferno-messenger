using System.Data.Common;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Inferno.Server.Data;

/// <summary>
/// Applies Inferno's pragmas and registers <see cref="InfernoDbFunctions"/>
/// on every opened SQLite connection.
/// <para>
/// <c>secure_delete</c> overwrites deleted content with zeros in the
/// database file instead of only marking its pages free. It is a setting of
/// the connection, hence set here. It does not reach copies outside the
/// file: older snapshots, the write-ahead log until its next checkpoint
/// rewrites it, and whatever the file system or an SSD keeps of old blocks.
/// </para>
/// </summary>
public sealed class SqlitePragmaInterceptor : DbConnectionInterceptor
{
    public override void ConnectionOpened(DbConnection connection, ConnectionEndEventData eventData)
    {
        ApplyPragmas(connection);
    }

    public override async Task ConnectionOpenedAsync(
        DbConnection connection,
        ConnectionEndEventData eventData,
        CancellationToken cancellationToken = default)
    {
        ApplyPragmas(connection);
        await Task.CompletedTask;
    }

    private static void ApplyPragmas(DbConnection connection)
    {
        if (connection is SqliteConnection sqlite)
        {
            sqlite.CreateFunction(
                InfernoDbFunctions.UnicodeLowerName,
                (string? value) => value?.ToLowerInvariant(),
                isDeterministic: true);
        }

        using var command = connection.CreateCommand();
        if (IsReadOnly(connection))
        {
            // EF opens a read-only connection to see whether the database
            // exists, before every migration check. Switching the journal
            // mode writes the file header: on a database that is not in WAL
            // mode yet (a snapshot put back in place, VACUUM INTO writes
            // rollback mode) that failed with "attempt to write a readonly
            // database", and the server did not start. The first writing
            // connection switches the mode.
            command.CommandText = """
                PRAGMA busy_timeout = 5000;
                PRAGMA foreign_keys = ON;
                """;
            command.ExecuteNonQuery();
            return;
        }

        command.CommandText = """
            PRAGMA journal_mode = WAL;
            PRAGMA synchronous = NORMAL;
            PRAGMA busy_timeout = 5000;
            PRAGMA foreign_keys = ON;
            PRAGMA secure_delete = ON;
            """;
        command.ExecuteNonQuery();
    }

    private static bool IsReadOnly(DbConnection connection) =>
        connection.ConnectionString.Contains("Mode=ReadOnly", StringComparison.OrdinalIgnoreCase);
}
