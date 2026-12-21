using Stopwatch = System.Diagnostics.Stopwatch;
using System.Text.Json;
using System.Threading.Channels;
using IndustrialMonitoring.Api.Alerts;
using IndustrialMonitoring.Api.Data;
using IndustrialMonitoring.Api.Domain;
using IndustrialMonitoring.Api.Messaging;
using IndustrialMonitoring.Api.Monitoring;
using IndustrialMonitoring.Api.Options;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace IndustrialMonitoring.Api.Processing;

/// <summary>
/// Consumes MQTT messages from the in-process channel (single reader, so messages are
/// processed in arrival order) and routes them by topic:
///   industrial/{site}/{device}/telemetry      -> telemetry ingestion
///   industrial/{site}/{device}/status         -> gateway's device communication status
///   industrial/{site}/{gateway}/availability  -> gateway online/offline (LWT)
///   industrial/{site}/simulator/state         -> current simulation state
/// </summary>
public sealed class TelemetryIngestionService(
    Channel<InboundMqttMessage> channel,
    IServiceScopeFactory scopeFactory,
    DeviceStateStore store,
    SiteStatusStore site,
    AlertManager alerts,
    IOptionsMonitor<MonitoringOptions> monitoring,
    IOptions<MqttOptions> mqtt,
    TimeProvider clock,
    ILogger<TelemetryIngestionService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await foreach (var message in channel.Reader.ReadAllAsync(stoppingToken))
        {
            try
            {
                await ProcessAsync(message, stoppingToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // One bad message must never stop the pipeline.
                AppMetrics.TelemetryErrors.WithLabels("processing_failed").Inc();
                logger.LogError(ex, "Failed to process message on {Topic}", message.Topic);
            }
        }
    }

    public async Task ProcessAsync(InboundMqttMessage message, CancellationToken ct)
    {
        var parts = message.Topic.Split('/');
        if (parts.Length != 4 || parts[0] != "industrial" || parts[1] != mqtt.Value.SiteId)
        {
            AppMetrics.TelemetryErrors.WithLabels("unexpected_topic").Inc();
            return;
        }
        switch (parts[3])
        {
            case "telemetry": await ProcessTelemetryAsync(parts[2], message, ct); break;
            case "status": ProcessDeviceStatus(parts[2], message); break;
            case "availability": await ProcessGatewayAvailabilityAsync(parts[2], message, ct); break;
            case "state" when parts[2] == "simulator": ProcessSimulationState(message); break;
            default: AppMetrics.TelemetryErrors.WithLabels("unexpected_topic").Inc(); break;
        }
    }

    /// <summary>Returns null when valid, otherwise a bounded rejection reason (used as a metric label).</summary>
    public static string? Validate(TelemetryMessage m, string topicDeviceId, string siteId, DateTime now, MonitoringOptions o)
    {
        if (m.SchemaVersion != 1) return "unsupported_schema";
        if (string.IsNullOrWhiteSpace(m.DeviceId) || m.DeviceId != topicDeviceId) return "device_mismatch";
        if (m.SiteId != siteId) return "site_mismatch";
        if (string.IsNullOrWhiteSpace(m.DeviceType) || m.DeviceType.Length > 32) return "invalid_device_type";
        if (string.IsNullOrWhiteSpace(m.SessionId) || m.Sequence <= 0) return "invalid_sequence";
        if (m.Timestamp is null) return "missing_timestamp";
        if (m.Timestamp.Value.UtcDateTime > now.AddSeconds(o.MaxClockSkewSeconds)) return "future_timestamp";
        if (m.Metrics is null || m.Metrics.Count == 0 || m.Metrics.Count > 64) return "invalid_metrics";
        foreach (var value in m.Metrics.Values)
            if (value.ValueKind is not (JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False or JsonValueKind.String))
                return "invalid_metrics";
        return null;
    }

    private async Task ProcessTelemetryAsync(string topicDeviceId, InboundMqttMessage message, CancellationToken ct)
    {
        var started = Stopwatch.GetTimestamp();
        var options = monitoring.CurrentValue;
        var now = clock.GetUtcNow().UtcDateTime;

        if (message.Retain)
        {
            // Telemetry is never published retained; a retained copy is by definition old data.
            AppMetrics.TelemetryErrors.WithLabels("retained").Inc();
            return;
        }

        TelemetryMessage? m;
        try { m = JsonSerializer.Deserialize<TelemetryMessage>(message.Payload, JsonDefaults.Options); }
        catch (JsonException) { m = null; }
        if (m is null)
        {
            AppMetrics.TelemetryErrors.WithLabels("invalid_json").Inc();
            return;
        }
        if (Validate(m, topicDeviceId, mqtt.Value.SiteId, now, options) is { } reason)
        {
            AppMetrics.TelemetryErrors.WithLabels(reason).Inc();
            logger.LogWarning("Rejected telemetry on {Topic}: {Reason}", message.Topic, reason);
            return;
        }

        var timestamp = m.Timestamp!.Value.UtcDateTime;
        var state = store.GetOrAdd(m.DeviceId!, m.DeviceType!, m.SiteId!, now);
        bool isNewer, isLive, becameOnline;
        lock (state)
        {
            if (state.LastSessionId == m.SessionId && m.Sequence <= state.LastSequence)
            {
                AppMetrics.TelemetryDuplicates.Inc();
                return; // QoS 1 redelivery or out-of-order replay of something already stored
            }
            isNewer = state.LastSeenAt is null || timestamp > state.LastSeenAt;
            isLive = isNewer && now - timestamp <= TimeSpan.FromSeconds(options.MaxLiveMessageAgeSeconds);
            becameOnline = isLive && !state.Online;
        }

        var metricsJson = JsonSerializer.Serialize(m.Metrics);
        await using (var scope = scopeFactory.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.Telemetry.Add(new TelemetryRecord
            {
                DeviceId = m.DeviceId!, Timestamp = timestamp, ReceivedAt = message.ReceivedAt,
                SessionId = m.SessionId!, Sequence = m.Sequence, MetricsJson = metricsJson,
            });
            var device = await db.Devices.FindAsync([m.DeviceId!], ct);
            if (device is null)
            {
                device = new Device
                {
                    Id = m.DeviceId!, DeviceType = m.DeviceType!, SiteId = m.SiteId!,
                    DisplayName = state.DisplayName, Location = state.Location, FirstSeenAt = now,
                };
                db.Devices.Add(device);
            }
            device.LastSessionId = m.SessionId;
            device.LastSequence = m.Sequence;
            device.LastReceivedAt = message.ReceivedAt;
            device.MessageCount++;
            if (isNewer)
            {
                device.LastSeenAt = timestamp;
                device.LatestMetricsJson = metricsJson;
                device.UnitsJson = JsonSerializer.Serialize(m.Units ?? []);
            }
            if (becameOnline)
                db.Events.Add(new EventLogEntry
                {
                    Timestamp = now, Category = "Device", EventType = "DeviceOnline", DeviceId = m.DeviceId,
                    Message = $"{state.DisplayName} is online (receiving telemetry)",
                });
            try
            {
                await db.SaveChangesAsync(ct);
            }
            catch (DbUpdateException ex) when (ex.InnerException?.Message.Contains("UNIQUE", StringComparison.OrdinalIgnoreCase) == true)
            {
                AppMetrics.TelemetryDuplicates.Inc();
                return;
            }
        }

        lock (state)
        {
            state.LastSessionId = m.SessionId;
            state.LastSequence = m.Sequence;
            state.LastReceivedAt = message.ReceivedAt;
            state.MessageCount++;
            if (isNewer)
            {
                state.LastSeenAt = timestamp;
                state.Metrics = m.Metrics!;
                state.Units = m.Units ?? [];
            }
            if (isLive)
            {
                state.Online = true;
                state.CommunicationStatus = "online";
            }
        }

        AppMetrics.TelemetryMessages.WithLabels(m.DeviceType!).Inc();
        if (isLive)
        {
            if (becameOnline)
            {
                logger.LogInformation("Device {DeviceId} online", m.DeviceId);
                AppMetrics.SetOnline(state.DeviceId, state.DeviceType, true);
            }
            var snapshot = state.ToSnapshot();
            AppMetrics.RecordTelemetry(snapshot, timestamp);
            await alerts.EvaluateTelemetryAsync(snapshot, ct);
        }
        else
        {
            // Stored as history, but never used as live state or for alert evaluation.
            AppMetrics.TelemetryLate.Inc();
        }
        AppMetrics.IngestionDuration.Observe(Stopwatch.GetElapsedTime(started).TotalSeconds);
    }

    private void ProcessDeviceStatus(string deviceId, InboundMqttMessage message)
    {
        if (message.Retain) return;
        var status = Deserialize<DeviceStatusMessage>(message);
        if (status?.Status is not ("online" or "offline")) return;
        if (store.Find(deviceId) is { } state)
        {
            lock (state)
                state.CommunicationStatus = status.Status == "online" ? "online" : $"gateway reports offline: {status.Reason}";
        }
        logger.LogInformation("Gateway reports {DeviceId} {Status}: {Reason}", deviceId, status.Status, status.Reason);
    }

    private async Task ProcessGatewayAvailabilityAsync(string gatewayId, InboundMqttMessage message, CancellationToken ct)
    {
        var availability = Deserialize<GatewayAvailabilityMessage>(message);
        if (availability?.Status is not ("online" or "offline")) return;
        var online = availability.Status == "online";
        var changed = site.GatewayOnline != online;
        site.GatewayId = gatewayId;
        site.GatewayOnline = online;
        site.GatewayStatusAt = availability.Timestamp?.UtcDateTime;
        AppMetrics.GatewayOnline.WithLabels(gatewayId).Set(online ? 1 : 0);
        if (changed)
            logger.Log(online ? LogLevel.Information : LogLevel.Warning, "Gateway {GatewayId} is {Status}", gatewayId, availability.Status);
        // Raise immediately; the StaleDeviceMonitor re-evaluates every second so the recovery delay can elapse.
        await alerts.SetConditionAsync(gatewayId, AlertTypes.GatewayOffline, GatewayCondition(gatewayId, online), ct);
    }

    public static AlertCondition? GatewayCondition(string gatewayId, bool online) =>
        online ? null : new AlertCondition(AlertTypes.GatewayOffline, AlertSeverity.Critical,
            $"IoT gateway {gatewayId} is offline (shutdown or MQTT last will); no field data can be collected");

    private void ProcessSimulationState(InboundMqttMessage message)
    {
        try
        {
            using var doc = JsonDocument.Parse(message.Payload);
            site.SimulationState = doc.RootElement.Clone();
            site.SimulationStateReceivedAt = message.ReceivedAt;
        }
        catch (JsonException)
        {
            AppMetrics.TelemetryErrors.WithLabels("invalid_json").Inc();
        }
    }

    private static T? Deserialize<T>(InboundMqttMessage message) where T : class
    {
        try { return JsonSerializer.Deserialize<T>(message.Payload, JsonDefaults.Options); }
        catch (JsonException) { AppMetrics.TelemetryErrors.WithLabels("invalid_json").Inc(); return null; }
    }
}
