using System.ComponentModel.DataAnnotations;
using System.Threading.Channels;
using IndustrialMonitoring.Api.Contracts;
using IndustrialMonitoring.Api.Data;
using IndustrialMonitoring.Api.Domain;
using IndustrialMonitoring.Api.Messaging;
using IndustrialMonitoring.Api.Processing;
using IndustrialMonitoring.Api.Security;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace IndustrialMonitoring.Api.Controllers;

/// <summary>Security history and platform-wide pipeline details, for administrators only.</summary>
[ApiController]
[Route("api")]
[Produces("application/json")]
[Authorize(Policies.AdminOnly)]
public sealed class AdministrationController(
    AppDbContext db, SiteStatusStore sites, TelemetryHealthTracker health, Channel<InboundMqttMessage> queue, TimeProvider clock) : ControllerBase
{
    /// <summary>Audit log, newest first (paged), filterable by user, action, outcome and site.</summary>
    [HttpGet("audit")]
    public async Task<PagedResult<AuditEntry>> GetAudit(
        [FromQuery] string? userName, [FromQuery] string? action, [FromQuery] string? outcome, [FromQuery] string? siteId,
        [FromQuery, Range(1, 10_000)] int page = 1, [FromQuery, Range(1, 200)] int pageSize = 50, CancellationToken ct = default)
    {
        var query = db.AuditLog.AsNoTracking().Where(a => (userName == null || a.UserName == userName) && (action == null || a.Action == action)
            && (outcome == null || a.Outcome == outcome) && (siteId == null || a.SiteId == siteId));
        var total = await query.CountAsync(ct);
        var items = await query.OrderByDescending(a => a.Id).Skip((page - 1) * pageSize).Take(pageSize).ToListAsync(ct);
        return new PagedResult<AuditEntry>(items, page, pageSize, total);
    }

    /// <summary>Shared pipeline: broker connection, ingestion queue, processing and database write times.</summary>
    [HttpGet("infrastructure/status")]
    public InfrastructureStatusDto GetInfrastructure()
    {
        var now = clock.GetUtcNow().UtcDateTime;
        return new InfrastructureStatusDto(now, sites.Broker.Connected, sites.Broker.Since, queue.Reader.Count, RollingWindow.Seconds,
            health.QueueWaitMs.Read(now), health.ProcessingMs.Read(now), health.DatabaseWriteMs.Read(now));
    }

    /// <summary>Events that belong to no single site, e.g. Prometheus alerts about the platform itself.</summary>
    [HttpGet("infrastructure/events")]
    public async Task<PagedResult<EventLogEntry>> GetEvents(
        [FromQuery, Range(1, 10_000)] int page = 1, [FromQuery, Range(1, 200)] int pageSize = 20, CancellationToken ct = default)
    {
        var query = db.Events.AsNoTracking().Where(e => e.SiteId == null);
        var total = await query.CountAsync(ct);
        var items = await query.OrderByDescending(e => e.Id).Skip((page - 1) * pageSize).Take(pageSize).ToListAsync(ct);
        return new PagedResult<EventLogEntry>(items, page, pageSize, total);
    }
}
