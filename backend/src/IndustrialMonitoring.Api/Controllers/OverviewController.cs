using IndustrialMonitoring.Api.Alerts;
using IndustrialMonitoring.Api.Contracts;
using IndustrialMonitoring.Api.Data;
using IndustrialMonitoring.Api.Domain;
using IndustrialMonitoring.Api.Options;
using IndustrialMonitoring.Api.Processing;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace IndustrialMonitoring.Api.Controllers;

[ApiController]
[Route("api/overview")]
[Produces("application/json")]
public sealed class OverviewController(
    AppDbContext db, DeviceStateStore store, SiteStatusStore site, IOptions<MqttOptions> mqtt, TimeProvider clock) : ControllerBase
{
    /// <summary>Site summary: device health, alert counts, power and environment, recent incidents.</summary>
    [HttpGet]
    public async Task<OverviewDto> Get(CancellationToken ct)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        var devices = store.All.Select(s => s.View()).ToList();
        var open = await db.Alerts.AsNoTracking().Where(a => a.Status != AlertStatus.Resolved)
            .Select(a => new { a.Severity, a.Status }).ToListAsync(ct);
        var incidents = await db.Incidents.AsNoTracking().OrderByDescending(i => i.StartedAt).Take(5)
            .Include(i => i.Alerts).ToListAsync(ct);

        // Values from offline devices are unknown (null), never shown as current.
        DeviceSnapshot? Live(string type) =>
            devices.FirstOrDefault(d => d.DeviceType == type && d.Online) is { } v ? new DeviceSnapshot(v.DeviceId, v.DeviceType, v.Metrics) : null;
        var ups = Live("ups");
        var gen = Live("generator");
        var panel = Live("electrical_panel");
        var hvac = Live("hvac");
        var sensor = Live("environmental_sensor");

        var mains = panel?.Flag("mainsAvailable") ?? ups?.Flag("mainsAvailable");
        var source = mains switch
        {
            true => "mains",
            false when gen?.Text("state") == "running" => "generator",
            false when ups?.Flag("onBattery") == true && ups.Number("statusCode") != 3 => "ups-battery",
            false when ups is not null => "none",
            _ => "unknown",
        };

        return new OverviewDto(
            mqtt.Value.SiteId, now, site.MqttConnected, site.GatewayOnline,
            new DeviceCountsDto(devices.Count, devices.Count(d => d.Online), devices.Count(d => !d.Online)),
            new AlertCountsDto(open.Count, open.Count(a => a.Status == AlertStatus.Active), open.Count(a => a.Status == AlertStatus.Acknowledged),
                open.Count(a => a.Severity == AlertSeverity.Critical), open.Count(a => a.Severity == AlertSeverity.Warning),
                open.Count(a => a.Severity == AlertSeverity.Information)),
            new PowerOverviewDto(source, mains, ups?.Number("batteryPercentage"), ups?.Flag("onBattery"),
                ups?.Number("runtimeRemainingMinutes"), ups?.Number("loadPercentage"), gen?.Text("state"),
                gen?.Number("fuelLevel"), panel?.Number("powerWatts"), panel?.Number("voltage")),
            new EnvironmentOverviewDto(hvac?.Number("ambientTemperature"), sensor?.Number("temperature"),
                hvac?.Number("humidity") ?? sensor?.Number("humidity"), hvac?.Flag("coolingActive"), hvac?.Number("temperatureSetpoint")),
            site.SimulationState,
            incidents.Select(i => IncidentDto.From(i, now)).ToList());
    }
}
