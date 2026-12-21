using IndustrialMonitoring.Api.Alerts;
using IndustrialMonitoring.Api.Domain;
using IndustrialMonitoring.Api.Options;
using Xunit;

namespace IndustrialMonitoring.Api.Tests;

public class AlertEvaluatorTests
{
    private static readonly AlertRuleOptions Rules = new();
    private static readonly Dictionary<string, AlertSeverity> NoneOpen = [];

    private static AlertCondition? Battery(double pct, AlertSeverity? open = null)
    {
        var openMap = open is { } o ? new Dictionary<string, AlertSeverity> { [AlertTypes.UpsBatteryLow] = o } : NoneOpen;
        var snapshot = TestHost.Snapshot("ups01", "ups", new { batteryPercentage = pct, onBattery = false, statusCode = 0 });
        return AlertEvaluator.Evaluate(snapshot, openMap, Rules).SingleOrDefault(c => c.AlertType == AlertTypes.UpsBatteryLow);
    }

    [Theory]
    [InlineData(80, null)]
    [InlineData(29.9, AlertSeverity.Warning)]
    [InlineData(15.0, AlertSeverity.Warning)]
    [InlineData(14.9, AlertSeverity.Critical)]
    public void Ups_battery_thresholds(double pct, AlertSeverity? expected) =>
        Assert.Equal(expected, Battery(pct)?.Severity);

    [Fact]
    public void Open_warning_stays_open_inside_hysteresis_band_and_clears_above_it()
    {
        Assert.Equal(AlertSeverity.Warning, Battery(32, AlertSeverity.Warning)?.Severity); // 30..35 keeps it open
        Assert.Null(Battery(35.5, AlertSeverity.Warning));
        Assert.Null(Battery(32)); // without an open alert, 32 % is not an alert
    }

    [Fact]
    public void Critical_deescalates_to_warning_only_above_critical_plus_hysteresis()
    {
        Assert.Equal(AlertSeverity.Critical, Battery(18, AlertSeverity.Critical)?.Severity);
        Assert.Equal(AlertSeverity.Warning, Battery(21, AlertSeverity.Critical)?.Severity);
    }

    [Theory]
    [InlineData(29.0, null, null)]
    [InlineData(30.5, null, AlertSeverity.Warning)]
    [InlineData(35.2, null, AlertSeverity.Critical)]
    [InlineData(34.5, AlertSeverity.Critical, AlertSeverity.Critical)]
    [InlineData(33.9, AlertSeverity.Critical, AlertSeverity.Warning)]
    [InlineData(29.5, AlertSeverity.Warning, AlertSeverity.Warning)]
    [InlineData(28.9, AlertSeverity.Warning, null)]
    public void High_temperature_with_hysteresis(double temp, AlertSeverity? open, AlertSeverity? expected) =>
        Assert.Equal(expected, AlertEvaluator.AboveThreshold(temp, 30, 35, 1, open));

    [Fact]
    public void Panel_mains_failure_and_overload_are_critical()
    {
        var s = TestHost.Snapshot("panel01", "electrical_panel", new { mainsAvailable = false, overload = true, powerWatts = 25000 });
        var result = AlertEvaluator.Evaluate(s, NoneOpen, Rules);
        Assert.Contains(result, c => c.AlertType == AlertTypes.MainsPowerFailure && c.Severity == AlertSeverity.Critical);
        Assert.Contains(result, c => c.AlertType == AlertTypes.ElectricalOverload && c.Severity == AlertSeverity.Critical);
    }

    [Fact]
    public void Healthy_devices_produce_no_conditions()
    {
        Assert.Empty(AlertEvaluator.Evaluate(TestHost.Snapshot("panel01", "electrical_panel",
            new { mainsAvailable = true, overload = false, powerWatts = 15000 }), NoneOpen, Rules));
        Assert.Empty(AlertEvaluator.Evaluate(TestHost.Snapshot("camera01", "ip_camera",
            new { online = true, streamActive = true }), NoneOpen, Rules));
        Assert.Empty(AlertEvaluator.Evaluate(TestHost.Snapshot("hvac01", "hvac",
            new { ambientTemperature = 22.4, coolingActive = true, fault = "none" }), NoneOpen, Rules));
    }

    [Fact]
    public void Generator_start_failure_is_critical_and_fuel_warning_below_20()
    {
        var s = TestHost.Snapshot("generator01", "generator", new { running = false, state = "failed", startFailure = true, fuelLevel = 18.0 });
        var result = AlertEvaluator.Evaluate(s, NoneOpen, Rules);
        Assert.Contains(result, c => c.AlertType == AlertTypes.GeneratorStartFailure && c.Severity == AlertSeverity.Critical);
        Assert.Contains(result, c => c.AlertType == AlertTypes.GeneratorFuelLow && c.Severity == AlertSeverity.Warning);
        Assert.DoesNotContain(result, c => c.AlertType == AlertTypes.GeneratorRunning);
    }

    [Fact]
    public void Hvac_stopped_by_power_loss_correlates_with_power_domain()
    {
        var s = TestHost.Snapshot("hvac01", "hvac", new { ambientTemperature = 23.0, coolingActive = false, fault = "no_power" });
        var c = Assert.Single(AlertEvaluator.Evaluate(s, NoneOpen, Rules));
        Assert.Equal("power", c.Domain);
    }

    [Fact]
    public void Camera_offline_raises_stream_unavailable_warning()
    {
        var s = TestHost.Snapshot("camera01", "ip_camera", new { online = false, streamActive = false });
        var c = Assert.Single(AlertEvaluator.Evaluate(s, NoneOpen, Rules));
        Assert.Equal((AlertTypes.CameraStreamUnavailable, AlertSeverity.Warning), (c.AlertType, c.Severity));
    }
}
