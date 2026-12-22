using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Channels;
using IndustrialMonitoring.Api.Alerts;
using IndustrialMonitoring.Api.Data;
using IndustrialMonitoring.Api.Messaging;
using IndustrialMonitoring.Api.Monitoring;
using IndustrialMonitoring.Api.Options;
using IndustrialMonitoring.Api.Processing;
using IndustrialMonitoring.Api.Simulation;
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
builder.Services.Configure<DatabaseOptions>(builder.Configuration.GetSection(DatabaseOptions.Section));
builder.Services.Configure<MonitoringOptions>(builder.Configuration.GetSection(MonitoringOptions.Section));
builder.Services.Configure<AlertRuleOptions>(builder.Configuration.GetSection(AlertRuleOptions.Section));
builder.Services.Configure<AlertmanagerOptions>(builder.Configuration.GetSection(AlertmanagerOptions.Section));

// ---- Persistence: EF Core + SQLite (file in a Docker volume)
var dbPath = builder.Configuration.GetValue<string>("Database:Path") ?? "industrial-monitoring.db";
builder.Services.AddDbContext<AppDbContext>(o => o.UseSqlite($"Data Source={dbPath};Cache=Shared"));

// ---- Application services
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton(Channel.CreateBounded<InboundMqttMessage>(
    new BoundedChannelOptions(10_000) { SingleReader = true, FullMode = BoundedChannelFullMode.Wait }));
builder.Services.AddSingleton<DeviceStateStore>();
builder.Services.AddSingleton<SiteStatusStore>();
builder.Services.AddSingleton<AlertManager>();
builder.Services.AddSingleton<SimulationService>();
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
    doc.Info.Version = "v1";
    doc.Info.Description = "Telemetry, device status, alerts/incidents and failure simulation for a simulated critical-infrastructure site.";
    return Task.CompletedTask;
}));
builder.Services.AddHealthChecks()
    .AddCheck<DatabaseHealthCheck>("database", tags: ["ready"])
    .AddCheck<MqttHealthCheck>("mqtt", tags: ["ready"]);

var app = builder.Build();

await InitializeDatabaseAsync(app);

app.UseExceptionHandler();
app.UseStatusCodePages();
app.UseHttpMetrics(); // request count/duration per endpoint (bounded route templates)

app.MapOpenApi(); // /openapi/v1.json
app.UseSwaggerUI(o =>
{
    o.SwaggerEndpoint("/openapi/v1.json", "Industrial IoT Monitoring API v1");
    o.RoutePrefix = "swagger";
    o.DocumentTitle = "Industrial IoT Monitoring API";
});
app.MapGet("/", () => Results.Redirect("/swagger")).ExcludeFromDescription();

// Liveness: the process is up. Readiness: database reachable AND broker connected.
app.MapHealthChecks("/health", new HealthCheckOptions { Predicate = _ => false, ResponseWriter = WriteHealthAsync });
app.MapHealthChecks("/health/ready", new HealthCheckOptions { Predicate = c => c.Tags.Contains("ready"), ResponseWriter = WriteHealthAsync });
app.MapMetrics(); // /metrics (Prometheus text format)
app.MapControllers();

app.Run();

static async Task InitializeDatabaseAsync(WebApplication app)
{
    var logger = app.Services.GetRequiredService<ILogger<Program>>();
    var path = app.Configuration.GetValue<string>("Database:Path");
    if (Path.GetDirectoryName(path) is { Length: > 0 } dir) Directory.CreateDirectory(dir);

    await using var scope = app.Services.CreateAsyncScope();
    var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
    // Schema is created from the EF Core model on first start (see docs/ARCHITECTURE.md).
    var created = await db.Database.EnsureCreatedAsync();
    await db.Database.ExecuteSqlRawAsync("PRAGMA journal_mode=WAL;");
    logger.LogInformation("SQLite database {Path} {State}", path, created ? "created" : "opened");

    var devices = await db.Devices.AsNoTracking().ToListAsync();
    app.Services.GetRequiredService<DeviceStateStore>().Load(devices);
    foreach (var d in devices) AppMetrics.SetOnline(d.Id, d.DeviceType, false);
    await app.Services.GetRequiredService<AlertManager>().RefreshMetricsAsync(CancellationToken.None);
    AppMetrics.MqttConnected.Set(0);
    logger.LogInformation("Loaded {Count} known devices from the database", devices.Count);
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
        Task.FromResult(mqtt.IsConnected ? HealthCheckResult.Healthy("MQTT connected") : HealthCheckResult.Unhealthy("MQTT disconnected"));
}

public partial class Program;
