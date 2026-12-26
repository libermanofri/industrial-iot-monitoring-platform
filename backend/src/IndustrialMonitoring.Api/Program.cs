using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Channels;
using IndustrialMonitoring.Api.Alerts;
using IndustrialMonitoring.Api.Data;
using IndustrialMonitoring.Api.Domain;
using IndustrialMonitoring.Api.Maintenance;
using IndustrialMonitoring.Api.Messaging;
using IndustrialMonitoring.Api.Monitoring;
using IndustrialMonitoring.Api.Options;
using IndustrialMonitoring.Api.Processing;
using IndustrialMonitoring.Api.Security;
using IndustrialMonitoring.Api.Simulation;
using IndustrialMonitoring.Api.Sites;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Prometheus;

var builder = WebApplication.CreateBuilder(args);

// ---- Logging: structured JSON to stdout (collected by Docker)
builder.Logging.ClearProviders();
builder.Logging.AddJsonConsole(o =>
{
    o.TimestampFormat = "yyyy-MM-ddTHH:mm:ss.fffZ ";
    o.UseUtcTimestamp = true;
});

// ---- Configuration (appsettings.json, overridden by environment variables such as Mqtt__Host)
builder.Services.Configure<MqttOptions>(builder.Configuration.GetSection(MqttOptions.Section));
builder.Services.Configure<MonitoringOptions>(builder.Configuration.GetSection(MonitoringOptions.Section));
builder.Services.Configure<AlertRuleOptions>(builder.Configuration.GetSection(AlertRuleOptions.Section));
builder.Services.Configure<AlertmanagerOptions>(builder.Configuration.GetSection(AlertmanagerOptions.Section));

// ---- Persistence: EF Core + SQLite (file in a Docker volume)
var dbPath = builder.Configuration.GetValue<string>("Database:Path") ?? "industrial-monitoring.db";
// No shared cache: SQLite discourages combining it with WAL. Concurrent writers wait for the busy timeout instead.
builder.Services.AddDbContext<AppDbContext>(o => o.UseSqlite($"Data Source={dbPath}")
    .AddInterceptors(new SqliteSynchronousNormal()));

// ---- Users, sessions and permissions
builder.Services.AddPlatformSecurity(builder.Configuration);

// ---- Application services
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton(SiteInventory.Load(builder.Configuration.GetValue<string>("Sites:File") ?? "sites.json"));
builder.Services.AddSingleton(Channel.CreateBounded<InboundMqttMessage>(
    new BoundedChannelOptions(10_000) { SingleReader = true, FullMode = BoundedChannelFullMode.Wait }));
builder.Services.AddSingleton<DeviceStateStore>();
builder.Services.AddSingleton<SiteStatusStore>();
builder.Services.AddSingleton<AlertManager>();
builder.Services.AddSingleton<MaintenanceService>();
builder.Services.AddSingleton<TelemetryHealthTracker>();
builder.Services.AddSingleton<SimulationCommandTracker>();
builder.Services.AddSingleton<SimulationService>();
builder.Services.AddScoped<SiteOverviewService>();
builder.Services.AddSingleton<AlertmanagerWebhookProcessor>();
builder.Services.AddSingleton<MqttConnectionService>();
builder.Services.AddSingleton<IMqttPublisher>(sp => sp.GetRequiredService<MqttConnectionService>());
builder.Services.AddHostedService(sp => sp.GetRequiredService<MqttConnectionService>());
builder.Services.AddHostedService<TelemetryIngestionService>();
builder.Services.AddHostedService<StaleDeviceMonitor>();
builder.Services.AddHostedService<RetentionService>();

// ---- Web API
builder.Services.AddControllers().AddJsonOptions(o =>
{
    o.JsonSerializerOptions.Converters.Add(new JsonStringEnumConverter());
    o.JsonSerializerOptions.DefaultIgnoreCondition = JsonIgnoreCondition.Never;
});
builder.Services.AddProblemDetails();
builder.Services.AddOpenApi(o => o.AddDocumentTransformer((doc, _, _) =>
{
    doc.Info.Title = "Industrial IoT Monitoring API";
    doc.Info.Version = "v2";
    doc.Info.Description = "Multi-site monitoring of simulated critical-infrastructure facilities: fleet view, telemetry, alerts, incidents, "
        + "maintenance and failure simulation. Sign in through POST /api/auth/login (cookie session). State-changing requests need the token "
        + $"from GET /api/auth/antiforgery in the {SecuritySetup.AntiforgeryHeader} header. A site-scoped request returns 403 without access to that site.";
    return Task.CompletedTask;
}));
builder.Services.AddHealthChecks()
    .AddCheck<DatabaseHealthCheck>("database", tags: ["ready"])
    .AddCheck<MqttHealthCheck>("mqtt", tags: ["ready"]);

var app = builder.Build();

await InitializeAsync(app); // complete before app.Run() starts the background services

app.UseForwardedHeaders(); // original client address and https scheme from nginx
app.UseExceptionHandler();
app.UseStatusCodePages();
app.UseRouting();
app.UseHttpMetrics(); // request count/duration per endpoint (bounded route templates)
app.UseRateLimiter();
app.UseAuthentication();

app.RequireAdminFor("/swagger");
app.UseSwaggerUI(o =>
{
    o.SwaggerEndpoint("/openapi/v1.json", "Industrial IoT Monitoring API v2");
    o.RoutePrefix = "swagger";
    o.DocumentTitle = "Industrial IoT Monitoring API";
    // "Try it out" needs the antiforgery token for state-changing requests
    o.UseRequestInterceptor("async (req) => { if (!['GET','HEAD'].includes((req.method || 'GET').toUpperCase())) { "
        + "const t = await (await fetch('/api/auth/antiforgery')).json(); req.headers[t.headerName] = t.token; } return req; }");
});

app.UseAuthorization();
app.UseAntiforgeryValidation();

app.MapOpenApi().RequireAuthorization(Policies.AdminOnly); // /openapi/v1.json

// Liveness: the process is up. Readiness: database reachable AND broker connected with all subscriptions.
// Health and metrics are anonymous but reachable only from the internal Docker networks (see frontend/nginx.conf.template).
app.MapHealthChecks("/health", new HealthCheckOptions { Predicate = _ => false, ResponseWriter = WriteHealthAsync }).AllowAnonymous();
app.MapHealthChecks("/health/ready", new HealthCheckOptions { Predicate = c => c.Tags.Contains("ready"), ResponseWriter = WriteHealthAsync }).AllowAnonymous();
app.MapMetrics().AllowAnonymous(); // /metrics (Prometheus text format)
app.MapControllers();

app.Run();

// Migrate, seed and restore state. Any failure stops the process before a message is consumed.
static async Task InitializeAsync(WebApplication app)
{
    var logger = app.Services.GetRequiredService<ILogger<Program>>();
    await using var scope = app.Services.CreateAsyncScope();
    var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
    await DatabaseInitializer.MigrateAsync(db, logger);
    await scope.ServiceProvider.GetRequiredService<IdentitySeeder>().SeedAsync();

    AppMetrics.Initialize(app.Services.GetRequiredService<SiteInventory>());
    var store = app.Services.GetRequiredService<DeviceStateStore>();
    var loaded = store.Load(await db.Devices.AsNoTracking().ToListAsync());
    foreach (var d in store.All) AppMetrics.SetOnline(d.Key, d.DeviceType, false);
    await app.Services.GetRequiredService<MaintenanceService>().LoadAsync();
    await app.Services.GetRequiredService<AlertManager>().RefreshMetricsAsync(CancellationToken.None);
    AppMetrics.MqttConnected.Set(0);
    logger.LogInformation("Monitoring {Sites} sites with {Devices} devices; restored the state of {Loaded}",
        app.Services.GetRequiredService<SiteInventory>().All.Count, store.All.Count(), loaded);
}

static Task WriteHealthAsync(HttpContext context, HealthReport report)
{
    context.Response.ContentType = "application/json";
    return context.Response.WriteAsync(JsonSerializer.Serialize(new
    {
        status = report.Status.ToString(),
        checks = report.Entries.ToDictionary(e => e.Key, e => new { status = e.Value.Status.ToString(), description = e.Value.Description }),
    }));
}

public sealed class DatabaseHealthCheck(AppDbContext db) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken ct = default) =>
        await db.Database.CanConnectAsync(ct) ? HealthCheckResult.Healthy("SQLite reachable") : HealthCheckResult.Unhealthy("SQLite unreachable");
}

public sealed class MqttHealthCheck(IMqttPublisher mqtt) : IHealthCheck
{
    public Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken ct = default) =>
        Task.FromResult(mqtt.IsConnected ? HealthCheckResult.Healthy("MQTT connected, all subscriptions active")
            : HealthCheckResult.Unhealthy("MQTT not connected or subscriptions incomplete"));
}

public partial class Program;
