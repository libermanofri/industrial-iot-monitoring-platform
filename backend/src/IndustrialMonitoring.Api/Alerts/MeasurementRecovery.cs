using System.Text.Json;
using IndustrialMonitoring.Api.Processing;

namespace IndustrialMonitoring.Api.Alerts;

/// <summary>
/// Recovery of a MeasurementInvalid alert, per metric. The alert remembers which metrics delivered an invalid
/// value and since when each of them is valid again (null: not yet). A metric is done after valid values
/// for the whole recovery delay; a sample without it, or with another invalid value, starts its delay again.
/// The state is stored with the alert, so it survives a restart and ends with the alert. It is bounded by the
/// expected metrics of the device type plus one entry for all unknown names.
/// </summary>
public static class MeasurementRecovery
{
    /// <summary>
    /// Shared entry of all unknown metric names. No valid value is defined for them, so here the evidence
    /// is a sample without unknown names. Otherwise a single typo would keep the alert open forever.
    /// </summary>
    public const string UnknownNames = "*unknown*";

    public static (Dictionary<string, DateTime?> Pending, DateTime? RecoveredSince) Observe(
        IReadOnlyDictionary<string, DateTime?> pending, DeviceSnapshot sample, DateTime now, TimeSpan recoveryDelay)
    {
        var invalid = sample.Rejected.Select(r => r.Value.Reason == TelemetryQuality.UnknownMetric ? UnknownNames : r.Key).ToHashSet();
        var next = new Dictionary<string, DateTime?>();
        DateTime? recoveredSince = null;
        foreach (var metric in pending.Keys.Union(invalid).Order(StringComparer.Ordinal))
        {
            var valid = !invalid.Contains(metric) && (metric == UnknownNames || sample.Metrics.ContainsKey(metric));
            DateTime? validSince = valid ? pending[metric] ?? now : null;
            if (now - validSince >= recoveryDelay)
                recoveredSince = recoveredSince is null || validSince > recoveredSince ? validSince : recoveredSince;
            else
                next[metric] = validSince;
        }
        return (next, recoveredSince);
    }

    /// <summary>An outage: every metric has to prove itself again.</summary>
    public static string? Interrupt(string? json) =>
        json is null ? null : Serialize(Read(json).ToDictionary(p => p.Key, _ => (DateTime?)null));

    /// <summary>An alert without recorded metrics (raised by an earlier build) waits for all of them.</summary>
    public static Dictionary<string, DateTime?> Parse(string? json, string deviceType) =>
        json is null ? TelemetryQuality.ExpectedMetrics(deviceType).ToDictionary(m => m, _ => (DateTime?)null) : Read(json);

    public static string Serialize(Dictionary<string, DateTime?> pending) => JsonSerializer.Serialize(pending);

    private static Dictionary<string, DateTime?> Read(string json) => JsonSerializer.Deserialize<Dictionary<string, DateTime?>>(json) ?? [];
}
