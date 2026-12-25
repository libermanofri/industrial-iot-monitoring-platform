using System.Threading.RateLimiting;
using IndustrialMonitoring.Api.Data;
using IndustrialMonitoring.Api.Domain;
using IndustrialMonitoring.Api.Options;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.Identity;

namespace IndustrialMonitoring.Api.Security;

/// <summary>Registration of authentication, authorization, antiforgery and login throttling.</summary>
public static class SecuritySetup
{
    public const string LoginRateLimit = "login";
    public const string AntiforgeryHeader = "X-CSRF-TOKEN";

    public static void AddPlatformSecurity(this IServiceCollection services, IConfiguration configuration)
    {
        var auth = configuration.GetSection(AuthOptions.Section).Get<AuthOptions>() ?? new AuthOptions();
        services.Configure<AuthOptions>(configuration.GetSection(AuthOptions.Section));

        // Keys that protect the session and antiforgery cookies; kept in the data volume.
        services.AddDataProtection().SetApplicationName("industrial-monitoring-v2")
            .PersistKeysToFileSystem(Directory.CreateDirectory(auth.KeysDirectory));

        services.AddIdentityCore<ApplicationUser>(o =>
            {
                // Passwords are long random values, so length matters and composition rules do not.
                o.Password = new PasswordOptions
                {
                    RequiredLength = 16, RequireDigit = false, RequireLowercase = false, RequireUppercase = false, RequireNonAlphanumeric = false,
                };
                o.Lockout.MaxFailedAccessAttempts = auth.MaxFailedLogins;
                o.Lockout.DefaultLockoutTimeSpan = TimeSpan.FromMinutes(auth.LockoutMinutes);
            })
            .AddRoles<IdentityRole>()
            .AddEntityFrameworkStores<AppDbContext>()
            .AddSignInManager()
            .AddClaimsPrincipalFactory<SiteClaimsPrincipalFactory>();
        services.AddScoped<IdentitySeeder>();

        services.AddAuthentication(IdentityConstants.ApplicationScheme).AddIdentityCookies();
        services.ConfigureApplicationCookie(o =>
        {
            o.Cookie.Name = "__Host-iiot-session"; // the __Host- prefix makes browsers enforce Secure, Path=/ and no Domain
            o.Cookie.HttpOnly = true;
            o.Cookie.SameSite = SameSiteMode.Strict;
            o.Cookie.SecurePolicy = CookieSecurePolicy.Always;
            o.ExpireTimeSpan = TimeSpan.FromHours(auth.SessionHours);
            o.SlidingExpiration = false;
            // An API answers with status codes, not with redirects to a login page.
            o.Events.OnRedirectToLogin = c => WriteStatusAsync(c, StatusCodes.Status401Unauthorized);
            o.Events.OnRedirectToAccessDenied = c => WriteStatusAsync(c, StatusCodes.Status403Forbidden);
        });

        services.AddAuthorizationBuilder()
            // Secure by default: an endpoint without an explicit rule still requires a signed-in user.
            .SetFallbackPolicy(new AuthorizationPolicyBuilder().RequireAuthenticatedUser().Build())
            .AddPolicy(Policies.ViewSite, p => p.AddRequirements(new SiteAccessRequirement(Roles.All)))
            .AddPolicy(Policies.OperateSite, p => p.AddRequirements(new SiteAccessRequirement(Roles.Operator, Roles.Admin)))
            .AddPolicy(Policies.ManageSite, p => p.AddRequirements(new SiteAccessRequirement(Roles.Admin)))
            .AddPolicy(Policies.AdminOnly, p => p.RequireRole(Roles.Admin));
        services.AddSingleton<IAuthorizationHandler, SiteAccessHandler>();
        services.AddSingleton<IAuthorizationMiddlewareResultHandler, AuditingAuthorizationResultHandler>();
        services.AddSingleton<AuditService>();

        services.AddAntiforgery(o =>
        {
            o.HeaderName = AntiforgeryHeader;
            o.Cookie.Name = "__Host-iiot-csrf";
            o.Cookie.SameSite = SameSiteMode.Strict;
            o.Cookie.SecurePolicy = CookieSecurePolicy.Always;
        });

        // Per-address throttle in addition to the per-account lockout of ASP.NET Core Identity.
        services.AddRateLimiter(o =>
        {
            o.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            o.AddPolicy(LoginRateLimit, http => RateLimitPartition.GetFixedWindowLimiter(
                http.Connection.RemoteIpAddress?.ToString() ?? "unknown",
                _ => new FixedWindowRateLimiterOptions { PermitLimit = auth.LoginRequestsPerMinute, Window = TimeSpan.FromMinutes(1) }));
        });

        // TLS ends at nginx, the only client on the internal web network. Trust its headers only
        // when they come from a private (Docker) address.
        services.Configure<ForwardedHeadersOptions>(o =>
        {
            o.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
            o.KnownIPNetworks.Clear();
            foreach (var network in new[] { "10.0.0.0/8", "172.16.0.0/12", "192.168.0.0/16", "127.0.0.0/8" })
                o.KnownIPNetworks.Add(System.Net.IPNetwork.Parse(network));
        });
    }

    /// <summary>
    /// Validates the antiforgery token on every state-changing request. Endpoints opt out explicitly
    /// (only the Alertmanager webhook, which authenticates with a bearer token instead of a cookie).
    /// </summary>
    public static void UseAntiforgeryValidation(this WebApplication app) => app.Use(async (context, next) =>
    {
        var safe = HttpMethods.IsGet(context.Request.Method) || HttpMethods.IsHead(context.Request.Method)
                   || HttpMethods.IsOptions(context.Request.Method) || HttpMethods.IsTrace(context.Request.Method);
        var exempt = context.GetEndpoint()?.Metadata.GetMetadata<IAntiforgeryMetadata>() is { RequiresValidation: false };
        if (!safe && !exempt && !await context.RequestServices.GetRequiredService<IAntiforgery>().IsRequestValidAsync(context))
        {
            await Results.Problem("Missing or invalid antiforgery token; reload the page and try again",
                statusCode: StatusCodes.Status400BadRequest).ExecuteAsync(context);
            return;
        }
        await next(context);
    });

    /// <summary>The Swagger UI is served by middleware, not by an endpoint, so it needs its own check.</summary>
    public static void RequireAdminFor(this WebApplication app, PathString path) => app.UseWhen(
        c => c.Request.Path.StartsWithSegments(path),
        branch => branch.Use(async (context, next) =>
        {
            if (context.User.IsInRole(Roles.Admin)) await next(context);
            else if (context.User.Identity?.IsAuthenticated == true) await context.ForbidAsync();
            else await context.ChallengeAsync();
        }));

    private static Task WriteStatusAsync(RedirectContext<CookieAuthenticationOptions> context, int status) =>
        Results.Problem(statusCode: status).ExecuteAsync(context.HttpContext);
}
