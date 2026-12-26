using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using IndustrialMonitoring.Api.Contracts;
using IndustrialMonitoring.Api.Data;
using IndustrialMonitoring.Api.Domain;
using IndustrialMonitoring.Api.Maintenance;
using IndustrialMonitoring.Api.Processing;
using IndustrialMonitoring.Api.Security;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace IndustrialMonitoring.Api.Controllers;

public sealed class DevicesController(
    SiteInventory inventory, AppDbContext db, DeviceStateStore store, SiteStatusStore sites, TelemetryHealthTracker health,
    MaintenanceService maintenance, TimeProvider clock) : SiteControllerBase(inventory)
{
    /// <summary>All devices of the site with live status, last trusted values and their quality.</summary>
    [HttpGet("devices")]
    public async Task<IReadOnlyList<DeviceDto>> GetAll(CancellationToken ct)
    {
        var openAlerts = await OpenAlertSummaryAsync(ct);
        return store.OfSite(CurrentSite.SiteId).Select(s => ToDto(s.View(), openAlerts)).ToList();
    }

    /// <summary>One device with live status, last trusted values and their quality.</summary>
    [HttpGet("devices/{deviceId}")]
    public async Task<ActionResult<DeviceDto>> Get(string deviceId, CancellationToken ct) =>
        store.Find(KeyOf(deviceId)) is { } state ? ToDto(state.View(), await OpenAlertSummaryAsync(ct)) : NotFound();

    /// <summary>
    /// Historical telemetry in a bounded time window (default: last 15 minutes, max 24 h),
    /// oldest first. At most <paramref name="limit"/> newest points are returned.
    /// </summary>
    [HttpGet("devices/{deviceId}/telemetry")]
    public async Task<ActionResult<TelemetryHistoryDto>> GetTelemetry(
        string deviceId, [FromQuery] DateTime? from, [FromQuery] DateTime? to,
        [FromQuery, Range(1, 1440)] int minutes = 15,
        [FromQuery, Range(1, 2000)] int limit = 500,
        CancellationToken ct = default)
    {
        var siteId = CurrentSite.SiteId;
        if (store.Find(KeyOf(deviceId)) is null) return NotFound();
        var end = (to ?? Now()).ToUniversalTime();
        var start = (from ?? end.AddMinutes(-minutes)).ToUniversalTime();
        if (start >= end) return ValidationProblem("'from' must be earlier than 'to'");
        if (end - start > TimeSpan.FromHours(24)) return ValidationProblem("The time window may not exceed 24 hours");

        var rows = await db.Telemetry.AsNoTracking()
            .Where(t => t.SiteId == siteId && t.DeviceId == deviceId && t.Timestamp >= start && t.Timestamp <= end)
            .OrderByDescending(t => t.Timestamp).Take(limit + 1).ToListAsync(ct);
        var points = rows.Take(limit).Reverse()
            .Select(r => new TelemetryPointDto(r.Timestamp, r.ReceivedAt, r.SessionId, r.Sequence, JsonSerializer.Deserialize<JsonElement>(r.MetricsJson),
                r.RejectedMetricsJson is null ? null : JsonSerializer.Deserialize<JsonElement>(r.RejectedMetricsJson)))
            .ToList();
        return new TelemetryHistoryDto(siteId, deviceId, start, end, points.Count, rows.Count > limit, points);
    }

    /// <summary>Message rate, delays and data quality per device of the site.</summary>
    [HttpGet("telemetry-health")]
    public TelemetryHealthDto GetTelemetryHealth()
    {
        var now = Now();
        var devices = store.OfSite(CurrentSite.SiteId).Select(s => s.View()).Select(v =>
        {
            var windows = health.For(v.Key);
            var age = windows.SampleAgeMs.Read(now);
            return new DeviceTelemetryHealthDto(v.Key.DeviceId, v.DisplayName, v.Online, Freshness(v), v.LastSeenAt,
                Math.Round(age.Count / (double)RollingWindow.Seconds, 2), windows.PollMs.Read(now), age,
                v.Quality.Where(q => q.Value.Unresolved).Select(q => q.Key).Order().ToList(), v.MessageCount, v.Counters);
        }).ToList();
        return new TelemetryHealthDto(CurrentSite.SiteId, now, RollingWindow.Seconds, Math.Round(devices.Sum(d => d.MessagesPerSecond), 2),
            sites.For(CurrentSite.SiteId).GatewayOnline, devices.Count(d => d.Online), devices.Count, devices);
    }

    /// <summary>Maintenance windows of the site, newest first (active and past).</summary>
    [HttpGet("maintenance")]
    public async Task<PagedResult<MaintenanceDto>> GetMaintenance(
        [FromQuery, Range(1, 10_000)] int page = 1, [FromQuery, Range(1, 100)] int pageSize = 20, CancellationToken ct = default)
    {
        var siteId = CurrentSite.SiteId;
        var query = db.MaintenanceWindows.AsNoTracking().Where(m => m.SiteId == siteId);
        var total = await query.CountAsync(ct);
        var items = await query.OrderByDescending(m => m.StartedAt).Skip((page - 1) * pageSize).Take(pageSize).ToListAsync(ct);
        return new(items.Select(m => MaintenanceDto.From(m, Now())).ToList(), page, pageSize, total);
    }

    /// <summary>Start timed maintenance (1, 5, 15 or 30 minutes). Withholds only the expected communication alert.</summary>
    [HttpPost("devices/{deviceId}/maintenance")]
    [Authorize(Policies.ManageSite)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<ActionResult<MaintenanceDto>> StartMaintenance(string deviceId, [FromBody] StartMaintenanceRequest request, CancellationToken ct)
    {
        if (store.Find(KeyOf(deviceId)) is null) return NotFound();
        if (!MaintenanceService.AllowedMinutes.Contains(request.DurationMinutes))
            return ValidationProblem($"durationMinutes must be one of: {string.Join(", ", MaintenanceService.AllowedMinutes)}");
        var reason = request.Reason?.Trim();
        if (reason is not { Length: >= 3 and <= 200 }) return ValidationProblem("reason must have 3 to 200 characters");

        var (result, window) = await maintenance.StartAsync(KeyOf(deviceId), request.DurationMinutes, reason, AuditActor.From(User), ct);
        return result == MaintenanceResult.AlreadyActive
            ? Problem("The device is already in maintenance", statusCode: StatusCodes.Status409Conflict)
            : MaintenanceDto.From(window!, Now());
    }

    /// <summary>End the active maintenance of a device early; monitoring resumes immediately.</summary>
    [HttpDelete("devices/{deviceId}/maintenance")]
    [Authorize(Policies.ManageSite)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> EndMaintenance(string deviceId, CancellationToken ct)
    {
        if (store.Find(KeyOf(deviceId)) is null) return NotFound();
        return await maintenance.EndAsync(KeyOf(deviceId), AuditActor.From(User), ct) == MaintenanceResult.NotActive
            ? Problem("The device is not in maintenance", statusCode: StatusCodes.Status409Conflict)
            : NoContent();
    }

    private async Task<Dictionary<string, (int Count, AlertSeverity Max)>> OpenAlertSummaryAsync(CancellationToken ct)
    {
        var siteId = CurrentSite.SiteId;
        var open = await db.Alerts.AsNoTracking().Where(a => a.SiteId == siteId && a.Status != AlertStatus.Resolved)
            .Select(a => new { a.DeviceId, a.Severity }).ToListAsync(ct);
        return open.GroupBy(a => a.DeviceId).ToDictionary(g => g.Key, g => (g.Count(), g.Max(a => a.Severity)));
    }

    private DeviceDto ToDto(DeviceStateView v, IReadOnlyDictionary<string, (int Count, AlertSeverity Max)> alerts)
    {
        var now = Now();
        var hasAlerts = alerts.TryGetValue(v.Key.DeviceId, out var a);
        return new DeviceDto(v.Key.SiteId, v.Key.DeviceId, v.DeviceType, v.DisplayName, v.Location,
            v.LastSeenAt is null ? "unknown" : v.Online ? "online" : "offline", v.Online, Freshness(v), v.CommunicationStatus, v.LastSeenAt,
            v.LastSeenAt is { } seen ? Math.Round((now - seen).TotalSeconds, 1) : null,
            v.FirstSeenAt, v.MessageCount, hasAlerts ? a.Count : 0, hasAlerts ? a.Max : null,
            v.MetricsAreLive, v.Metrics, v.Quality, v.Units,
            maintenance.ActiveFor(v.Key) is { } window ? MaintenanceDto.From(window, now) : null);
    }

    /// <summary>Live = recent data, Stale = only old data, Missing = nothing was ever received.</summary>
    private static string Freshness(DeviceStateView v) => v.LastSeenAt is null ? "Missing" : v.MetricsAreLive ? "Live" : "Stale";

    private DateTime Now() => clock.GetUtcNow().UtcDateTime;
}
