using System.ComponentModel.DataAnnotations;
using IndustrialMonitoring.Api.Alerts;
using IndustrialMonitoring.Api.Contracts;
using IndustrialMonitoring.Api.Data;
using IndustrialMonitoring.Api.Domain;
using IndustrialMonitoring.Api.Security;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace IndustrialMonitoring.Api.Controllers;

public sealed class AlertsController(
    SiteInventory inventory, AppDbContext db, AlertManager alertManager, AuditService audit, TimeProvider clock) : SiteControllerBase(inventory)
{
    /// <summary>Open alerts (Active or Acknowledged), most severe first.</summary>
    [HttpGet("alerts/active")]
    public async Task<IReadOnlyList<AlertDto>> GetActive([FromQuery] AlertSeverity? severity, [FromQuery] string? deviceId, CancellationToken ct)
    {
        var alerts = await SiteAlerts(severity, deviceId).Where(a => a.Status != AlertStatus.Resolved).ToListAsync(ct);
        return alerts.OrderByDescending(a => a.Severity).ThenByDescending(a => a.TriggeredAt).Select(a => AlertDto.From(a, Now())).ToList();
    }

    /// <summary>Resolved alerts, newest first (paged).</summary>
    [HttpGet("alerts/history")]
    public async Task<PagedResult<AlertDto>> GetHistory(
        [FromQuery] AlertSeverity? severity, [FromQuery] string? deviceId,
        [FromQuery, Range(1, 10_000)] int page = 1, [FromQuery, Range(1, 200)] int pageSize = 50, CancellationToken ct = default)
    {
        var query = SiteAlerts(severity, deviceId).Where(a => a.Status == AlertStatus.Resolved);
        var total = await query.CountAsync(ct);
        var items = await query.OrderByDescending(a => a.TriggeredAt).Skip((page - 1) * pageSize).Take(pageSize).ToListAsync(ct);
        return new PagedResult<AlertDto>(items.Select(a => AlertDto.From(a, Now())).ToList(), page, pageSize, total);
    }

    /// <summary>
    /// Acknowledge an open alert as the signed-in user. The alert stays open until its condition clears:
    /// acknowledging never resolves the underlying fault. An alert of another site is not found.
    /// </summary>
    [HttpPost("alerts/{alertId:guid}/acknowledge")]
    [Authorize(Policies.OperateSite)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<ActionResult<AlertDto>> Acknowledge(Guid alertId, CancellationToken ct)
    {
        var actor = AuditActor.From(User);
        var (result, alert) = await alertManager.AcknowledgeAsync(CurrentSite.SiteId, alertId, actor.UserName, ct);
        await audit.WriteAsync(actor, AuditActions.AlertAcknowledge,
            result == AcknowledgeResult.Acknowledged ? AuditOutcomes.Success : AuditOutcomes.Failure, CurrentSite.SiteId,
            alert is null ? alertId.ToString() : $"{alert.DeviceId}/{alert.AlertType} {alertId}");
        return result switch
        {
            AcknowledgeResult.NotFound => NotFound(),
            AcknowledgeResult.AlreadyResolved => Problem("Alert is already resolved", statusCode: StatusCodes.Status409Conflict),
            _ => AlertDto.From(alert!, Now()),
        };
    }

    /// <summary>Correlated incidents of the site with their alerts, newest first (paged).</summary>
    [HttpGet("incidents")]
    public async Task<PagedResult<IncidentDto>> GetIncidents(
        [FromQuery] IncidentStatus? status,
        [FromQuery, Range(1, 10_000)] int page = 1, [FromQuery, Range(1, 100)] int pageSize = 20, CancellationToken ct = default)
    {
        var siteId = CurrentSite.SiteId;
        var query = db.Incidents.AsNoTracking().Where(i => i.SiteId == siteId && (status == null || i.Status == status));
        var total = await query.CountAsync(ct);
        var items = await query.OrderByDescending(i => i.StartedAt).Skip((page - 1) * pageSize).Take(pageSize)
            .Include(i => i.Alerts).ToListAsync(ct);
        return new PagedResult<IncidentDto>(items.Select(i => IncidentDto.From(i, Now())).ToList(), page, pageSize, total);
    }

    /// <summary>Operational event log of the site, newest first (paged).</summary>
    [HttpGet("events")]
    public async Task<PagedResult<EventLogEntry>> GetEvents(
        [FromQuery] string? category, [FromQuery] string? deviceId,
        [FromQuery, Range(1, 10_000)] int page = 1, [FromQuery, Range(1, 500)] int pageSize = 100, CancellationToken ct = default)
    {
        var siteId = CurrentSite.SiteId;
        var query = db.Events.AsNoTracking().Where(e => e.SiteId == siteId
            && (category == null || e.Category == category) && (deviceId == null || e.DeviceId == deviceId));
        var total = await query.CountAsync(ct);
        var items = await query.OrderByDescending(e => e.Id).Skip((page - 1) * pageSize).Take(pageSize).ToListAsync(ct);
        return new PagedResult<EventLogEntry>(items, page, pageSize, total);
    }

    private IQueryable<Alert> SiteAlerts(AlertSeverity? severity, string? deviceId)
    {
        var siteId = CurrentSite.SiteId;
        return db.Alerts.AsNoTracking().Where(a => a.SiteId == siteId
            && (severity == null || a.Severity == severity) && (deviceId == null || a.DeviceId == deviceId));
    }

    private DateTime Now() => clock.GetUtcNow().UtcDateTime;
}
