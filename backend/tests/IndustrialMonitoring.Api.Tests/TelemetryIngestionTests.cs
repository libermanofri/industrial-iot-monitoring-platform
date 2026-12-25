using IndustrialMonitoring.Api.Alerts;
using IndustrialMonitoring.Api.Domain;
using IndustrialMonitoring.Api.Messaging;
using IndustrialMonitoring.Api.Monitoring;
using IndustrialMonitoring.Api.Options;
using IndustrialMonitoring.Api.Processing;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace IndustrialMonitoring.Api.Tests;

public class TelemetryIngestionTests : IDisposable
{
    private readonly TestHost _host = new();
    private TelemetryIngestionService Ingestion => _host.Get<TelemetryIngestionService>();
    private static readonly CancellationToken Ct = CancellationToken.None;
    private static readonly Site Site01 = TestHost.Inventory.Find("site01")!;
    private static readonly object Sensor = new { temperature = 23.0, humidity = 45.0, available = true };
    private static readonly object HealthyUps = new { batteryPercentage = 100.0, onBattery = false, statusCode = 0 };

    [Fact]
    public async Task Valid_telemetry_is_stored_and_updates_live_device_state()
    {
        await Ingestion.ProcessAsync(_host.Telemetry("ups01", "ups", 1, HealthyUps), Ct);
        var db = _host.NewDb();
        Assert.Equal(1, db.Telemetry.Count());
        var device = db.Devices.Single();
        Assert.Equal(("site01", "ups01", 1L), (device.SiteId, device.DeviceId, device.MessageCount));
        Assert.True(_host.State("ups01").Online);
        Assert.Equal(100.0, _host.State("ups01").LiveSnapshot()!.Number("batteryPercentage"));
    }

    [Fact]
    public async Task Duplicate_delivery_is_ignored()
    {
        var message = _host.Telemetry("ups01", "ups", 7, HealthyUps);
        await Ingestion.ProcessAsync(message, Ct);
        await Ingestion.ProcessAsync(message, Ct); // QoS 1 redelivery
        await Ingestion.ProcessAsync(_host.Telemetry("ups01", "ups", 8, HealthyUps), Ct);
        await Ingestion.ProcessAsync(message, Ct); // late redelivery, no longer the newest message
        Assert.Equal(2, _host.NewDb().Telemetry.Count());
        Assert.Equal(2, _host.State("ups01").Counters.Duplicates);
    }

    [Fact]
    public async Task New_gateway_session_restarting_sequence_is_accepted()
    {
        await Ingestion.ProcessAsync(_host.Telemetry("ups01", "ups", 500, HealthyUps, session: "a"), Ct);
        _host.Clock.Advance(TimeSpan.FromSeconds(2));
        await Ingestion.ProcessAsync(_host.Telemetry("ups01", "ups", 1, HealthyUps, session: "b"), Ct);
        Assert.Equal(2, _host.NewDb().Telemetry.Count());
    }

    [Fact]
    public async Task Retained_telemetry_is_rejected()
    {
        await Ingestion.ProcessAsync(_host.Telemetry("ups01", "ups", 1, HealthyUps, retain: true), Ct);
        Assert.Equal(0, _host.NewDb().Telemetry.Count());
        Assert.Null(_host.State("ups01").LastSeenAt);
    }

    [Fact]
    public async Task Late_telemetry_is_kept_as_history_but_not_treated_as_live()
    {
        var old = _host.Clock.GetUtcNow().AddMinutes(-5);
        var lowBattery = new { batteryPercentage = 10.0, onBattery = true, statusCode = 2 };
        await Ingestion.ProcessAsync(_host.Telemetry("ups01", "ups", 1, lowBattery, timestamp: old), Ct);
        var db = _host.NewDb();
        Assert.Equal(1, db.Telemetry.Count());
        Assert.False(_host.State("ups01").Online);
        Assert.Empty(db.Alerts); // old data must not raise alerts about the present
    }

    [Theory]
    [InlineData("ups02", "device_mismatch")]
    [InlineData("ups01", null)]
    public void Validation_checks_topic_device_match(string payloadDevice, string? expected)
    {
        var m = new TelemetryMessage
        {
            SchemaVersion = 1, SiteId = "site01", GatewayId = "gateway01", DeviceId = payloadDevice, DeviceType = "ups", SessionId = "s", Sequence = 1,
            Timestamp = DateTimeOffset.UtcNow, Metrics = new() { ["batteryPercentage"] = System.Text.Json.JsonDocument.Parse("50").RootElement },
        };
        Assert.Equal(expected, TelemetryIngestionService.Validate(m, "ups01", Site01, DateTime.UtcNow, new MonitoringOptions()));
    }

    [Fact]
    public void Validation_rejects_future_timestamps_and_missing_metrics()
    {
        var now = DateTime.UtcNow;
        var m = new TelemetryMessage
        {
            SchemaVersion = 1, SiteId = "site01", GatewayId = "gateway01", DeviceId = "ups01", DeviceType = "ups", SessionId = "s", Sequence = 1,
            Timestamp = now.AddMinutes(5), Metrics = new() { ["x"] = System.Text.Json.JsonDocument.Parse("1").RootElement },
        };
        Assert.Equal("future_timestamp", TelemetryIngestionService.Validate(m, "ups01", Site01, now, new MonitoringOptions()));
        m.Timestamp = now;
        m.Metrics = [];
        Assert.Equal("invalid_metrics", TelemetryIngestionService.Validate(m, "ups01", Site01, now, new MonitoringOptions()));
    }

    [Fact]
    public async Task Invalid_json_does_not_throw()
    {
        var bad = new InboundMqttMessage("industrial/site01/ups01/telemetry", "{not json"u8.ToArray(), false, false, DateTime.UtcNow);
        await Ingestion.ProcessAsync(bad, Ct);
        Assert.Equal(0, _host.NewDb().Telemetry.Count());
    }

    [Fact]
    public async Task Stale_device_goes_offline_with_critical_alert_and_recovers()
    {
        await ReportAllDevicesAsync(); // so that only sensor01 becomes stale later
        _host.BrokerConnected();
        var monitor = _host.Get<StaleDeviceMonitor>();

        await Ingestion.ProcessAsync(_host.Telemetry("sensor01", "environmental_sensor", 1, Sensor), Ct);
        _host.Clock.Advance(TimeSpan.FromSeconds(9));
        await ReportAllDevicesAsync(except: new DeviceKey("site01", "sensor01"));
        await monitor.CheckAsync(Ct);
        Assert.Empty(_host.NewDb().Alerts);

        _host.Clock.Advance(TimeSpan.FromSeconds(2)); // 11 s without telemetry
        await monitor.CheckAsync(Ct);
        await monitor.CheckAsync(Ct);
        var alert = Assert.Single(_host.NewDb().Alerts.AsNoTracking().ToList());
        Assert.Equal((AlertTypes.TelemetryMissing, AlertSeverity.Critical), (alert.AlertType, alert.Severity));
        Assert.False(_host.State("sensor01").Online);

        await Ingestion.ProcessAsync(_host.Telemetry("sensor01", "environmental_sensor", 2, Sensor), Ct);
        Assert.True(_host.State("sensor01").Online);
        await monitor.CheckAsync(Ct);
        _host.Clock.Advance(TimeSpan.FromSeconds(6));
        await ReportAllDevicesAsync(except: new DeviceKey("site01", "sensor01"));
        await Ingestion.ProcessAsync(_host.Telemetry("sensor01", "environmental_sensor", 3, Sensor), Ct);
        await monitor.CheckAsync(Ct);
        Assert.Equal(AlertStatus.Resolved, _host.NewDb().Alerts.Single().Status);
    }

    [Fact]
    public async Task Stale_alerts_are_suppressed_while_backend_is_disconnected_from_broker()
    {
        await Ingestion.ProcessAsync(_host.Telemetry("sensor01", "environmental_sensor", 1, Sensor), Ct);
        _host.Clock.Advance(TimeSpan.FromSeconds(30));
        _host.Get<SiteStatusStore>().Broker = new BrokerLink(false, null);
        await _host.Get<StaleDeviceMonitor>().CheckAsync(Ct);
        Assert.False(_host.State("sensor01").Online);
        Assert.Empty(_host.NewDb().Alerts);
    }

    /// <summary>One harmless sample from every device of every site (a separate session, so sequences never clash).</summary>
    private async Task ReportAllDevicesAsync(DeviceKey? except = null)
    {
        foreach (var key in TestHost.Inventory.ExpectedDevices.Where(k => k != except))
            await Ingestion.ProcessAsync(_host.HealthySample(key, 1, $"{key}-{_host.Clock.GetUtcNow().Ticks}"), Ct);
    }

    public void Dispose() => _host.Dispose();
}

public class GatewayAvailabilityTests : IDisposable
{
    private readonly TestHost _host = new();
    private static readonly CancellationToken Ct = CancellationToken.None;

    private InboundMqttMessage Availability(string status) => new("industrial/site01/gateway01/availability",
        System.Text.Encoding.UTF8.GetBytes($$"""{"siteId":"site01","gatewayId":"gateway01","status":"{{status}}","timestamp":"{{_host.Clock.GetUtcNow():O}}"}"""),
        true, false, _host.Clock.GetUtcNow().UtcDateTime);

    [Fact]
    public async Task Gateway_offline_raises_critical_and_resolves_after_it_returns()
    {
        var ingestion = _host.Get<TelemetryIngestionService>();
        var monitor = _host.Get<StaleDeviceMonitor>();
        _host.BrokerConnected();
        await ingestion.ProcessAsync(Availability("offline"), Ct);
        _host.Clock.Advance(TimeSpan.FromSeconds(3));
        await monitor.CheckAsync(Ct);
        var alert = Assert.Single(_host.NewDb().Alerts.Where(a => a.DeviceId == "gateway01").ToList());
        Assert.Equal((AlertTypes.GatewayOffline, AlertSeverity.Critical), (alert.AlertType, alert.Severity));

        await ingestion.ProcessAsync(Availability("online"), Ct); // the only message the gateway sends on return
        await monitor.CheckAsync(Ct);
        Assert.Equal(AlertStatus.Active, _host.NewDb().Alerts.Single(a => a.AlertType == AlertTypes.GatewayOffline).Status); // recovery delay not yet elapsed
        _host.Clock.Advance(TimeSpan.FromSeconds(6));
        await monitor.CheckAsync(Ct); // periodic re-evaluation resolves it without further messages
        Assert.Equal(AlertStatus.Resolved, _host.NewDb().Alerts.Single(a => a.AlertType == AlertTypes.GatewayOffline).Status);
    }

    [Fact]
    public async Task Last_will_during_a_broker_shutdown_raises_nothing_and_leaves_nothing_open()
    {
        var ingestion = _host.Get<TelemetryIngestionService>();
        var monitor = _host.Get<StaleDeviceMonitor>();
        _host.BrokerConnected();
        await ingestion.ProcessAsync(Availability("online"), Ct);
        await monitor.CheckAsync(Ct);
        for (var restart = 0; restart < 3; restart++)
        {
            await ingestion.ProcessAsync(Availability("offline"), Ct); // the backend is still connected at this moment
            await monitor.CheckAsync(Ct);
            _host.Clock.Advance(TimeSpan.FromSeconds(1));
            await ingestion.ProcessAsync(Availability("online"), Ct);
            _host.Clock.Advance(TimeSpan.FromSeconds(6));
            await monitor.CheckAsync(Ct);
        }
        Assert.DoesNotContain(_host.NewDb().Alerts, a => a.AlertType == AlertTypes.GatewayOffline);
    }

    [Theory]
    [InlineData(true, 0)]  // reconnected within the warm-up after a broker restart: no alert
    [InlineData(false, 1)] // still offline afterwards: a real outage
    public async Task Gateway_that_reconnects_after_the_backend_is_not_an_outage(bool returns, int expectedAlerts)
    {
        var ingestion = _host.Get<TelemetryIngestionService>();
        var monitor = _host.Get<StaleDeviceMonitor>();
        _host.Get<SiteStatusStore>().Broker = new BrokerLink(true, _host.Clock.GetUtcNow().UtcDateTime); // just connected
        await ingestion.ProcessAsync(Availability("offline"), Ct);
        await monitor.CheckAsync(Ct);
        _host.Clock.Advance(TimeSpan.FromSeconds(3));
        if (returns) await ingestion.ProcessAsync(Availability("online"), Ct);
        await monitor.CheckAsync(Ct);
        Assert.Empty(_host.NewDb().Alerts);
        _host.Clock.Advance(TimeSpan.FromSeconds(20));
        await monitor.CheckAsync(Ct);
        Assert.Equal(expectedAlerts, _host.NewDb().Alerts.Count(a => a.AlertType == AlertTypes.GatewayOffline));
    }

    public void Dispose() => _host.Dispose();
}
