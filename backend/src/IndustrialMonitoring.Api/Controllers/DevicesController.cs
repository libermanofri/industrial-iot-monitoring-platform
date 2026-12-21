using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using IndustrialMonitoring.Api.Contracts;
using IndustrialMonitoring.Api.Data;
using IndustrialMonitoring.Api.Domain;
using IndustrialMonitoring.Api.Processing;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace IndustrialMonitoring.Api.Controllers;

[ApiController]
[Route("api/devices")]
[Produces("application/json")]
public sealed class DevicesController(AppDbContext db, DeviceStateStore store, TimeProvider clock) : ControllerBase
{
    /// <summary>All devices with live status and latest values.</summary>
    [HttpGet]
    public async Task<ActionResult<IReadOnlyList<DeviceDto>>> GetAll(CancellationToken ct)
    {
        var openAlerts = await OpenAlertSummaryAsync(null, ct);
        var now = clock.GetUtcNow().UtcDateTime;
        return store.All.Select(s => s.View()).OrderBy(v => v.DeviceId)
            .Select(v => ToDto(v, openAlerts, now)).ToList();
    }

    /// <summary>One device with live status and latest values.</summary>
    [HttpGet("{id}")]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<DeviceDto>> Get([RegularExpression("^[a-z0-9_-]{1,64}$")] string id, CancellationToken ct)
    {
        if (store.Find(id) is not { } state) return NotFound();
        var openAlerts = await OpenAlertSummaryAsync(id, ct);
        return ToDto(state.View(), openAlerts, clock.GetUtcNow().UtcDateTime);
    }

    /// <summary>
    /// Historical telemetry in a bounded time window (default: last 15 minutes, max 24 h),
    /// oldest first. At most <paramref name="limit"/> newest points are returned.
    /// </summary>
    [HttpGet("{id}/telemetry")]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<TelemetryHistoryDto>> GetTelemetry(
        [RegularExpression("^[a-z0-9_-]{1,64}$")] string id,
        [FromQuery] DateTime? from, [FromQuery] DateTime? to,
        [FromQuery, Range(1, 1440)] int minutes = 15,
        [FromQuery, Range(1, 2000)] int limit = 500,
        CancellationToken ct = default)
    {
        if (store.Find(id) is null) return NotFound();
        var end = (to ?? clock.GetUtcNow().UtcDateTime).ToUniversalTime();
        var start = (from ?? end.AddMinutes(-minutes)).ToUniversalTime();
        if (start >= end) return ValidationProblem("'from' must be earlier than 'to'");
        if (end - start > TimeSpan.FromHours(24)) return ValidationProblem("The time window may not exceed 24 hours");

        var rows = await db.Telemetry.AsNoTracking()
            .Where(t => t.DeviceId == id && t.Timestamp >= start && t.Timestamp <= end)
            .OrderByDescending(t => t.Timestamp).Take(limit + 1)
            .Select(t => new { t.Timestamp, t.Sequence, t.MetricsJson }).ToListAsync(ct);
        var truncated = rows.Count > limit;
        var points = rows.Take(limit).Reverse()
            .Select(r => new TelemetryPointDto(r.Timestamp, r.Sequence, JsonSerializer.Deserialize<JsonElement>(r.MetricsJson)))
            .ToList();
        return new TelemetryHistoryDto(id, start, end, points.Count, truncated, points);
    }

    private async Task<Dictionary<string, (int Count, AlertSeverity Max)>> OpenAlertSummaryAsync(string? deviceId, CancellationToken ct)
    {
        var open = await db.Alerts.AsNoTracking()
            .Where(a => a.Status != AlertStatus.Resolved && (deviceId == null || a.DeviceId == deviceId))
            .Select(a => new { a.DeviceId, a.Severity }).ToListAsync(ct);
        return open.GroupBy(a => a.DeviceId).ToDictionary(g => g.Key, g => (g.Count(), g.Max(a => a.Severity)));
    }

    internal static DeviceDto ToDto(DeviceStateView v, IReadOnlyDictionary<string, (int Count, AlertSeverity Max)> alerts, DateTime now)
    {
        var hasAlerts = alerts.TryGetValue(v.DeviceId, out var a);
        var status = v.LastSeenAt is null ? "unknown" : v.Online ? "online" : "offline";
        return new DeviceDto(v.DeviceId, v.DeviceType, v.DisplayName, v.Location, v.SiteId, status, v.Online,
            v.CommunicationStatus, v.LastSeenAt,
            v.LastSeenAt is { } seen ? Math.Round((now - seen).TotalSeconds, 1) : null,
            v.FirstSeenAt, v.MessageCount, hasAlerts ? a.Count : 0, hasAlerts ? a.Max : null,
            v.Online, v.Metrics, v.Units);
    }
}
