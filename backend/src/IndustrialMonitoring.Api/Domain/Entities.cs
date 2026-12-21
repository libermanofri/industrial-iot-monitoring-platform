namespace IndustrialMonitoring.Api.Domain;

public enum AlertSeverity { Information = 0, Warning = 1, Critical = 2 }

public enum AlertStatus { Active, Acknowledged, Resolved }

public enum IncidentStatus { Open, Resolved }

/// <summary>A field device known to the platform, with its latest known state.</summary>
public class Device
{
    public required string Id { get; set; }
    public required string DeviceType { get; set; }
    public required string SiteId { get; set; }
    public required string DisplayName { get; set; }
    public string? Location { get; set; }
    public DateTime FirstSeenAt { get; set; }
    /// <summary>Source timestamp (gateway read time) of the newest telemetry.</summary>
    public DateTime? LastSeenAt { get; set; }
    public DateTime? LastReceivedAt { get; set; }
    public string? LastSessionId { get; set; }
    public long LastSequence { get; set; }
    public long MessageCount { get; set; }
    public string LatestMetricsJson { get; set; } = "{}";
    public string UnitsJson { get; set; } = "{}";
}

/// <summary>One historical telemetry sample.</summary>
public class TelemetryRecord
{
    public long Id { get; set; }
    public required string DeviceId { get; set; }
    public DateTime Timestamp { get; set; }
    public DateTime ReceivedAt { get; set; }
    public required string SessionId { get; set; }
    public long Sequence { get; set; }
    public required string MetricsJson { get; set; }
}

public class Alert
{
    public Guid Id { get; set; }
    public required string DeviceId { get; set; }
    public required string AlertType { get; set; }
    public AlertSeverity Severity { get; set; }
    public AlertSeverity PeakSeverity { get; set; }
    public required string Description { get; set; }
    public AlertStatus Status { get; set; }
    public DateTime TriggeredAt { get; set; }
    public DateTime LastChangedAt { get; set; }
    public DateTime? AcknowledgedAt { get; set; }
    public string? AcknowledgedBy { get; set; }
    public DateTime? ResolvedAt { get; set; }
    /// <summary>When the condition was first observed clear (recovery-delay timer).</summary>
    public DateTime? ClearingSince { get; set; }
    public double? Value { get; set; }
    public Guid? IncidentId { get; set; }
    public Incident? Incident { get; set; }

    public bool IsOpen => Status != AlertStatus.Resolved;
}

/// <summary>A group of correlated alerts (e.g. one power failure causing several alerts).</summary>
public class Incident
{
    public Guid Id { get; set; }
    public required string CorrelationKey { get; set; }
    public required string Title { get; set; }
    public AlertSeverity Severity { get; set; }
    public IncidentStatus Status { get; set; }
    public DateTime StartedAt { get; set; }
    public DateTime? ResolvedAt { get; set; }
    public List<Alert> Alerts { get; set; } = [];
}

/// <summary>Audit trail: alert lifecycle, device connectivity, simulation commands.</summary>
public class EventLogEntry
{
    public long Id { get; set; }
    public DateTime Timestamp { get; set; }
    public required string Category { get; set; }
    public required string EventType { get; set; }
    public string? DeviceId { get; set; }
    public AlertSeverity? Severity { get; set; }
    public required string Message { get; set; }
    public Guid? AlertId { get; set; }
}

/// <summary>Static metadata for the known site devices.</summary>
public static class DeviceCatalog
{
    private static readonly Dictionary<string, (string Name, string Location)> Known = new()
    {
        ["ups01"] = ("UPS 01 (20 kVA)", "Electrical room"),
        ["generator01"] = ("Diesel Generator 01", "Generator yard"),
        ["hvac01"] = ("CRAC Unit 01", "Server room"),
        ["panel01"] = ("Main Distribution Panel", "Electrical room"),
        ["camera01"] = ("IP Camera - Main Entrance", "Main entrance"),
        ["sensor01"] = ("Environmental Sensor - Cold Aisle", "Server room"),
    };

    public static IReadOnlyCollection<string> KnownDeviceIds => Known.Keys;

    public static (string Name, string? Location) Describe(string deviceId) =>
        Known.TryGetValue(deviceId, out var d) ? (d.Name, d.Location) : (deviceId, null);
}
