using System.Text.Json;
using System.Text.RegularExpressions;

namespace IndustrialMonitoring.Api.Domain;

/// <summary>One monitored facility with the gateway that serves it.</summary>
public sealed record Site(string SiteId, string Name, string GatewayId);

/// <summary>Device IDs repeat in every facility, so a device is only identified by site AND device ID.</summary>
public readonly record struct DeviceKey(string SiteId, string DeviceId)
{
    public override string ToString() => $"{SiteId}/{DeviceId}";
}

/// <summary>
/// The configured facilities (deploy/config/sites.json). The same file drives the broker accounts and ACL,
/// so an unknown or duplicated site stops the start-up instead of being half-configured.
/// </summary>
public sealed partial class SiteInventory
{
    private readonly Dictionary<string, Site> _byId;

    public IReadOnlyList<Site> All { get; }

    public SiteInventory(IEnumerable<Site> sites)
    {
        All = [.. sites];
        if (All.Count == 0) throw new InvalidOperationException("The site inventory is empty");
        foreach (var s in All)
        {
            if (!IdPattern().IsMatch(s.SiteId ?? "")) throw new InvalidOperationException($"Invalid siteId '{s.SiteId}'");
            if (!IdPattern().IsMatch(s.GatewayId ?? "") || s.GatewayId == "simulator")
                throw new InvalidOperationException($"Invalid gatewayId '{s.GatewayId}'");
            if (string.IsNullOrWhiteSpace(s.Name)) throw new InvalidOperationException($"Site '{s.SiteId}' needs a name");
        }
        RejectDuplicates("siteId", s => s.SiteId);
        RejectDuplicates("gatewayId", s => s.GatewayId);
        RejectDuplicates("name", s => s.Name);
        _byId = All.ToDictionary(s => s.SiteId, StringComparer.Ordinal);
    }

    public Site? Find(string? siteId) => siteId is null ? null : _byId.GetValueOrDefault(siteId);

    /// <summary>Every device that is expected to report (each site has the same set).</summary>
    public IEnumerable<DeviceKey> ExpectedDevices =>
        from site in All from deviceId in DeviceCatalog.KnownDeviceIds select new DeviceKey(site.SiteId, deviceId);

    public static SiteInventory Load(string path)
    {
        if (!File.Exists(path)) throw new InvalidOperationException($"Site inventory '{path}' not found (setting Sites:File)");
        try
        {
            var file = JsonSerializer.Deserialize<InventoryFile>(File.ReadAllText(path), JsonSerializerOptions.Web);
            return new SiteInventory(file?.Sites ?? []);
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException($"Site inventory '{path}' is not valid JSON: {ex.Message}", ex);
        }
    }

    private void RejectDuplicates(string field, Func<Site, string> selector)
    {
        if (All.GroupBy(selector, StringComparer.Ordinal).FirstOrDefault(g => g.Count() > 1) is { } duplicate)
            throw new InvalidOperationException($"Duplicate {field} '{duplicate.Key}' in the site inventory");
    }

    private sealed record InventoryFile(List<Site>? Sites);

    [GeneratedRegex("^[a-z][a-z0-9]{1,31}$")]
    private static partial Regex IdPattern();
}

/// <summary>Static metadata of the device set installed in every facility.</summary>
public static class DeviceCatalog
{
    public sealed record Entry(string DeviceType, string Name, string Location);

    private static readonly Dictionary<string, Entry> Known = new(StringComparer.Ordinal)
    {
        ["ups01"] = new("ups", "UPS 01 (20 kVA)", "Electrical room"),
        ["generator01"] = new("generator", "Diesel Generator 01", "Generator yard"),
        ["hvac01"] = new("hvac", "CRAC Unit 01", "Server room"),
        ["panel01"] = new("electrical_panel", "Main Distribution Panel", "Electrical room"),
        ["camera01"] = new("ip_camera", "IP Camera - Main Entrance", "Main entrance"),
        ["sensor01"] = new("environmental_sensor", "Environmental Sensor - Cold Aisle", "Server room"),
    };

    public static IReadOnlyCollection<string> KnownDeviceIds => Known.Keys;

    public static Entry? Find(string? deviceId) => deviceId is null ? null : Known.GetValueOrDefault(deviceId);

    /// <summary>Display name; falls back to the ID for non-devices such as a gateway.</summary>
    public static string DisplayName(string deviceId) => Find(deviceId)?.Name ?? deviceId;
}
