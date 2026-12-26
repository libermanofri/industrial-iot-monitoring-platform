using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using IndustrialMonitoring.Api.Alerts;
using IndustrialMonitoring.Api.Data;
using IndustrialMonitoring.Api.Domain;
using IndustrialMonitoring.Api.Messaging;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace IndustrialMonitoring.Api.Tests;

/// <summary>The complete HTTP pipeline with real authentication and SQLite; only broker access and background services are replaced.</summary>
public sealed class ApiFactory : WebApplicationFactory<Program>
{
    private readonly string _root = Directory.CreateTempSubdirectory("iiot-api-").FullName;
    public const string WebhookToken = "test-webhook-token";
    public FakePublisher Publisher { get; } = new();
    public static string PasswordOf(string user) => $"test-password-of-{user}";

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        foreach (var user in new[] { "admin", "operator", "viewer" })
            File.WriteAllText(Path.Combine(_root, $"user_{user}_password"), PasswordOf(user));
        File.WriteAllText(Path.Combine(_root, "webhook"), WebhookToken);
        File.WriteAllText(Path.Combine(_root, "sites.json"),
            JsonSerializer.Serialize(new { sites = TestHost.Inventory.All.Select(s => new { siteId = s.SiteId, name = s.Name, gatewayId = s.GatewayId }) }));
        builder.UseSetting("Database:Path", Path.Combine(_root, "api.db"));
        builder.UseSetting("Sites:File", Path.Combine(_root, "sites.json"));
        builder.UseSetting("Auth:CredentialsDirectory", _root);
        builder.UseSetting("Auth:KeysDirectory", Path.Combine(_root, "keys"));
        builder.UseSetting("Auth:LoginRequestsPerMinute", "1000");
        builder.UseSetting("Alertmanager:WebhookTokenFile", Path.Combine(_root, "webhook"));
        builder.ConfigureTestServices(services =>
        {
            foreach (var hosted in services.Where(d => d.ServiceType == typeof(IHostedService)
                         && (d.ImplementationType ?? d.ImplementationFactory?.Method.DeclaringType)?.Assembly == typeof(Program).Assembly).ToList())
                services.Remove(hosted);
            services.RemoveAll<IMqttPublisher>();
            services.AddSingleton<IMqttPublisher>(Publisher);
        });
    }

    public ApiSession NewSession() => new(CreateClient(new() { BaseAddress = new Uri("https://localhost"), AllowAutoRedirect = false }));

    public async Task<ApiSession> LoginAsync(string user)
    {
        var session = NewSession();
        Assert.Equal(HttpStatusCode.OK, (await session.LoginAsync(user, PasswordOf(user))).StatusCode);
        return session;
    }

    public async Task<Guid> RaiseAlertAsync(string site)
    {
        await Services.GetRequiredService<AlertManager>().EvaluateTelemetryAsync(
            TestHost.Snapshot("panel01", "electrical_panel", new { mainsAvailable = false, overload = false }, site), default);
        return Query(db => db.Alerts.Where(a => a.SiteId == site && a.Status != AlertStatus.Resolved).Select(a => a.Id).Single());
    }

    public T Query<T>(Func<AppDbContext, T> query)
    {
        using var scope = Services.CreateScope();
        return query(scope.ServiceProvider.GetRequiredService<AppDbContext>());
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if (disposing && Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }
}

/// <summary>A browser-like client: keeps cookies and sends the antiforgery token.</summary>
public sealed class ApiSession(HttpClient client)
{
    public Task<HttpResponseMessage> GetAsync(string path) => client.GetAsync(path);

    public async Task<JsonElement> GetJsonAsync(string path)
    {
        var response = await client.GetAsync(path);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    public async Task<HttpStatusCode> StatusAsync(string path) => (await client.GetAsync(path)).StatusCode;

    public async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, object? body = null, bool withToken = true)
    {
        using var request = new HttpRequestMessage(method, path) { Content = body is null ? null : JsonContent.Create(body) };
        if (withToken)
        {
            var token = await client.GetFromJsonAsync<JsonElement>("/api/auth/antiforgery");
            request.Headers.Add(token.GetProperty("headerName").GetString()!, token.GetProperty("token").GetString());
        }
        return await client.SendAsync(request);
    }

    public Task<HttpResponseMessage> PostAsync(string path, object? body = null, bool withToken = true) => SendAsync(HttpMethod.Post, path, body, withToken);

    public Task<HttpResponseMessage> LoginAsync(string userName, string password) => PostAsync("/api/auth/login", new { userName, password });
}

public class ApiSecurityTests : IDisposable
{
    private readonly ApiFactory _api = new();

    private static readonly string[] SiteReads =
    [
        "overview", "devices", "devices/ups01", "devices/ups01/telemetry", "telemetry-health", "maintenance", "alerts/active",
        "alerts/history", "incidents", "events", "simulation/scenarios", "simulation/state",
    ];

    [Fact]
    public async Task Anonymous_requests_are_rejected_everywhere()
    {
        var anonymous = _api.NewSession();
        string[] paths = ["/api/sites", "/api/fleet/overview", "/api/auth/me", "/api/audit", "/api/infrastructure/status",
            "/openapi/v1.json", "/swagger/index.html", "/api/overview", "/no-such-page", .. SiteReads.Select(p => $"/api/sites/site01/{p}")];
        foreach (var path in paths)
            Assert.True(await anonymous.StatusAsync(path) == HttpStatusCode.Unauthorized, path);
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.PostAsync("/api/sites/site01/simulation/reset")).StatusCode);
        Assert.Empty(_api.Publisher.Published);
    }

    [Fact]
    public async Task Operator_sees_only_the_assigned_site_and_only_its_totals()
    {
        var op = await _api.LoginAsync("operator");
        await _api.RaiseAlertAsync("site01");

        Assert.Equal(["site02"], (await op.GetJsonAsync("/api/sites")).EnumerateArray().Select(s => s.GetProperty("siteId").GetString()));
        var fleet = await op.GetJsonAsync("/api/fleet/overview");
        var totals = fleet.GetProperty("totals");
        Assert.Equal((1, 6, 0), (totals.GetProperty("sites").GetInt32(), totals.GetProperty("devices").GetInt32(), totals.GetProperty("criticalAlerts").GetInt32()));
        Assert.DoesNotContain("site01", fleet.GetRawText());

        foreach (var path in SiteReads)
        {
            Assert.True(await op.StatusAsync($"/api/sites/site02/{path}") == HttpStatusCode.OK, path);
            Assert.True(await op.StatusAsync($"/api/sites/site01/{path}") == HttpStatusCode.Forbidden, path);
            Assert.True(await op.StatusAsync($"/api/sites/site99/{path}") == HttpStatusCode.Forbidden, path); // existence is not disclosed
        }
    }

    [Fact]
    public async Task Operator_can_acknowledge_and_simulate_in_the_assigned_site_only()
    {
        var foreign = await _api.RaiseAlertAsync("site01");
        var own = await _api.RaiseAlertAsync("site02");
        var op = await _api.LoginAsync("operator");

        Assert.Equal(HttpStatusCode.Forbidden, (await op.PostAsync($"/api/sites/site01/alerts/{foreign}/acknowledge")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await op.PostAsync($"/api/sites/site02/alerts/{foreign}/acknowledge")).StatusCode); // foreign ID under the own site
        Assert.Equal(HttpStatusCode.OK, (await op.PostAsync($"/api/sites/site02/alerts/{own}/acknowledge", new { acknowledgedBy = "mallory" })).StatusCode);
        Assert.Equal("operator", _api.Query(db => db.Alerts.Single(a => a.Id == own).AcknowledgedBy)); // identity comes from the session
        Assert.Equal(AlertStatus.Active, _api.Query(db => db.Alerts.Single(a => a.Id == foreign).Status));

        Assert.Equal(HttpStatusCode.Accepted, (await op.PostAsync("/api/sites/site02/simulation/power-failure")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await op.PostAsync("/api/sites/site03/simulation/power-failure")).StatusCode);
        Assert.Equal(["industrial/site02/simulator/commands"], _api.Publisher.Published.Select(p => p.Topic));

        Assert.Equal(HttpStatusCode.Forbidden, await op.StatusAsync("/api/audit"));
        Assert.Equal(HttpStatusCode.Forbidden, (await op.PostAsync("/api/sites/site02/devices/ups01/maintenance", new { durationMinutes = 1, reason = "test" })).StatusCode);
    }

    [Fact]
    public async Task Viewer_reads_all_sites_but_cannot_change_anything()
    {
        var alert = await _api.RaiseAlertAsync("site01");
        var viewer = await _api.LoginAsync("viewer");
        foreach (var path in SiteReads.SelectMany(p => new[] { $"/api/sites/site01/{p}", $"/api/sites/site03/{p}" }))
            Assert.True(await viewer.StatusAsync(path) == HttpStatusCode.OK, path);
        Assert.Equal(HttpStatusCode.NotFound, await viewer.StatusAsync("/api/sites/site99/overview"));

        foreach (var path in new[] { $"alerts/{alert}/acknowledge", "simulation/reset", "devices/ups01/maintenance" })
            Assert.True((await viewer.PostAsync($"/api/sites/site01/{path}", new { durationMinutes = 1, reason = "test" })).StatusCode == HttpStatusCode.Forbidden, path);
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.SendAsync(HttpMethod.Delete, "/api/sites/site01/devices/ups01/maintenance")).StatusCode);
        foreach (var path in new[] { "/api/audit", "/api/infrastructure/status", "/api/infrastructure/events", "/openapi/v1.json", "/swagger/index.html" })
            Assert.True(await viewer.StatusAsync(path) == HttpStatusCode.Forbidden, path);
        Assert.Empty(_api.Publisher.Published);
        Assert.Contains(_api.Query(db => db.AuditLog.ToList()), a =>
            a is { UserName: "viewer", Action: "AccessDenied", Outcome: "Denied", SiteId: "site01" } && a.Resource!.EndsWith("simulation/reset"));
    }

    [Fact]
    public async Task State_changes_require_the_antiforgery_token()
    {
        var admin = await _api.LoginAsync("admin");
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PostAsync("/api/sites/site01/simulation/reset", withToken: false)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PostAsync("/api/auth/logout", withToken: false)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await _api.NewSession().PostAsync("/api/auth/login",
            new { userName = "admin", password = ApiFactory.PasswordOf("admin") }, withToken: false)).StatusCode);
        Assert.Empty(_api.Publisher.Published);
    }

    [Fact]
    public async Task Session_cookie_is_hardened_and_logout_ends_the_session()
    {
        var session = _api.NewSession();
        var login = await session.LoginAsync("admin", ApiFactory.PasswordOf("admin"));
        var cookie = login.Headers.GetValues("Set-Cookie").Single(c => c.StartsWith("__Host-iiot-session="));
        foreach (var attribute in new[] { "secure", "httponly", "samesite=strict", "path=/" }) Assert.Contains(attribute, cookie);
        Assert.DoesNotContain("expires", cookie); // ends with the browser session

        Assert.Equal("Admin", (await session.GetJsonAsync("/api/auth/me")).GetProperty("role").GetString());
        Assert.Equal(HttpStatusCode.NoContent, (await session.PostAsync("/api/auth/logout")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, await session.StatusAsync("/api/auth/me"));
    }

    [Fact]
    public async Task Repeated_wrong_passwords_lock_the_account_and_are_audited_without_secrets()
    {
        var session = _api.NewSession();
        for (var i = 0; i < 5; i++)
            Assert.Equal(HttpStatusCode.Unauthorized, (await session.LoginAsync("operator", "wrong-password-value")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await session.LoginAsync("operator", ApiFactory.PasswordOf("operator"))).StatusCode); // locked
        Assert.Equal(HttpStatusCode.Unauthorized, (await session.LoginAsync("my-secret-typed-as-name", "x")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await session.LoginAsync("viewer", ApiFactory.PasswordOf("viewer"))).StatusCode); // other accounts unaffected

        var audit = JsonSerializer.Serialize(_api.Query(db => db.AuditLog.ToList()));
        Assert.Contains("(unknown user)", audit);
        foreach (var secret in new[] { "wrong-password-value", "my-secret-typed-as-name", ApiFactory.PasswordOf("viewer") }) Assert.DoesNotContain(secret, audit);
    }

    [Fact]
    public async Task Admin_manages_maintenance_with_validated_input()
    {
        var admin = await _api.LoginAsync("admin");
        const string path = "/api/sites/site03/devices/sensor01/maintenance";
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PostAsync(path, new { durationMinutes = 7, reason = "test" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PostAsync(path, new { durationMinutes = 5, reason = " " })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await admin.PostAsync("/api/sites/site03/devices/plc99/maintenance", new { durationMinutes = 5, reason = "test" })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await admin.PostAsync(path, new { durationMinutes = 5, reason = "Replace probe" })).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await admin.PostAsync(path, new { durationMinutes = 5, reason = "again" })).StatusCode);

        var device = await admin.GetJsonAsync("/api/sites/site03/devices/sensor01");
        Assert.Equal("admin", device.GetProperty("maintenance").GetProperty("startedBy").GetString());
        Assert.InRange(device.GetProperty("maintenance").GetProperty("remainingSeconds").GetDouble(), 280, 300);
        Assert.Equal(JsonValueKind.Null, (await admin.GetJsonAsync("/api/sites/site01/devices/sensor01")).GetProperty("maintenance").ValueKind);

        Assert.Equal(HttpStatusCode.NoContent, (await admin.SendAsync(HttpMethod.Delete, path)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await admin.SendAsync(HttpMethod.Delete, path)).StatusCode);
        var actions = (await admin.GetJsonAsync("/api/audit?siteId=site03")).GetProperty("items").EnumerateArray().Select(a => a.GetProperty("action").GetString());
        Assert.Equal(["MaintenanceEnd", "MaintenanceStart"], actions);
    }

    [Theory]
    [InlineData("no-such-scenario", "")]
    [InlineData("power-failure", "?deviceId=ups01")]
    [InlineData("missing-samples", "?deviceId=plc99")]
    public async Task Invalid_simulation_requests_are_refused(string scenario, string query)
    {
        var admin = await _api.LoginAsync("admin");
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PostAsync($"/api/sites/site01/simulation/{scenario}{query}")).StatusCode);
        Assert.Empty(_api.Publisher.Published);
    }

    [Fact]
    public async Task Admin_reaches_the_api_documentation_and_removed_routes_are_gone()
    {
        var admin = await _api.LoginAsync("admin");
        var paths = (await admin.GetJsonAsync("/openapi/v1.json")).GetProperty("paths").EnumerateObject().Select(p => p.Name).ToList();
        Assert.Contains("/api/sites/{siteId}/overview", paths);
        Assert.Equal(HttpStatusCode.OK, await admin.StatusAsync("/swagger/index.html"));
        foreach (var old in new[] { "/api/overview", "/api/devices", "/api/alerts/active", "/api/simulation/state" })
            Assert.True(await admin.StatusAsync(old) == HttpStatusCode.NotFound, old);
    }

    [Fact]
    public async Task Webhook_uses_its_own_token_and_never_a_user_session()
    {
        var admin = await _api.LoginAsync("admin");
        Assert.Equal(HttpStatusCode.Unauthorized, (await admin.PostAsync("/api/integrations/alertmanager", new { alerts = Array.Empty<object>() })).StatusCode);

        using var client = _api.CreateClient();
        client.DefaultRequestHeaders.Authorization = new("Bearer", ApiFactory.WebhookToken);
        Assert.Equal(HttpStatusCode.OK, (await client.PostAsJsonAsync("/api/integrations/alertmanager", new { alerts = Array.Empty<object>() })).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/sites")).StatusCode); // the token opens nothing else
    }

    [Fact]
    public void Accounts_are_seeded_once_with_the_documented_roles()
    {
        _ = _api.Server; // start the application
        var users = _api.Query(db => db.Users.OrderBy(u => u.UserName).Select(u => new { u.UserName, u.AllSites, Sites = u.Sites.Select(s => s.SiteId).ToList() }).ToList());
        Assert.Equal(["admin", "operator", "viewer"], users.Select(u => u.UserName));
        Assert.Equal([true, false, true], users.Select(u => u.AllSites));
        Assert.Equal(["site02"], users[1].Sites);
    }

    public void Dispose() => _api.Dispose();
}
