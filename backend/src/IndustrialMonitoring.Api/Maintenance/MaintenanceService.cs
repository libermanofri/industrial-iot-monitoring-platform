using System.Collections.Concurrent;
using IndustrialMonitoring.Api.Data;
using IndustrialMonitoring.Api.Domain;
using IndustrialMonitoring.Api.Monitoring;
using IndustrialMonitoring.Api.Security;
using Microsoft.EntityFrameworkCore;

namespace IndustrialMonitoring.Api.Maintenance;

public enum MaintenanceResult { Ok, AlreadyActive, NotActive }

/// <summary>
/// Timed maintenance for one device. The only effect is that the expected notification, a missing
/// connection to that device (TelemetryMissing), is not raised while the window is active.
/// Telemetry, events, equipment alerts and alerts that are already open are never affected.
/// </summary>
public sealed class MaintenanceService(IServiceScopeFactory scopeFactory, AuditService audit, TimeProvider clock, ILogger<MaintenanceService> logger)
{
    public static readonly IReadOnlyList<int> AllowedMinutes = [1, 5, 15, 30];

    private readonly ConcurrentDictionary<DeviceKey, MaintenanceWindow> _active = new();
    private readonly SemaphoreSlim _gate = new(1, 1); // API requests and the expiry check run concurrently

    /// <summary>The active window of a device. A window past its expiry no longer counts, even before it is closed.</summary>
    public MaintenanceWindow? ActiveFor(DeviceKey key) =>
        _active.TryGetValue(key, out var w) && w.ExpiresAt > Now() ? w : null;

    /// <summary>Restores unfinished windows at startup; those that expired meanwhile are closed by the next check.</summary>
    public async Task LoadAsync(CancellationToken ct = default)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        foreach (var w in await Db(scope).MaintenanceWindows.AsNoTracking().Where(m => m.EndedAt == null).ToListAsync(ct))
        {
            var key = new DeviceKey(w.SiteId, w.DeviceId);
            _active[key] = w;
            AppMetrics.SetMaintenance(key, w.ExpiresAt > Now());
        }
    }

    public async Task<(MaintenanceResult Result, MaintenanceWindow? Window)> StartAsync(DeviceKey key, int minutes, string reason, AuditActor actor, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            if (ActiveFor(key) is { } existing) return (MaintenanceResult.AlreadyActive, existing);
            if (_active.TryGetValue(key, out var expired)) await CloseAsync(expired, null); // expired, not yet closed by the timer

            var now = Now();
            var window = new MaintenanceWindow
            {
                Id = Guid.NewGuid(), SiteId = key.SiteId, DeviceId = key.DeviceId, StartedAt = now,
                ExpiresAt = now.AddMinutes(minutes), Reason = reason, StartedBy = actor.UserName,
            };
            await using var scope = scopeFactory.CreateAsyncScope();
            var db = Db(scope);
            db.MaintenanceWindows.Add(window);
            AddEvent(db, window, "MaintenanceStarted", $"Maintenance started by {actor.UserName} for {minutes} min: {reason}");
            await db.SaveChangesAsync(ct);
            _active[key] = window;
            AppMetrics.SetMaintenance(key, true);
            await audit.WriteAsync(actor, AuditActions.MaintenanceStart, AuditOutcomes.Success, key.SiteId, $"{key.DeviceId} ({minutes} min)");
            return (MaintenanceResult.Ok, window);
        }
        finally { _gate.Release(); }
    }

    public async Task<MaintenanceResult> EndAsync(DeviceKey key, AuditActor actor, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            if (ActiveFor(key) is not { } window) return MaintenanceResult.NotActive;
            await CloseAsync(window, actor);
            return MaintenanceResult.Ok;
        }
        finally { _gate.Release(); }
    }

    /// <summary>Called every second by the stale device monitor, before it evaluates the devices.</summary>
    public async Task CloseExpiredAsync(CancellationToken ct)
    {
        if (_active.Values.All(w => w.ExpiresAt > Now())) return;
        await _gate.WaitAsync(ct);
        try
        {
            foreach (var window in _active.Values.Where(w => w.ExpiresAt <= Now()).ToList()) await CloseAsync(window, null);
        }
        finally { _gate.Release(); }
    }

    /// <summary>Ends a window; <paramref name="endedBy"/> is null when it expired. The caller holds the gate.</summary>
    private async Task CloseAsync(MaintenanceWindow window, AuditActor? endedBy)
    {
        var key = new DeviceKey(window.SiteId, window.DeviceId);
        await using var scope = scopeFactory.CreateAsyncScope();
        var db = Db(scope);
        var stored = await db.MaintenanceWindows.SingleAsync(m => m.Id == window.Id);
        stored.EndedAt = endedBy is null ? stored.ExpiresAt : Now();
        stored.EndedBy = endedBy?.UserName;
        AddEvent(db, window, endedBy is null ? "MaintenanceExpired" : "MaintenanceEnded",
            endedBy is null ? "Maintenance expired; regular monitoring restored" : $"Maintenance ended by {endedBy.UserName}; regular monitoring restored");
        await db.SaveChangesAsync();
        _active.TryRemove(key, out _);
        AppMetrics.SetMaintenance(key, false);
        logger.LogInformation("Maintenance of {Device} {How}", key, endedBy is null ? "expired" : "ended");
        await audit.WriteAsync(endedBy ?? AuditActor.System, endedBy is null ? AuditActions.MaintenanceExpired : AuditActions.MaintenanceEnd,
            AuditOutcomes.Success, key.SiteId, key.DeviceId);
    }

    private void AddEvent(AppDbContext db, MaintenanceWindow w, string type, string message) => db.Events.Add(new EventLogEntry
    {
        Timestamp = Now(), SiteId = w.SiteId, Category = "Maintenance", EventType = type, DeviceId = w.DeviceId, Message = message,
    });

    private static AppDbContext Db(AsyncServiceScope scope) => scope.ServiceProvider.GetRequiredService<AppDbContext>();

    private DateTime Now() => clock.GetUtcNow().UtcDateTime;
}
