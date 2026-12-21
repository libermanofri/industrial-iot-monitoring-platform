using System.Text.Json;
using IndustrialMonitoring.Api.Domain;

namespace IndustrialMonitoring.Api.Contracts;

public sealed record PagedResult<T>(IReadOnlyList<T> Items, int Page, int PageSize, int TotalCount);

/// <summary>
/// Device with its latest known values. When <c>Online</c> is false the metrics are the
/// last known values (<c>MetricsAreLive</c> = false) and must not be shown as current.
/// </summary>
public sealed record DeviceDto(
    string Id, string DeviceType, string DisplayName, string? Location, string SiteId,
    string Status, bool Online, string? CommunicationStatus,
    DateTime? LastSeenAt, double? SecondsSinceLastSeen, DateTime FirstSeenAt, long MessageCount,
    int OpenAlerts, AlertSeverity? HighestOpenSeverity,
    bool MetricsAreLive, IReadOnlyDictionary<string, JsonElement> Metrics, IReadOnlyDictionary<string, string> Units);

public sealed record TelemetryPointDto(DateTime Timestamp, long Sequence, JsonElement Metrics);

public sealed record TelemetryHistoryDto(string DeviceId, DateTime From, DateTime To, int Count, bool Truncated, IReadOnlyList<TelemetryPointDto> Points);

public sealed record AlertDto(
    Guid Id, string DeviceId, string DeviceName, string AlertType, AlertSeverity Severity, AlertSeverity PeakSeverity,
    AlertStatus Status, string Description, double? Value, DateTime TriggeredAt, DateTime? AcknowledgedAt,
    string? AcknowledgedBy, DateTime? ResolvedAt, double DurationSeconds, Guid? IncidentId)
{
    public static AlertDto From(Alert a, DateTime now) => new(
        a.Id, a.DeviceId, DeviceCatalog.Describe(a.DeviceId).Name, a.AlertType, a.Severity, a.PeakSeverity, a.Status,
        a.Description, a.Value, a.TriggeredAt, a.AcknowledgedAt, a.AcknowledgedBy, a.ResolvedAt,
        Math.Round(((a.ResolvedAt ?? now) - a.TriggeredAt).TotalSeconds, 1), a.IncidentId);
}

public sealed record IncidentDto(
    Guid Id, string Title, AlertSeverity Severity, IncidentStatus Status, DateTime StartedAt, DateTime? ResolvedAt,
    double DurationSeconds, int AlertCount, int OpenAlertCount, IReadOnlyList<string> Devices, IReadOnlyList<AlertDto> Alerts)
{
    public static IncidentDto From(Incident i, DateTime now) => new(
        i.Id, i.Title, i.Severity, i.Status, i.StartedAt, i.ResolvedAt,
        Math.Round(((i.ResolvedAt ?? now) - i.StartedAt).TotalSeconds, 1), i.Alerts.Count,
        i.Alerts.Count(a => a.IsOpen), i.Alerts.Select(a => a.DeviceId).Distinct().Order().ToList(),
        i.Alerts.OrderBy(a => a.TriggeredAt).Select(a => AlertDto.From(a, now)).ToList());
}

public sealed record AcknowledgeRequest(string? AcknowledgedBy);

public sealed record SimulationCommandResponse(string CommandId, string Scenario, string? DeviceId, DateTime IssuedAt, string Message);

public sealed record OverviewDto(
    string SiteId, DateTime GeneratedAt, bool MqttConnected, bool? GatewayOnline,
    DeviceCountsDto Devices, AlertCountsDto Alerts, PowerOverviewDto Power, EnvironmentOverviewDto Environment,
    JsonElement? Simulation, IReadOnlyList<IncidentDto> RecentIncidents);

public sealed record DeviceCountsDto(int Total, int Online, int Offline);

public sealed record AlertCountsDto(int Open, int Active, int Acknowledged, int Critical, int Warning, int Information);

/// <summary>Power status; null values mean the source device is offline (unknown, not zero).</summary>
public sealed record PowerOverviewDto(
    string Source, bool? MainsAvailable, double? UpsBatteryPercentage, bool? UpsOnBattery, double? UpsRuntimeMinutes,
    double? UpsLoadPercentage, string? GeneratorState, double? GeneratorFuelPercentage, double? PowerConsumptionWatts,
    double? PanelVoltage);

public sealed record EnvironmentOverviewDto(
    double? RoomTemperature, double? ColdAisleTemperature, double? Humidity, bool? CoolingActive, double? Setpoint);
