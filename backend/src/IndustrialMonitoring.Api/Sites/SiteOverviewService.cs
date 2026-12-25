using System.Text.Json.Serialization;
using IndustrialMonitoring.Api.Alerts;
using IndustrialMonitoring.Api.Contracts;
using IndustrialMonitoring.Api.Data;
using IndustrialMonitoring.Api.Domain;
using IndustrialMonitoring.Api.Maintenance;
using IndustrialMonitoring.Api.Options;
using IndustrialMonitoring.Api.Processing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace IndustrialMonitoring.Api.Sites;

[JsonConverter(typeof(JsonStringEnumConverter<SiteHealth>))]
public enum SiteHealth { Unknown, Healthy, Warning, Critical, Offline }

/// <summary>Everything the health decision depends on.</summary>
public sealed record SiteHealthInput(
    bool CanJudge, bool? GatewayOnline, int Devices, int OnlineDevices, int CriticalAlerts, int WarningAlerts, int InvalidDevices)
{
    /// <summary>Only explains why the backend cannot judge; CanJudge decides.</summary>
    public bool BrokerConnected { get; init; } = true;
    public int StaleOnlineDevices { get; init; }
}

/// <summary>
/// One health state per site. Order of precedence, first match wins:
///   1. Offline   the gateway reported offline (explicit evidence, valid until it reports online again)
///   2. Unknown   the backend itself cannot judge (not connected, warming up): devices that were online a moment
///                ago prove nothing about the present
///   3. Offline   no device of a known site delivers fresh data; Unknown if the site never reported
///   4. Critical  at least one critical alert is open
///   5. Warning   a warning alert is open, a device is offline, or a reading is invalid
///   6. Healthy   every expected device delivers fresh, valid data
/// A site is therefore never healthy by default. Open critical alerts are reported separately on every
/// site card and in the fleet totals, so neither an outage nor an unknown state can hide them.
/// </summary>
public static class SiteHealthEvaluator
{
    public static (SiteHealth Health, string Reason) Evaluate(SiteHealthInput s) => s switch
    {
        { GatewayOnline: false } => (SiteHealth.Offline, "Gateway is offline"),
        { CanJudge: false, BrokerConnected: false } => (SiteHealth.Unknown, "Backend is not connected to the MQTT broker"),
        { CanJudge: false } => (SiteHealth.Unknown, "Backend has just connected and is still collecting data"),
        { OnlineDevices: 0, GatewayOnline: not null } => (SiteHealth.Offline, "No device is delivering data"),
        { OnlineDevices: 0 } => (SiteHealth.Unknown, "Waiting for data"),
        { CriticalAlerts: > 0 } => (SiteHealth.Critical, $"{s.CriticalAlerts} critical alert(s) open"),
        { WarningAlerts: > 0 } => (SiteHealth.Warning, $"{s.WarningAlerts} warning(s) open"),
        _ when s.OnlineDevices < s.Devices => (SiteHealth.Warning, $"{s.Devices - s.OnlineDevices} device(s) not delivering data"),
        { InvalidDevices: > 0 } => (SiteHealth.Warning, $"{s.InvalidDevices} device(s) with invalid readings"),
        { StaleOnlineDevices: > 0 } => (SiteHealth.Warning, $"{s.StaleOnlineDevices} online device(s) with stale readings"),
        _ => (SiteHealth.Healthy, "All devices deliver valid data"),
    };
}

/// <summary>Builds the summary of one site. The fleet view is composed of the same summaries.</summary>
public sealed class SiteOverviewService(
    AppDbContext db, DeviceStateStore store, SiteStatusStore sites, MaintenanceService maintenance,
    IOptionsMonitor<MonitoringOptions> options, TimeProvider clock)
{
    public async Task<OverviewDto> BuildAsync(Site site, int recentIncidents, CancellationToken ct)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        var status = sites.For(site.SiteId);
        var devices = store.OfSite(site.SiteId).Select(s => s.View()).ToList();
        var open = await db.Alerts.AsNoTracking().Where(a => a.SiteId == site.SiteId && a.Status != AlertStatus.Resolved)
            .Select(a => new { a.Severity, a.Status }).ToListAsync(ct);
        var incidents = recentIncidents == 0 ? [] : await db.Incidents.AsNoTracking().Where(i => i.SiteId == site.SiteId)
            .OrderByDescending(i => i.StartedAt).Take(recentIncidents).Include(i => i.Alerts).ToListAsync(ct);

        // Values that are stale or invalid are unknown (null), never shown as current.
        DeviceSnapshot? Live(string type) => devices.FirstOrDefault(d => d.DeviceType == type)?.LiveSnapshot();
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

        var counts = new DeviceCountsDto(devices.Count, devices.Count(d => d.Online), devices.Count(d => !d.Online),
            devices.Count(d => maintenance.ActiveFor(d.Key) is not null), devices.Count(d => d.Online && d.InvalidMetricCount > 0));
        var alerts = new AlertCountsDto(open.Count, open.Count(a => a.Status == AlertStatus.Active), open.Count(a => a.Status == AlertStatus.Acknowledged),
            open.Count(a => a.Severity == AlertSeverity.Critical), open.Count(a => a.Severity == AlertSeverity.Warning),
            open.Count(a => a.Severity == AlertSeverity.Information));
        var (health, reason) = SiteHealthEvaluator.Evaluate(new SiteHealthInput(
            sites.CanJudgeFreshness(now, options.CurrentValue.WarmupSeconds), status.GatewayOnline,
            counts.Total, counts.Online, alerts.Critical, alerts.Warning, counts.WithInvalidReadings)
        {
            BrokerConnected = sites.Broker.Connected,
            StaleOnlineDevices = devices.Count(d => d.Online && !d.MetricsAreLive),
        });

        return new OverviewDto(
            site.SiteId, site.Name, health, reason, now, sites.Broker.Connected, site.GatewayId, status.GatewayOnline,
            devices.Max(d => d.LastSeenAt), counts, alerts,
            new PowerOverviewDto(source, mains, ups?.Number("batteryPercentage"), ups?.Flag("onBattery"),
                ups?.Number("runtimeRemainingMinutes"), ups?.Number("loadPercentage"), gen?.Text("state"),
                gen?.Number("fuelLevel"), panel?.Number("powerWatts"), panel?.Number("voltage")),
            new EnvironmentOverviewDto(hvac?.Number("ambientTemperature"), sensor?.Number("temperature"),
                hvac?.Number("humidity") ?? sensor?.Number("humidity"), hvac?.Flag("coolingActive"), hvac?.Number("temperatureSetpoint")),
            incidents.Select(i => IncidentDto.From(i, now)).ToList());
    }
}
