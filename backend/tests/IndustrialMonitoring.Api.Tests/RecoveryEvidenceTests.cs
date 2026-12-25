using System.Text.Json;
using IndustrialMonitoring.Api.Alerts;
using IndustrialMonitoring.Api.Domain;
using IndustrialMonitoring.Api.Messaging;
using IndustrialMonitoring.Api.Monitoring;
using IndustrialMonitoring.Api.Processing;
using Xunit;

namespace IndustrialMonitoring.Api.Tests;

/// <summary>An alert resolves only after the recovery delay was observed without interruption (5 s in these tests).</summary>
public class RecoveryEvidenceTests : IDisposable
{
    private TestHost _host = new();
    private readonly TestHost _first;
    private static readonly CancellationToken Ct = CancellationToken.None;
    private long _sequence;

    public RecoveryEvidenceTests()
    {
        _first = _host;
        _host.BrokerConnected();
    }

    private async Task Send(object metrics, int afterSeconds = 2, int ageSeconds = 0)
    {
        _host.Clock.Advance(TimeSpan.FromSeconds(afterSeconds));
        await _host.Get<TelemetryIngestionService>().ProcessAsync(
            _host.Telemetry("ups01", "ups", ++_sequence, metrics, timestamp: _host.Clock.GetUtcNow().AddSeconds(-ageSeconds)), Ct);
    }

    private Task Battery(object value, int afterSeconds = 2) => Send(new { batteryPercentage = value }, afterSeconds);
    private Task MonitorAsync() => _host.Get<StaleDeviceMonitor>().CheckAsync(Ct);
    private Alert Ups(string type) => _host.NewDb().Alerts.Single(a => a.DeviceId == "ups01" && a.SiteId == "site01" && a.AlertType == type);
    private bool IsOpen(string type) => Ups(type).Status != AlertStatus.Resolved;

    private void RestartBackend()
    {
        _host = new TestHost(restartOf: _first);
        _host.Get<DeviceStateStore>().Load([.. _host.NewDb().Devices]);
        _host.BrokerConnected();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)] // the gap must also be noticed when the periodic monitor did not run
    public async Task Offline_time_does_not_count_as_recovery(bool monitorRuns)
    {
        await Battery(10);
        await Battery(85); // recovery begins
        _host.Clock.Advance(TimeSpan.FromSeconds(20));
        if (monitorRuns)
        {
            await MonitorAsync();
            Assert.False(_host.State("ups01").Online);
        }
        await Battery(85, afterSeconds: 0);
        Assert.True(IsOpen(AlertTypes.UpsBatteryLow));
        await Battery(85);
        await Battery(85);
        Assert.True(IsOpen(AlertTypes.UpsBatteryLow)); // 4 s of new evidence
        await Battery(85);
        Assert.False(IsOpen(AlertTypes.UpsBatteryLow));
    }

    [Fact]
    public async Task Short_gap_within_the_stale_limit_keeps_the_recovery_running()
    {
        await Battery(10);
        await Battery(85);
        await Battery(85, afterSeconds: 9);
        Assert.False(IsOpen(AlertTypes.UpsBatteryLow));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(600)]
    public async Task Backend_restart_begins_a_new_recovery_period(int downtimeSeconds)
    {
        await Battery(10);
        await Battery(85);
        await Battery(85);
        _host.Clock.Advance(TimeSpan.FromSeconds(downtimeSeconds));
        RestartBackend();
        await Battery(85);
        Assert.True(IsOpen(AlertTypes.UpsBatteryLow));
        for (var i = 0; i < 3; i++) await Battery(85);
        Assert.False(IsOpen(AlertTypes.UpsBatteryLow));
    }

    [Fact]
    public async Task Delayed_samples_are_no_recovery_evidence_and_interrupt_it()
    {
        await Battery(10);
        await Battery(85);
        for (var i = 0; i < 10; i++) await Send(new { batteryPercentage = 85.0 }, ageSeconds: 11);
        await Battery(85);
        Assert.True(IsOpen(AlertTypes.UpsBatteryLow));
    }

    [Fact]
    public async Task Missing_telemetry_alert_needs_fresh_evidence_after_a_broker_outage()
    {
        await Battery(85);
        _host.Clock.Advance(TimeSpan.FromSeconds(11));
        await MonitorAsync();
        Assert.True(IsOpen(AlertTypes.TelemetryMissing));
        await Battery(85);
        await MonitorAsync(); // recovery begins
        _host.Get<SiteStatusStore>().Broker = new BrokerLink(false, null);
        _host.Clock.Advance(TimeSpan.FromSeconds(60));
        await MonitorAsync();
        _host.BrokerConnected();
        await Battery(85);
        await MonitorAsync();
        Assert.True(IsOpen(AlertTypes.TelemetryMissing));
        for (var i = 0; i < 3; i++) { await Battery(85); await MonitorAsync(); }
        Assert.False(IsOpen(AlertTypes.TelemetryMissing));
    }

    private Task Availability(string status) => _host.Get<TelemetryIngestionService>().ProcessAsync(_host.Message(
        "industrial/site01/gateway01/availability", new { siteId = "site01", gatewayId = "gateway01", status }, retain: true), Ct);
    private bool GatewayAlertOpen() => _host.NewDb().Alerts.Single(a => a.AlertType == AlertTypes.GatewayOffline).Status != AlertStatus.Resolved;

    [Fact]
    public async Task Gateway_that_drops_again_during_its_recovery_starts_a_new_one()
    {
        async Task After(int seconds, string? status = null)
        {
            _host.Clock.Advance(TimeSpan.FromSeconds(seconds));
            if (status is not null) await Availability(status);
            await MonitorAsync();
        }
        await Availability("offline");
        await After(4);
        await After(0, "online");  // recovery begins
        await After(2, "offline"); // shorter than the 3 s that would count as a new outage
        await After(2, "online");
        await After(2);            // 6 s after the first, 2 s after the second return
        Assert.True(GatewayAlertOpen());
        await After(3);
        Assert.False(GatewayAlertOpen());
    }

    [Fact]
    public async Task Gateway_alert_does_not_recover_while_the_backend_is_disconnected()
    {
        await Availability("offline");
        _host.Clock.Advance(TimeSpan.FromSeconds(4));
        await MonitorAsync();
        await Availability("online");
        await MonitorAsync(); // recovery begins
        _host.Get<SiteStatusStore>().Broker = new BrokerLink(false, null);
        for (var i = 0; i < 10; i++) { _host.Clock.Advance(TimeSpan.FromSeconds(2)); await MonitorAsync(); }
        Assert.True(GatewayAlertOpen()); // the last known "online" is not an observation
        _host.BrokerConnected();
        await MonitorAsync();
        Assert.True(GatewayAlertOpen());
        _host.Clock.Advance(TimeSpan.FromSeconds(5));
        await MonitorAsync();
        Assert.False(GatewayAlertOpen());
    }

    // ---- invalid measurements

    [Fact]
    public async Task Missing_metric_is_no_recovery_of_an_invalid_one()
    {
        await Battery(85);
        var goodAt = _host.Clock.GetUtcNow().UtcDateTime;
        await Battery(150);
        for (var i = 0; i < 5; i++) await Send(new { onBattery = false });
        Assert.True(IsOpen(AlertTypes.MeasurementInvalid));
        var quality = _host.State("ups01").Quality["batteryPercentage"];
        Assert.Equal((MetricValidity.Missing, (DateTime?)goodAt), (quality.Validity, quality.LastGoodAt));
        Assert.Equal(85, _host.State("ups01").Metrics["batteryPercentage"].GetDouble());

        for (var i = 0; i < 3; i++) await Battery(80);
        Assert.True(IsOpen(AlertTypes.MeasurementInvalid)); // valid for 4 s only
        await Battery(80);
        Assert.False(IsOpen(AlertTypes.MeasurementInvalid));
    }

    [Fact]
    public async Task Metric_that_disappears_during_its_recovery_starts_again()
    {
        await Battery(150);
        await Battery(80);
        for (var i = 0; i < 5; i++) await Send(new { onBattery = false });
        await Battery(80);
        Assert.True(IsOpen(AlertTypes.MeasurementInvalid));
    }

    [Fact]
    public async Task Several_invalid_metrics_recover_independently()
    {
        await Send(new { batteryPercentage = 150.0, inputVoltage = 230.0 });
        await Send(new { batteryPercentage = 80.0, inputVoltage = 900.0 });
        Assert.Contains("inputVoltage", Ups(AlertTypes.MeasurementInvalid).Description);
        for (var i = 0; i < 4; i++) await Send(new { batteryPercentage = 80.0 }); // battery is proven good, voltage is absent
        Assert.True(IsOpen(AlertTypes.MeasurementInvalid));
        for (var i = 0; i < 4; i++) await Send(new { inputVoltage = 230.0 });     // now the battery may be absent
        Assert.False(IsOpen(AlertTypes.MeasurementInvalid));
        Assert.Single(_host.NewDb().Alerts);
    }

    [Fact]
    public async Task Invalid_metric_is_remembered_across_a_restart()
    {
        await Battery(150);
        await Send(new { onBattery = false });
        RestartBackend();
        for (var i = 0; i < 5; i++) await Send(new { onBattery = false });
        Assert.True(IsOpen(AlertTypes.MeasurementInvalid));
        for (var i = 0; i < 4; i++) await Battery(80);
        Assert.False(IsOpen(AlertTypes.MeasurementInvalid));
    }

    [Fact]
    public async Task Offline_time_is_no_recovery_of_an_invalid_metric()
    {
        await Battery(150);
        await Battery(80);
        await Battery(80, afterSeconds: 30);
        Assert.True(IsOpen(AlertTypes.MeasurementInvalid));
    }

    [Fact]
    public async Task Unknown_metric_names_raise_the_alert_but_cannot_keep_it_open_or_grow_the_state()
    {
        await Send(new { batteryPercentage = 80.0, typo1 = 1 });
        for (var i = 0; i < 20; i++) await Send(new Dictionary<string, object> { ["batteryPercentage"] = 80.0, [$"random{i}"] = i });
        Assert.True(IsOpen(AlertTypes.MeasurementInvalid));
        for (var i = 0; i < 4; i++) await Battery(80); // the names are gone: nothing else could ever prove them "good"
        Assert.False(IsOpen(AlertTypes.MeasurementInvalid));
        Assert.DoesNotContain(_host.State("ups01").Quality.Keys, k => k.StartsWith("random") || k.StartsWith("typo"));
    }

    [Fact]
    public async Task Metric_without_any_good_reading_has_quality_but_no_value()
    {
        await Battery(150);
        await Send(new { onBattery = false });
        var state = _host.State("ups01");
        Assert.False(state.Metrics.ContainsKey("batteryPercentage"));
        var quality = state.Quality["batteryPercentage"];
        Assert.Equal((MetricValidity.Missing, true, (DateTime?)null), (quality.Validity, quality.Unresolved, quality.LastGoodAt));
        Assert.Equal(150, quality.RejectedValue!.Value.GetDouble());
        Assert.Equal(1, state.InvalidMetricCount); // still counted, although the newest sample omits it
        Assert.True(JsonSerializer.SerializeToElement(quality, JsonDefaults.Options).GetProperty("unresolved").GetBoolean());
        await Battery(80);
        Assert.Equal(0, _host.State("ups01").InvalidMetricCount);
    }

    [Fact]
    public async Task Metric_that_was_never_sent_is_missing_but_no_fault()
    {
        await Battery(80);
        await Battery(80);
        Assert.Equal(MetricValidity.Missing, _host.State("ups01").Quality["inputVoltage"].Validity);
        Assert.Equal(0, _host.State("ups01").InvalidMetricCount);
        Assert.Empty(_host.NewDb().Alerts);
    }

    public void Dispose()
    {
        if (_host != _first) _host.Dispose();
        _first.Dispose();
    }
}
