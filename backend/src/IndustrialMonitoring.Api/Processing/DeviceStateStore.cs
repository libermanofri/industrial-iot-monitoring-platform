using System.Collections.Concurrent;
using System.Text.Json;
using IndustrialMonitoring.Api.Alerts;
using IndustrialMonitoring.Api.Domain;

namespace IndustrialMonitoring.Api.Processing;

/// <summary>Latest known state of one device (mutable, guarded by its own lock).</summary>
public sealed class DeviceState
{
    public required DeviceKey Key { get; init; }
    public required string DeviceType { get; init; }
    public required string DisplayName { get; init; }
    public string? Location { get; init; }
    public DateTime? FirstSeenAt { get; set; }
    /// <summary>Source time of the newest sample, live or not: the age of the last known values.</summary>
    public DateTime? LastSeenAt { get; set; }
    /// <summary>
    /// Source time of the newest sample that was recent on arrival; decides whether the device is online.
    /// Not persisted: after a restart nothing has been observed yet.
    /// </summary>
    public DateTime? LastLiveAt { get; set; }
    public DateTime? LastReceivedAt { get; set; }
    /// <summary>Active gateway session, see <see cref="SequenceTracker"/>.</summary>
    public string? LastSessionId { get; set; }
    public long LastSequence { get; set; }
    public long MessageCount { get; set; }
    public bool Online { get; set; }
    public string? CommunicationStatus { get; set; }
    /// <summary>Last trusted value per metric. May be older than the newest sample, see <see cref="Quality"/>.</summary>
    public IReadOnlyDictionary<string, JsonElement> Metrics { get; set; } = new Dictionary<string, JsonElement>();
    public IReadOnlyDictionary<string, MetricQuality> Quality { get; set; } = new Dictionary<string, MetricQuality>();
    public IReadOnlyDictionary<string, string> Units { get; set; } = new Dictionary<string, string>();
    public QualityCounters Counters { get; set; } = new();

    public DeviceStateView View()
    {
        lock (this)
            return new DeviceStateView(Key, DeviceType, DisplayName, Location, Online, CommunicationStatus,
                FirstSeenAt, LastSeenAt, LastReceivedAt, MessageCount, Metrics, Quality, Units, Counters,
                Online && LastLiveAt.HasValue && LastSeenAt == LastLiveAt);
    }
}

/// <summary>
/// Cumulative data quality counters of one device. OutOfOrderSamples counts samples of the active session that
/// were seen for the first time after a later one. It is no statement about loss: the missing number may
/// have been counted in MissingSamples, or may precede the first sample the backend ever saw.
/// </summary>
public sealed record QualityCounters(
    long Duplicates = 0, long Late = 0, long InvalidMeasurements = 0, long SequenceGaps = 0,
    long MissingSamples = 0, long OutOfOrderSamples = 0, DateTime? LastSequenceGapAt = null);

/// <summary>Immutable copy of a device state for API responses.</summary>
public sealed record DeviceStateView(
    DeviceKey Key, string DeviceType, string DisplayName, string? Location, bool Online,
    string? CommunicationStatus, DateTime? FirstSeenAt, DateTime? LastSeenAt, DateTime? LastReceivedAt, long MessageCount,
    IReadOnlyDictionary<string, JsonElement> Metrics, IReadOnlyDictionary<string, MetricQuality> Quality,
    IReadOnlyDictionary<string, string> Units, QualityCounters Counters, bool MetricsAreLive)
{
    /// <summary>Metrics whose last received value was invalid, also when newer samples omit them.</summary>
    public int InvalidMetricCount => Quality.Values.Count(q => q.Unresolved);

    /// <summary>A late sample may advance the last known values while the device is still online.</summary>
    public DeviceSnapshot? LiveSnapshot() => MetricsAreLive
        ? new DeviceSnapshot(Key, DeviceType, Metrics
            .Where(m => Quality.GetValueOrDefault(m.Key)?.Validity == MetricValidity.Good).ToDictionary(m => m.Key, m => m.Value))
        : null;
}

/// <summary>
/// In-memory latest state of every expected device, keyed by (site, device). Created from the
/// inventory, so a device that never reported is visible as unknown instead of being absent.
/// </summary>
public sealed class DeviceStateStore
{
    private readonly ConcurrentDictionary<DeviceKey, DeviceState> _devices;

    public DeviceStateStore(SiteInventory inventory) =>
        _devices = new(inventory.ExpectedDevices.ToDictionary(k => k, k =>
        {
            var entry = DeviceCatalog.Find(k.DeviceId)!;
            return new DeviceState
            {
                Key = k, DeviceType = entry.DeviceType, DisplayName = entry.Name, Location = entry.Location,
                CommunicationStatus = "awaiting telemetry",
            };
        }));

    public IEnumerable<DeviceState> All => _devices.Values;

    public IEnumerable<DeviceState> OfSite(string siteId) =>
        _devices.Values.Where(d => d.Key.SiteId == siteId).OrderBy(d => d.Key.DeviceId, StringComparer.Ordinal);

    public DeviceState? Find(DeviceKey key) => _devices.GetValueOrDefault(key);

    /// <summary>Restores the persisted state at startup. Devices stay offline until fresh telemetry arrives.</summary>
    public int Load(IEnumerable<Device> devices)
    {
        var loaded = 0;
        foreach (var d in devices)
        {
            if (Find(new DeviceKey(d.SiteId, d.DeviceId)) is not { } state) continue; // removed from the inventory
            state.FirstSeenAt = d.FirstSeenAt;
            state.LastSeenAt = d.LastSeenAt;
            state.LastReceivedAt = d.LastReceivedAt;
            state.LastSessionId = d.LastSessionId;
            state.LastSequence = d.LastSequence;
            state.MessageCount = d.MessageCount;
            state.Metrics = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(d.LatestMetricsJson) ?? [];
            state.Quality = JsonSerializer.Deserialize<Dictionary<string, MetricQuality>>(d.MetricQualityJson) ?? [];
            state.Units = JsonSerializer.Deserialize<Dictionary<string, string>>(d.UnitsJson) ?? [];
            state.Counters = new(d.DuplicateCount, d.LateCount, d.InvalidMeasurementCount, d.SequenceGapCount,
                d.MissingSampleCount, d.OutOfOrderSampleCount, d.LastSequenceGapAt);
            loaded++;
        }
        return loaded;
    }
}

/// <summary>Latest state reported by one site's gateway and simulator (not device telemetry).</summary>
public sealed record SiteStatus(
    bool? GatewayOnline = null, DateTime? GatewayChangedAt = null,
    JsonElement? SimulatorState = null, DateTime? SimulatorStateAt = null,
    JsonElement? GatewayState = null, DateTime? GatewayStateAt = null);

/// <summary>The backend's own broker link. Connected means usable: connection AND all required subscriptions are established.</summary>
public sealed record BrokerLink(bool Connected, DateTime? Since);

/// <summary>Per-site gateway/simulator status plus the shared broker connection. Records are replaced, never mutated.</summary>
public sealed class SiteStatusStore(SiteInventory inventory)
{
    private readonly ConcurrentDictionary<string, SiteStatus> _sites =
        new(inventory.All.ToDictionary(s => s.SiteId, _ => new SiteStatus()));
    private volatile BrokerLink _broker = new(false, null);

    public BrokerLink Broker { get => _broker; set => _broker = value; }

    public SiteStatus For(string siteId) => _sites[siteId];

    public void Update(string siteId, Func<SiteStatus, SiteStatus> change) =>
        _sites.AddOrUpdate(siteId, _ => change(new SiteStatus()), (_, current) => change(current));

    /// <summary>
    /// Missing data only means something once the backend has been connected long enough to have
    /// received it. Before that, silence says nothing about the sites.
    /// </summary>
    public bool CanJudgeFreshness(DateTime now, int warmupSeconds) =>
        Broker is { Connected: true, Since: { } since } && now - since >= TimeSpan.FromSeconds(warmupSeconds);
}
