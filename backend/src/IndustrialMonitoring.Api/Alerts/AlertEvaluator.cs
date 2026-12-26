using System.Text.Json;
using IndustrialMonitoring.Api.Domain;
using IndustrialMonitoring.Api.Options;
using IndustrialMonitoring.Api.Processing;

namespace IndustrialMonitoring.Api.Alerts;

public static class AlertTypes
{
    public const string MainsPowerFailure = "MainsPowerFailure";
    public const string ElectricalOverload = "ElectricalOverload";
    public const string UpsOnBattery = "UpsOnBattery";
    public const string UpsBatteryLow = "UpsBatteryLow";
    public const string UpsOutputOff = "UpsOutputOff";
    public const string GeneratorRunning = "GeneratorRunning";
    public const string GeneratorStartFailure = "GeneratorStartFailure";
    public const string GeneratorFuelLow = "GeneratorFuelLow";
    public const string HvacCoolingFailure = "HvacCoolingFailure";
    public const string HighTemperature = "HighTemperature";
    public const string SensorFault = "SensorFault";
    public const string CameraStreamUnavailable = "CameraStreamUnavailable";
    public const string TelemetryMissing = "TelemetryMissing";
    public const string GatewayOffline = "GatewayOffline";
    public const string MeasurementInvalid = "MeasurementInvalid";

    /// <summary>Alert types derived from a device's telemetry, per device type.</summary>
    public static IReadOnlyList<string> TelemetryDerived(string deviceType) => deviceType switch
    {
        "electrical_panel" => [MainsPowerFailure, ElectricalOverload],
        "ups" => [UpsOnBattery, UpsBatteryLow, UpsOutputOff],
        "generator" => [GeneratorRunning, GeneratorStartFailure, GeneratorFuelLow],
        "hvac" => [HvacCoolingFailure, HighTemperature],
        "environmental_sensor" => [HighTemperature, SensorFault],
        "ip_camera" => [CameraStreamUnavailable],
        _ => [],
    };

    /// <summary>Metrics a telemetry-derived rule needs. Without valid values for all of them it must not decide anything.</summary>
    public static IReadOnlyList<string> RequiredMetrics(string alertType, string deviceType) => alertType switch
    {
        MainsPowerFailure => ["mainsAvailable"],
        ElectricalOverload => ["overload"],
        UpsOnBattery => ["onBattery"],
        UpsBatteryLow => ["batteryPercentage"],
        UpsOutputOff => ["statusCode"],
        GeneratorRunning => ["running", "state"],
        GeneratorStartFailure => ["startFailure"],
        GeneratorFuelLow => ["fuelLevel"],
        HvacCoolingFailure => ["coolingActive"],
        HighTemperature => [deviceType == "hvac" ? "ambientTemperature" : "temperature"],
        SensorFault => ["available"],
        CameraStreamUnavailable => ["online", "streamActive"],
        _ => [],
    };

    /// <summary>Correlation domain used to group alerts into incidents.</summary>
    public static string? Domain(string alertType) => alertType switch
    {
        MainsPowerFailure or UpsOnBattery or UpsBatteryLow or UpsOutputOff
            or GeneratorRunning or GeneratorStartFailure => "power",
        HvacCoolingFailure or HighTemperature => "cooling",
        TelemetryMissing or GatewayOffline => "communication",
        _ => null,
    };
}

/// <summary>
/// A condition that should currently have an open alert. <paramref name="Domain"/> overrides the
/// default correlation domain (e.g. HVAC stopped by lost power belongs to the power incident).
/// </summary>
public sealed record AlertCondition(string AlertType, AlertSeverity Severity, string Description, double? Value = null, string? Domain = null)
{
    /// <summary>MeasurementInvalid only, see <see cref="MeasurementRecovery"/>.</summary>
    public string? PendingMetricsJson { get; init; }
}

/// <summary>The valid metrics of one sample, plus those that failed validation.</summary>
public sealed record DeviceSnapshot(DeviceKey Key, string DeviceType, IReadOnlyDictionary<string, JsonElement> Metrics)
{
    public IReadOnlyDictionary<string, RejectedMetric> Rejected { get; init; } = new Dictionary<string, RejectedMetric>();

    /// <summary>True when every metric the rule depends on is present and valid.</summary>
    public bool HasEvidenceFor(string alertType) => AlertTypes.RequiredMetrics(alertType, DeviceType).All(Metrics.ContainsKey);

    public double? Number(string name) =>
        Metrics.TryGetValue(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : null;

    public bool? Flag(string name) =>
        Metrics.TryGetValue(name, out var v)
            ? v.ValueKind switch
            {
                JsonValueKind.True => true,
                JsonValueKind.False => false,
                JsonValueKind.Number => v.GetDouble() != 0,
                _ => null,
            }
            : null;

    public string? Text(string name) =>
        Metrics.TryGetValue(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
}

/// <summary>
/// Pure rule evaluation: telemetry snapshot -> set of active conditions.
/// Hysteresis: an alert that is already open uses a relaxed clear threshold, so a value
/// hovering around a threshold does not flap between raised and resolved.
/// </summary>
public static class AlertEvaluator
{
    public static IReadOnlyList<AlertCondition> Evaluate(
        DeviceSnapshot s,
        IReadOnlyDictionary<string, AlertSeverity> openSeverities,
        AlertRuleOptions r)
    {
        var result = new List<AlertCondition>();
        AlertSeverity? Open(string type) => openSeverities.TryGetValue(type, out var sev) ? sev : null;

        switch (s.DeviceType)
        {
            case "electrical_panel":
                if (s.Flag("mainsAvailable") == false)
                    result.Add(new(AlertTypes.MainsPowerFailure, AlertSeverity.Critical,
                        "Utility mains power failure detected at the main distribution panel"));
                if (s.Flag("overload") == true)
                    result.Add(new(AlertTypes.ElectricalOverload, AlertSeverity.Critical,
                        $"Electrical overload: {s.Number("powerWatts") / 1000:0.0} kW exceeds the panel rating", s.Number("powerWatts")));
                break;

            case "ups":
                if (s.Flag("onBattery") == true)
                    result.Add(new(AlertTypes.UpsOnBattery, AlertSeverity.Warning,
                        "UPS running on battery: input supply lost"));
                if (s.Number("batteryPercentage") is { } battery)
                {
                    var sev = BelowThreshold(battery, r.UpsBatteryWarningPercent, r.UpsBatteryCriticalPercent,
                        r.UpsBatteryHysteresisPercent, Open(AlertTypes.UpsBatteryLow));
                    if (sev is { } level)
                        result.Add(new(AlertTypes.UpsBatteryLow, level,
                            $"UPS battery at {battery:0.0}% (warning < {r.UpsBatteryWarningPercent}%, critical < {r.UpsBatteryCriticalPercent}%)", battery));
                }
                if (s.Number("statusCode") == 3)
                    result.Add(new(AlertTypes.UpsOutputOff, AlertSeverity.Critical,
                        "UPS output is off: protected load has lost power"));
                break;

            case "generator":
                if (s.Flag("running") == true && s.Text("state") == "running")
                    result.Add(new(AlertTypes.GeneratorRunning, AlertSeverity.Information,
                        "Standby generator is running and supplying the site"));
                if (s.Flag("startFailure") == true)
                    result.Add(new(AlertTypes.GeneratorStartFailure, AlertSeverity.Critical,
                        "Generator failed to start after a mains failure"));
                if (s.Number("fuelLevel") is { } fuel)
                {
                    var sev = BelowThreshold(fuel, r.GeneratorFuelWarningPercent, r.GeneratorFuelCriticalPercent,
                        r.GeneratorFuelHysteresisPercent, Open(AlertTypes.GeneratorFuelLow));
                    if (sev is { } level)
                        result.Add(new(AlertTypes.GeneratorFuelLow, level,
                            $"Generator fuel at {fuel:0.0}% (warning < {r.GeneratorFuelWarningPercent}%, critical < {r.GeneratorFuelCriticalPercent}%)", fuel));
                }
                break;

            case "hvac":
                if (s.Flag("coolingActive") == false)
                {
                    var noPower = s.Text("fault") == "no_power";
                    result.Add(new(AlertTypes.HvacCoolingFailure, AlertSeverity.Warning,
                        noPower ? "HVAC cooling stopped: unit has no power" : $"HVAC cooling stopped (fault: {s.Text("fault") ?? "unknown"})",
                        Domain: noPower ? "power" : null));
                }
                AddTemperature(result, s.Number("ambientTemperature"), "Server room temperature", Open(AlertTypes.HighTemperature), r);
                break;

            case "environmental_sensor":
                if (s.Flag("available") == false)
                    result.Add(new(AlertTypes.SensorFault, AlertSeverity.Warning, "Environmental sensor reports a fault"));
                AddTemperature(result, s.Number("temperature"), "Cold aisle temperature", Open(AlertTypes.HighTemperature), r);
                break;

            case "ip_camera":
                if (s.Flag("online") == false)
                    result.Add(new(AlertTypes.CameraStreamUnavailable, AlertSeverity.Warning, "Camera is offline: video stream unavailable"));
                else if (s.Flag("streamActive") == false)
                    result.Add(new(AlertTypes.CameraStreamUnavailable, AlertSeverity.Warning, "Camera is online but the video stream is unavailable"));
                break;
        }

        if (s.Rejected.Count > 0)
            result.Add(new(AlertTypes.MeasurementInvalid, AlertSeverity.Warning,
                $"Untrusted reading: {string.Join(", ", s.Rejected.OrderBy(m => m.Key).Take(5).Select(Describe))}. The last good value is kept."));
        return result;
    }

    private static string Describe(KeyValuePair<string, RejectedMetric> metric)
    {
        var value = metric.Value.Value.ToString();
        return $"{Shorten(metric.Key)} = {Shorten(value)} ({metric.Value.Reason})";
    }

    private static string Shorten(string s) => s.Length <= 32 ? s : s[..32] + "...";

    private static void AddTemperature(List<AlertCondition> result, double? temp, string label,
        AlertSeverity? open, AlertRuleOptions r)
    {
        if (temp is not { } t) return;
        var sev = AboveThreshold(t, r.TemperatureWarningCelsius, r.TemperatureCriticalCelsius, r.TemperatureHysteresisCelsius, open);
        if (sev is { } level)
            result.Add(new(AlertTypes.HighTemperature, level,
                $"{label} {t:0.0} °C (warning > {r.TemperatureWarningCelsius} °C, critical > {r.TemperatureCriticalCelsius} °C)", t));
    }

    /// <summary>Two-level "low value" rule with hysteresis on both levels.</summary>
    public static AlertSeverity? BelowThreshold(double value, double warning, double critical, double hysteresis, AlertSeverity? open)
    {
        if (value < critical || (open == AlertSeverity.Critical && value < critical + hysteresis))
            return AlertSeverity.Critical;
        if (value < warning || (open is not null && value < warning + hysteresis))
            return AlertSeverity.Warning;
        return null;
    }

    /// <summary>Two-level "high value" rule with hysteresis on both levels.</summary>
    public static AlertSeverity? AboveThreshold(double value, double warning, double critical, double hysteresis, AlertSeverity? open)
    {
        if (value > critical || (open == AlertSeverity.Critical && value > critical - hysteresis))
            return AlertSeverity.Critical;
        if (value > warning || (open is not null && value > warning - hysteresis))
            return AlertSeverity.Warning;
        return null;
    }
}
