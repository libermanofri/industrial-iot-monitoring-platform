using System.Text.Json;
using IndustrialMonitoring.Api.Domain;
using IndustrialMonitoring.Api.Processing;
using IndustrialMonitoring.Api.Sites;

namespace IndustrialMonitoring.Api.Contracts;

public sealed record PagedResult<T>(IReadOnlyList<T> Items, int Page, int PageSize, int TotalCount);

// ---- sites and fleet

public sealed record SiteDto(string SiteId, string Name, string GatewayId);

/// <summary>Totals over the sites the current user may see. No other site influences any number.</summary>
public sealed record FleetOverviewDto(DateTime GeneratedAt, FleetTotalsDto Totals, IReadOnlyList<SiteCardDto> Sites);

public sealed record FleetTotalsDto(
    int Sites, int HealthySites, int WarningSites, int CriticalSites, int OfflineSites, int UnknownSites,
    int Devices, int OnlineDevices, int OfflineDevices, int OpenAlerts, int CriticalAlerts);

public sealed record SiteCardDto(
    string SiteId, string Name, string GatewayId, SiteHealth Health, string HealthReason, bool? GatewayOnline,
    DeviceCountsDto Devices, string PowerSource, double? UpsBatteryPercentage, double? RoomTemperature,
    int OpenAlerts, int CriticalAlerts, DateTime? LastTelemetryAt);

public sealed record OverviewDto(
    string SiteId, string SiteName, SiteHealth Health, string HealthReason, DateTime GeneratedAt,
    bool MqttConnected, string GatewayId, bool? GatewayOnline, DateTime? LastTelemetryAt,
    DeviceCountsDto Devices, AlertCountsDto Alerts, PowerOverviewDto Power, EnvironmentOverviewDto Environment,
    IReadOnlyList<IncidentDto> RecentIncidents);

public sealed record DeviceCountsDto(int Total, int Online, int Offline, int InMaintenance, int WithInvalidReadings);

public sealed record AlertCountsDto(int Open, int Active, int Acknowledged, int Critical, int Warning, int Information);

/// <summary>Power status; null values mean there is no live, valid reading (unknown, not zero).</summary>
public sealed record PowerOverviewDto(
    string Source, bool? MainsAvailable, double? UpsBatteryPercentage, bool? UpsOnBattery, double? UpsRuntimeMinutes,
    double? UpsLoadPercentage, string? GeneratorState, double? GeneratorFuelPercentage, double? PowerConsumptionWatts,
    double? PanelVoltage);

public sealed record EnvironmentOverviewDto(
    double? RoomTemperature, double? ColdAisleTemperature, double? Humidity, bool? CoolingActive, double? Setpoint);

// ---- devices and telemetry

/// <summary>
/// Device with its last trusted values. Two independent questions are answered per device and metric:
/// <c>MetricsAreLive</c> / <c>Freshness</c> (is the data recent?) and <c>Quality</c> (is the value valid?).
/// </summary>
public sealed record DeviceDto(
    string SiteId, string DeviceId, string DeviceType, string DisplayName, string? Location,
    string Status, bool Online, string Freshness, string? CommunicationStatus,
    DateTime? LastSeenAt, double? SecondsSinceLastSeen, DateTime? FirstSeenAt, long MessageCount,
    int OpenAlerts, AlertSeverity? HighestOpenSeverity,
    bool MetricsAreLive, IReadOnlyDictionary<string, JsonElement> Metrics, IReadOnlyDictionary<string, MetricQuality> Quality,
    IReadOnlyDictionary<string, string> Units, MaintenanceDto? Maintenance);

/// <summary>One stored sample. Metrics holds validated values; Rejected holds values that failed validation with the reason, or null.</summary>
public sealed record TelemetryPointDto(DateTime Timestamp, DateTime ReceivedAt, string SessionId, long Sequence, JsonElement Metrics, JsonElement? Rejected);

public sealed record TelemetryHistoryDto(string SiteId, string DeviceId, DateTime From, DateTime To, int Count, bool Truncated, IReadOnlyList<TelemetryPointDto> Points);

/// <summary>Durations and rates cover the last 60 s, counters the whole lifetime of the database.</summary>
public sealed record TelemetryHealthDto(
    string SiteId, DateTime GeneratedAt, int WindowSeconds, double MessagesPerSecond, bool? GatewayOnline,
    int DevicesOnline, int DevicesTotal, IReadOnlyList<DeviceTelemetryHealthDto> Devices);

public sealed record DeviceTelemetryHealthDto(
    string DeviceId, string DisplayName, bool Online, string Freshness, DateTime? LastSeenAt, double MessagesPerSecond,
    WindowStats PollDurationMs, WindowStats SampleAgeMs, IReadOnlyList<string> InvalidMetrics, long MessageCount, QualityCounters Counters);

// ---- maintenance

public sealed record MaintenanceDto(
    Guid Id, string DeviceId, DateTime StartedAt, DateTime ExpiresAt, double RemainingSeconds, string Reason, string StartedBy,
    DateTime? EndedAt, string? EndedBy)
{
    public static MaintenanceDto From(MaintenanceWindow m, DateTime now) => new(m.Id, m.DeviceId, m.StartedAt, m.ExpiresAt,
        m.EndedAt is null ? Math.Max(0, Math.Round((m.ExpiresAt - now).TotalSeconds)) : 0, m.Reason, m.StartedBy, m.EndedAt, m.EndedBy);
}

public sealed record StartMaintenanceRequest(int DurationMinutes, string? Reason);

// ---- alerts and incidents

public sealed record AlertDto(
    Guid Id, string SiteId, string DeviceId, string DeviceName, string AlertType, AlertSeverity Severity, AlertSeverity PeakSeverity,
    AlertStatus Status, string Description, double? Value, DateTime TriggeredAt, DateTime? AcknowledgedAt,
    string? AcknowledgedBy, DateTime? ResolvedAt, double DurationSeconds, Guid? IncidentId)
{
    public static AlertDto From(Alert a, DateTime now) => new(
        a.Id, a.SiteId, a.DeviceId, DeviceCatalog.DisplayName(a.DeviceId), a.AlertType, a.Severity, a.PeakSeverity, a.Status,
        a.Description, a.Value, a.TriggeredAt, a.AcknowledgedAt, a.AcknowledgedBy, a.ResolvedAt,
        Math.Round(((a.ResolvedAt ?? now) - a.TriggeredAt).TotalSeconds, 1), a.IncidentId);
}

public sealed record IncidentDto(
    Guid Id, string SiteId, string Title, AlertSeverity Severity, IncidentStatus Status, DateTime StartedAt, DateTime? ResolvedAt,
    double DurationSeconds, int AlertCount, int OpenAlertCount, IReadOnlyList<string> Devices, IReadOnlyList<AlertDto> Alerts)
{
    public static IncidentDto From(Incident i, DateTime now) => new(
        i.Id, i.SiteId, i.Title, i.Severity, i.Status, i.StartedAt, i.ResolvedAt,
        Math.Round(((i.ResolvedAt ?? now) - i.StartedAt).TotalSeconds, 1), i.Alerts.Count,
        i.Alerts.Count(a => a.IsOpen), i.Alerts.Select(a => a.DeviceId).Distinct().Order().ToList(),
        i.Alerts.OrderBy(a => a.TriggeredAt).Select(a => AlertDto.From(a, now)).ToList());
}

// ---- simulation

/// <summary>202 response: the command was sent. Query the command status for the confirmation.</summary>
public sealed record SimulationCommandResponse(string CommandId, string SiteId, string Scenario, string? DeviceId, DateTime IssuedAt, string Message);

public sealed record SimulationCommandStatusDto(string CommandId, string Scenario, string? DeviceId, DateTime IssuedAt, string Status);

/// <summary>Last state reported by the site's simulator and gateway over MQTT; null until the first report.</summary>
public sealed record SimulationStateDto(JsonElement? Simulator, DateTime? SimulatorReportedAt, JsonElement? Gateway, DateTime? GatewayReportedAt);

// ---- authentication

public sealed record LoginRequest(string? UserName, string? Password);

/// <summary>The signed-in user; Sites lists the sites the user can open.</summary>
public sealed record CurrentUserDto(string UserName, string Role, bool CanOperate, bool IsAdmin, IReadOnlyList<SiteDto> Sites);

public sealed record AntiforgeryTokenDto(string Token, string HeaderName);

// ---- administration

/// <summary>Platform-wide pipeline status, administrators only.</summary>
public sealed record InfrastructureStatusDto(
    DateTime GeneratedAt, bool MqttConnected, DateTime? MqttConnectedSince, int QueueDepth, int WindowSeconds,
    WindowStats QueueWaitMs, WindowStats ProcessingMs, WindowStats DatabaseWriteMs);
