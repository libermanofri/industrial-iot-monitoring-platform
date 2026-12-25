using System.Collections.Concurrent;
using System.Text.Json;
using IndustrialMonitoring.Api.Data;
using IndustrialMonitoring.Api.Domain;
using IndustrialMonitoring.Api.Messaging;
using IndustrialMonitoring.Api.Security;

namespace IndustrialMonitoring.Api.Simulation;

/// <summary>Physical scenarios change the simulated equipment; Telemetry scenarios disturb measuring and transport.</summary>
public enum ScenarioCategory { Physical, Telemetry, Reset }

public sealed record ScenarioInfo(string Name, ScenarioCategory Category, string Description, bool AcceptsDeviceId);

/// <summary>
/// Validates simulation requests and publishes them on the command topic of ONE site.
/// The backend never changes device values, telemetry or alerts directly: the simulator changes its
/// physical model or a sensor reading, the gateway disturbs publishing, and the ingestion pipeline
/// has to detect the result.
/// </summary>
public sealed class SimulationService(
    IMqttPublisher mqtt,
    IServiceScopeFactory scopeFactory,
    SimulationCommandTracker tracker,
    AuditService audit,
    TimeProvider clock,
    ILogger<SimulationService> logger)
{
    public const string SimulatorTarget = "simulator";
    public const string DefaultDevice = "sensor01";

    private static readonly HashSet<string> GatewayScenarios = ["duplicate-telemetry", "delayed-telemetry", "missing-samples"];

    public static readonly IReadOnlyList<ScenarioInfo> Scenarios =
    [
        new("power-failure", ScenarioCategory.Physical, "Utility mains fails; UPS goes to battery; generator auto-starts after ~5 s and takes the load.", false),
        new("generator-start-failure", ScenarioCategory.Physical, "Mains fails AND the generator fails to start: UPS keeps discharging, cooling stops.", false),
        new("hvac-failure", ScenarioCategory.Physical, "Compressor fault: cooling stops and the server room heats up past warning and critical thresholds.", false),
        new("device-communication-loss", ScenarioCategory.Physical, "A device stops answering Modbus requests.", true),
        new("low-ups-battery", ScenarioCategory.Physical, "Failing battery string: UPS battery drains while on mains, crossing warning then critical.", false),
        new("low-generator-fuel", ScenarioCategory.Physical, "Fuel leak: generator fuel level drops steadily below the warning threshold.", false),
        new("camera-offline", ScenarioCategory.Physical, "IP camera goes offline and its stream becomes unavailable.", false),
        new("electrical-overload", ScenarioCategory.Physical, "Extra 9 kW load pushes the main panel above its 20 kW rating; overload trips after 2 s.", false),
        new("sensor-out-of-range", ScenarioCategory.Telemetry, "One reading of the device becomes physically impossible for 120 s. It must be flagged as invalid and the last good value kept.", true),
        new("duplicate-telemetry", ScenarioCategory.Telemetry, "The gateway publishes every sample of the device twice for 60 s. Only one record per sample may be stored.", true),
        new("delayed-telemetry", ScenarioCategory.Telemetry, "Samples of the device arrive 15 s late for 60 s. Old data must not make the device look live.", true),
        new("missing-samples", ScenarioCategory.Telemetry, "The gateway drops every third sample of the device for 60 s. The sequence gaps must be counted.", true),
        new("reset", ScenarioCategory.Reset, "Clear all physical and telemetry faults of this site. Values recover gradually; alerts resolve automatically; history is kept.", false),
    ];

    public static ScenarioInfo? Find(string scenario) => Scenarios.FirstOrDefault(s => s.Name == scenario);

    public async Task<SimulationCommand> SendAsync(Site site, ScenarioInfo scenario, string? deviceId, AuditActor actor, CancellationToken ct)
    {
        var command = new SimulationCommand(Guid.NewGuid().ToString("N"), site.SiteId, scenario.Name,
            scenario.AcceptsDeviceId ? deviceId ?? DefaultDevice : null, clock.GetUtcNow().UtcDateTime, "backend-api");
        // reset concerns both layers; every other scenario is implemented by exactly one of them
        string[] targets = scenario.Category == ScenarioCategory.Reset ? [SimulatorTarget, site.GatewayId]
            : GatewayScenarios.Contains(scenario.Name) ? [site.GatewayId] : [SimulatorTarget];

        var action = scenario.Category == ScenarioCategory.Reset ? AuditActions.SimulationReset : AuditActions.SimulationTrigger;
        var resource = command.DeviceId is null ? command.Scenario : $"{command.Scenario}:{command.DeviceId}";
        tracker.Register(command, targets, action, resource); // before publishing: the confirmation can be faster than this method
        try
        {
            foreach (var target in targets)
                await mqtt.PublishJsonAsync($"industrial/{site.SiteId}/{target}/commands", command, ct);
        }
        catch
        {
            await audit.WriteAsync(actor, action, AuditOutcomes.Failure, site.SiteId, resource, command.CommandId);
            throw;
        }
        logger.LogInformation("Simulation command {CommandId} sent to {Site}: {Scenario} {DeviceId}", command.CommandId, site.SiteId, scenario.Name, command.DeviceId);
        await audit.WriteAsync(actor, action, AuditOutcomes.Submitted, site.SiteId, resource, command.CommandId);

        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        db.Events.Add(new EventLogEntry
        {
            Timestamp = command.IssuedAt, SiteId = site.SiteId, Category = "Simulation", EventType = "SimulationCommandSent",
            DeviceId = command.DeviceId,
            Message = $"Simulation scenario '{scenario.Name}' requested{(command.DeviceId is null ? "" : $" for {command.DeviceId}")} by {actor.UserName}",
        });
        await db.SaveChangesAsync(CancellationToken.None);
        return command;
    }
}

public enum CommandStatus
{
    /// <summary>Published to the broker; no confirmation yet.</summary>
    Submitted,
    /// <summary>Every target reported that it applied the command.</summary>
    Applied,
    /// <summary>A target refused the command (invalid or expired).</summary>
    Rejected,
    /// <summary>No confirmation within the expected time, e.g. the site is offline.</summary>
    Unconfirmed,
}

/// <summary>
/// Matches commands with the confirmations that simulator and gateway publish in their state messages,
/// so the UI can distinguish "sent" from "applied". Kept in memory: commands live for seconds.
/// </summary>
public sealed class SimulationCommandTracker(AuditService audit, TimeProvider clock)
{
    private static readonly TimeSpan ConfirmWithin = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan KeepFor = TimeSpan.FromMinutes(10);

    private sealed record Tracked(SimulationCommand Command, ConcurrentDictionary<string, string?> Results, string Action, string Resource);

    private readonly ConcurrentDictionary<string, Tracked> _commands = new();

    public void Register(SimulationCommand command, IEnumerable<string> targets, string action, string resource)
    {
        var cutoff = clock.GetUtcNow().UtcDateTime - KeepFor;
        foreach (var old in _commands.Where(c => c.Value.Command.IssuedAt < cutoff).ToList()) _commands.TryRemove(old.Key, out _);
        _commands[command.CommandId] = new Tracked(command, new(targets.ToDictionary(t => t, _ => (string?)null)), action, resource);
    }

    /// <summary>Status of a command of this site; null when unknown (or belonging to another site).</summary>
    public (CommandStatus Status, SimulationCommand Command)? Find(string siteId, string commandId)
    {
        if (!_commands.TryGetValue(commandId, out var t) || t.Command.SiteId != siteId) return null;
        var status = StatusOf(t);
        if (status == CommandStatus.Submitted && clock.GetUtcNow().UtcDateTime - t.Command.IssuedAt > ConfirmWithin) status = CommandStatus.Unconfirmed;
        return (status, t.Command);
    }

    /// <summary>Reads recentCommands from a state message published by <paramref name="target"/> of the site.</summary>
    public async Task ConfirmAsync(string siteId, string target, JsonElement state)
    {
        if (!state.TryGetProperty("recentCommands", out var recent) || recent.ValueKind != JsonValueKind.Array) return;
        foreach (var entry in recent.EnumerateArray())
        {
            if (Text(entry, "commandId") is not { } id || Text(entry, "result") is not { } result) continue;
            if (!_commands.TryGetValue(id, out var t) || t.Command.SiteId != siteId || !t.Results.TryUpdate(target, result, null)) continue;
            if (StatusOf(t) is var status and not CommandStatus.Submitted)
                await audit.WriteAsync(AuditActor.System, t.Action,
                    status == CommandStatus.Applied ? AuditOutcomes.Confirmed : AuditOutcomes.Rejected, siteId, t.Resource, id);
        }
    }

    private static CommandStatus StatusOf(Tracked t) =>
        t.Results.Values.Any(r => r is not null and not "applied") ? CommandStatus.Rejected
        : t.Results.Values.All(r => r == "applied") ? CommandStatus.Applied : CommandStatus.Submitted;

    private static string? Text(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
}
