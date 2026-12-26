using IndustrialMonitoring.Api.Contracts;
using IndustrialMonitoring.Api.Domain;
using IndustrialMonitoring.Api.Messaging;
using IndustrialMonitoring.Api.Processing;
using IndustrialMonitoring.Api.Security;
using IndustrialMonitoring.Api.Simulation;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace IndustrialMonitoring.Api.Controllers;

/// <summary>Failure simulation for the SIMULATED devices of one site (no real equipment control).</summary>
public sealed class SimulationController(
    SiteInventory inventory, SimulationService simulation, SimulationCommandTracker tracker, IMqttPublisher mqtt, SiteStatusStore sites)
    : SiteControllerBase(inventory)
{
    /// <summary>Available scenarios: physical failures and telemetry faults.</summary>
    [HttpGet("simulation/scenarios")]
    public IReadOnlyList<ScenarioInfo> GetScenarios() => SimulationService.Scenarios;

    /// <summary>Current state as last reported by the site's simulator and gateway over MQTT.</summary>
    [HttpGet("simulation/state")]
    public SimulationStateDto GetState()
    {
        var s = sites.For(CurrentSite.SiteId);
        return new SimulationStateDto(s.SimulatorState, s.SimulatorStateAt, s.GatewayState, s.GatewayStateAt);
    }

    /// <summary>Submitted, Applied (confirmed by the site), Rejected, or Unconfirmed after 15 s without an answer.</summary>
    [HttpGet("simulation/commands/{commandId}")]
    public ActionResult<SimulationCommandStatusDto> GetCommand(string commandId) =>
        tracker.Find(CurrentSite.SiteId, commandId) is var (status, c)
            ? new SimulationCommandStatusDto(c.CommandId, c.Scenario, c.DeviceId, c.IssuedAt, status.ToString())
            : NotFound();

    /// <summary>
    /// Trigger a scenario (or <c>reset</c>) in this site only. The command is published over MQTT;
    /// 202 means it was sent, not that it was applied.
    /// </summary>
    /// <param name="scenario">Scenario name, see GET simulation/scenarios.</param>
    /// <param name="deviceId">Only for scenarios with acceptsDeviceId (default sensor01).</param>
    /// <param name="ct">Cancellation token.</param>
    [HttpPost("simulation/{scenario}")]
    [Authorize(Policies.OperateSite)]
    [ProducesResponseType(StatusCodes.Status202Accepted)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
    public async Task<ActionResult<SimulationCommandResponse>> Trigger(string scenario, [FromQuery] string? deviceId, CancellationToken ct)
    {
        if (SimulationService.Find(scenario) is not { } info)
            return ValidationProblem($"Unknown scenario. Valid: {string.Join(", ", SimulationService.Scenarios.Select(s => s.Name))}");
        if (deviceId is not null && !info.AcceptsDeviceId)
            return ValidationProblem($"Scenario '{info.Name}' affects the whole site and does not accept a deviceId");
        if (deviceId is not null && DeviceCatalog.Find(deviceId) is null)
            return ValidationProblem($"deviceId must be one of: {string.Join(", ", DeviceCatalog.KnownDeviceIds)}");
        if (!mqtt.IsConnected)
            return Problem("MQTT broker unavailable; command not sent", statusCode: StatusCodes.Status503ServiceUnavailable);

        var command = await simulation.SendAsync(CurrentSite, info, deviceId, AuditActor.From(User), ct);
        return Accepted(new SimulationCommandResponse(command.CommandId, command.SiteId, command.Scenario, command.DeviceId, command.IssuedAt,
            "Command sent; waiting for confirmation from the site"));
    }
}
