using IndustrialMonitoring.Api.Controllers;
using IndustrialMonitoring.Api.Domain;
using IndustrialMonitoring.Api.Monitoring;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace IndustrialMonitoring.Api.Tests;

public class AlertmanagerWebhookTests : IDisposable
{
    private readonly TestHost _host = new();
    private readonly AlertmanagerWebhookProcessor _processor;
    private static readonly CancellationToken Ct = CancellationToken.None;
    private static readonly DateTime Start = new(2026, 12, 21, 18, 0, 0, DateTimeKind.Utc);

    public AlertmanagerWebhookTests() =>
        _processor = new AlertmanagerWebhookProcessor(_host.Services.GetRequiredService<IServiceScopeFactory>(), TestHost.Inventory, _host.Clock);

    private static AlertmanagerNotification Notification(params AlertmanagerAlert[] alerts) => new("4", "firing", "backend-webhook", [.. alerts]);

    private static AlertmanagerAlert Alert(string status, string name = "DeviceOffline", string? deviceId = "sensor01",
        string severity = "warning", string fingerprint = "fp1") =>
        new(status,
            deviceId is null
                ? new() { ["alertname"] = name, ["severity"] = severity }
                : new() { ["alertname"] = name, ["severity"] = severity, ["device_id"] = deviceId },
            new() { ["summary"] = $"{name} summary" }, Start, default, fingerprint);

    private List<EventLogEntry> Events() => [.. _host.NewDb().Events.Where(e => e.Category == "Prometheus").OrderBy(e => e.Id)];

    [Fact]
    public async Task Firing_alert_is_logged_with_severity_and_device()
    {
        Assert.Equal(1, await _processor.ProcessAsync(Notification(Alert("firing", severity: "critical")), Ct));
        var e = Assert.Single(Events());
        Assert.Equal(("PrometheusAlertFiring", AlertSeverity.Critical, "sensor01"), (e.EventType, e.Severity, e.DeviceId));
        Assert.Contains("[DeviceOffline]", e.Message);
    }

    [Fact]
    public async Task Repeated_notification_for_an_unchanged_alert_is_logged_once()
    {
        await _processor.ProcessAsync(Notification(Alert("firing")), Ct);
        // group update: same alert re-sent together with a new one
        await _processor.ProcessAsync(Notification(Alert("firing"), Alert("firing", "IotGatewayOffline", null, "critical", "fp2")), Ct);
        Assert.Equal(2, Events().Count);
    }

    [Fact]
    public async Task Resolution_is_logged_and_unknown_device_labels_are_dropped()
    {
        await _processor.ProcessAsync(Notification(Alert("firing", deviceId: "plc99")), Ct);
        await _processor.ProcessAsync(Notification(Alert("resolved", deviceId: "plc99")), Ct);
        var events = Events();
        Assert.Equal(["PrometheusAlertFiring", "PrometheusAlertResolved"], events.Select(e => e.EventType));
        Assert.All(events, e => Assert.Null(e.DeviceId));
        Assert.Null(events[1].Severity);
        Assert.Equal("[DeviceOffline] resolved (device_id=plc99)", events[1].Message);
    }

    [Fact]
    public async Task Alerts_are_attributed_to_known_sites_and_stay_platform_wide_otherwise()
    {
        AlertmanagerAlert For(string site, string fp) => Alert("firing", fingerprint: fp) with
        {
            Labels = new() { ["alertname"] = "DeviceOffline", ["site_id"] = site, ["device_id"] = "ups01" },
        };
        await _processor.ProcessAsync(Notification(For("site02", "a"), For("site99", "b")), Ct);
        Assert.Equal(["site02", null], Events().Select(e => e.SiteId));
    }

    [Theory]
    [InlineData("Bearer s3cret", true)]
    [InlineData("Bearer wrong", false)]
    [InlineData("s3cret", false)]
    [InlineData("", false)]
    public void Webhook_requires_the_bearer_token(string header, bool expected) =>
        Assert.Equal(expected, IntegrationsController.IsAuthorized(header, "s3cret"));

    public void Dispose() => _host.Dispose();
}
