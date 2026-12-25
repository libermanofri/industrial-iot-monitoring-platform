using System.Security.Claims;
using IndustrialMonitoring.Api.Data;
using IndustrialMonitoring.Api.Domain;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace IndustrialMonitoring.Api.Security;

public static class Roles
{
    public const string Admin = "Admin";
    public const string Operator = "Operator";
    public const string Viewer = "Viewer";
    public static readonly string[] All = [Admin, Operator, Viewer];
}

/// <summary>Policy names. Every site policy checks the role AND access to the {siteId} in the route.</summary>
public static class Policies
{
    public const string ViewSite = nameof(ViewSite);
    public const string OperateSite = nameof(OperateSite);
    public const string ManageSite = nameof(ManageSite);
    public const string AdminOnly = nameof(AdminOnly);
}

/// <summary>The sites a signed-in user may see, taken from the claims in the encrypted session cookie.</summary>
public sealed class SiteScope
{
    public const string ClaimType = "site_access";
    public const string AllSites = "*";
    private readonly HashSet<string> _sites;

    private SiteScope(IEnumerable<string> sites) => _sites = new(sites, StringComparer.Ordinal);

    public static SiteScope Of(ClaimsPrincipal user) => new(user.FindAll(ClaimType).Select(c => c.Value));

    public bool Allows(string siteId) => _sites.Contains(AllSites) || _sites.Contains(siteId);
}

public sealed class SiteAccessRequirement(params string[] roles) : IAuthorizationRequirement
{
    public IReadOnlyList<string> Roles { get; } = roles;
}

/// <summary>Grants access only when both the role and the site of the requested route match.</summary>
public sealed class SiteAccessHandler : AuthorizationHandler<SiteAccessRequirement>
{
    protected override Task HandleRequirementAsync(AuthorizationHandlerContext context, SiteAccessRequirement requirement)
    {
        if (context.Resource is HttpContext http
            && http.GetRouteValue("siteId") is string siteId
            && requirement.Roles.Any(context.User.IsInRole)
            && SiteScope.Of(context.User).Allows(siteId))
            context.Succeed(requirement);
        return Task.CompletedTask;
    }
}

/// <summary>Adds the user's site access to the session at sign-in (and at every periodic revalidation).</summary>
public sealed class SiteClaimsPrincipalFactory(
    UserManager<ApplicationUser> users, RoleManager<IdentityRole> roles, IOptions<IdentityOptions> options, AppDbContext db)
    : UserClaimsPrincipalFactory<ApplicationUser, IdentityRole>(users, roles, options)
{
    protected override async Task<ClaimsIdentity> GenerateClaimsAsync(ApplicationUser user)
    {
        var identity = await base.GenerateClaimsAsync(user);
        var sites = user.AllSites
            ? [SiteScope.AllSites]
            : await db.UserSites.Where(s => s.UserId == user.Id).Select(s => s.SiteId).ToListAsync();
        identity.AddClaims(sites.Select(s => new Claim(SiteScope.ClaimType, s)));
        return identity;
    }
}
