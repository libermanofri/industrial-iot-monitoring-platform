using System.Security.Cryptography;
using System.Text;
using IndustrialMonitoring.Api.Monitoring;
using IndustrialMonitoring.Api.Options;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;

namespace IndustrialMonitoring.Api.Controllers;

/// <summary>
/// Inbound integrations from the monitoring stack. Services authenticate with a bearer token instead of a user
/// session, so the cookie rules (login, antiforgery) do not apply. nginx does not forward this path.
/// </summary>
[ApiController]
[AllowAnonymous]
[RequireAntiforgeryToken(required: false)]
[Route("api/integrations")]
[Produces("application/json")]
public sealed class IntegrationsController(AlertmanagerWebhookProcessor processor, IOptions<AlertmanagerOptions> options) : ControllerBase
{
    /// <summary>
    /// Alertmanager webhook receiver. Requires <c>Authorization: Bearer &lt;token&gt;</c> with the token
    /// generated into the credentials volume. Firing/resolved Prometheus alerts are written to the event log.
    /// </summary>
    [HttpPost("alertmanager")]
    [RequestSizeLimit(1_000_000)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
    public async Task<IActionResult> Alertmanager([FromBody] AlertmanagerNotification notification, CancellationToken ct)
    {
        var expected = ReadToken(options.Value.WebhookTokenFile);
        if (expected is null)
            return Problem("Alertmanager webhook is not configured (no token file)", statusCode: StatusCodes.Status503ServiceUnavailable);
        if (!IsAuthorized(Request.Headers.Authorization.ToString(), expected))
            return Unauthorized();
        if (notification.Alerts is null)
            return ValidationProblem("'alerts' is required");
        if (notification.Alerts.Count > AlertmanagerWebhookProcessor.MaxAlertsPerNotification)
            return ValidationProblem($"At most {AlertmanagerWebhookProcessor.MaxAlertsPerNotification} alerts per notification");

        var written = await processor.ProcessAsync(notification, ct);
        return Ok(new { received = notification.Alerts.Count, logged = written });
    }

    internal static bool IsAuthorized(string header, string expected)
    {
        const string prefix = "Bearer ";
        if (!header.StartsWith(prefix, StringComparison.Ordinal)) return false;
        return CryptographicOperations.FixedTimeEquals(
            Encoding.UTF8.GetBytes(header[prefix.Length..].Trim()), Encoding.UTF8.GetBytes(expected));
    }

    private static string? ReadToken(string? path) =>
        path is not null && System.IO.File.Exists(path) && System.IO.File.ReadAllText(path).Trim() is { Length: > 0 } token ? token : null;
}
