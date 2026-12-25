using System.Text.Json;
using System.Text.Json.Serialization;

namespace IndustrialMonitoring.Api.Messaging;

/// <summary>
/// Raw message received from the broker, queued for processing. QueuedAt is a Stopwatch timestamp used to
/// measure how long the message waited in the queue.
/// </summary>
public sealed record InboundMqttMessage(string Topic, byte[] Payload, bool Retain, bool Duplicate, DateTime ReceivedAt, long QueuedAt = 0);

/// <summary>Telemetry payload published by the IoT gateway.</summary>
public sealed class TelemetryMessage
{
    public int SchemaVersion { get; set; }
    public string? SiteId { get; set; }
    public string? DeviceId { get; set; }
    public string? DeviceType { get; set; }
    public string? GatewayId { get; set; }
    public string? SessionId { get; set; }
    public long Sequence { get; set; }
    public DateTimeOffset? Timestamp { get; set; }
    /// <summary>Duration of the Modbus read, measured by the gateway. Optional: older gateways do not send it.</summary>
    public double? PollDurationMs { get; set; }
    public Dictionary<string, JsonElement>? Metrics { get; set; }
    public Dictionary<string, string>? Units { get; set; }
}

/// <summary>Device communication status published by the gateway on transitions.</summary>
public sealed class DeviceStatusMessage
{
    public string? SiteId { get; set; }
    public string? GatewayId { get; set; }
    public string? DeviceId { get; set; }
    public string? Status { get; set; }
    public string? Reason { get; set; }
    public DateTimeOffset? Timestamp { get; set; }
}

/// <summary>Gateway availability (retained, with an MQTT Last Will "offline").</summary>
public sealed class GatewayAvailabilityMessage
{
    public string? SiteId { get; set; }
    public string? GatewayId { get; set; }
    public string? Status { get; set; }
    public DateTimeOffset? Timestamp { get; set; }
}

/// <summary>Command sent to a site's simulator or gateway (simulated equipment only).</summary>
public sealed record SimulationCommand(
    [property: JsonPropertyName("commandId")] string CommandId,
    [property: JsonPropertyName("siteId")] string SiteId,
    [property: JsonPropertyName("scenario")] string Scenario,
    [property: JsonPropertyName("deviceId")] string? DeviceId,
    [property: JsonPropertyName("issuedAt")] DateTime IssuedAt,
    [property: JsonPropertyName("source")] string Source);

public static class JsonDefaults
{
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web);
}
