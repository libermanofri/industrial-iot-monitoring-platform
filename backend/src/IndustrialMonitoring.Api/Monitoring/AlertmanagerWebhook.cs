using System.Collections.Concurrent;
using System.Text.Json.Serialization;
using IndustrialMonitoring.Api.Data;
using IndustrialMonitoring.Api.Domain;
using Prometheus;

namespace IndustrialMonitoring.Api.Monitoring;

/// <summary>Alertmanager webhook payload (version 4), reduced to the fields we use.</summary>
public sealed record AlertmanagerNotification(
    [property: JsonPropertyName("version")] string? Version,
    [property: JsonPropertyName("status")] string? Status,
    [property: JsonPropertyName("receiver")] string? Receiver,
    [property: JsonPropertyName("alerts")] List<AlertmanagerAlert>? Alerts);

public sealed record AlertmanagerAlert(
    [property: JsonPropertyName("status")] string? Status,
    [property: JsonPropertyName("labels")] Dictionary<string, string>? Labels,
    [property: JsonPropertyName("annotations")] Dictionary<string, string>? Annotations,
    [property: JsonPropertyName("startsAt")] DateTime StartsAt,
    [property: JsonPropertyName("endsAt")] DateTime EndsAt,
    [property: JsonPropertyName("fingerprint")] string? Fingerprint);

/// <summary>
/// Records Prometheus/Alertmanager notifications in the event log, so platform-health alerts appear
/// next to site events. Alerts with a known site_id belong to that site; all others are platform-wide and
/// visible to administrators only. Alertmanager re-sends a whole group whenever it changes and repeats it on
/// repeat_interval, so each alert is logged only when its state (firing/resolved) changes.
/// </summary>
public sealed class AlertmanagerWebhookProcessor(IServiceScopeFactory scopeFactory, SiteInventory inventory, TimeProvider clock)
{
    public const int MaxAlertsPerNotification = 200;
    private const int MaxTracked = 2000;

    private static readonly Counter Notifications = Metrics.CreateCounter("industrial_alertmanager_notifications_total",
        "Alertmanager webhook notifications received, by alert status", new CounterConfiguration { LabelNames = ["status"] });

    private readonly ConcurrentDictionary<string, (string Status, DateTime StartsAt)> _lastSeen = new();

    /// <summary>Returns the number of event log entries written (alerts whose state changed).</summary>
    public async Task<int> ProcessAsync(AlertmanagerNotification notification, CancellationToken ct)
    {
        var alerts = notification.Alerts ?? [];
        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var written = 0;

        foreach (var alert in alerts)
        {
            var status = alert.Status == "resolved" ? "resolved" : "firing";
            Notifications.WithLabels(status).Inc();
            var labels = alert.Labels ?? [];
            var name = labels.GetValueOrDefault("alertname", "UnnamedAlert");
            var fingerprint = alert.Fingerprint ?? string.Join(",", labels.OrderBy(l => l.Key).Select(l => $"{l.Key}={l.Value}"));

            if (_lastSeen.TryGetValue(fingerprint, out var last) && last.Status == status && last.StartsAt == alert.StartsAt)
                continue; // repeated notification for an unchanged alert
            _lastSeen[fingerprint] = (status, alert.StartsAt);

            var summary = alert.Annotations?.GetValueOrDefault("summary") ?? name;
            var deviceId = labels.GetValueOrDefault("device_id");
            db.Events.Add(new EventLogEntry
            {
                Timestamp = clock.GetUtcNow().UtcDateTime,
                SiteId = inventory.Find(labels.GetValueOrDefault("site_id"))?.SiteId,
                Category = "Prometheus",
                EventType = status == "firing" ? "PrometheusAlertFiring" : "PrometheusAlertResolved",
                DeviceId = DeviceCatalog.Find(deviceId) is null ? null : deviceId,
                Severity = status == "firing" ? MapSeverity(labels.GetValueOrDefault("severity")) : null,
                // the summary may embed the value at the time it was rendered, so resolutions only name the alert
                Message = Truncate(status == "firing" ? $"[{name}] {summary}" : $"[{name}] resolved{Scope(labels)}", 500),
            });
            written++;
        }

        if (written > 0) await db.SaveChangesAsync(ct);
        if (_lastSeen.Count > MaxTracked)
            foreach (var key in _lastSeen.Where(kv => kv.Value.Status == "resolved").Select(kv => kv.Key).ToList())
                _lastSeen.TryRemove(key, out _);
        return written;
    }

    internal static AlertSeverity MapSeverity(string? severity) => severity?.ToLowerInvariant() switch
    {
        "critical" => AlertSeverity.Critical,
        "warning" => AlertSeverity.Warning,
        _ => AlertSeverity.Information,
    };

    private static string Scope(Dictionary<string, string> labels)
    {
        var parts = new[] { "site_id", "device_id", "gateway_id", "job" }
            .Where(labels.ContainsKey).Select(k => $"{k}={labels[k]}").ToList();
        return parts.Count == 0 ? "" : $" ({string.Join(", ", parts)})";
    }

    private static string Truncate(string s, int max) => s.Length <= max ? s : s[..max];
}
