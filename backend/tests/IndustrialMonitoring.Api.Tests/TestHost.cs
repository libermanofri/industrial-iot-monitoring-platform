using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using IndustrialMonitoring.Api.Alerts;
using IndustrialMonitoring.Api.Data;
using IndustrialMonitoring.Api.Domain;
using IndustrialMonitoring.Api.Maintenance;
using IndustrialMonitoring.Api.Messaging;
using IndustrialMonitoring.Api.Monitoring;
using IndustrialMonitoring.Api.Options;
using IndustrialMonitoring.Api.Processing;
using IndustrialMonitoring.Api.Security;
using IndustrialMonitoring.Api.Simulation;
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
    public static readonly SiteInventory Inventory = new(
    [
        new Site("site01", "Tel Aviv Data Center", "gateway01"),
        new Site("site02", "Haifa Data Center", "gateway02"),
        new Site("site03", "Beer Sheva Data Center", "gateway03"),
    ]);

    private readonly SqliteConnection _connection;
    private readonly bool _ownsConnection;
    public ServiceProvider Services { get; }
    public ManualTimeProvider Clock { get; }
    public FakePublisher Publisher { get; } = new();

    /// <summary>Pass the connection and clock of another host to simulate a backend restart on the same database.</summary>
    public TestHost(int recoveryDelaySeconds = 5, TestHost? restartOf = null)
    {
        Clock = restartOf?.Clock ?? new(new DateTimeOffset(2026, 12, 21, 18, 0, 0, TimeSpan.Zero));
        _ownsConnection = restartOf is null;
        _connection = restartOf?._connection ?? new("Data Source=:memory:");
        if (_ownsConnection) _connection.Open();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<AppDbContext>(o => o.UseSqlite(_connection));
        services.AddSingleton<TimeProvider>(Clock);
        services.Configure<AlertRuleOptions>(o => o.RecoveryDelaySeconds = recoveryDelaySeconds);
        services.Configure<MonitoringOptions>(_ => { });
        services.AddSingleton(Inventory);
        services.AddSingleton<IMqttPublisher>(Publisher);
        services.AddSingleton(Channel.CreateUnbounded<InboundMqttMessage>());
        services.AddSingleton<DeviceStateStore>();
        services.AddSingleton<SiteStatusStore>();
        services.AddSingleton<AlertManager>();
        services.AddSingleton<AuditService>();
        services.AddSingleton<MaintenanceService>();
        services.AddSingleton<TelemetryHealthTracker>();
        services.AddSingleton<SimulationCommandTracker>();
        services.AddSingleton<SimulationService>();
        services.AddSingleton<TelemetryIngestionService>();
        services.AddSingleton<StaleDeviceMonitor>();
        Services = services.BuildServiceProvider();
        using var scope = Services.CreateScope();
        scope.ServiceProvider.GetRequiredService<AppDbContext>().Database.Migrate(); // the real migrations, not the model
    }

    /// <summary>The backend has been connected long enough to judge missing telemetry.</summary>
    public void BrokerConnected() =>
        Get<SiteStatusStore>().Broker = new BrokerLink(true, Clock.GetUtcNow().UtcDateTime.AddMinutes(-1));

    public DeviceStateView State(string deviceId, string siteId = "site01") =>
        Get<DeviceStateStore>().Find(new DeviceKey(siteId, deviceId))!.View();

    public T Get<T>() where T : notnull => Services.GetRequiredService<T>();

    public AppDbContext NewDb() => Services.CreateScope().ServiceProvider.GetRequiredService<AppDbContext>();

    public InboundMqttMessage Telemetry(string deviceId, string deviceType, long sequence, object metrics,
        string session = "s1", DateTimeOffset? timestamp = null, bool retain = false, string siteId = "site01",
        string? gatewayId = null, double? pollDurationMs = null)
    {
        var payload = JsonSerializer.Serialize(new
        {
            schemaVersion = 1, siteId, deviceId, deviceType, gatewayId = gatewayId ?? siteId.Replace("site", "gateway"),
            sessionId = session, sequence, timestamp = timestamp ?? Clock.GetUtcNow(), pollDurationMs, metrics,
        });
        return new InboundMqttMessage($"industrial/{siteId}/{deviceId}/telemetry", Encoding.UTF8.GetBytes(payload),
            retain, false, Clock.GetUtcNow().UtcDateTime);
    }

    /// <summary>One valid, uneventful sample of a device.</summary>
    public InboundMqttMessage HealthySample(DeviceKey key, long sequence, string session = "s1")
    {
        var type = DeviceCatalog.Find(key.DeviceId)!.DeviceType;
        object metrics = type switch
        {
            "ups" => new { batteryPercentage = 100.0, onBattery = false, statusCode = 0 },
            "generator" => new { running = false, state = "standby", startFailure = false, fuelLevel = 86.0 },
            "hvac" => new { ambientTemperature = 22.0, coolingActive = true, fault = "none" },
            "electrical_panel" => new { mainsAvailable = true, overload = false },
            "ip_camera" => new { online = true, streamActive = true },
            _ => new { temperature = 23.0, available = true },
        };
        return Telemetry(key.DeviceId, type, sequence, metrics, session, siteId: key.SiteId);
    }

    public InboundMqttMessage Message(string topic, object payload, bool retain = false) =>
        new(topic, JsonSerializer.SerializeToUtf8Bytes(payload), retain, false, Clock.GetUtcNow().UtcDateTime);

    /// <summary>A sample of a device whose metrics passed (or partly failed) validation.</summary>
    public static DeviceSnapshot Snapshot(string deviceId, string type, object metrics, string siteId = "site01")
    {
        var all = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(JsonSerializer.Serialize(metrics))!;
        var (good, rejected) = TelemetryQuality.Assess(type, all);
        return new DeviceSnapshot(new DeviceKey(siteId, deviceId), type, good) { Rejected = rejected };
    }

    public void Dispose()
    {
        Services.Dispose();
        if (_ownsConnection) _connection.Dispose();
    }
}

/// <summary>Records published commands instead of sending them to a broker.</summary>
public sealed class FakePublisher : IMqttPublisher
{
    public List<(string Topic, object Payload)> Published { get; } = [];
    public bool IsConnected { get; set; } = true;

    public Task PublishJsonAsync<T>(string topic, T payload, CancellationToken ct)
    {
        if (!IsConnected) throw new InvalidOperationException("not connected");
        Published.Add((topic, payload!));
        return Task.CompletedTask;
    }
}
