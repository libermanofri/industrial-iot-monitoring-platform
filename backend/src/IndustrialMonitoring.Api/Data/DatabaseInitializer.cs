using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace IndustrialMonitoring.Api.Data;

/// <summary>The configured file is not a database this version may touch. The message tells the operator what to do.</summary>
public sealed class UnsupportedDatabaseException(string path, string problem) : Exception(
    $"Database '{path}' was left unchanged: {problem}. Version 2 does not convert or adopt other schemas. " +
    "Start it with its own Compose project and a fresh backend-data volume, or point Database__Path to a new file. " +
    "To use version 1 data, run version 1 (Git revision d66f097) with its original volume.");

/// <summary>Brings the database to the current schema before any background service starts.</summary>
public static class DatabaseInitializer
{
    private const string HistoryTable = "__EFMigrationsHistory";

    public static async Task MigrateAsync(AppDbContext db, ILogger logger, CancellationToken ct = default)
    {
        var path = new SqliteConnectionStringBuilder(db.Database.GetConnectionString()).DataSource;
        if (Path.GetDirectoryName(path) is { Length: > 0 } directory) Directory.CreateDirectory(directory);

        if (new FileInfo(path) is { Exists: true, Length: > 0 })
            await VerifyExistingAsync(path, db.Database.GetMigrations().ToHashSet(), ct);

        var pending = (await db.Database.GetPendingMigrationsAsync(ct)).ToList();
        await db.Database.MigrateAsync(ct);
        await db.Database.ExecuteSqlRawAsync("PRAGMA journal_mode=WAL;", ct);
        logger.LogInformation("SQLite database {Path} ready; {Count} migration(s) applied: {Migrations}",
            path, pending.Count, string.Join(", ", pending));
    }

    /// <summary>Read-only inspection, so an unexpected file is never modified.</summary>
    private static async Task VerifyExistingAsync(string path, HashSet<string> known, CancellationToken ct)
    {
        try
        {
            await using var connection = new SqliteConnection(
                new SqliteConnectionStringBuilder { DataSource = path, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
            await connection.OpenAsync(ct);

            var tables = await ReadColumnAsync(connection,
                "SELECT name FROM sqlite_master WHERE type = 'table' AND name NOT LIKE 'sqlite_%' AND name <> '__EFMigrationsLock'", ct);
            if (tables.Count == 0) return;
            var applied = tables.Contains(HistoryTable)
                ? await ReadColumnAsync(connection, $"SELECT MigrationId FROM \"{HistoryTable}\"", ct)
                : [];
            if (applied.Count == 0 && tables.Any(t => t != HistoryTable))
                throw new UnsupportedDatabaseException(path, "it has tables but no migration history (a version 1 or foreign database)");
            if (applied.FirstOrDefault(m => !known.Contains(m)) is { } unknown)
                throw new UnsupportedDatabaseException(path, $"it contains migration '{unknown}', which this build does not know (created by a newer or different version)");
        }
        catch (SqliteException ex)
        {
            throw new UnsupportedDatabaseException(path, $"it cannot be read as a SQLite database ({ex.Message})");
        }
    }

    private static async Task<List<string>> ReadColumnAsync(SqliteConnection connection, string sql, CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await using var reader = await command.ExecuteReaderAsync(ct);
        var values = new List<string>();
        while (await reader.ReadAsync(ct)) values.Add(reader.GetString(0));
        return values;
    }
}
