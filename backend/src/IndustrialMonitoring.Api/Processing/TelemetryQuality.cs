using System.Text.Json;
using System.Text.Json.Serialization;

namespace IndustrialMonitoring.Api.Processing;

/// <summary>Can this measurement be trusted? Independent of freshness (how old it is).</summary>
[JsonConverter(typeof(JsonStringEnumConverter<MetricValidity>))]
public enum MetricValidity
{
    Good,
    /// <summary>The newest sample carried a value that failed validation.</summary>
    Invalid,
    /// <summary>The newest sample did not contain the metric.</summary>
    Missing,
}

/// <summary>Quality of one metric. The last trusted value itself is stored with the device metrics.</summary>
public sealed record MetricQuality(
    MetricValidity Validity, string? Reason, DateTime? LastGoodAt, JsonElement? RejectedValue, DateTime? RejectedAt)
{
    /// <summary>The last value received was invalid. Stays true while newer samples omit the metric: silence proves nothing.</summary>
    public bool Unresolved => RejectedAt is { } rejected && !(LastGoodAt >= rejected);
}

/// <summary>A value that failed validation, with a reason from a fixed set.</summary>
public sealed record RejectedMetric(JsonElement Value, string Reason);

/// <summary>
/// Validates measurements against the physical limits of each device type. The limits answer "can this
/// sensor produce this value?", not "is this value dangerous?": 42 °C in a server room is a valid
/// reading that raises a critical alert, 250 °C is a broken sensor.
/// </summary>
public static class TelemetryQuality
{
    public const string OutOfRange = "out_of_range";
    public const string WrongType = "wrong_type";
    public const string UnknownMetric = "unknown_metric";

    private enum Kind { Number, Flag, Label }

    private sealed record Rule(Kind Kind, double Min = 0, double Max = 0, string[]? Labels = null);

    private static Rule Range(double min, double max) => new(Kind.Number, min, max);
    private static Rule Label(params string[] labels) => new(Kind.Label, Labels: labels);
    private static readonly Rule Flag = new(Kind.Flag);

    /// <summary>Documented in docs/TELEMETRY_QUALITY.md; keep both in step.</summary>
    private static readonly Dictionary<string, Dictionary<string, Rule>> Rules = new()
    {
        ["ups"] = new()
        {
            ["inputVoltage"] = Range(0, 300), ["outputVoltage"] = Range(0, 300), ["batteryPercentage"] = Range(0, 100),
            ["loadPercentage"] = Range(0, 150), ["runtimeRemainingMinutes"] = Range(0, 2880), ["onBattery"] = Flag,
            ["mainsAvailable"] = Flag, ["statusCode"] = Range(0, 3), ["status"] = Label("normal", "on_battery", "battery_low", "output_off"),
        },
        ["generator"] = new()
        {
            ["running"] = Flag, ["fuelLevel"] = Range(0, 100), ["engineTemperature"] = Range(-40, 150), ["outputVoltage"] = Range(0, 300),
            ["operatingHours"] = Range(0, 200_000), ["startFailure"] = Flag, ["stateCode"] = Range(0, 4),
            ["state"] = Label("standby", "cranking", "running", "failed", "cooldown"),
        },
        ["hvac"] = new()
        {
            ["ambientTemperature"] = Range(-40, 85), ["humidity"] = Range(0, 100), ["coolingActive"] = Flag, ["compressorRunning"] = Flag,
            ["temperatureSetpoint"] = Range(5, 40), ["faultCode"] = Range(0, 2), ["fault"] = Label("none", "compressor_fault", "no_power"),
        },
        ["electrical_panel"] = new()
        {
            ["voltage"] = Range(0, 300), ["current"] = Range(0, 250), ["powerWatts"] = Range(0, 60_000), ["mainsAvailable"] = Flag,
            ["overload"] = Flag, ["frequency"] = Range(0, 70),
        },
        ["ip_camera"] = new()
        {
            ["online"] = Flag, ["latencyMs"] = Range(0, 10_000), ["streamActive"] = Flag, ["fps"] = Range(0, 120),
        },
        ["environmental_sensor"] = new()
        {
            ["temperature"] = Range(-40, 85), ["humidity"] = Range(0, 100), ["available"] = Flag,
        },
    };

    /// <summary>Every metric a device of this type can report.</summary>
    public static IReadOnlyCollection<string> ExpectedMetrics(string deviceType) => Rules.TryGetValue(deviceType, out var rules) ? rules.Keys : [];

    /// <summary>Splits a sample into trusted and rejected measurements.</summary>
    public static (Dictionary<string, JsonElement> Good, Dictionary<string, RejectedMetric> Rejected) Assess(
        string deviceType, IReadOnlyDictionary<string, JsonElement> metrics)
    {
        var good = new Dictionary<string, JsonElement>();
        var rejected = new Dictionary<string, RejectedMetric>();
        foreach (var (name, value) in metrics)
        {
            var reason = Rules.GetValueOrDefault(deviceType)?.GetValueOrDefault(name) is { } rule ? Check(rule, value) : UnknownMetric;
            if (reason is null) good[name] = value;
            else rejected[name] = new RejectedMetric(value, reason);
        }
        return (good, rejected);
    }

    /// <summary>Quality of every expected metric after a sample; keeps the last good time of the others.</summary>
    public static Dictionary<string, MetricQuality> Update(string deviceType, IReadOnlyDictionary<string, MetricQuality> previous,
        IReadOnlyDictionary<string, JsonElement> good, IReadOnlyDictionary<string, RejectedMetric> rejected, DateTime timestamp)
    {
        var result = new Dictionary<string, MetricQuality>();
        foreach (var name in Rules[deviceType].Keys)
        {
            var before = previous.GetValueOrDefault(name);
            result[name] = good.ContainsKey(name) ? new(MetricValidity.Good, null, timestamp, before?.RejectedValue, before?.RejectedAt)
                : rejected.TryGetValue(name, out var r) ? new(MetricValidity.Invalid, r.Reason, before?.LastGoodAt, r.Value, timestamp)
                : new(MetricValidity.Missing, "not_in_sample", before?.LastGoodAt, before?.RejectedValue, before?.RejectedAt);
        }
        return result;
    }

    private static string? Check(Rule rule, JsonElement value) => rule.Kind switch
    {
        Kind.Flag => value.ValueKind is JsonValueKind.True or JsonValueKind.False ? null : WrongType,
        Kind.Label => value.ValueKind != JsonValueKind.String ? WrongType : rule.Labels!.Contains(value.GetString()) ? null : OutOfRange,
        _ => value.ValueKind != JsonValueKind.Number || !value.TryGetDouble(out var n) ? WrongType
            : n >= rule.Min && n <= rule.Max ? null : OutOfRange,
    };
}
