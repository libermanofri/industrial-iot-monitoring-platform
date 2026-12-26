using IndustrialMonitoring.Api.Data;
using IndustrialMonitoring.Api.Domain;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace IndustrialMonitoring.Api.Tests;

public sealed class DatabaseTests : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"iiot-{Guid.NewGuid():N}", "test.db");

    private AppDbContext Open() => new(new DbContextOptionsBuilder<AppDbContext>().UseSqlite($"Data Source={_path};Pooling=False").Options);

    private async Task MigrateAsync()
    {
        await using var db = Open();
        await DatabaseInitializer.MigrateAsync(db, NullLogger.Instance);
    }

    private void Execute(string sql)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        using var connection = new SqliteConnection($"Data Source={_path};Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    [Fact]
    public async Task Fresh_database_is_migrated_and_repeated_startup_keeps_the_data()
    {
        await MigrateAsync();
        await using (var db = Open())
        {
            db.Events.Add(new EventLogEntry { Timestamp = DateTime.UtcNow, SiteId = "site01", Category = "Test", EventType = "Kept", Message = "x" });
            await db.SaveChangesAsync();
        }
        await MigrateAsync();
        await using var after = Open();
        Assert.Equal("Kept", after.Events.Single().EventType);
        Assert.Empty(await after.Database.GetPendingMigrationsAsync());
        Assert.Equal("wal", after.Database.SqlQueryRaw<string>("PRAGMA journal_mode").AsEnumerable().Single());
    }

    [Fact]
    public async Task Database_of_the_first_v2_build_is_upgraded_and_keeps_its_data()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        await using (var db = Open()) await db.GetService<IMigrator>().MigrateAsync("InitialV2");
        Execute("INSERT INTO \"Devices\" (\"SiteId\", \"DeviceId\", \"DeviceType\", \"DisplayName\", \"FirstSeenAt\", \"LastSessionId\", \"PreviousSessionId\", \"LastSequence\", "
            + "\"MessageCount\", \"LatestMetricsJson\", \"MetricQualityJson\", \"UnitsJson\", \"DuplicateCount\", \"LateCount\", \"InvalidMeasurementCount\", \"SequenceGapCount\", "
            + "\"MissingSampleCount\", \"RecoveredSampleCount\") VALUES ('site01', 'ups01', 'ups', 'UPS', '2026-12-24 10:00:00', 'b', 'a', 7, 9, '{\"batteryPercentage\":88}', '{}', '{}', 1, 2, 3, 4, 5, 6);");
        await MigrateAsync();
        await using var after = Open();
        var device = after.Devices.Single();
        Assert.Equal(("b", 7L, 9L, 5L, 6L), (device.LastSessionId, device.LastSequence, device.MessageCount, device.MissingSampleCount, device.OutOfOrderSampleCount));
        Assert.Contains("88", device.LatestMetricsJson);
        Assert.Empty(await after.Database.GetPendingMigrationsAsync());
    }

    [Fact]
    public void Migrations_match_the_model()
    {
        using var db = Open();
        Assert.False(db.Database.HasPendingModelChanges(), "The model changed: add a migration (see docs/DATABASE.md)");
    }

    [Fact]
    public async Task Version_1_database_is_refused_and_left_unchanged()
    {
        Execute("CREATE TABLE \"Devices\" (\"Id\" TEXT PRIMARY KEY); INSERT INTO \"Devices\" VALUES ('ups01');");
        var before = await File.ReadAllBytesAsync(_path);
        var ex = await Assert.ThrowsAsync<UnsupportedDatabaseException>(MigrateAsync);
        Assert.Contains("fresh backend-data volume", ex.Message);
        Assert.Equal(before, await File.ReadAllBytesAsync(_path));
    }

    [Fact]
    public async Task Database_of_a_newer_version_is_refused()
    {
        await MigrateAsync();
        Execute("INSERT INTO \"__EFMigrationsHistory\" VALUES ('29990101000000_FromTheFuture', '99.0.0');");
        var ex = await Assert.ThrowsAsync<UnsupportedDatabaseException>(MigrateAsync);
        Assert.Contains("FromTheFuture", ex.Message);
    }

    [Fact]
    public async Task File_that_is_not_a_database_is_refused_and_left_unchanged()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        var content = Enumerable.Repeat((byte)'x', 5000).ToArray();
        await File.WriteAllBytesAsync(_path, content);
        await Assert.ThrowsAsync<UnsupportedDatabaseException>(MigrateAsync);
        Assert.Equal(content, await File.ReadAllBytesAsync(_path));
    }

    [Fact]
    public async Task Unique_indexes_include_the_site()
    {
        await MigrateAsync();
        await using var db = Open();
        TelemetryRecord Row(string site) => new() { SiteId = site, DeviceId = "ups01", SessionId = "s", Sequence = 1, MetricsJson = "{}" };
        db.Telemetry.AddRange(Row("site01"), Row("site02"));
        await db.SaveChangesAsync();
        db.Telemetry.Add(Row("site01"));
        await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
    }

    public void Dispose()
    {
        if (Path.GetDirectoryName(_path) is { } dir && Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
    }
}
