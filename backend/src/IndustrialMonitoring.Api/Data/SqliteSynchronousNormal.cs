using System.Data.Common;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace IndustrialMonitoring.Api.Data;

/// <summary>
/// Uses synchronous=NORMAL, the setting SQLite recommends for WAL. The default (FULL) waits for the disk on
/// every commit, which took ~30 ms per telemetry sample. NORMAL syncs at checkpoints: a crash of the
/// application loses nothing and the file cannot be corrupted; only a power failure can lose the last commits.
/// The setting belongs to a connection, not to the file, so it is applied whenever one is opened.
/// </summary>
public sealed class SqliteSynchronousNormal : DbConnectionInterceptor
{
    private const string Sql = "PRAGMA synchronous=NORMAL;";

    public override void ConnectionOpened(DbConnection connection, ConnectionEndEventData eventData)
    {
        using var command = connection.CreateCommand();
        command.CommandText = Sql;
        command.ExecuteNonQuery();
    }

    public override async Task ConnectionOpenedAsync(DbConnection connection, ConnectionEndEventData eventData, CancellationToken cancellationToken = default)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = Sql;
        await command.ExecuteNonQueryAsync(cancellationToken);
    }
}
