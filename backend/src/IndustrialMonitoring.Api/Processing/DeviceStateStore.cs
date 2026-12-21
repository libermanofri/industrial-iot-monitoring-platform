using System.Collections.Concurrent;
using System.Text.Json;
using IndustrialMonitoring.Api.Alerts;
using IndustrialMonitoring.Api.Domain;

namespace IndustrialMonitoring.Api.Processing;

/// <summary>Latest known state of one device (mutable, guarded by its own lock).</summary>
public sealed class DeviceState
{
    public required string DeviceId { get; init; }
    public required string DeviceType { get; set; }
    public required string SiteId { get; set; }
    public required string DisplayName { get; init; }
    public string? Location { get; init; }
    public DateTime FirstSeenAt { get; set; }
    public DateTime? LastSeenAt { get; set; }
    public DateTime? LastReceivedAt { get; set; }
    public string? LastSessionId { get; set; }
    public long LastSequence { get; set; }
    public long MessageCount { get; set; }
    public bool Online { get; set; }
    public string? CommunicationStatus { get; set; }
    public IReadOnlyDictionary<string, JsonElement> Metrics { get; set; } = new Dictionary<string, JsonElement>();
    public IReadOnlyDictionary<string, string> Units { get; set; } = new Dictionary<string, string>();

    public DeviceSnapshot ToSnapshot() => new(DeviceId, DeviceType, Metrics);

    public DeviceStateView View()
    {
        lock (this)
            return new DeviceStateView(DeviceId, DeviceType, SiteId, DisplayName, Location, Online, CommunicationStatus,
                FirstSeenAt, LastSeenAt, LastReceivedAt, MessageCount, Metrics, Units);
    }
}

/// <summary>Immutable copy of a device state for API responses.</summary>
public sealed record DeviceStateView(
    string DeviceId, string DeviceType, string SiteId, string DisplayName, string? Location, bool Online,
    string? CommunicationStatus, DateTime FirstSeenAt, DateTime? LastSeenAt, DateTime? LastReceivedAt, long MessageCount,
    IReadOnlyDictionary<string, JsonElement> Metrics, IReadOnlyDictionary<string, string> Units);

/// <summary>In-memory latest state for all devices; persisted copy lives in the Devices table.</summary>
public sealed class DeviceStateStore
{
    private readonly ConcurrentDictionary<string, DeviceState> _devices = new(StringComparer.Ordinal);

    public IEnumerable<DeviceState> All => _devices.Values;

    public DeviceState? Find(string deviceId) => _devices.GetValueOrDefault(deviceId);

    public DeviceState GetOrAdd(string deviceId, string deviceType, string siteId, DateTime now) =>
        _devices.GetOrAdd(deviceId, id =>
        {
            var (name, location) = DeviceCatalog.Describe(id);
            return new DeviceState { DeviceId = id, DeviceType = deviceType, SiteId = siteId, DisplayName = name, Location = location, FirstSeenAt = now };
        });

    public void Load(IEnumerable<Device> devices)
    {
        foreach (var d in devices)
        {
            _devices[d.Id] = new DeviceState
            {
                DeviceId = d.Id, DeviceType = d.DeviceType, SiteId = d.SiteId, DisplayName = d.DisplayName,
                Location = d.Location, FirstSeenAt = d.FirstSeenAt, LastSeenAt = d.LastSeenAt,
                LastReceivedAt = d.LastReceivedAt, LastSessionId = d.LastSessionId, LastSequence = d.LastSequence,
                MessageCount = d.MessageCount, Online = false, CommunicationStatus = "awaiting telemetry",
                Metrics = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(d.LatestMetricsJson) ?? [],
                Units = JsonSerializer.Deserialize<Dictionary<string, string>>(d.UnitsJson) ?? [],
            };
        }
    }
}

/// <summary>Latest state reported by the simulator and the gateway (not device telemetry).</summary>
public sealed class SiteStatusStore
{
    public JsonElement? SimulationState { get; set; }
    public DateTime? SimulationStateReceivedAt { get; set; }
    public string? GatewayId { get; set; }
    public bool? GatewayOnline { get; set; }
    public DateTime? GatewayStatusAt { get; set; }
    public volatile bool MqttConnected;
    public DateTime? MqttConnectedSince { get; set; }
}
