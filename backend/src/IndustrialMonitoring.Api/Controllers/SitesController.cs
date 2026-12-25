using IndustrialMonitoring.Api.Contracts;
using IndustrialMonitoring.Api.Domain;
using IndustrialMonitoring.Api.Security;
using IndustrialMonitoring.Api.Sites;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace IndustrialMonitoring.Api.Controllers;

/// <summary>Views across sites. Both endpoints start from the user's permitted sites, so totals never include others.</summary>
[ApiController]
[Route("api")]
[Produces("application/json")]
[Authorize]
public sealed class SitesController(SiteInventory inventory, SiteOverviewService overviews, TimeProvider clock) : ControllerBase
{
    /// <summary>Sites the current user may access.</summary>
    [HttpGet("sites")]
    public IReadOnlyList<SiteDto> GetSites() => PermittedSites().Select(s => new SiteDto(s.SiteId, s.Name, s.GatewayId)).ToList();

    /// <summary>Totals and one card per site, limited to the sites the current user may access.</summary>
    [HttpGet("fleet/overview")]
    public async Task<FleetOverviewDto> GetFleet(CancellationToken ct)
    {
        var cards = new List<SiteCardDto>();
        foreach (var site in PermittedSites())
        {
            var o = await overviews.BuildAsync(site, recentIncidents: 0, ct);
            cards.Add(new SiteCardDto(site.SiteId, site.Name, site.GatewayId, o.Health, o.HealthReason, o.GatewayOnline, o.Devices, o.Power.Source,
                o.Power.UpsBatteryPercentage, o.Environment.RoomTemperature, o.Alerts.Open, o.Alerts.Critical, o.LastTelemetryAt));
        }
        int Sites(SiteHealth health) => cards.Count(c => c.Health == health);
        return new FleetOverviewDto(clock.GetUtcNow().UtcDateTime,
            new FleetTotalsDto(cards.Count, Sites(SiteHealth.Healthy), Sites(SiteHealth.Warning), Sites(SiteHealth.Critical), Sites(SiteHealth.Offline),
                Sites(SiteHealth.Unknown), cards.Sum(c => c.Devices.Total), cards.Sum(c => c.Devices.Online), cards.Sum(c => c.Devices.Offline),
                cards.Sum(c => c.OpenAlerts), cards.Sum(c => c.CriticalAlerts)),
            cards);
    }

    private IEnumerable<Site> PermittedSites()
    {
        var scope = SiteScope.Of(User);
        return inventory.All.Where(s => scope.Allows(s.SiteId));
    }
}

public sealed class SiteOverviewController(SiteInventory inventory, SiteOverviewService overviews) : SiteControllerBase(inventory)
{
    /// <summary>Site summary: health, device and alert counts, power, environment and recent incidents.</summary>
    [HttpGet("overview")]
    public Task<OverviewDto> Get(CancellationToken ct) => overviews.BuildAsync(CurrentSite, recentIncidents: 5, ct);
}
