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
/// * Deduplication: at most one open alert per (site, device, alert type); repeated evaluations update it.
/// * Escalation / de-escalation: severity changes in place and is recorded in the event log.
/// * Automatic resolution after the condition stays clear for the recovery delay.
/// * Acknowledgement never resolves an alert; only the underlying condition clearing does.
/// * Incident correlation: alerts of the same site and domain (power, cooling, communication) share an open incident.
/// * No evidence, no decision: a rule whose input metrics are invalid or missing leaves its alert untouched.
/// * Recovery must be observed: an outage interrupts it, so elapsed time alone never resolves an alert.
/// All mutations are serialized through a single gate, because telemetry ingestion, the stale
/// monitor and API requests can change alerts concurrently.
/// </summary>
public sealed class AlertManager(
    IServiceScopeFactory scopeFactory,
    SiteInventory inventory,
    IOptionsMonitor<AlertRuleOptions> rules,
    TimeProvider clock,
    ILogger<AlertManager> logger)
{
    private readonly SemaphoreSlim _gate = new(1, 1);

    /// <summary>Evaluate telemetry-derived rules for one device.</summary>
    public Task EvaluateTelemetryAsync(DeviceSnapshot snapshot, CancellationToken ct) =>
        WithDbAsync(async db =>
        {
            var open = await OpenAlertsAsync(db, snapshot.Key, ct);
            var conditions = AlertEvaluator.Evaluate(snapshot, open.ToDictionary(a => a.AlertType, a => a.Severity), rules.CurrentValue);
            var derived = AlertTypes.TelemetryDerived(snapshot.DeviceType).ToLookup(snapshot.HasEvidenceFor);
            // An undecidable sample also interrupts a running recovery timer: "clear for 5 s" must be observed, not assumed.
            foreach (var alert in open.Where(a => a.ClearingSince is not null && derived[false].Contains(a.AlertType)))
                alert.ClearingSince = null;
            var (decided, all) = ObserveMeasurements(snapshot, conditions, open.FirstOrDefault(a => a.AlertType == AlertTypes.MeasurementInvalid));
            if (db.ChangeTracker.HasChanges()) await db.SaveChangesAsync(ct);
            await ReconcileAsync(db, snapshot.Key, decided ? [.. derived[true], AlertTypes.MeasurementInvalid] : [.. derived[true]], all, open, ct);
        }, ct);

    /// <summary>
    /// The evidence for the open alerts of a device was interrupted (telemetry stale, broker lost, backend restarted):
    /// pending recoveries start again with the next observation. The alerts themselves do not change.
    /// </summary>
    public Task InterruptRecoveryAsync(DeviceKey key, CancellationToken ct) =>
        WithDbAsync(async db =>
        {
            foreach (var alert in await OpenAlertsAsync(db, key, ct))
            {
                alert.ClearingSince = null;
                alert.PendingMetricsJson = MeasurementRecovery.Interrupt(alert.PendingMetricsJson);
            }
            if (db.ChangeTracker.HasChanges()) await db.SaveChangesAsync(ct);
        }, ct);

    /// <summary>
    /// Set or clear a single externally evaluated condition (stale telemetry, gateway offline).
    /// Returns true while an alert of that type is still open (e.g. waiting out the recovery delay).
    /// </summary>
    public async Task<bool> SetConditionAsync(DeviceKey key, string alertType, AlertCondition? condition, CancellationToken ct)
    {
        var stillOpen = false;
        await WithDbAsync(async db =>
        {
            var open = await OpenAlertsAsync(db, key, ct);
            await ReconcileAsync(db, key, [alertType], condition is null ? [] : [condition], open, ct);
            stillOpen = await db.Alerts.AnyAsync(a => a.SiteId == key.SiteId && a.DeviceId == key.DeviceId
                && a.AlertType == alertType && a.Status != AlertStatus.Resolved, ct);
        }, ct);
        return stillOpen;
    }

    /// <summary>The site is part of the lookup: an alert ID of another site is simply not found.</summary>
    public async Task<(AcknowledgeResult Result, Alert? Alert)> AcknowledgeAsync(string siteId, Guid alertId, string acknowledgedBy, CancellationToken ct)
    {
        (AcknowledgeResult, Alert?) outcome = (AcknowledgeResult.NotFound, null);
        await WithDbAsync(async db =>
        {
            var alert = await db.Alerts.FirstOrDefaultAsync(a => a.SiteId == siteId && a.Id == alertId, ct);
            if (alert is null) { outcome = (AcknowledgeResult.NotFound, null); return; }
            if (alert.Status == AlertStatus.Resolved) { outcome = (AcknowledgeResult.AlreadyResolved, alert); return; }
            if (alert.Status == AlertStatus.Acknowledged) { outcome = (AcknowledgeResult.AlreadyAcknowledged, alert); return; }
            var now = Now();
            alert.Status = AlertStatus.Acknowledged;
            alert.AcknowledgedAt = now;
            alert.AcknowledgedBy = acknowledgedBy;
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

    /// <summary>
    /// Follows the invalid metrics of MeasurementInvalid one by one. Returns false while a metric still lacks
    /// evidence, so that the alert stays as it is, and the conditions with the updated state attached.
    /// </summary>
    private (bool Decided, IReadOnlyList<AlertCondition> Conditions) ObserveMeasurements(DeviceSnapshot snapshot, IReadOnlyList<AlertCondition> conditions, Alert? alert)
    {
        var condition = conditions.FirstOrDefault(c => c.AlertType == AlertTypes.MeasurementInvalid);
        if (condition is null && alert is null) return (true, conditions);

        var now = Now();
        var before = alert is null ? [] : MeasurementRecovery.Parse(alert.PendingMetricsJson, snapshot.DeviceType);
        var (pending, recoveredSince) = MeasurementRecovery.Observe(before, snapshot, now, TimeSpan.FromSeconds(rules.CurrentValue.RecoveryDelaySeconds));
        var json = MeasurementRecovery.Serialize(pending);
        if (alert is null)
            return (true, [.. conditions.Select(c => c == condition ? c with { PendingMetricsJson = json } : c)]);

        if (alert.PendingMetricsJson != json) alert.PendingMetricsJson = json;
        if (condition is not null && pending.Keys.Any(m => !before.ContainsKey(m)))
        {
            alert.Description = condition.Description; // another metric became invalid: name it
            alert.LastChangedAt = now;
        }
        if (pending.Count == 0) alert.ClearingSince = recoveredSince; // every metric completed its own recovery delay
        return (condition is not null || pending.Count == 0, conditions);
    }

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

    private static Task<List<Alert>> OpenAlertsAsync(AppDbContext db, DeviceKey key, CancellationToken ct) =>
        db.Alerts.Where(a => a.SiteId == key.SiteId && a.DeviceId == key.DeviceId && a.Status != AlertStatus.Resolved).ToListAsync(ct);

    private async Task ReconcileAsync(AppDbContext db, DeviceKey key, IReadOnlyList<string> managedTypes,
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
                alert = await RaiseAsync(db, key, condition, now, ct);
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
                    logger.LogInformation("Alert resolved {AlertType} on {Device}", alert.AlertType, key);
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

    private async Task<Alert> RaiseAsync(AppDbContext db, DeviceKey key, AlertCondition c, DateTime now, CancellationToken ct)
    {
        var alert = new Alert
        {
            Id = Guid.NewGuid(),
            SiteId = key.SiteId,
            DeviceId = key.DeviceId,
            AlertType = c.AlertType,
            Severity = c.Severity,
            PeakSeverity = c.Severity,
            Description = c.Description,
            Value = c.Value,
            PendingMetricsJson = c.PendingMetricsJson,
            Status = AlertStatus.Active,
            TriggeredAt = now,
            LastChangedAt = now,
        };
        var incident = await FindOrOpenIncidentAsync(db, key, c, now, ct);
        alert.IncidentId = incident.Id;
        db.Alerts.Add(alert);
        AddEvent(db, now, "AlertRaised", alert, $"{c.Severity} {c.AlertType} on {key.DeviceId}: {c.Description}");
        AppMetrics.AlertsRaised.WithLabels(key.SiteId, c.Severity.ToString().ToLowerInvariant(), c.AlertType).Inc();
        logger.LogWarning("Alert raised {Severity} {AlertType} on {Device}: {Description}", c.Severity, c.AlertType, key, c.Description);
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
        logger.LogInformation("Alert {AlertType} on {Device} severity {Previous} -> {Severity}", alert.AlertType, new DeviceKey(alert.SiteId, alert.DeviceId), previous, c.Severity);
    }

    private static async Task<Incident> FindOrOpenIncidentAsync(AppDbContext db, DeviceKey device, AlertCondition c, DateTime now, CancellationToken ct)
    {
        var domain = c.Domain ?? AlertTypes.Domain(c.AlertType);
        var key = domain is null ? $"{device.SiteId}:{device.DeviceId}:{c.AlertType}" : $"{device.SiteId}:domain:{domain}";
        var incident = db.Incidents.Local.FirstOrDefault(i => i.CorrelationKey == key && i.Status == IncidentStatus.Open)
                       ?? await db.Incidents.FirstOrDefaultAsync(i => i.CorrelationKey == key && i.Status == IncidentStatus.Open, ct);
        if (incident is not null) return incident;

        incident = new Incident
        {
            Id = Guid.NewGuid(),
            SiteId = device.SiteId,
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
            Timestamp = now, SiteId = device.SiteId, Category = "Incident", EventType = "IncidentOpened", DeviceId = device.DeviceId,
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
                    Timestamp = now, SiteId = incident.SiteId, Category = "Incident", EventType = "IncidentResolved", Severity = incident.Severity,
                    Message = $"Incident resolved: {incident.Title} ({incident.Alerts.Count} alerts, {FormatDuration(now - incident.StartedAt)})",
                });
            }
        }
    }

    private async Task RefreshGaugesAsync(AppDbContext db, CancellationToken ct)
    {
        var counts = await db.Alerts.Where(a => a.Status != AlertStatus.Resolved)
            .GroupBy(a => new { a.SiteId, a.Severity }).Select(g => new { g.Key.SiteId, g.Key.Severity, Count = g.Count() }).ToListAsync(ct);
        foreach (var site in inventory.All)
            foreach (var severity in Enum.GetValues<AlertSeverity>())
                AppMetrics.ActiveAlerts.WithLabels(site.SiteId, severity.ToString().ToLowerInvariant())
                    .Set(counts.FirstOrDefault(c => c.SiteId == site.SiteId && c.Severity == severity)?.Count ?? 0);
    }

    private static void AddEvent(AppDbContext db, DateTime now, string type, Alert alert, string message) =>
        db.Events.Add(new EventLogEntry
        {
            Timestamp = now, SiteId = alert.SiteId, Category = "Alert", EventType = type, DeviceId = alert.DeviceId,
            Severity = alert.Severity, Message = message, AlertId = alert.Id,
        });

    internal static string FormatDuration(TimeSpan d) =>
        d.TotalHours >= 1 ? $"{(int)d.TotalHours}h {d.Minutes}m" : d.TotalMinutes >= 1 ? $"{(int)d.TotalMinutes}m {d.Seconds}s" : $"{d.Seconds}s";
}
