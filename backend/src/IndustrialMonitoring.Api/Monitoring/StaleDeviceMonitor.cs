using IndustrialMonitoring.Api.Alerts;
using IndustrialMonitoring.Api.Data;
using IndustrialMonitoring.Api.Domain;
using IndustrialMonitoring.Api.Maintenance;
using IndustrialMonitoring.Api.Options;
using IndustrialMonitoring.Api.Processing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace IndustrialMonitoring.Api.Monitoring;

/// <summary>
/// Detects missing telemetry: a device whose newest live sample (source timestamp) is older than
/// StaleAfterSeconds is marked offline and gets a Critical TelemetryMissing alert. Samples that arrived too
/// late to be live never keep a device online. Going offline also interrupts every pending recovery.
/// Offline gateways are evaluated here as well. Both alerts are suppressed while the backend itself
/// cannot judge freshness: during the warm-up after startup and while its own MQTT connection is down.
/// During maintenance of a device its new TelemetryMissing alert is withheld; the outage itself is still
/// recorded, and the condition is evaluated again as soon as the window ends or expires.
/// </summary>
public sealed class StaleDeviceMonitor(
    SiteInventory inventory,
    DeviceStateStore store,
    SiteStatusStore sites,
    MaintenanceService maintenance,
    AlertManager alerts,
    IServiceScopeFactory scopeFactory,
    IOptionsMonitor<MonitoringOptions> options,
    TimeProvider clock,
    ILogger<StaleDeviceMonitor> logger) : BackgroundService
{
    private readonly HashSet<DeviceKey> _openMissingAlerts = [];
    private readonly HashSet<string> _openGatewayAlerts = [.. inventory.All.Select(s => s.SiteId)]; // all re-checked on the first tick

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await using (var scope = scopeFactory.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var open = await db.Alerts
                .Where(a => a.AlertType == AlertTypes.TelemetryMissing && a.Status != AlertStatus.Resolved)
                .Select(a => new { a.SiteId, a.DeviceId }).ToListAsync(stoppingToken);
            _openMissingAlerts.UnionWith(open.Select(a => new DeviceKey(a.SiteId, a.DeviceId)));
        }

        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1), clock);
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                await CheckAsync(stoppingToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "Stale device check failed");
            }
        }
    }

    /// <summary>
    /// A gateway is an outage when it stays offline while the backend can judge it. A broker that shuts down
    /// publishes the last will of every gateway just before the backend loses its own connection; the grace
    /// period and the warm-up after reconnecting keep such a restart from raising alerts.
    /// </summary>
    private async Task CheckGatewayAsync(Site site, DateTime now, bool canJudge, CancellationToken ct)
    {
        if (sites.For(site.SiteId) is not { GatewayOnline: { } online } status) return; // never reported
        var gateway = new DeviceKey(site.SiteId, site.GatewayId);
        var alertMayBeOpen = _openGatewayAlerts.Contains(site.SiteId);
        if (online && !alertMayBeOpen) return;
        // Without a broker connection "online" is a memory, not an observation.
        var decided = online ? sites.Broker.Connected
            : canJudge && now - status.GatewayChangedAt >= TimeSpan.FromSeconds(options.CurrentValue.GatewayOfflineGraceSeconds);
        if (!decided)
        {
            // Too early for a new alert, but an open one must not complete its recovery meanwhile.
            if (alertMayBeOpen) await alerts.InterruptRecoveryAsync(gateway, ct);
            return;
        }

        var condition = online ? null : new AlertCondition(AlertTypes.GatewayOffline, AlertSeverity.Critical,
            $"IoT gateway {site.GatewayId} is offline (shutdown or MQTT last will); no field data can be collected");
        if (await alerts.SetConditionAsync(gateway, AlertTypes.GatewayOffline, condition, ct))
            _openGatewayAlerts.Add(site.SiteId);
        else
            _openGatewayAlerts.Remove(site.SiteId);
    }

    internal async Task CheckAsync(CancellationToken ct)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        var staleAfter = TimeSpan.FromSeconds(options.CurrentValue.StaleAfterSeconds);
        var canJudge = sites.CanJudgeFreshness(now, options.CurrentValue.WarmupSeconds);
        await maintenance.CloseExpiredAsync(ct);

        foreach (var site in inventory.All) await CheckGatewayAsync(site, now, canJudge, ct);

        foreach (var state in store.All)
        {
            bool fresh, wentOffline;
            DateTime? lastSeen;
            lock (state)
            {
                lastSeen = state.LastSeenAt;
                fresh = state.LastLiveAt is { } t && now - t <= staleAfter;
                wentOffline = !fresh && state.Online;
                if (wentOffline)
                {
                    state.Online = false;
                    state.CommunicationStatus = $"no telemetry for more than {staleAfter.TotalSeconds:0} s";
                }
            }
            AppMetrics.SetOnline(state.Key, state.DeviceType, fresh);
            var inMaintenance = maintenance.ActiveFor(state.Key) is not null;

            if (wentOffline)
            {
                logger.LogWarning("Device {Device} offline: last telemetry {LastSeen:O}", state.Key, lastSeen);
                await alerts.InterruptRecoveryAsync(state.Key, ct); // also when the backend cannot judge the outage itself
                await using var scope = scopeFactory.CreateAsyncScope();
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                db.Events.Add(new EventLogEntry
                {
                    Timestamp = now, SiteId = state.Key.SiteId, Category = "Device", EventType = "DeviceOffline", DeviceId = state.Key.DeviceId,
                    Severity = inMaintenance ? AlertSeverity.Information : AlertSeverity.Critical,
                    Message = $"{state.DisplayName} stopped sending telemetry" + (inMaintenance ? " (expected: device is in maintenance, no alert raised)" : ""),
                });
                await db.SaveChangesAsync(ct);
            }

            // Withhold only a NEW alert. One that was open before the maintenance started stays open.
            if (!fresh && inMaintenance && !_openMissingAlerts.Contains(state.Key)) continue;
            if (!canJudge || (fresh && !_openMissingAlerts.Contains(state.Key)))
                continue;

            var condition = fresh ? null : new AlertCondition(AlertTypes.TelemetryMissing, AlertSeverity.Critical,
                lastSeen is { } ls
                    ? $"No telemetry from {state.DisplayName} for more than {staleAfter.TotalSeconds:0} s (last seen {ls:yyyy-MM-dd HH:mm:ss} UTC)"
                    : $"No telemetry received from {state.DisplayName}");
            if (await alerts.SetConditionAsync(state.Key, AlertTypes.TelemetryMissing, condition, ct))
                _openMissingAlerts.Add(state.Key);
            else
                _openMissingAlerts.Remove(state.Key);
        }
    }
}

/// <summary>Deletes telemetry, events and audit entries older than their configured retention.</summary>
public sealed class RetentionService(IServiceScopeFactory scopeFactory, IOptionsMonitor<MonitoringOptions> options,
    TimeProvider clock, ILogger<RetentionService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(10), clock);
        do
        {
            try
            {
                await using var scope = scopeFactory.CreateAsyncScope();
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                var now = clock.GetUtcNow().UtcDateTime;
                var telemetryCutoff = now.AddHours(-options.CurrentValue.TelemetryRetentionHours);
                var eventCutoff = now.AddDays(-options.CurrentValue.EventRetentionDays);
                var t = await db.Telemetry.Where(x => x.Timestamp < telemetryCutoff).ExecuteDeleteAsync(stoppingToken);
                var e = await db.Events.Where(x => x.Timestamp < eventCutoff).ExecuteDeleteAsync(stoppingToken);
                var auditCutoff = now.AddDays(-options.CurrentValue.AuditRetentionDays);
                var a = await db.AuditLog.Where(x => x.Timestamp < auditCutoff).ExecuteDeleteAsync(stoppingToken);
                if (t + e + a > 0) logger.LogInformation("Retention removed {Telemetry} telemetry rows, {Events} events and {Audit} audit entries", t, e, a);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "Retention job failed");
            }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
