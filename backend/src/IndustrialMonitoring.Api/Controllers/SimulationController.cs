using IndustrialMonitoring.Api.Contracts;
using IndustrialMonitoring.Api.Domain;
using IndustrialMonitoring.Api.Messaging;
using IndustrialMonitoring.Api.Processing;
using IndustrialMonitoring.Api.Simulation;
using Microsoft.AspNetCore.Mvc;

namespace IndustrialMonitoring.Api.Controllers;

/// <summary>Failure simulation for the SIMULATED devices only (no real equipment control).</summary>
[ApiController]
[Route("api/simulation")]
[Produces("application/json")]
public sealed class SimulationController(SimulationService simulation, IMqttPublisher mqtt, SiteStatusStore site) : ControllerBase
{
    /// <summary>Available failure scenarios.</summary>
    [HttpGet("scenarios")]
    public IReadOnlyList<ScenarioInfo> GetScenarios() => SimulationService.Scenarios;

    /// <summary>Current simulator state as last reported by the simulator over MQTT.</summary>
    [HttpGet("state")]
    public IActionResult GetState() =>
        site.SimulationState is { } state
            ? Ok(new { receivedAt = site.SimulationStateReceivedAt, state })
            : Problem("No simulator state received yet", statusCode: StatusCodes.Status503ServiceUnavailable);

    /// <summary>
    /// Trigger a scenario (or <c>reset</c>). The command is published to the simulator over MQTT;
    /// effects appear in telemetry within a few seconds.
    /// </summary>
    /// <param name="scenario">Scenario name, see GET /api/simulation/scenarios.</param>
    /// <param name="deviceId">Only for device-communication-loss (default sensor01).</param>
    /// <param name="ct">Cancellation token.</param>
    [HttpPost("{scenario}")]
    [ProducesResponseType(StatusCodes.Status202Accepted)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
    public async Task<ActionResult<SimulationCommandResponse>> Trigger(string scenario, [FromQuery] string? deviceId, CancellationToken ct)
    {
        if (!SimulationService.IsKnownScenario(scenario))
            return ValidationProblem($"Unknown scenario '{scenario}'. Valid: {string.Join(", ", SimulationService.Scenarios.Select(s => s.Name))}");
        if (deviceId is not null && (scenario != "device-communication-loss" || !DeviceCatalog.KnownDeviceIds.Contains(deviceId)))
            return ValidationProblem($"deviceId is only valid for device-communication-loss and must be one of: {string.Join(", ", DeviceCatalog.KnownDeviceIds)}");
        if (!mqtt.IsConnected)
            return Problem("MQTT broker unavailable; command not sent", statusCode: StatusCodes.Status503ServiceUnavailable);

        var command = await simulation.SendAsync(scenario, deviceId, ct);
        return Accepted(new SimulationCommandResponse(command.CommandId, command.Scenario, command.DeviceId, command.IssuedAt,
            "Command published to the simulator; watch telemetry and alerts for the effect"));
    }
}
