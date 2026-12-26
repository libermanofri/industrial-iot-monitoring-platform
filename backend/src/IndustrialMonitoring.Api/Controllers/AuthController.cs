using IndustrialMonitoring.Api.Contracts;
using IndustrialMonitoring.Api.Domain;
using IndustrialMonitoring.Api.Security;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace IndustrialMonitoring.Api.Controllers;

/// <summary>Cookie sessions for the dashboard. State-changing calls need the antiforgery token as a header.</summary>
[ApiController]
[Route("api/auth")]
[Produces("application/json")]
[Authorize]
public sealed class AuthController(
    SignInManager<ApplicationUser> signIn, UserManager<ApplicationUser> users, SiteInventory inventory, AuditService audit, IAntiforgery antiforgery) : ControllerBase
{
    /// <summary>
    /// Antiforgery token for the current session. It is bound to the user, so request a new one after login and logout.
    /// </summary>
    [HttpGet("antiforgery")]
    [AllowAnonymous]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public AntiforgeryTokenDto GetAntiforgeryToken() =>
        new(antiforgery.GetAndStoreTokens(HttpContext).RequestToken!, SecuritySetup.AntiforgeryHeader);

    /// <summary>
    /// Start a session. Unknown user, wrong password and locked account give the same answer.
    /// Five wrong passwords lock the account for five minutes; requests are also limited per address.
    /// </summary>
    [HttpPost("login")]
    [AllowAnonymous]
    [EnableRateLimiting(SecuritySetup.LoginRateLimit)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status429TooManyRequests)]
    public async Task<ActionResult<CurrentUserDto>> Login([FromBody] LoginRequest request)
    {
        var user = request.UserName is { Length: > 0 and <= 64 } name ? await users.FindByNameAsync(name) : null;
        if (user is null || request.Password is not { Length: > 0 and <= 256 } password
            || !(await signIn.PasswordSignInAsync(user, password, isPersistent: false, lockoutOnFailure: true)).Succeeded)
        {
            // An unknown name is not stored: people sometimes type a password into the user name field.
            await audit.WriteAsync(new AuditActor(user?.UserName ?? "(unknown user)", null), AuditActions.Login, AuditOutcomes.Failure);
            return Problem("Invalid user name or password, or the account is temporarily locked", statusCode: StatusCodes.Status401Unauthorized);
        }

        var principal = await signIn.CreateUserPrincipalAsync(user);
        await audit.WriteAsync(AuditActor.From(principal), AuditActions.Login, AuditOutcomes.Success);
        return Describe(principal);
    }

    /// <summary>End the session in this browser.</summary>
    [HttpPost("logout")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public async Task<IActionResult> Logout()
    {
        await HttpContext.SignOutAsync(IdentityConstants.ApplicationScheme);
        await audit.WriteAsync(AuditActor.From(User), AuditActions.Logout, AuditOutcomes.Success);
        return NoContent();
    }

    /// <summary>The signed-in user with role and accessible sites; 401 without a session.</summary>
    [HttpGet("me")]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    public CurrentUserDto Me() => Describe(User);

    private CurrentUserDto Describe(System.Security.Claims.ClaimsPrincipal user)
    {
        var scope = SiteScope.Of(user);
        return new CurrentUserDto(user.Identity!.Name!, AuditActor.From(user).Role ?? "",
            user.IsInRole(Roles.Admin) || user.IsInRole(Roles.Operator), user.IsInRole(Roles.Admin),
            inventory.All.Where(s => scope.Allows(s.SiteId)).Select(s => new SiteDto(s.SiteId, s.Name, s.GatewayId)).ToList());
    }
}
