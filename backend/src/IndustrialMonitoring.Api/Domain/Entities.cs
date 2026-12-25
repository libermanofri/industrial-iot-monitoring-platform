using Microsoft.AspNetCore.Identity;

namespace IndustrialMonitoring.Api.Domain;

public enum AlertSeverity { Information = 0, Warning = 1, Critical = 2 }

public enum AlertStatus { Active, Acknowledged, Resolved }

public enum IncidentStatus { Open, Resolved }

/// <summary>A field device with its latest known state. Key: (SiteId, DeviceId).</summary>
public class Device
{
    public required string SiteId { get; set; }
    public required string DeviceId { get; set; }
    public required string DeviceType { get; set; }
    public required string DisplayName { get; set; }
    public string? Location { get; set; }
    public DateTime FirstSeenAt { get; set; }
    /// <summary>Source timestamp (gateway read time) of the newest telemetry.</summary>
    public DateTime? LastSeenAt { get; set; }
    public DateTime? LastReceivedAt { get; set; }
    /// <summary>Active gateway session. Replaced only by a session with newer measurements.</summary>
    public string? LastSessionId { get; set; }
    public long LastSequence { get; set; }
    public long MessageCount { get; set; }
    /// <summary>Last trusted value of every metric.</summary>
    public string LatestMetricsJson { get; set; } = "{}";
    /// <summary>Validity, last good time and rejection details per metric.</summary>
    public string MetricQualityJson { get; set; } = "{}";
    public string UnitsJson { get; set; } = "{}";

    // Cumulative data quality counters
    public long DuplicateCount { get; set; }
    public long LateCount { get; set; }
    public long InvalidMeasurementCount { get; set; }
    public long SequenceGapCount { get; set; }
    public long MissingSampleCount { get; set; }
    public long OutOfOrderSampleCount { get; set; }
    public DateTime? LastSequenceGapAt { get; set; }
}

/// <summary>One historical telemetry sample.</summary>
public class TelemetryRecord
{
    public long Id { get; set; }
    public required string SiteId { get; set; }
    public required string DeviceId { get; set; }
    public DateTime Timestamp { get; set; }
    public DateTime ReceivedAt { get; set; }
    public required string SessionId { get; set; }
    public long Sequence { get; set; }
    /// <summary>Validated measurements only.</summary>
    public required string MetricsJson { get; set; }
    /// <summary>Measurements that failed validation, with the reason; null when all were good.</summary>
    public string? RejectedMetricsJson { get; set; }
}

public class Alert
{
    public Guid Id { get; set; }
    public required string SiteId { get; set; }
    /// <summary>Device ID, or the gateway ID for gateway availability.</summary>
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
    /// <summary>MeasurementInvalid only: metrics that still have to prove a valid value, see <see cref="Alerts.MeasurementRecovery"/>.</summary>
    public string? PendingMetricsJson { get; set; }
    public double? Value { get; set; }
    public Guid? IncidentId { get; set; }
    public Incident? Incident { get; set; }

    public bool IsOpen => Status != AlertStatus.Resolved;
}

/// <summary>A group of correlated alerts of one site (e.g. one power failure causing several alerts).</summary>
public class Incident
{
    public Guid Id { get; set; }
    public required string SiteId { get; set; }
    /// <summary>Always starts with the site ID, so two sites can never share an incident.</summary>
    public required string CorrelationKey { get; set; }
    public required string Title { get; set; }
    public AlertSeverity Severity { get; set; }
    public IncidentStatus Status { get; set; }
    public DateTime StartedAt { get; set; }
    public DateTime? ResolvedAt { get; set; }
    public List<Alert> Alerts { get; set; } = [];
}

/// <summary>
/// Operational history: alert lifecycle, device connectivity, simulation, maintenance.
/// SiteId is null for platform-wide events, which only administrators can read.
/// </summary>
public class EventLogEntry
{
    public long Id { get; set; }
    public DateTime Timestamp { get; set; }
    public string? SiteId { get; set; }
    public required string Category { get; set; }
    public required string EventType { get; set; }
    public string? DeviceId { get; set; }
    public AlertSeverity? Severity { get; set; }
    public required string Message { get; set; }
    public Guid? AlertId { get; set; }
}

/// <summary>Planned work on one device. Active while EndedAt is null and ExpiresAt is in the future.</summary>
public class MaintenanceWindow
{
    public Guid Id { get; set; }
    public required string SiteId { get; set; }
    public required string DeviceId { get; set; }
    public DateTime StartedAt { get; set; }
    public DateTime ExpiresAt { get; set; }
    public required string Reason { get; set; }
    public required string StartedBy { get; set; }
    public DateTime? EndedAt { get; set; }
    /// <summary>User who ended it early; null when it expired.</summary>
    public string? EndedBy { get; set; }
}

/// <summary>Security history: who did what, and whether it was allowed. Never contains secrets.</summary>
public class AuditEntry
{
    public long Id { get; set; }
    public DateTime Timestamp { get; set; }
    public required string UserName { get; set; }
    public string? Role { get; set; }
    public string? SiteId { get; set; }
    public required string Action { get; set; }
    public string? Resource { get; set; }
    public required string Outcome { get; set; }
    public string? CommandId { get; set; }
}

/// <summary>Platform user. Access is limited to the rows in <see cref="Sites"/> unless AllSites is set.</summary>
public class ApplicationUser : IdentityUser
{
    public bool AllSites { get; set; }
    public List<UserSite> Sites { get; set; } = [];
}

public class UserSite
{
    public required string UserId { get; set; }
    public required string SiteId { get; set; }
}
