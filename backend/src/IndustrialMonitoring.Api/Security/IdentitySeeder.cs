using IndustrialMonitoring.Api.Data;
using IndustrialMonitoring.Api.Domain;
using IndustrialMonitoring.Api.Options;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Options;

namespace IndustrialMonitoring.Api.Security;

/// <summary>
/// Creates the three demonstration accounts once. Existing accounts are never changed, so a password
/// is not reset by a restart. Passwords come from files generated on first start (credentials-init).
/// </summary>
public sealed class IdentitySeeder(
    AppDbContext db, UserManager<ApplicationUser> users, RoleManager<IdentityRole> roles, SiteInventory inventory,
    IOptions<AuthOptions> options, ILogger<IdentitySeeder> logger)
{
    /// <summary>Sites = null means access to every site.</summary>
    private sealed record DemoUser(string Name, string Role, string[]? Sites);

    private static readonly DemoUser[] DemoUsers =
    [
        new("admin", Roles.Admin, null),
        new("operator", Roles.Operator, ["site02"]),
        new("viewer", Roles.Viewer, null),
    ];

    public async Task SeedAsync()
    {
        // One transaction: an interrupted first start cannot leave an account without its role or sites.
        await using var transaction = await db.Database.BeginTransactionAsync();
        foreach (var role in Roles.All)
            if (!await roles.RoleExistsAsync(role))
                Ensure(await roles.CreateAsync(new IdentityRole(role)), role);

        foreach (var demo in DemoUsers)
        {
            if (await users.FindByNameAsync(demo.Name) is not null) continue;
            var user = new ApplicationUser
            {
                UserName = demo.Name,
                AllSites = demo.Sites is null,
                Sites = [],
            };
            user.Sites.AddRange((demo.Sites ?? []).Where(s => inventory.Find(s) is not null)
                .Select(s => new UserSite { UserId = user.Id, SiteId = s }));
            Ensure(await users.CreateAsync(user, ReadPassword(demo.Name)), demo.Name);
            Ensure(await users.AddToRoleAsync(user, demo.Role), demo.Name);
            logger.LogInformation("Created demo account {User} with role {Role}", demo.Name, demo.Role);
        }
        await transaction.CommitAsync();
    }

    private string ReadPassword(string userName)
    {
        var path = Path.Combine(options.Value.CredentialsDirectory, $"user_{userName}_password");
        return File.Exists(path) && File.ReadAllText(path).Trim() is { Length: > 0 } password
            ? password
            : throw new InvalidOperationException($"No initial password for account '{userName}': {path} is missing or empty");
    }

    private static void Ensure(IdentityResult result, string subject)
    {
        if (!result.Succeeded)
            throw new InvalidOperationException($"Could not create '{subject}': {string.Join("; ", result.Errors.Select(e => e.Description))}");
    }
}
