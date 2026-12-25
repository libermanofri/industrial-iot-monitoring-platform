using System.Security.Claims;
using IndustrialMonitoring.Api.Data;
using IndustrialMonitoring.Api.Domain;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Authorization.Policy;

namespace IndustrialMonitoring.Api.Security;

public static class AuditActions
{
    public const string Login = "Login";
    public const string Logout = "Logout";
    public const string AccessDenied = "AccessDenied";
    public const string AlertAcknowledge = "AlertAcknowledge";
    public const string SimulationTrigger = "SimulationTrigger";
    public const string SimulationReset = "SimulationReset";
    public const string MaintenanceStart = "MaintenanceStart";
    public const string MaintenanceEnd = "MaintenanceEnd";
    public const string MaintenanceExpired = "MaintenanceExpired";
}

public static class AuditOutcomes
{
    public const string Success = "Success";
    public const string Failure = "Failure";
    public const string Denied = "Denied";
    /// <summary>A simulation command was published; the equipment has not confirmed it yet.</summary>
    public const string Submitted = "Submitted";
    public const string Confirmed = "Confirmed";
    public const string Rejected = "Rejected";
}

/// <summary>Who performed an action. Built from the authenticated session, never from request data.</summary>
public sealed record AuditActor(string UserName, string? Role)
{
    public static readonly AuditActor System = new("system", null);

    public static AuditActor From(ClaimsPrincipal user) =>
        new(user.Identity?.Name ?? "anonymous", user.FindFirstValue(ClaimTypes.Role));
}

/// <summary>Appends to the security audit log. Callers pass identifiers only, never request bodies or credentials.</summary>
public sealed class AuditService(IServiceScopeFactory scopeFactory, TimeProvider clock, ILogger<AuditService> logger)
{
    public async Task WriteAsync(AuditActor actor, string action, string outcome,
        string? siteId = null, string? resource = null, string? commandId = null)
    {
        try
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.AuditLog.Add(new AuditEntry
            {
                Timestamp = clock.GetUtcNow().UtcDateTime, UserName = actor.UserName, Role = actor.Role, SiteId = siteId,
                Action = action, Resource = resource is { Length: > 200 } ? resource[..200] : resource,
                Outcome = outcome, CommandId = commandId,
            });
            // Not tied to the request: a client that disconnects must not be able to skip its audit entry.
            await db.SaveChangesAsync(CancellationToken.None);
        }
        catch (Exception ex)
        {
            // The action already happened; losing its audit entry is an operational error, not a request error.
            logger.LogError(ex, "Audit entry could not be stored: {Action} {Outcome} by {User}", action, outcome, actor.UserName);
        }
    }
}

/// <summary>Audits requests of signed-in users that authorization refuses, then applies the default handling.</summary>
public sealed class AuditingAuthorizationResultHandler(AuditService audit, SiteInventory inventory) : IAuthorizationMiddlewareResultHandler
{
    private readonly AuthorizationMiddlewareResultHandler _default = new();

    public async Task HandleAsync(RequestDelegate next, HttpContext context, AuthorizationPolicy policy, PolicyAuthorizationResult result)
    {
        if (result.Forbidden)
            await audit.WriteAsync(AuditActor.From(context.User), AuditActions.AccessDenied, AuditOutcomes.Denied,
                inventory.Find(context.GetRouteValue("siteId") as string)?.SiteId,
                $"{context.Request.Method} {context.Request.Path}");
        await _default.HandleAsync(next, context, policy, result);
    }
}
