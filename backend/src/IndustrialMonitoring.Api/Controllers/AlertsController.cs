using System.ComponentModel.DataAnnotations;
using IndustrialMonitoring.Api.Alerts;
using IndustrialMonitoring.Api.Contracts;
using IndustrialMonitoring.Api.Data;
using IndustrialMonitoring.Api.Domain;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace IndustrialMonitoring.Api.Controllers;

[ApiController]
[Route("api")]
[Produces("application/json")]
public sealed class AlertsController(AppDbContext db, AlertManager alertManager, TimeProvider clock) : ControllerBase
{
    /// <summary>Alerts, newest first, filterable by status, severity and device (paged).</summary>
    [HttpGet("alerts")]
    public Task<PagedResult<AlertDto>> GetAlerts(
        [FromQuery] AlertStatus? status, [FromQuery] AlertSeverity? severity, [FromQuery] string? deviceId,
        [FromQuery, Range(1, 10_000)] int page = 1, [FromQuery, Range(1, 200)] int pageSize = 50,
        CancellationToken ct = default) =>
        QueryAsync(db.Alerts.Where(a => status == null || a.Status == status), severity, deviceId, page, pageSize, ct);

    /// <summary>Open alerts (Active or Acknowledged), most severe first.</summary>
    [HttpGet("alerts/active")]
    public async Task<IReadOnlyList<AlertDto>> GetActive([FromQuery] AlertSeverity? severity, [FromQuery] string? deviceId, CancellationToken ct)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        var alerts = await Filter(db.Alerts.Where(a => a.Status != AlertStatus.Resolved), severity, deviceId)
            .AsNoTracking().ToListAsync(ct);
        return alerts.OrderByDescending(a => a.Severity).ThenByDescending(a => a.TriggeredAt)
            .Select(a => AlertDto.From(a, now)).ToList();
    }

    /// <summary>Resolved alerts, newest first (paged).</summary>
    [HttpGet("alerts/history")]
    public Task<PagedResult<AlertDto>> GetHistory(
        [FromQuery] AlertSeverity? severity, [FromQuery] string? deviceId,
        [FromQuery, Range(1, 10_000)] int page = 1, [FromQuery, Range(1, 200)] int pageSize = 50,
        CancellationToken ct = default) =>
        QueryAsync(db.Alerts.Where(a => a.Status == AlertStatus.Resolved), severity, deviceId, page, pageSize, ct);

    /// <summary>
    /// Acknowledge an open alert. The alert stays open until its condition clears:
    /// acknowledging never resolves the underlying fault.
    /// </summary>
    [HttpPost("alerts/{id:guid}/acknowledge")]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<ActionResult<AlertDto>> Acknowledge(Guid id, [FromBody] AcknowledgeRequest? request, CancellationToken ct)
    {
        if (request?.AcknowledgedBy is { Length: > 64 })
            return ValidationProblem("acknowledgedBy may not exceed 64 characters");
        var (result, alert) = await alertManager.AcknowledgeAsync(id, request?.AcknowledgedBy, ct);
        var now = clock.GetUtcNow().UtcDateTime;
        return result switch
        {
            AcknowledgeResult.NotFound => NotFound(),
            AcknowledgeResult.AlreadyResolved => Problem("Alert is already resolved", statusCode: StatusCodes.Status409Conflict),
            _ => AlertDto.From(alert!, now),
        };
    }

    /// <summary>Correlated incidents with their alerts, newest first (paged).</summary>
    [HttpGet("incidents")]
    public async Task<PagedResult<IncidentDto>> GetIncidents(
        [FromQuery] IncidentStatus? status,
        [FromQuery, Range(1, 10_000)] int page = 1, [FromQuery, Range(1, 100)] int pageSize = 20,
        CancellationToken ct = default)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        var query = db.Incidents.AsNoTracking().Where(i => status == null || i.Status == status);
        var total = await query.CountAsync(ct);
        var items = await query.OrderByDescending(i => i.StartedAt).Skip((page - 1) * pageSize).Take(pageSize)
            .Include(i => i.Alerts).ToListAsync(ct);
        return new PagedResult<IncidentDto>(items.Select(i => IncidentDto.From(i, now)).ToList(), page, pageSize, total);
    }

    /// <summary>Event log (alert lifecycle, device connectivity, simulation commands), newest first.</summary>
    [HttpGet("events")]
    public async Task<PagedResult<EventLogEntry>> GetEvents(
        [FromQuery] string? category, [FromQuery] string? deviceId,
        [FromQuery, Range(1, 10_000)] int page = 1, [FromQuery, Range(1, 500)] int pageSize = 100,
        CancellationToken ct = default)
    {
        var query = db.Events.AsNoTracking()
            .Where(e => (category == null || e.Category == category) && (deviceId == null || e.DeviceId == deviceId));
        var total = await query.CountAsync(ct);
        var items = await query.OrderByDescending(e => e.Id).Skip((page - 1) * pageSize).Take(pageSize).ToListAsync(ct);
        return new PagedResult<EventLogEntry>(items, page, pageSize, total);
    }

    private static IQueryable<Alert> Filter(IQueryable<Alert> q, AlertSeverity? severity, string? deviceId) =>
        q.Where(a => (severity == null || a.Severity == severity) && (deviceId == null || a.DeviceId == deviceId));

    private async Task<PagedResult<AlertDto>> QueryAsync(IQueryable<Alert> q, AlertSeverity? severity, string? deviceId,
        int page, int pageSize, CancellationToken ct)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        var filtered = Filter(q, severity, deviceId).AsNoTracking();
        var total = await filtered.CountAsync(ct);
        var items = await filtered.OrderByDescending(a => a.TriggeredAt).Skip((page - 1) * pageSize).Take(pageSize).ToListAsync(ct);
        return new PagedResult<AlertDto>(items.Select(a => AlertDto.From(a, now)).ToList(), page, pageSize, total);
    }
}
