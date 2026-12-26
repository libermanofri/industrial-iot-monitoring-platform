using IndustrialMonitoring.Api.Alerts;
using IndustrialMonitoring.Api.Domain;
using IndustrialMonitoring.Api.Processing;
using Xunit;

namespace IndustrialMonitoring.Api.Tests;

/// <summary>Only a newer gateway session may take over a device. Delayed packets of older sessions are history.</summary>
public class SessionCursorTests : IDisposable
{
    private readonly TestHost _host = new();
    private static readonly CancellationToken Ct = CancellationToken.None;

    /// <summary>Two seconds pass before every packet, as with a real gateway.</summary>
    private async Task Ups(string session, long sequence, double battery, int ageSeconds = 0, string site = "site01", TestHost? host = null)
    {
        host ??= _host;
        host.Clock.Advance(TimeSpan.FromSeconds(2));
        await host.Get<TelemetryIngestionService>().ProcessAsync(host.Telemetry("ups01", "ups", sequence, new { batteryPercentage = battery },
            session, host.Clock.GetUtcNow().AddSeconds(-ageSeconds), siteId: site), Ct);
    }

    private double Battery(string site = "site01", TestHost? host = null) => (host ?? _host).State("ups01", site).Metrics["batteryPercentage"].GetDouble();
    private Device Stored(string site = "site01") => _host.NewDb().Devices.Single(d => d.SiteId == site);
    private Alert? BatteryAlert(string site = "site01") => _host.NewDb().Alerts.SingleOrDefault(a => a.SiteId == site && a.AlertType == AlertTypes.UpsBatteryLow);

    [Fact]
    public async Task Gateway_restart_continues_with_the_new_session()
    {
        await Ups("a", 500, 90);
        await Ups("b", 1, 89);
        await Ups("b", 2, 10);
        Assert.Equal(10, Battery());
        Assert.Equal(AlertSeverity.Critical, BatteryAlert()!.Severity);
        Assert.Equal(("b", 2L), (Stored().LastSessionId, Stored().LastSequence));
        Assert.Equal(0, _host.State("ups01").Counters.SequenceGaps);
    }

    [Fact]
    public async Task Delayed_packet_of_an_older_session_cannot_replace_the_active_one()
    {
        await Ups("a", 1, 90);
        await Ups("b", 1, 89);
        await Ups("c", 1, 88);
        await Ups("a", 2, 87, ageSeconds: 30); // never seen before, but measured before session c began
        Assert.Equal(88, Battery());
        Assert.Equal(("c", 1L), (Stored().LastSessionId, Stored().LastSequence));

        await Ups("c", 2, 10);
        Assert.Equal(10, Battery());
        Assert.Equal(AlertSeverity.Critical, BatteryAlert()!.Severity); // the current reading was evaluated
        await Ups("c", 3, 9);
        Assert.Equal(("c", 3L), (Stored().LastSessionId, Stored().LastSequence));
        Assert.Equal(6, _host.NewDb().Telemetry.Count()); // the delayed measurement is kept as history
        Assert.Equal((1L, 0L, 0L), (_host.State("ups01").Counters.Late, _host.State("ups01").Counters.SequenceGaps, _host.State("ups01").Counters.Duplicates));
    }

    [Fact]
    public async Task Many_restarts_with_stragglers_of_every_session_keep_the_newest_session_active()
    {
        for (var i = 0; i < 6; i++)
        {
            await Ups($"s{i}", 1, 90 - i);
            for (var old = 0; old < i; old++) await Ups($"s{old}", 100 + i, 50, ageSeconds: 60); // unknown number of an old session
            await Ups($"s{i}", 2, 80 - i);
            Assert.Equal(80 - i, Battery());
            Assert.Equal(($"s{i}", 2L), (Stored().LastSessionId, Stored().LastSequence));
        }
        Assert.Equal(0, _host.State("ups01").Counters.SequenceGaps);
    }

    [Fact]
    public async Task Duplicate_of_a_historical_packet_is_stored_once()
    {
        await Ups("a", 1, 90);
        await Ups("b", 1, 89);
        await Ups("c", 1, 88);
        var straggler = _host.Telemetry("ups01", "ups", 2, new { batteryPercentage = 87.0 }, "a", _host.Clock.GetUtcNow().AddSeconds(-30));
        for (var i = 0; i < 3; i++) await _host.Get<TelemetryIngestionService>().ProcessAsync(straggler, Ct);
        Assert.Equal(4, _host.NewDb().Telemetry.Count());
        Assert.Equal(2, _host.State("ups01").Counters.Duplicates);
        Assert.Equal("c", _host.State("ups01").Metrics.Count == 0 ? null : Stored().LastSessionId);
    }

    [Fact]
    public async Task Restarted_backend_still_knows_the_active_session()
    {
        await Ups("a", 1, 90);
        await Ups("b", 1, 89);
        await Ups("c", 1, 88);
        using var restarted = new TestHost(restartOf: _host);
        restarted.Get<DeviceStateStore>().Load([.. restarted.NewDb().Devices]);

        await Ups("a", 2, 87, ageSeconds: 30, host: restarted);
        Assert.False(restarted.State("ups01").Online);
        await Ups("c", 2, 10, host: restarted);
        Assert.Equal(10, Battery(host: restarted));
        Assert.True(restarted.State("ups01").Online);
        Assert.Equal(("c", 2L), (Stored().LastSessionId, Stored().LastSequence));
        Assert.Equal(AlertSeverity.Critical, BatteryAlert()!.Severity);
        await Ups("c", 2, 10, host: restarted); // redelivery across the restart
        Assert.Equal(1, restarted.State("ups01").Counters.Duplicates);
    }

    [Fact]
    public async Task Session_that_began_while_the_backend_was_down_is_accepted_from_the_broker_queue()
    {
        await Ups("a", 1, 90);
        _host.Clock.Advance(TimeSpan.FromSeconds(120));
        await Ups("a", 2, 89, ageSeconds: 100);
        await Ups("b", 1, 88, ageSeconds: 60);
        await Ups("b", 2, 87, ageSeconds: 58);
        Assert.Equal(("b", 2L), (Stored().LastSessionId, Stored().LastSequence));
        Assert.Equal(87, Battery());
        await Ups("b", 3, 86);
        Assert.Equal(0, _host.State("ups01").Counters.SequenceGaps);
    }

    [Fact]
    public async Task Identical_device_and_session_ids_in_two_sites_have_separate_cursors()
    {
        foreach (var session in new[] { "a", "b", "c" })
            foreach (var site in new[] { "site01", "site02" }) await Ups(session, 1, 88, site: site);
        await Ups("a", 2, 70, ageSeconds: 30, site: "site01"); // delayed in one site only
        await Ups("c", 2, 10, site: "site01");
        await Ups("c", 2, 60, site: "site02");
        Assert.Equal((10.0, 60.0), (Battery("site01"), Battery("site02")));
        Assert.Equal(("c", "c"), (Stored("site01").LastSessionId, Stored("site02").LastSessionId));
        Assert.NotNull(BatteryAlert("site01"));
        Assert.Null(BatteryAlert("site02"));
    }

    public void Dispose() => _host.Dispose();
}
