using IndustrialMonitoring.Api.Data;
using IndustrialMonitoring.Api.Domain;
using IndustrialMonitoring.Api.Monitoring;
using IndustrialMonitoring.Api.Options;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace IndustrialMonitoring.Api.Alerts;

public enum AcknowledgeResult { Acknowledged, AlreadyAcknowledged, AlreadyResolved, NotFound }

/// <summary>
/// Owns the alert lifecycle: Active -> (Acknowledged) -> Resolved.
/// * Deduplication: at most one open alert per (device, alert type); repeated evaluations update it.
/// * Escalation / de-escalation: severity changes in place and is recorded in the event log.
/// * Automatic resolution after the condition stays clear for the recovery delay.
/// * Acknowledgement never resolves an alert; only the underlying condition clearing does.
/// * Incident correlation: alerts of the same domain (power, cooling, communication) share an open incident.
/// All mutations are serialized through a single gate, because telemetry ingestion, the stale
/// monitor and API requests can change alerts concurrently.
/// </summary>
public sealed class AlertManager(
    IServiceScopeFactory scopeFactory,
    IOptionsMonitor<AlertRuleOptions> rules,
    TimeProvider clock,
    ILogger<AlertManager> logger)
{
    private readonly SemaphoreSlim _gate = new(1, 1);

    /// <summary>Evaluate telemetry-derived rules for one device.</summary>
    public Task EvaluateTelemetryAsync(DeviceSnapshot snapshot, CancellationToken ct) =>
        WithDbAsync(async db =>
        {
            var open = await OpenAlertsAsync(db, snapshot.DeviceId, ct);
            var conditions = AlertEvaluator.Evaluate(snapshot, open.ToDictionary(a => a.AlertType, a => a.Severity), rules.CurrentValue);
            await ReconcileAsync(db, snapshot.DeviceId, AlertTypes.TelemetryDerived(snapshot.DeviceType), conditions, open, ct);
        }, ct);

    /// <summary>
    /// Set or clear a single externally evaluated condition (stale telemetry, gateway offline).
    /// Returns true while an alert of that type is still open (e.g. waiting out the recovery delay).
    /// </summary>
    public async Task<bool> SetConditionAsync(string deviceId, string alertType, AlertCondition? condition, CancellationToken ct)
    {
        var stillOpen = false;
        await WithDbAsync(async db =>
        {
            var open = await OpenAlertsAsync(db, deviceId, ct);
            await ReconcileAsync(db, deviceId, [alertType], condition is null ? [] : [condition], open, ct);
            stillOpen = await db.Alerts.AnyAsync(a => a.DeviceId == deviceId && a.AlertType == alertType && a.Status != AlertStatus.Resolved, ct);
        }, ct);
        return stillOpen;
    }

    public async Task<(AcknowledgeResult Result, Alert? Alert)> AcknowledgeAsync(Guid alertId, string? acknowledgedBy, CancellationToken ct)
    {
        (AcknowledgeResult, Alert?) outcome = (AcknowledgeResult.NotFound, null);
        await WithDbAsync(async db =>
        {
            var alert = await db.Alerts.FirstOrDefaultAsync(a => a.Id == alertId, ct);
            if (alert is null) { outcome = (AcknowledgeResult.NotFound, null); return; }
            if (alert.Status == AlertStatus.Resolved) { outcome = (AcknowledgeResult.AlreadyResolved, alert); return; }
            if (alert.Status == AlertStatus.Acknowledged) { outcome = (AcknowledgeResult.AlreadyAcknowledged, alert); return; }
            var now = Now();
            alert.Status = AlertStatus.Acknowledged;
            alert.AcknowledgedAt = now;
            alert.AcknowledgedBy = string.IsNullOrWhiteSpace(acknowledgedBy) ? "operator" : acknowledgedBy.Trim();
            alert.LastChangedAt = now;
            AddEvent(db, now, "AlertAcknowledged", alert, $"{alert.AlertType} on {alert.DeviceId} acknowledged by {alert.AcknowledgedBy}");
            await db.SaveChangesAsync(ct);
            outcome = (AcknowledgeResult.Acknowledged, alert);
        }, ct);
        return outcome;
    }

    /// <summary>Recompute the active-alert gauges (called at startup).</summary>
    public Task RefreshMetricsAsync(CancellationToken ct) => WithDbAsync(db => RefreshGaugesAsync(db, ct), ct);

    // ------------------------------------------------------------------------------------

    private async Task WithDbAsync(Func<AppDbContext, Task> action, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            await action(scope.ServiceProvider.GetRequiredService<AppDbContext>());
        }
        finally
        {
            _gate.Release();
        }
    }

    private DateTime Now() => clock.GetUtcNow().UtcDateTime;

    private static Task<List<Alert>> OpenAlertsAsync(AppDbContext db, string deviceId, CancellationToken ct) =>
        db.Alerts.Where(a => a.DeviceId == deviceId && a.Status != AlertStatus.Resolved).ToListAsync(ct);

    private async Task ReconcileAsync(AppDbContext db, string deviceId, IReadOnlyList<string> managedTypes,
        IReadOnlyList<AlertCondition> conditions, List<Alert> open, CancellationToken ct)
    {
        var now = Now();
        var recoveryDelay = TimeSpan.FromSeconds(rules.CurrentValue.RecoveryDelaySeconds);
        var touchedIncidents = new HashSet<Guid>();
        var changed = false;

        foreach (var type in managedTypes)
        {
            var condition = conditions.FirstOrDefault(c => c.AlertType == type);
            var alert = open.FirstOrDefault(a => a.AlertType == type);

            if (condition is not null && alert is null)
            {
                alert = await RaiseAsync(db, deviceId, condition, now, ct);
                touchedIncidents.Add(alert.IncidentId!.Value);
                changed = true;
            }
            else if (condition is not null && alert is not null)
            {
                if (alert.ClearingSince is not null)
                {
                    alert.ClearingSince = null; // condition came back within the recovery window
                    changed = true;
                }
                if (condition.Severity != alert.Severity)
                {
                    ChangeSeverity(db, alert, condition, now);
                    if (alert.IncidentId is { } id) touchedIncidents.Add(id);
                    changed = true;
                }
            }
            else if (condition is null && alert is not null)
            {
                alert.ClearingSince ??= now;
                if (now - alert.ClearingSince.Value >= recoveryDelay)
                {
                    alert.Status = AlertStatus.Resolved;
                    alert.ResolvedAt = now;
                    alert.LastChangedAt = now;
                    AddEvent(db, now, "AlertResolved", alert,
                        $"{alert.AlertType} on {alert.DeviceId} resolved after {FormatDuration(now - alert.TriggeredAt)}");
                    logger.LogInformation("Alert resolved {AlertType} on {DeviceId}", alert.AlertType, alert.DeviceId);
                    if (alert.IncidentId is { } id) touchedIncidents.Add(id);
                }
                changed = true;
            }
        }

        if (!changed) return;
        await db.SaveChangesAsync(ct);
        if (touchedIncidents.Count > 0)
        {
            await UpdateIncidentsAsync(db, touchedIncidents, now, ct);
            await db.SaveChangesAsync(ct);
        }
        await RefreshGaugesAsync(db, ct);
    }

    private async Task<Alert> RaiseAsync(AppDbContext db, string deviceId, AlertCondition c, DateTime now, CancellationToken ct)
    {
        var alert = new Alert
        {
            Id = Guid.NewGuid(),
            DeviceId = deviceId,
            AlertType = c.AlertType,
            Severity = c.Severity,
            PeakSeverity = c.Severity,
            Description = c.Description,
            Value = c.Value,
            Status = AlertStatus.Active,
            TriggeredAt = now,
            LastChangedAt = now,
        };
        var incident = await FindOrOpenIncidentAsync(db, deviceId, c, now, ct);
        alert.IncidentId = incident.Id;
        db.Alerts.Add(alert);
        AddEvent(db, now, "AlertRaised", alert, $"{c.Severity} {c.AlertType} on {deviceId}: {c.Description}");
        AppMetrics.AlertsRaised.WithLabels(c.Severity.ToString().ToLowerInvariant(), c.AlertType).Inc();
        logger.LogWarning("Alert raised {Severity} {AlertType} on {DeviceId}: {Description}", c.Severity, c.AlertType, deviceId, c.Description);
        return alert;
    }

    private void ChangeSeverity(AppDbContext db, Alert alert, AlertCondition c, DateTime now)
    {
        var escalated = c.Severity > alert.Severity;
        var previous = alert.Severity;
        alert.Severity = c.Severity;
        if (c.Severity > alert.PeakSeverity) alert.PeakSeverity = c.Severity;
        alert.Description = c.Description;
        alert.Value = c.Value;
        alert.LastChangedAt = now;
        var note = "";
        if (escalated && alert.Status == AlertStatus.Acknowledged)
        {
            // An escalation needs fresh operator attention.
            alert.Status = AlertStatus.Active;
            alert.AcknowledgedAt = null;
            alert.AcknowledgedBy = null;
            note = " (acknowledgement cleared)";
        }
        AddEvent(db, now, escalated ? "AlertEscalated" : "AlertDeescalated", alert,
            $"{alert.AlertType} on {alert.DeviceId} {(escalated ? "escalated" : "de-escalated")} {previous} -> {c.Severity}{note}");
        logger.LogInformation("Alert {AlertType} on {DeviceId} severity {Previous} -> {Severity}", alert.AlertType, alert.DeviceId, previous, c.Severity);
    }

    private static async Task<Incident> FindOrOpenIncidentAsync(AppDbContext db, string deviceId, AlertCondition c, DateTime now, CancellationToken ct)
    {
        var domain = c.Domain ?? AlertTypes.Domain(c.AlertType);
        var key = domain is null ? $"{deviceId}:{c.AlertType}" : $"domain:{domain}";
        var incident = db.Incidents.Local.FirstOrDefault(i => i.CorrelationKey == key && i.Status == IncidentStatus.Open)
                       ?? await db.Incidents.FirstOrDefaultAsync(i => i.CorrelationKey == key && i.Status == IncidentStatus.Open, ct);
        if (incident is not null) return incident;

        incident = new Incident
        {
            Id = Guid.NewGuid(),
            CorrelationKey = key,
            Title = domain switch
            {
                "power" => "Power supply disruption",
                "cooling" => "Cooling / thermal event",
                "communication" => "Device communication loss",
                _ => c.Description,
            },
            Severity = c.Severity,
            Status = IncidentStatus.Open,
            StartedAt = now,
        };
        db.Incidents.Add(incident);
        db.Events.Add(new EventLogEntry
        {
            Timestamp = now, Category = "Incident", EventType = "IncidentOpened", DeviceId = deviceId,
            Severity = c.Severity, Message = $"Incident opened: {incident.Title}",
        });
        return incident;
    }

    private static async Task UpdateIncidentsAsync(AppDbContext db, IEnumerable<Guid> ids, DateTime now, CancellationToken ct)
    {
        foreach (var id in ids)
        {
            var incident = await db.Incidents.Include(i => i.Alerts).FirstAsync(i => i.Id == id, ct);
            if (incident.Alerts.Count == 0) continue;
            incident.Severity = incident.Alerts.Max(a => a.PeakSeverity);
            if (incident.Status == IncidentStatus.Open && incident.Alerts.All(a => a.Status == AlertStatus.Resolved))
            {
                incident.Status = IncidentStatus.Resolved;
                incident.ResolvedAt = now;
                db.Events.Add(new EventLogEntry
                {
                    Timestamp = now, Category = "Incident", EventType = "IncidentResolved", Severity = incident.Severity,
                    Message = $"Incident resolved: {incident.Title} ({incident.Alerts.Count} alerts, {FormatDuration(now - incident.StartedAt)})",
                });
            }
        }
    }

    private static async Task RefreshGaugesAsync(AppDbContext db, CancellationToken ct)
    {
        var counts = await db.Alerts.Where(a => a.Status != AlertStatus.Resolved)
            .GroupBy(a => a.Severity).Select(g => new { g.Key, Count = g.Count() }).ToListAsync(ct);
        foreach (var severity in Enum.GetValues<AlertSeverity>())
            AppMetrics.ActiveAlerts.WithLabels(severity.ToString().ToLowerInvariant())
                .Set(counts.FirstOrDefault(c => c.Key == severity)?.Count ?? 0);
    }

    private static void AddEvent(AppDbContext db, DateTime now, string type, Alert alert, string message) =>
        db.Events.Add(new EventLogEntry
        {
            Timestamp = now, Category = "Alert", EventType = type, DeviceId = alert.DeviceId,
            Severity = alert.Severity, Message = message, AlertId = alert.Id,
        });

    internal static string FormatDuration(TimeSpan d) =>
        d.TotalHours >= 1 ? $"{(int)d.TotalHours}h {d.Minutes}m" : d.TotalMinutes >= 1 ? $"{(int)d.TotalMinutes}m {d.Seconds}s" : $"{d.Seconds}s";
}
