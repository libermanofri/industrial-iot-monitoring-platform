using IndustrialMonitoring.Api.Alerts;
using IndustrialMonitoring.Api.Data;
using IndustrialMonitoring.Api.Domain;
using IndustrialMonitoring.Api.Options;
using IndustrialMonitoring.Api.Processing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace IndustrialMonitoring.Api.Monitoring;

/// <summary>
/// Detects missing telemetry: a device whose newest sample (source timestamp) is older than
/// StaleAfterSeconds is marked offline and gets a Critical TelemetryMissing alert.
/// Stale *alerts* are suppressed while the backend itself cannot judge freshness: during the
/// warm-up after startup and while the backend's own MQTT connection is down.
/// </summary>
public sealed class StaleDeviceMonitor(
    DeviceStateStore store,
    SiteStatusStore site,
    AlertManager alerts,
    IServiceScopeFactory scopeFactory,
    IOptionsMonitor<MonitoringOptions> options,
    TimeProvider clock,
    ILogger<StaleDeviceMonitor> logger) : BackgroundService
{
    private readonly HashSet<string> _openMissingAlerts = [];
    private bool _gatewayAlertOpen = true; // re-checked on the first tick

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await using (var scope = scopeFactory.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            _openMissingAlerts.UnionWith(await db.Alerts
                .Where(a => a.AlertType == AlertTypes.TelemetryMissing && a.Status != AlertStatus.Resolved)
                .Select(a => a.DeviceId).ToListAsync(stoppingToken));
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

    internal async Task CheckAsync(CancellationToken ct)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        var staleAfter = TimeSpan.FromSeconds(options.CurrentValue.StaleAfterSeconds);
        var canJudge = site.MqttConnected && site.MqttConnectedSince is { } since && now - since >= staleAfter;

        // Gateway availability is event-driven (retained message + LWT); re-evaluating it here lets
        // the recovery delay elapse after the gateway comes back.
        if (site.GatewayId is { } gatewayId && site.GatewayOnline is { } gatewayOnline && (_gatewayAlertOpen || !gatewayOnline))
            _gatewayAlertOpen = await alerts.SetConditionAsync(gatewayId, AlertTypes.GatewayOffline,
                TelemetryIngestionService.GatewayCondition(gatewayId, gatewayOnline), ct);

        foreach (var state in store.All)
        {
            bool fresh, wentOffline;
            DateTime? lastSeen;
            lock (state)
            {
                lastSeen = state.LastSeenAt;
                fresh = lastSeen is { } t && now - t <= staleAfter;
                wentOffline = !fresh && state.Online;
                if (wentOffline)
                {
                    state.Online = false;
                    state.CommunicationStatus = $"no telemetry for more than {staleAfter.TotalSeconds:0} s";
                }
            }
            AppMetrics.SetOnline(state.DeviceId, state.DeviceType, fresh);

            if (wentOffline)
            {
                logger.LogWarning("Device {DeviceId} offline: last telemetry {LastSeen:O}", state.DeviceId, lastSeen);
                await using var scope = scopeFactory.CreateAsyncScope();
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                db.Events.Add(new EventLogEntry
                {
                    Timestamp = now, Category = "Device", EventType = "DeviceOffline", DeviceId = state.DeviceId,
                    Severity = AlertSeverity.Critical, Message = $"{state.DisplayName} stopped sending telemetry",
                });
                await db.SaveChangesAsync(ct);
            }

            if (!canJudge || (fresh && !_openMissingAlerts.Contains(state.DeviceId)))
                continue;

            var condition = fresh ? null : new AlertCondition(AlertTypes.TelemetryMissing, AlertSeverity.Critical,
                lastSeen is { } ls
                    ? $"No telemetry from {state.DisplayName} for more than {staleAfter.TotalSeconds:0} s (last seen {ls:yyyy-MM-dd HH:mm:ss} UTC)"
                    : $"No telemetry received from {state.DisplayName}");
            if (await alerts.SetConditionAsync(state.DeviceId, AlertTypes.TelemetryMissing, condition, ct))
                _openMissingAlerts.Add(state.DeviceId);
            else
                _openMissingAlerts.Remove(state.DeviceId);
        }
    }
}

/// <summary>Deletes telemetry and events older than the configured retention.</summary>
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
                if (t + e > 0) logger.LogInformation("Retention removed {Telemetry} telemetry rows and {Events} events", t, e);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "Retention job failed");
            }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
