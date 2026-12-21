using IndustrialMonitoring.Api.Data;
using IndustrialMonitoring.Api.Domain;
using IndustrialMonitoring.Api.Messaging;
using IndustrialMonitoring.Api.Options;
using Microsoft.Extensions.Options;

namespace IndustrialMonitoring.Api.Simulation;

public sealed record ScenarioInfo(string Name, string Description, bool AcceptsDeviceId);

/// <summary>
/// Validates simulation requests and publishes them on the simulator's command topic.
/// The backend never changes device values or alerts directly: the simulator changes its
/// physical model and the effects travel back through Modbus -> gateway -> MQTT.
/// </summary>
public sealed class SimulationService(
    IMqttPublisher mqtt,
    IOptions<MqttOptions> options,
    IServiceScopeFactory scopeFactory,
    TimeProvider clock,
    ILogger<SimulationService> logger)
{
    public static readonly IReadOnlyList<ScenarioInfo> Scenarios =
    [
        new("power-failure", "Utility mains fails; UPS goes to battery; generator auto-starts after ~5 s and takes the load.", false),
        new("generator-start-failure", "Mains fails AND the generator fails to start: UPS keeps discharging, cooling stops.", false),
        new("hvac-failure", "Compressor fault: cooling stops and the server room heats up past warning and critical thresholds.", false),
        new("device-communication-loss", "A device stops answering Modbus requests (default sensor01; pass ?deviceId=).", true),
        new("low-ups-battery", "Failing battery string: UPS battery drains while on mains, crossing warning then critical.", false),
        new("low-generator-fuel", "Fuel leak: generator fuel level drops steadily below the warning threshold.", false),
        new("camera-offline", "IP camera goes offline and its stream becomes unavailable.", false),
        new("electrical-overload", "Extra 9 kW load pushes the main panel above its 20 kW rating; overload trips after 2 s.", false),
        new("reset", "Clear all faults. Values recover gradually; alerts resolve automatically; history is kept.", false),
    ];

    public static bool IsKnownScenario(string scenario) => Scenarios.Any(s => s.Name == scenario);

    public async Task<SimulationCommand> SendAsync(string scenario, string? deviceId, CancellationToken ct)
    {
        var command = new SimulationCommand(Guid.NewGuid().ToString("N"), scenario,
            scenario == "device-communication-loss" ? deviceId ?? "sensor01" : null,
            clock.GetUtcNow().UtcDateTime, "backend-api");
        await mqtt.PublishJsonAsync($"industrial/{options.Value.SiteId}/simulator/commands", command, ct);
        logger.LogInformation("Simulation command {CommandId} sent: {Scenario} {DeviceId}", command.CommandId, scenario, command.DeviceId);

        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        db.Events.Add(new EventLogEntry
        {
            Timestamp = command.IssuedAt, Category = "Simulation", EventType = "SimulationCommandSent",
            DeviceId = command.DeviceId,
            Message = $"Simulation scenario '{scenario}' requested{(command.DeviceId is null ? "" : $" for {command.DeviceId}")}",
        });
        await db.SaveChangesAsync(ct);
        return command;
    }
}
