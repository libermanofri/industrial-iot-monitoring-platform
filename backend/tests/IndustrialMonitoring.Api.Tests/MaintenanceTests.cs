using IndustrialMonitoring.Api.Alerts;
using IndustrialMonitoring.Api.Domain;
using IndustrialMonitoring.Api.Maintenance;
using IndustrialMonitoring.Api.Monitoring;
using IndustrialMonitoring.Api.Processing;
using IndustrialMonitoring.Api.Security;
using Xunit;

namespace IndustrialMonitoring.Api.Tests;

public class MaintenanceTests : IDisposable
{
    private readonly TestHost _host = new();
    private static readonly DeviceKey Sensor = new("site01", "sensor01");
    private static readonly AuditActor Admin = new("admin", Roles.Admin);
    private static readonly CancellationToken Ct = CancellationToken.None;
    private int _round;

    public MaintenanceTests() => _host.BrokerConnected();

    /// <summary>Advances the clock; every device except sensor01 keeps reporting, sensor01 only when a temperature is given.</summary>
    private async Task StepAsync(int seconds, double? sensorTemperature = null, TestHost? host = null)
    {
        host ??= _host;
        host.Clock.Advance(TimeSpan.FromSeconds(seconds));
        _round++;
        foreach (var key in TestHost.Inventory.ExpectedDevices.Where(k => k != Sensor))
            await host.Get<TelemetryIngestionService>().ProcessAsync(host.HealthySample(key, _round), Ct);
        if (sensorTemperature is { } t)
            await host.Get<TelemetryIngestionService>().ProcessAsync(host.Telemetry("sensor01", "environmental_sensor", _round,
                new { temperature = t, humidity = 45.0, available = true }), Ct);
        await host.Get<StaleDeviceMonitor>().CheckAsync(Ct);
    }

    private Task<(MaintenanceResult, MaintenanceWindow?)> StartAsync(int minutes = 1) =>
        _host.Get<MaintenanceService>().StartAsync(Sensor, minutes, "Replace probe", Admin, Ct);

    private List<string> OpenAlerts() => [.. _host.NewDb().Alerts.Where(a => a.Status != AlertStatus.Resolved).Select(a => a.AlertType)];

    [Fact]
    public async Task Expected_outage_is_recorded_but_not_alerted_until_the_window_expires()
    {
        await StepAsync(0, 23);
        await StartAsync();
        await StepAsync(11);
        Assert.False(_host.State("sensor01").Online);
        Assert.Empty(OpenAlerts());
        Assert.Contains(_host.NewDb().Events, e => e.EventType == "DeviceOffline" && e.DeviceId == "sensor01" && e.Message.Contains("maintenance"));

        await StepAsync(48); // 59 s: still active
        Assert.Empty(OpenAlerts());
        await StepAsync(2);  // expired: the persistent outage is evaluated again
        Assert.Equal([AlertTypes.TelemetryMissing], OpenAlerts());
        var window = _host.NewDb().MaintenanceWindows.Single();
        Assert.Equal((window.ExpiresAt, (string?)null), (window.EndedAt!.Value, window.EndedBy));
        Assert.Equal([AuditActions.MaintenanceStart, AuditActions.MaintenanceExpired], _host.NewDb().AuditLog.OrderBy(a => a.Id).Select(a => a.Action));
    }

    [Fact]
    public async Task Critical_measurements_are_still_alerted_during_maintenance()
    {
        await StartAsync();
        await StepAsync(1, 42);
        Assert.Equal([AlertTypes.HighTemperature], OpenAlerts());
    }

    [Fact]
    public async Task Alert_that_was_open_before_stays_open()
    {
        await StepAsync(0, 23);
        await StepAsync(11);
        Assert.Equal([AlertTypes.TelemetryMissing], OpenAlerts());
        await StartAsync();
        for (var i = 0; i < 5; i++) await StepAsync(5);
        Assert.Equal([AlertTypes.TelemetryMissing], OpenAlerts());
    }

    [Fact]
    public async Task Manual_end_restores_monitoring_immediately()
    {
        await StepAsync(0, 23);
        await StartAsync(30);
        await StepAsync(11);
        Assert.Equal(MaintenanceResult.Ok, await _host.Get<MaintenanceService>().EndAsync(Sensor, Admin, Ct));
        await StepAsync(1);
        Assert.Equal([AlertTypes.TelemetryMissing], OpenAlerts());
        Assert.Equal(MaintenanceResult.NotActive, await _host.Get<MaintenanceService>().EndAsync(Sensor, Admin, Ct));
        Assert.Equal("admin", _host.NewDb().MaintenanceWindows.Single().EndedBy);
    }

    [Fact]
    public async Task Only_one_window_per_device_and_other_sites_are_unaffected()
    {
        await StartAsync();
        Assert.Equal(MaintenanceResult.AlreadyActive, (await StartAsync()).Item1);
        Assert.Null(_host.Get<MaintenanceService>().ActiveFor(new DeviceKey("site02", "sensor01")));
        Assert.Single(_host.NewDb().MaintenanceWindows);
        _host.Clock.Advance(TimeSpan.FromMinutes(2)); // expired but not yet closed by the timer
        Assert.Equal(MaintenanceResult.Ok, (await StartAsync()).Item1);
        Assert.Equal(2, _host.NewDb().MaintenanceWindows.Count());
    }

    [Theory]
    [InlineData(30, true)]   // restarted during the window: still withheld
    [InlineData(300, false)] // window expired while the backend was down: evaluated again
    public async Task Window_survives_a_backend_restart(int downtimeSeconds, bool stillActive)
    {
        await StepAsync(0, 23);
        await StartAsync();
        await StepAsync(11);

        _host.Clock.Advance(TimeSpan.FromSeconds(downtimeSeconds));
        using var restarted = new TestHost(restartOf: _host);
        restarted.Get<DeviceStateStore>().Load([.. restarted.NewDb().Devices]);
        await restarted.Get<MaintenanceService>().LoadAsync(Ct);
        restarted.BrokerConnected();
        await StepAsync(1, host: restarted);
        Assert.Equal(stillActive, restarted.Get<MaintenanceService>().ActiveFor(Sensor) is not null);
        Assert.Equal(stillActive ? [] : [AlertTypes.TelemetryMissing], OpenAlerts());
    }

    public void Dispose() => _host.Dispose();
}
