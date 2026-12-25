using IndustrialMonitoring.Api.Alerts;
using IndustrialMonitoring.Api.Domain;
using IndustrialMonitoring.Api.Processing;
using Xunit;

namespace IndustrialMonitoring.Api.Tests;

public class TelemetryQualityTests : IDisposable
{
    private readonly TestHost _host = new();
    private TelemetryIngestionService Ingestion => _host.Get<TelemetryIngestionService>();
    private static readonly CancellationToken Ct = CancellationToken.None;
    private long _sequence;

    private async Task Send(string device, string type, object metrics, int afterSeconds = 2)
    {
        _host.Clock.Advance(TimeSpan.FromSeconds(afterSeconds));
        await Ingestion.ProcessAsync(_host.Telemetry(device, type, ++_sequence, metrics), Ct);
    }

    private Task Ups(double battery) => Send("ups01", "ups", new { batteryPercentage = battery, onBattery = false, statusCode = 0 });
    private Task Sensor(object temperature) => Send("sensor01", "environmental_sensor", new { temperature, humidity = 45.0, available = true });
    private List<Alert> OpenAlerts() => [.. _host.NewDb().Alerts.Where(a => a.Status != AlertStatus.Resolved)];

    [Theory]
    [InlineData(0, true)]
    [InlineData(100, true)]
    [InlineData(100.1, false)]
    [InlineData(-0.1, false)]
    public void Battery_percentage_limits(double value, bool good)
    {
        var s = TestHost.Snapshot("ups01", "ups", new { batteryPercentage = value });
        Assert.Equal(good, s.Metrics.ContainsKey("batteryPercentage"));
        Assert.Equal(!good, s.Rejected.ContainsKey("batteryPercentage"));
    }

    [Fact]
    public void Wrong_types_and_unknown_metrics_are_rejected_with_fixed_reasons()
    {
        var s = TestHost.Snapshot("generator01", "generator", new { running = 1, fuelLevel = "full", state = "exploded", foo = 1, startFailure = false });
        Assert.Equal(["foo:unknown_metric", "fuelLevel:wrong_type", "running:wrong_type", "state:out_of_range"],
            s.Rejected.Select(r => $"{r.Key}:{r.Value.Reason}").Order());
        Assert.Equal(["startFailure"], s.Metrics.Keys);
    }

    [Fact]
    public async Task Invalid_value_keeps_the_last_good_value_and_its_time()
    {
        await Sensor(23.4);
        var goodAt = _host.Clock.GetUtcNow().UtcDateTime;
        await Sensor(250.0);

        var state = _host.State("sensor01");
        var quality = state.Quality["temperature"];
        Assert.Equal(23.4, state.Metrics["temperature"].GetDouble());
        Assert.Equal((MetricValidity.Invalid, "out_of_range", (DateTime?)goodAt), (quality.Validity, quality.Reason, quality.LastGoodAt));
        Assert.Equal(250.0, quality.RejectedValue!.Value.GetDouble());
        Assert.True(state.Online); // validity and freshness are independent
        Assert.Null(state.LiveSnapshot()!.Number("temperature")); // and an untrusted value is not presented as current
        Assert.Equal(45.0, state.LiveSnapshot()!.Number("humidity"));

        var stored = _host.NewDb().Telemetry.OrderBy(t => t.Id).Last();
        Assert.DoesNotContain("temperature", stored.MetricsJson);
        Assert.Contains("250", stored.RejectedMetricsJson);
        Assert.Equal(1, state.Counters.InvalidMeasurements);
    }

    [Fact]
    public async Task Invalid_value_raises_a_quality_alert_that_clears_with_good_data()
    {
        await Sensor(23.0);
        await Sensor(250.0);
        var alert = Assert.Single(OpenAlerts()); // not HighTemperature: the reading is not evidence of heat
        Assert.Equal((AlertTypes.MeasurementInvalid, AlertSeverity.Warning), (alert.AlertType, alert.Severity));
        await Sensor(23.0);
        await Sensor(23.0);
        await Sensor(23.0);
        await Sensor(23.0);
        Assert.Empty(OpenAlerts());
    }

    [Fact]
    public async Task Dangerous_but_possible_temperature_still_raises_a_critical_alert()
    {
        await Sensor(42.0);
        var alert = Assert.Single(OpenAlerts());
        Assert.Equal((AlertTypes.HighTemperature, AlertSeverity.Critical), (alert.AlertType, alert.Severity));
    }

    [Fact]
    public async Task Invalid_or_missing_values_never_resolve_an_equipment_alert()
    {
        await Ups(10);
        for (var i = 0; i < 10; i++) await Ups(150); // 20 s of garbage, far beyond the recovery delay
        for (var i = 0; i < 10; i++) await Send("ups01", "ups", new { onBattery = false });
        Assert.Contains(OpenAlerts(), a => a.AlertType == AlertTypes.UpsBatteryLow && a.Severity == AlertSeverity.Critical);
        Assert.Equal(MetricValidity.Missing, _host.State("ups01").Quality["batteryPercentage"].Validity);
    }

    [Fact]
    public async Task Untrusted_samples_interrupt_the_recovery_delay()
    {
        await Ups(10);
        await Ups(80);  // clear: the 5 s timer starts
        await Ups(150);
        await Ups(150);
        await Ups(80);  // 6 s later, but only two clear samples were observed: the timer starts again
        Assert.Contains(OpenAlerts(), a => a.AlertType == AlertTypes.UpsBatteryLow);
        await Ups(80);
        await Ups(80);
        await Ups(80);
        Assert.DoesNotContain(OpenAlerts(), a => a.AlertType == AlertTypes.UpsBatteryLow);
    }

    [Fact]
    public async Task Quality_and_counters_survive_a_restart()
    {
        await Sensor(23.4);
        await Sensor(250.0);
        using var restarted = new TestHost(restartOf: _host);
        restarted.Get<DeviceStateStore>().Load([.. restarted.NewDb().Devices]);
        var state = restarted.State("sensor01");
        Assert.False(state.Online); // offline until fresh telemetry arrives
        Assert.Equal(23.4, state.Metrics["temperature"].GetDouble());
        Assert.Equal(MetricValidity.Invalid, state.Quality["temperature"].Validity);
        Assert.Equal(1, state.Counters.InvalidMeasurements);
    }

    public void Dispose() => _host.Dispose();
}

public class SequenceTests : IDisposable
{
    private readonly TestHost _host = new();
    private static readonly CancellationToken Ct = CancellationToken.None;

    private Task Send(long sequence, string session = "a", int ageSeconds = 0, string site = "site01") => _host.Get<TelemetryIngestionService>().ProcessAsync(
        _host.Telemetry("sensor01", "environmental_sensor", sequence, new { temperature = 20.0 + sequence / 10.0, available = true }, session,
            _host.Clock.GetUtcNow().AddSeconds(-ageSeconds), siteId: site), Ct);

    private QualityCounters Counters(string site = "site01") => _host.State("sensor01", site).Counters;

    [Fact]
    public async Task Gap_is_counted_once_and_duplicates_do_not_change_it()
    {
        await Send(1);
        await Send(2);
        await Send(5);
        await Send(5);
        await Send(6);
        Assert.Equal((1L, 2L, 1L), (Counters().SequenceGaps, Counters().MissingSamples, Counters().Duplicates));
        Assert.Contains(_host.NewDb().Events, e => e.EventType == "SequenceGap" && e.SiteId == "site01");
    }

    [Fact]
    public async Task First_message_and_new_session_are_not_gaps()
    {
        await Send(40);
        await Send(41);
        await Send(7, session: "b"); // gateway restart
        await Send(8, session: "b");
        Assert.Equal(0, Counters().SequenceGaps);
    }

    [Fact]
    public async Task Gaps_are_counted_per_site()
    {
        await Send(1);
        await Send(9, site: "site02");
        await Send(4);
        await Send(10, site: "site02");
        Assert.Equal(1, Counters().SequenceGaps);
        Assert.Equal(0, Counters("site02").SequenceGaps);
    }

    [Fact]
    public async Task Out_of_order_sample_is_stored_as_history_and_counted()
    {
        await Send(1, ageSeconds: 6);
        await Send(3, ageSeconds: 2);
        await Send(2, ageSeconds: 4);
        Assert.Equal(3, _host.NewDb().Telemetry.Count());
        Assert.Equal((1L, 1L, 1L, 0L), (Counters().MissingSamples, Counters().OutOfOrderSamples, Counters().Late, Counters().Duplicates));
        Assert.Equal(20.3, _host.State("sensor01").Metrics["temperature"].GetDouble()); // sequence 3 stays the current value
        await Send(4);
        Assert.Equal(1, Counters().SequenceGaps); // the straggler did not move the sequence back
    }

    [Fact]
    public async Task Out_of_order_counter_makes_no_statement_about_loss()
    {
        await Send(55, ageSeconds: 2); // the first sample the backend ever saw
        await Send(54, ageSeconds: 4);
        await Send(54, ageSeconds: 4);
        Assert.Equal((0L, 0L, 1L, 1L), (Counters().SequenceGaps, Counters().MissingSamples, Counters().OutOfOrderSamples, Counters().Duplicates));
    }

    [Fact]
    public async Task Late_but_newer_sample_updates_the_last_known_value_only()
    {
        _host.BrokerConnected();
        var monitor = _host.Get<IndustrialMonitoring.Api.Monitoring.StaleDeviceMonitor>();
        async Task Temperature(long sequence, double value, int ageSeconds) => await _host.Get<TelemetryIngestionService>().ProcessAsync(
            _host.Telemetry("sensor01", "environmental_sensor", sequence, new { temperature = value, available = true }, "a", _host.Clock.GetUtcNow().AddSeconds(-ageSeconds)), Ct);

        await Temperature(1, 21, 0);
        _host.Clock.Advance(TimeSpan.FromSeconds(30));
        await monitor.CheckAsync(Ct);
        await Temperature(3, 60, ageSeconds: 11); // newer than sequence 1, dangerous, but not recent
        var state = _host.State("sensor01");
        Assert.Equal(60, state.Metrics["temperature"].GetDouble());                             // last known value ...
        Assert.Equal(_host.Clock.GetUtcNow().UtcDateTime.AddSeconds(-11), state.LastSeenAt);    // ... with its true age
        Assert.False(state.Online);
        Assert.Null(state.LiveSnapshot());
        Assert.DoesNotContain(_host.NewDb().Alerts, a => a.AlertType == AlertTypes.HighTemperature);

        await Temperature(2, 22, ageSeconds: 20); // older evidence never replaces newer evidence
        Assert.Equal(60, _host.State("sensor01").Metrics["temperature"].GetDouble());
        await monitor.CheckAsync(Ct);
        Assert.False(_host.State("sensor01").Online);

        await Temperature(4, 23, 0);
        Assert.Equal(23, _host.State("sensor01").LiveSnapshot()!.Number("temperature"));
    }

    [Theory]
    [InlineData(10, false)] // no monitor tick between the last live sample and the late one
    [InlineData(30, true)]  // online window exceeds the maximum age on arrival
    public async Task Newer_but_late_values_are_not_live_while_device_is_online(int staleSeconds, bool checkMonitor)
    {
        _host.Get<Microsoft.Extensions.Options.IOptionsMonitor<IndustrialMonitoring.Api.Options.MonitoringOptions>>()
            .CurrentValue.StaleAfterSeconds = staleSeconds;
        var monitor = _host.Get<IndustrialMonitoring.Api.Monitoring.StaleDeviceMonitor>();
        await Send(1);
        _host.Clock.Advance(TimeSpan.FromSeconds(17));
        if (checkMonitor) await monitor.CheckAsync(Ct);
        await Send(2, ageSeconds: 12);
        if (checkMonitor) await monitor.CheckAsync(Ct);

        var state = _host.State("sensor01");
        Assert.True(state.Online);
        Assert.Equal(20.2, state.Metrics["temperature"].GetDouble());
        Assert.False(state.MetricsAreLive);
        Assert.Null(state.LiveSnapshot());

        await Send(3);
        Assert.Equal(20.3, _host.State("sensor01").LiveSnapshot()!.Number("temperature"));
    }

    [Fact]
    public async Task Late_samples_cannot_keep_a_device_online_when_the_stale_limit_is_longer_than_the_live_limit()
    {
        _host.Get<Microsoft.Extensions.Options.IOptionsMonitor<IndustrialMonitoring.Api.Options.MonitoringOptions>>().CurrentValue.StaleAfterSeconds = 30;
        await Send(1);
        for (var i = 2; i < 20; i++)
        {
            _host.Clock.Advance(TimeSpan.FromSeconds(2));
            await Send(i, ageSeconds: 11);
        }
        await _host.Get<IndustrialMonitoring.Api.Monitoring.StaleDeviceMonitor>().CheckAsync(Ct);
        Assert.False(_host.State("sensor01").Online);
    }

    [Fact]
    public async Task Straggler_of_the_previous_session_does_not_restart_the_old_session()
    {
        await Send(1, session: "a", ageSeconds: 5);
        await Send(1, session: "b");
        await Send(2, session: "a", ageSeconds: 4);
        await Send(2, session: "b");
        Assert.Equal((0L, 0L), (Counters().SequenceGaps, Counters().Duplicates));
        Assert.Equal(4, _host.NewDb().Telemetry.Count());
    }

    [Fact]
    public async Task Corrupt_sequence_cannot_distort_the_counter_without_limit()
    {
        await Send(1);
        await Send(long.MaxValue);
        Assert.Equal(SequenceTracker.MaxGap, Counters().MissingSamples);
    }

    [Fact]
    public async Task Delayed_stream_cannot_bring_a_stale_device_back_online()
    {
        await Send(1);
        _host.Clock.Advance(TimeSpan.FromSeconds(12));
        await _host.Get<IndustrialMonitoring.Api.Monitoring.StaleDeviceMonitor>().CheckAsync(Ct);
        Assert.False(_host.State("sensor01").Online);
        for (var i = 2; i < 6; i++)
        {
            await Send(i, ageSeconds: 11); // newer than the last sample, but not recent
            Assert.False(_host.State("sensor01").Online);
            _host.Clock.Advance(TimeSpan.FromSeconds(2));
        }
        await Send(6);
        Assert.True(_host.State("sensor01").Online);
    }

    [Fact]
    public async Task Poll_duration_is_optional_and_feeds_the_health_window()
    {
        var ingestion = _host.Get<TelemetryIngestionService>();
        await ingestion.ProcessAsync(_host.Telemetry("ups01", "ups", 1, new { batteryPercentage = 90.0 }), Ct);
        await ingestion.ProcessAsync(_host.Telemetry("ups01", "ups", 2, new { batteryPercentage = 90.0 }, pollDurationMs: 4, timestamp: _host.Clock.GetUtcNow().AddSeconds(-2)), Ct);
        var windows = _host.Get<TelemetryHealthTracker>().For(new DeviceKey("site01", "ups01"));
        var now = _host.Clock.GetUtcNow().UtcDateTime;
        Assert.Equal(new WindowStats(1, 4, 4), windows.PollMs.Read(now));
        Assert.Equal(new WindowStats(2, 1000, 2000), windows.SampleAgeMs.Read(now));
        Assert.Equal(0, windows.PollMs.Read(now.AddSeconds(61)).Count); // the window slides
    }

    public void Dispose() => _host.Dispose();
}
