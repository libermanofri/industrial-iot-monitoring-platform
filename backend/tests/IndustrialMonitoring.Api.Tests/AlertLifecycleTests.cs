using IndustrialMonitoring.Api.Alerts;
using IndustrialMonitoring.Api.Domain;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace IndustrialMonitoring.Api.Tests;

public class AlertLifecycleTests : IDisposable
{
    private readonly TestHost _host = new(recoveryDelaySeconds: 5);
    private AlertManager Alerts => _host.Get<AlertManager>();
    private static readonly CancellationToken Ct = CancellationToken.None;

    private Task Ups(double battery, bool onBattery = false) =>
        Alerts.EvaluateTelemetryAsync(TestHost.Snapshot("ups01", "ups", new { batteryPercentage = battery, onBattery, statusCode = 0 }), Ct);

    private List<Alert> AllAlerts() => _host.NewDb().Alerts.AsNoTracking().OrderBy(a => a.TriggeredAt).ToList();

    [Fact]
    public async Task Repeated_evaluation_does_not_create_duplicate_alerts()
    {
        for (var i = 0; i < 10; i++)
        {
            await Ups(25);
            _host.Clock.Advance(TimeSpan.FromSeconds(2));
        }
        var alert = Assert.Single(AllAlerts());
        Assert.Equal((AlertTypes.UpsBatteryLow, AlertSeverity.Warning, AlertStatus.Active), (alert.AlertType, alert.Severity, alert.Status));
    }

    [Fact]
    public async Task Escalation_updates_the_same_alert_and_clears_acknowledgement()
    {
        await Ups(25);
        var id = AllAlerts().Single().Id;
        var (result, _) = await Alerts.AcknowledgeAsync("site01", id, "tester", Ct);
        Assert.Equal(AcknowledgeResult.Acknowledged, result);

        await Ups(12);
        var alert = Assert.Single(AllAlerts());
        Assert.Equal(id, alert.Id);
        Assert.Equal(AlertSeverity.Critical, alert.Severity);
        Assert.Equal(AlertStatus.Active, alert.Status); // escalation needs fresh attention
        Assert.Null(alert.AcknowledgedAt);

        await Ups(22); // de-escalate (above 15 + 5 hysteresis)
        alert = Assert.Single(AllAlerts());
        Assert.Equal((AlertSeverity.Warning, AlertSeverity.Critical), (alert.Severity, alert.PeakSeverity));
        var events = _host.NewDb().Events.Select(e => e.EventType).ToList();
        Assert.Contains("AlertEscalated", events);
        Assert.Contains("AlertDeescalated", events);
    }

    [Fact]
    public async Task Alert_resolves_only_after_condition_stays_clear_for_recovery_delay()
    {
        await Ups(25);
        _host.Clock.Advance(TimeSpan.FromSeconds(10));
        await Ups(60); // clear starts the recovery timer
        Assert.Equal(AlertStatus.Active, AllAlerts().Single().Status);

        _host.Clock.Advance(TimeSpan.FromSeconds(3));
        await Ups(25); // condition returns inside the window -> timer reset, same alert
        _host.Clock.Advance(TimeSpan.FromSeconds(3));
        await Ups(60);
        _host.Clock.Advance(TimeSpan.FromSeconds(4));
        await Ups(60);
        Assert.Equal(AlertStatus.Active, AllAlerts().Single().Status);

        _host.Clock.Advance(TimeSpan.FromSeconds(2));
        await Ups(60);
        var alert = Assert.Single(AllAlerts());
        Assert.Equal(AlertStatus.Resolved, alert.Status);
        Assert.Equal(_host.Clock.GetUtcNow().UtcDateTime, alert.ResolvedAt);
    }

    [Fact]
    public async Task Acknowledging_does_not_resolve_and_resolved_alerts_cannot_be_acknowledged()
    {
        await Ups(25);
        var id = AllAlerts().Single().Id;
        await Alerts.AcknowledgeAsync("site01", id, "alice", Ct);
        var alert = AllAlerts().Single();
        Assert.Equal(AlertStatus.Acknowledged, alert.Status);
        Assert.Null(alert.ResolvedAt);
        Assert.Equal("alice", alert.AcknowledgedBy);

        await Ups(80);
        _host.Clock.Advance(TimeSpan.FromSeconds(6));
        await Ups(80);
        Assert.Equal(AlertStatus.Resolved, AllAlerts().Single().Status);
        Assert.Equal(AcknowledgeResult.AlreadyResolved, (await Alerts.AcknowledgeAsync("site01", id, "alice", Ct)).Result);
        Assert.Equal(AcknowledgeResult.NotFound, (await Alerts.AcknowledgeAsync("site01", Guid.NewGuid(), "alice", Ct)).Result);
    }

    [Fact]
    public async Task New_occurrence_after_resolution_creates_a_new_alert()
    {
        await Ups(25);
        await Ups(80);
        _host.Clock.Advance(TimeSpan.FromSeconds(6));
        await Ups(80);
        await Ups(25);
        var alerts = AllAlerts();
        Assert.Equal(2, alerts.Count);
        Assert.Equal([AlertStatus.Resolved, AlertStatus.Active], alerts.Select(a => a.Status));
    }

    [Fact]
    public async Task Power_alerts_are_correlated_into_one_incident_which_resolves_with_them()
    {
        await Alerts.EvaluateTelemetryAsync(TestHost.Snapshot("panel01", "electrical_panel", new { mainsAvailable = false, overload = false }), Ct);
        await Ups(90, onBattery: true);
        await Alerts.EvaluateTelemetryAsync(TestHost.Snapshot("hvac01", "hvac", new { ambientTemperature = 23, coolingActive = false, fault = "no_power" }), Ct);

        var incident = Assert.Single(_host.NewDb().Incidents.Include(i => i.Alerts).ToList());
        Assert.Equal(3, incident.Alerts.Count);
        Assert.Equal(AlertSeverity.Critical, incident.Severity);

        _host.Clock.Advance(TimeSpan.FromSeconds(1));
        await Alerts.EvaluateTelemetryAsync(TestHost.Snapshot("panel01", "electrical_panel", new { mainsAvailable = true, overload = false }), Ct);
        await Ups(90);
        await Alerts.EvaluateTelemetryAsync(TestHost.Snapshot("hvac01", "hvac", new { ambientTemperature = 23, coolingActive = true, fault = "none" }), Ct);
        Assert.Equal(IncidentStatus.Open, _host.NewDb().Incidents.Single().Status);

        _host.Clock.Advance(TimeSpan.FromSeconds(6));
        await Alerts.EvaluateTelemetryAsync(TestHost.Snapshot("panel01", "electrical_panel", new { mainsAvailable = true, overload = false }), Ct);
        await Ups(90);
        await Alerts.EvaluateTelemetryAsync(TestHost.Snapshot("hvac01", "hvac", new { ambientTemperature = 23, coolingActive = true, fault = "none" }), Ct);
        var resolved = _host.NewDb().Incidents.Single();
        Assert.Equal(IncidentStatus.Resolved, resolved.Status);
        Assert.NotNull(resolved.ResolvedAt);
    }

    public void Dispose() => _host.Dispose();
}
