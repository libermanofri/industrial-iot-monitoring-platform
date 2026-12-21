using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using IndustrialMonitoring.Api.Alerts;
using IndustrialMonitoring.Api.Data;
using IndustrialMonitoring.Api.Messaging;
using IndustrialMonitoring.Api.Monitoring;
using IndustrialMonitoring.Api.Options;
using IndustrialMonitoring.Api.Processing;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace IndustrialMonitoring.Api.Tests;

/// <summary>Controllable clock for deterministic time-based tests.</summary>
public sealed class ManualTimeProvider(DateTimeOffset start) : TimeProvider
{
    private DateTimeOffset _now = start;
    public override DateTimeOffset GetUtcNow() => _now;
    public void Advance(TimeSpan by) => _now += by;
}

/// <summary>Real services wired with an in-memory SQLite database (no broker needed).</summary>
public sealed class TestHost : IDisposable
{
    private readonly SqliteConnection _connection = new("Data Source=:memory:");
    public ServiceProvider Services { get; }
    public ManualTimeProvider Clock { get; } = new(new DateTimeOffset(2026, 12, 21, 18, 0, 0, TimeSpan.Zero));

    public TestHost(int recoveryDelaySeconds = 5)
    {
        _connection.Open();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<AppDbContext>(o => o.UseSqlite(_connection));
        services.AddSingleton<TimeProvider>(Clock);
        services.Configure<AlertRuleOptions>(o => o.RecoveryDelaySeconds = recoveryDelaySeconds);
        services.Configure<MonitoringOptions>(_ => { });
        services.Configure<MqttOptions>(o => o.SiteId = "site01");
        services.AddSingleton(Channel.CreateUnbounded<InboundMqttMessage>());
        services.AddSingleton<DeviceStateStore>();
        services.AddSingleton<SiteStatusStore>();
        services.AddSingleton<AlertManager>();
        services.AddSingleton<TelemetryIngestionService>();
        services.AddSingleton<StaleDeviceMonitor>();
        Services = services.BuildServiceProvider();
        using var scope = Services.CreateScope();
        scope.ServiceProvider.GetRequiredService<AppDbContext>().Database.EnsureCreated();
    }

    public T Get<T>() where T : notnull => Services.GetRequiredService<T>();

    public AppDbContext NewDb() => Services.CreateScope().ServiceProvider.GetRequiredService<AppDbContext>();

    public InboundMqttMessage Telemetry(string deviceId, string deviceType, long sequence, object metrics,
        string session = "s1", DateTimeOffset? timestamp = null, bool retain = false)
    {
        var payload = JsonSerializer.Serialize(new
        {
            schemaVersion = 1, siteId = "site01", deviceId, deviceType, gatewayId = "gateway01",
            sessionId = session, sequence, timestamp = timestamp ?? Clock.GetUtcNow(), metrics,
        });
        return new InboundMqttMessage($"industrial/site01/{deviceId}/telemetry", Encoding.UTF8.GetBytes(payload),
            retain, false, Clock.GetUtcNow().UtcDateTime);
    }

    public static DeviceSnapshot Snapshot(string deviceId, string type, object metrics) =>
        new(deviceId, type, JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(JsonSerializer.Serialize(metrics))!);

    public void Dispose()
    {
        Services.Dispose();
        _connection.Dispose();
    }
}
