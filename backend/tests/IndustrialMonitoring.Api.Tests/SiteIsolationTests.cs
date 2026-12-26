using IndustrialMonitoring.Api.Alerts;
using IndustrialMonitoring.Api.Domain;
using IndustrialMonitoring.Api.Messaging;
using IndustrialMonitoring.Api.Monitoring;
using IndustrialMonitoring.Api.Processing;
using IndustrialMonitoring.Api.Security;
using IndustrialMonitoring.Api.Simulation;
using IndustrialMonitoring.Api.Sites;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace IndustrialMonitoring.Api.Tests;

public class SiteIsolationTests : IDisposable
{
    private readonly TestHost _host = new();
    private TelemetryIngestionService Ingestion => _host.Get<TelemetryIngestionService>();
    private AlertManager Alerts => _host.Get<AlertManager>();
    private static readonly CancellationToken Ct = CancellationToken.None;

    private Task PowerFailureAsync(string site, bool failed = true) => Alerts.EvaluateTelemetryAsync(
        TestHost.Snapshot("panel01", "electrical_panel", new { mainsAvailable = !failed, overload = false }, site), Ct);

    [Fact]
    public async Task Same_device_session_and_sequence_in_different_sites_do_not_collide()
    {
        foreach (var (site, battery) in new[] { ("site01", 90.0), ("site02", 50.0), ("site03", 70.0) })
            await Ingestion.ProcessAsync(_host.Telemetry("ups01", "ups", 1, new { batteryPercentage = battery }, siteId: site), Ct);

        Assert.Equal(3, _host.NewDb().Telemetry.Count());
        Assert.Equal(3, _host.NewDb().Devices.Count());
        Assert.Equal([90.0, 50.0, 70.0], new[] { "site01", "site02", "site03" }.Select(s => _host.State("ups01", s).Metrics["batteryPercentage"].GetDouble()));
    }

    [Fact]
    public async Task Simultaneous_power_failures_are_separate_alerts_and_incidents_and_resolve_independently()
    {
        await PowerFailureAsync("site01");
        await PowerFailureAsync("site02");
        Assert.Equal(2, _host.NewDb().Alerts.Count());
        Assert.Equal(["site01", "site02"], _host.NewDb().Incidents.Select(i => i.SiteId).OrderBy(s => s));

        await PowerFailureAsync("site01", failed: false);
        _host.Clock.Advance(TimeSpan.FromSeconds(6));
        await PowerFailureAsync("site01", failed: false);
        Assert.Equal(IncidentStatus.Resolved, _host.NewDb().Incidents.Single(i => i.SiteId == "site01").Status);
        Assert.Equal(IncidentStatus.Open, _host.NewDb().Incidents.Single(i => i.SiteId == "site02").Status);
    }

    [Fact]
    public async Task Alert_of_another_site_cannot_be_acknowledged()
    {
        await PowerFailureAsync("site01");
        var id = _host.NewDb().Alerts.Single().Id;
        Assert.Equal(AcknowledgeResult.NotFound, (await Alerts.AcknowledgeAsync("site02", id, "operator", Ct)).Result);
        Assert.Equal(AlertStatus.Active, _host.NewDb().Alerts.Single().Status);
    }

    [Theory]
    [InlineData("site01", "gateway02", "ups01", "ups", "gateway_mismatch")]
    [InlineData("site01", "gateway01", "ups99", "ups", "unknown_device")]
    [InlineData("site01", "gateway01", "ups01", "hvac", "invalid_device_type")]
    [InlineData("site02", "gateway02", "ups01", "ups", "site_mismatch")]
    public void Inconsistent_identities_are_rejected(string site, string gateway, string device, string type, string reason)
    {
        var m = new TelemetryMessage
        {
            SchemaVersion = 1, SiteId = site, GatewayId = gateway, DeviceId = device, DeviceType = type, SessionId = "s", Sequence = 1,
            Timestamp = DateTimeOffset.UtcNow, Metrics = [],
        };
        Assert.Equal(reason, TelemetryIngestionService.Validate(m, device, TestHost.Inventory.Find("site01")!, DateTime.UtcNow, new()));
    }

    [Fact]
    public async Task Unknown_site_topics_and_foreign_gateway_availability_are_ignored()
    {
        await Ingestion.ProcessAsync(_host.Telemetry("ups01", "ups", 1, new { batteryPercentage = 50.0 }, siteId: "site09"), Ct);
        await Ingestion.ProcessAsync(_host.Message("industrial/site01/gateway02/availability",
            new { siteId = "site01", gatewayId = "gateway02", status = "offline" }), Ct);
        await Ingestion.ProcessAsync(_host.Message("industrial/site01/gateway01/availability",
            new { siteId = "site02", gatewayId = "gateway01", status = "offline" }), Ct);
        Assert.Empty(_host.NewDb().Telemetry);
        Assert.Empty(_host.NewDb().Alerts);
        Assert.Null(_host.Get<SiteStatusStore>().For("site01").GatewayOnline);
    }

    [Fact]
    public async Task Gateway_outage_affects_only_its_own_site()
    {
        _host.BrokerConnected();
        await Ingestion.ProcessAsync(_host.Message("industrial/site02/gateway02/availability",
            new { siteId = "site02", gatewayId = "gateway02", status = "offline" }, retain: true), Ct);
        _host.Clock.Advance(TimeSpan.FromSeconds(3));
        await _host.Get<StaleDeviceMonitor>().CheckAsync(Ct);
        var alert = Assert.Single(_host.NewDb().Alerts.Where(a => a.AlertType == AlertTypes.GatewayOffline).ToList());
        Assert.Equal(("site02", "gateway02", AlertTypes.GatewayOffline), (alert.SiteId, alert.DeviceId, alert.AlertType));
        Assert.Null(_host.Get<SiteStatusStore>().For("site01").GatewayOnline);
    }

    [Fact]
    public async Task Commands_are_published_only_to_the_requested_site_and_the_right_layer()
    {
        var simulation = _host.Get<SimulationService>();
        var site = TestHost.Inventory.Find("site02")!;
        var actor = new AuditActor("operator", Roles.Operator);
        await simulation.SendAsync(site, SimulationService.Find("power-failure")!, null, actor, Ct);
        await simulation.SendAsync(site, SimulationService.Find("duplicate-telemetry")!, "ups01", actor, Ct);
        await simulation.SendAsync(site, SimulationService.Find("reset")!, null, actor, Ct);
        Assert.Equal(["industrial/site02/simulator/commands", "industrial/site02/gateway02/commands",
            "industrial/site02/simulator/commands", "industrial/site02/gateway02/commands"], _host.Publisher.Published.Select(p => p.Topic));
        Assert.All(_host.Publisher.Published, p => Assert.Equal("site02", ((SimulationCommand)p.Payload).SiteId));
    }

    [Fact]
    public async Task Command_is_applied_only_after_every_target_of_that_site_confirmed_it()
    {
        var tracker = _host.Get<SimulationCommandTracker>();
        var command = await _host.Get<SimulationService>().SendAsync(TestHost.Inventory.Find("site02")!,
            SimulationService.Find("reset")!, null, new AuditActor("operator", Roles.Operator), Ct);
        object State(string site) => new { siteId = site, gatewayId = site.Replace("site", "gateway"), recentCommands = new[] { new { commandId = command.CommandId, result = "applied" } } };
        CommandStatus? Status() => tracker.Find("site02", command.CommandId)?.Status;

        await Ingestion.ProcessAsync(_host.Message("industrial/site01/simulator/state", State("site01")), Ct); // a foreign site cannot confirm
        await Ingestion.ProcessAsync(_host.Message("industrial/site02/simulator/state", State("site02")), Ct);
        Assert.Equal(CommandStatus.Submitted, Status());
        await Ingestion.ProcessAsync(_host.Message("industrial/site02/gateway02/state", State("site02")), Ct);
        await Ingestion.ProcessAsync(_host.Message("industrial/site02/gateway02/state", State("site02")), Ct); // periodic repeat
        Assert.Equal(CommandStatus.Applied, Status());
        Assert.Null(tracker.Find("site01", command.CommandId)); // not visible to other sites

        var audit = _host.NewDb().AuditLog.OrderBy(a => a.Id).ToList();
        Assert.Equal([("operator", AuditOutcomes.Submitted), ("system", AuditOutcomes.Confirmed)], audit.Select(a => (a.UserName, a.Outcome)));
        Assert.All(audit, a => Assert.Equal((command.CommandId, "site02", AuditActions.SimulationReset), (a.CommandId, a.SiteId, a.Action)));
    }

    [Theory]
    [InlineData("site02", "gateway01")] // another gateway
    [InlineData("site01", "gateway02")] // another site
    [InlineData("site02", null)]
    [InlineData("site02", 2)]
    [InlineData(null, "gateway02")]
    public async Task Gateway_state_with_a_foreign_identity_changes_nothing(object? siteId, object? gatewayId)
    {
        var tracker = _host.Get<SimulationCommandTracker>();
        var command = await _host.Get<SimulationService>().SendAsync(TestHost.Inventory.Find("site02")!,
            SimulationService.Find("duplicate-telemetry")!, "ups01", new AuditActor("operator", Roles.Operator), Ct);
        object State(object? site, object? gateway) => new { siteId = site, gatewayId = gateway, recentCommands = new[] { new { commandId = command.CommandId, result = "applied" } } };

        await Ingestion.ProcessAsync(_host.Message("industrial/site02/gateway02/state", State(siteId, gatewayId)), Ct);
        Assert.Null(_host.Get<SiteStatusStore>().For("site02").GatewayState);
        Assert.Equal(CommandStatus.Submitted, tracker.Find("site02", command.CommandId)!.Value.Status);

        await Ingestion.ProcessAsync(_host.Message("industrial/site02/gateway02/state", State("site02", "gateway02")), Ct);
        Assert.NotNull(_host.Get<SiteStatusStore>().For("site02").GatewayState);
        Assert.Equal(CommandStatus.Applied, tracker.Find("site02", command.CommandId)!.Value.Status);
    }

    [Fact]
    public async Task Simulator_state_needs_the_site_but_no_gateway_id()
    {
        await Ingestion.ProcessAsync(_host.Message("industrial/site02/simulator/state", new { siteId = "site01" }), Ct);
        Assert.Null(_host.Get<SiteStatusStore>().For("site02").SimulatorState);
        await Ingestion.ProcessAsync(_host.Message("industrial/site02/simulator/state", new { siteId = "site02" }), Ct);
        Assert.NotNull(_host.Get<SiteStatusStore>().For("site02").SimulatorState);
    }

    [Fact]
    public async Task Command_without_an_answer_becomes_unconfirmed()
    {
        var command = await _host.Get<SimulationService>().SendAsync(TestHost.Inventory.Find("site01")!,
            SimulationService.Find("power-failure")!, null, new AuditActor("admin", Roles.Admin), Ct);
        _host.Clock.Advance(TimeSpan.FromSeconds(16));
        Assert.Equal(CommandStatus.Unconfirmed, _host.Get<SimulationCommandTracker>().Find("site01", command.CommandId)!.Value.Status);
    }

    public void Dispose() => _host.Dispose();
}

public class SiteInventoryTests
{
    [Theory]
    [InlineData("site01", "A", "gateway01", "site01", "B", "gateway02")] // duplicate site
    [InlineData("site01", "A", "gateway01", "site02", "B", "gateway01")] // duplicate gateway
    [InlineData("site01", "A", "gateway01", "site02", "A", "gateway02")] // duplicate name
    [InlineData("site01", "A", "gateway01", "site/02", "B", "gateway02")] // would break the topic structure
    [InlineData("site01", "A", "gateway01", "site02", "B", "simulator")] // reserved topic segment
    [InlineData("site01", "A", "gateway01", "site02", " ", "gateway02")]
    public void Ambiguous_inventories_are_rejected(string id1, string n1, string g1, string id2, string n2, string g2) =>
        Assert.Throws<InvalidOperationException>(() => new SiteInventory([new(id1, n1, g1), new(id2, n2, g2)]));

    [Fact]
    public void Empty_or_missing_inventory_is_rejected()
    {
        Assert.Throws<InvalidOperationException>(() => new SiteInventory([]));
        Assert.Throws<InvalidOperationException>(() => SiteInventory.Load("/does/not/exist.json"));
    }

    [Fact]
    public void Every_site_has_the_same_six_devices() => Assert.Equal(18, TestHost.Inventory.ExpectedDevices.Count());
}

public class SiteHealthTests
{
    private static readonly SiteHealthInput Good = new(true, true, 6, 6, 0, 0, 0);

    [Fact]
    public void Precedence_is_offline_unknown_critical_warning_healthy()
    {
        SiteHealth Of(SiteHealthInput i) => SiteHealthEvaluator.Evaluate(i).Health;
        Assert.Equal(SiteHealth.Healthy, Of(Good));
        Assert.Equal(SiteHealth.Warning, Of(Good with { InvalidDevices = 1 }));
        Assert.Equal(SiteHealth.Warning, Of(Good with { OnlineDevices = 5 }));
        Assert.Equal(SiteHealth.Warning, Of(Good with { WarningAlerts = 1 }));
        Assert.Equal(SiteHealth.Critical, Of(Good with { WarningAlerts = 1, CriticalAlerts = 1 }));
        Assert.Equal(SiteHealth.Offline, Of(Good with { GatewayOnline = false, CriticalAlerts = 2 }));
        Assert.Equal(SiteHealth.Offline, Of(Good with { OnlineDevices = 0 }));
    }

    [Fact]
    public void Absence_of_data_is_unknown_never_healthy()
    {
        Assert.Equal(SiteHealth.Unknown, SiteHealthEvaluator.Evaluate(new(false, null, 6, 0, 0, 0, 0)).Health);
        Assert.Equal(SiteHealth.Unknown, SiteHealthEvaluator.Evaluate(new(false, true, 6, 0, 0, 0, 0)).Health); // warming up
        Assert.Equal(SiteHealth.Unknown, SiteHealthEvaluator.Evaluate(new(true, null, 6, 0, 0, 0, 0)).Health); // site never seen
    }

    [Theory]
    [InlineData(false, "not connected")]
    [InlineData(true, "just connected")]
    public void Cached_online_devices_prove_nothing_while_the_backend_cannot_judge(bool brokerConnected, string reason)
    {
        var input = Good with { CanJudge = false, BrokerConnected = brokerConnected };
        Assert.Equal(SiteHealth.Unknown, SiteHealthEvaluator.Evaluate(input).Health);
        Assert.Contains(reason, SiteHealthEvaluator.Evaluate(input).Reason);
        Assert.Equal(SiteHealth.Unknown, SiteHealthEvaluator.Evaluate(input with { CriticalAlerts = 3 }).Health);
        Assert.Equal(SiteHealth.Offline, SiteHealthEvaluator.Evaluate(input with { GatewayOnline = false }).Health); // explicit evidence stays valid
    }
}
