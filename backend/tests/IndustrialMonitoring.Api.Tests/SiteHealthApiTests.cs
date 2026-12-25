using System.Text.Json;
using IndustrialMonitoring.Api.Processing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace IndustrialMonitoring.Api.Tests;

/// <summary>Site health as the dashboard sees it: site overview, fleet cards and fleet totals must agree.</summary>
public sealed class SiteHealthApiTests : IDisposable
{
    private readonly ApiFactory _api = new();
    private readonly TestHost _messages = new(); // only builds messages

    private SiteStatusStore Sites => _api.Services.GetRequiredService<SiteStatusStore>();

    private void Broker(bool connected, int sinceSeconds = 0) =>
        Sites.Broker = new BrokerLink(connected, connected ? DateTime.UtcNow.AddSeconds(-sinceSeconds) : null);

    private async Task AllDevicesReportAsync()
    {
        _messages.Clock.Advance(DateTimeOffset.UtcNow - _messages.Clock.GetUtcNow());
        var ingestion = ActivatorUtilities.CreateInstance<TelemetryIngestionService>(_api.Services);
        foreach (var key in TestHost.Inventory.ExpectedDevices) await ingestion.ProcessAsync(_messages.HealthySample(key, 1), default);
        foreach (var site in TestHost.Inventory.All) Sites.Update(site.SiteId, s => s with { GatewayOnline = true });
    }

    /// <summary>Health per site, after checking that totals, cards and site overviews say the same.</summary>
    private static async Task<string> HealthAsync(ApiSession session)
    {
        var fleet = await session.GetJsonAsync("/api/fleet/overview");
        var cards = fleet.GetProperty("sites").EnumerateArray().ToList();
        string Health(JsonElement e) => e.GetProperty("health").GetString()!;
        foreach (var state in new[] { "Healthy", "Warning", "Critical", "Offline", "Unknown" })
            Assert.Equal(cards.Count(c => Health(c) == state), fleet.GetProperty("totals").GetProperty($"{state.ToLowerInvariant()}Sites").GetInt32());
        foreach (var card in cards)
        {
            var overview = await session.GetJsonAsync($"/api/sites/{card.GetProperty("siteId").GetString()}/overview");
            Assert.Equal((Health(card), card.GetProperty("healthReason").GetString()), (Health(overview), overview.GetProperty("healthReason").GetString()));
            Assert.Equal(card.GetProperty("criticalAlerts").GetInt32(), overview.GetProperty("alerts").GetProperty("critical").GetInt32());
        }
        return string.Join(" ", cards.Select(Health));
    }

    [Fact]
    public async Task Disconnected_or_warming_up_backend_reports_no_site_as_healthy_and_keeps_critical_alerts_visible()
    {
        var admin = await _api.LoginAsync("admin");
        await AllDevicesReportAsync();
        Broker(true, sinceSeconds: 60);
        Assert.Equal("Healthy Healthy Healthy", await HealthAsync(admin));
        await _api.RaiseAlertAsync("site01");
        Assert.Equal("Critical Healthy Healthy", await HealthAsync(admin));

        Broker(false); // all 18 devices are still cached as online
        Assert.Equal("Unknown Unknown Unknown", await HealthAsync(admin));
        var fleet = await admin.GetJsonAsync("/api/fleet/overview");
        Assert.Equal(1, fleet.GetProperty("totals").GetProperty("criticalAlerts").GetInt32());
        Assert.Contains("not connected", fleet.GetProperty("sites")[1].GetProperty("healthReason").GetString());

        Sites.Update("site02", s => s with { GatewayOnline = false });
        Assert.Equal("Unknown Offline Unknown", await HealthAsync(admin));
        Sites.Update("site02", s => s with { GatewayOnline = true });

        Broker(true); // reconnected, fresh data arrives, but silence means nothing yet
        Assert.Equal("Unknown Unknown Unknown", await HealthAsync(admin));
        Broker(true, sinceSeconds: 21);
        Assert.Equal("Critical Healthy Healthy", await HealthAsync(admin));
    }

    public void Dispose()
    {
        _messages.Dispose();
        _api.Dispose();
    }
}
