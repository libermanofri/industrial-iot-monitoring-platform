using System.Text.Json;
using System.Threading.Channels;
using IndustrialMonitoring.Api.Alerts;
using IndustrialMonitoring.Api.Data;
using IndustrialMonitoring.Api.Domain;
using IndustrialMonitoring.Api.Messaging;
using IndustrialMonitoring.Api.Monitoring;
using IndustrialMonitoring.Api.Options;
using IndustrialMonitoring.Api.Simulation;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Stopwatch = System.Diagnostics.Stopwatch;

namespace IndustrialMonitoring.Api.Processing;

/// <summary>
/// Consumes MQTT messages from the in-process channel (single reader, so messages are
/// processed in arrival order) and routes them by topic:
///   industrial/{site}/{device}/telemetry      -> telemetry ingestion
///   industrial/{site}/{device}/status         -> gateway's device communication status
///   industrial/{site}/{gateway}/availability  -> gateway online/offline (LWT)
///   industrial/{site}/{gateway}/state         -> active telemetry faults, command confirmations
///   industrial/{site}/simulator/state         -> current simulation state, command confirmations
/// Site, device and gateway must match the configured inventory; anything else is rejected.
/// </summary>
public sealed class TelemetryIngestionService(
    Channel<InboundMqttMessage> channel,
    IServiceScopeFactory scopeFactory,
    SiteInventory inventory,
    DeviceStateStore store,
    SiteStatusStore sites,
    AlertManager alerts,
    SimulationCommandTracker commands,
    TelemetryHealthTracker health,
    IOptionsMonitor<MonitoringOptions> monitoring,
    TimeProvider clock,
    ILogger<TelemetryIngestionService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await foreach (var message in channel.Reader.ReadAllAsync(stoppingToken))
        {
            var waited = Stopwatch.GetElapsedTime(message.QueuedAt);
            AppMetrics.QueueDepth.Set(channel.Reader.Count);
            AppMetrics.QueueWait.Observe(waited.TotalSeconds);
            health.QueueWaitMs.Add(Now(), waited.TotalMilliseconds);
            try
            {
                await ProcessAsync(message, stoppingToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // One bad message must never stop the pipeline.
                Reject(message.Topic.Split('/').ElementAtOrDefault(1), "processing_failed");
                logger.LogError(ex, "Failed to process message on {Topic}", message.Topic);
            }
        }
    }

    public async Task ProcessAsync(InboundMqttMessage message, CancellationToken ct)
    {
        var parts = message.Topic.Split('/');
        if (parts.Length != 4 || parts[0] != "industrial" || inventory.Find(parts[1]) is not { } site)
        {
            Reject(null, "unexpected_topic");
            return;
        }
        var source = parts[2];
        switch (parts[3])
        {
            case "telemetry": await ProcessTelemetryAsync(site, source, message, ct); break;
            case "status": ProcessDeviceStatus(site, source, message); break;
            case "availability" when source == site.GatewayId: ProcessGatewayAvailability(site, message); break;
            case "state" when source == site.GatewayId || source == "simulator": await ProcessStateAsync(site, source, message); break;
            case "availability" or "state": Reject(site.SiteId, "gateway_mismatch"); break;
            default: Reject(site.SiteId, "unexpected_topic"); break;
        }
    }

    /// <summary>
    /// Checks the message envelope. Returns null when valid, otherwise a bounded rejection reason
    /// (used as a metric label). Individual measurements are judged by <see cref="TelemetryQuality"/>.
    /// </summary>
    public static string? Validate(TelemetryMessage m, string topicDeviceId, Site site, DateTime now, MonitoringOptions o)
    {
        if (m.SchemaVersion != 1) return "unsupported_schema";
        if (m.SiteId != site.SiteId) return "site_mismatch";
        if (m.GatewayId != site.GatewayId) return "gateway_mismatch";
        if (string.IsNullOrWhiteSpace(m.DeviceId) || m.DeviceId != topicDeviceId) return "device_mismatch";
        if (DeviceCatalog.Find(m.DeviceId) is not { } entry) return "unknown_device";
        if (m.DeviceType != entry.DeviceType) return "invalid_device_type";
        if (string.IsNullOrWhiteSpace(m.SessionId) || m.SessionId.Length > 64 || m.Sequence <= 0) return "invalid_sequence";
        if (m.Timestamp is null) return "missing_timestamp";
        if (m.Timestamp.Value.UtcDateTime > now.AddSeconds(o.MaxClockSkewSeconds)) return "future_timestamp";
        if (m.Metrics is null || m.Metrics.Count == 0 || m.Metrics.Count > 64 || m.Units?.Count > 64) return "invalid_metrics";
        foreach (var value in m.Metrics.Values)
            if (value.ValueKind is not (JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False or JsonValueKind.String))
                return "invalid_metrics";
        return null;
    }

    private async Task ProcessTelemetryAsync(Site site, string topicDeviceId, InboundMqttMessage message, CancellationToken ct)
    {
        var started = Stopwatch.GetTimestamp();
        var options = monitoring.CurrentValue;
        var now = Now();

        if (message.Retain)
        {
            // Telemetry is never published retained; a retained copy is by definition old data.
            Reject(site.SiteId, "retained");
            return;
        }
        if (Deserialize<TelemetryMessage>(site, message) is not { } m) return;
        if (Validate(m, topicDeviceId, site, now, options) is { } reason)
        {
            Reject(site.SiteId, reason);
            logger.LogWarning("Rejected telemetry on {Topic}: {Reason}", message.Topic, reason);
            return;
        }

        var key = new DeviceKey(site.SiteId, m.DeviceId!);
        var state = store.Find(key)!; // Validate() guarantees an expected device
        var timestamp = m.Timestamp!.Value.UtcDateTime;
        RecordTransport(key, state.DeviceType, m, timestamp, message.ReceivedAt);

        // Only this service changes telemetry state and it runs single-threaded, so the values read
        // here cannot change before they are written back below. (The monitor only clears Online.)
        var (kind, skipped) = SequenceTracker.Observe(new(state.LastSessionId, state.LastSequence, state.LastSeenAt), m.SessionId!, m.Sequence, timestamp);
        // isNewer: becomes the last known state. isLive: additionally recent enough to describe the present.
        var isNewer = kind.Advances() && (state.LastSeenAt is null || timestamp > state.LastSeenAt);
        var isLive = isNewer && now - timestamp <= TimeSpan.FromSeconds(options.MaxLiveMessageAgeSeconds);
        var becameOnline = isLive && !state.Online;

        // Nothing was observed since the last live sample, so a recovery cannot have continued. Checked here as
        // well as in the monitor, which may not have run during the gap. Done before the sample is stored: if it
        // fails, the message fails too, and the next sample finds the same gap.
        if (isNewer && (!state.Online || now - state.LastLiveAt > TimeSpan.FromSeconds(options.StaleAfterSeconds)))
            await alerts.InterruptRecoveryAsync(key, ct);

        var (good, rejected) = TelemetryQuality.Assess(state.DeviceType, m.Metrics!);
        IReadOnlyDictionary<string, JsonElement> metrics = state.Metrics;
        IReadOnlyDictionary<string, MetricQuality> quality = state.Quality;
        if (isNewer)
        {
            // Only trusted values replace the latest state; a rejected one leaves the last good value in place.
            metrics = new Dictionary<string, JsonElement>(state.Metrics.Concat(good).GroupBy(p => p.Key).Select(g => g.Last()));
            quality = TelemetryQuality.Update(state.DeviceType, state.Quality, good, rejected, timestamp);
        }

        await using (var scope = scopeFactory.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            if (!kind.Advances() && await db.Telemetry.AnyAsync(t => t.SiteId == key.SiteId
                    && t.DeviceId == key.DeviceId && t.SessionId == m.SessionId && t.Sequence == m.Sequence, ct))
            {
                CountDuplicate(state); // the same logical measurement again: QoS 1 redelivery or a repeating gateway
                return;
            }

            var counters = state.Counters;
            counters = counters with
            {
                InvalidMeasurements = counters.InvalidMeasurements + rejected.Count,
                Late = counters.Late + (isLive ? 0 : 1),
                SequenceGaps = counters.SequenceGaps + (kind == SequenceKind.Gap ? 1 : 0),
                MissingSamples = counters.MissingSamples + skipped,
                // seen for the first time, but after a later sample; whether it was counted as missing before is not tracked
                OutOfOrderSamples = counters.OutOfOrderSamples + (kind == SequenceKind.NotNewer ? 1 : 0),
                LastSequenceGapAt = kind == SequenceKind.Gap ? now : counters.LastSequenceGapAt,
            };

            db.Telemetry.Add(new TelemetryRecord
            {
                SiteId = key.SiteId, DeviceId = key.DeviceId, Timestamp = timestamp, ReceivedAt = message.ReceivedAt,
                SessionId = m.SessionId!, Sequence = m.Sequence, MetricsJson = JsonSerializer.Serialize(good),
                RejectedMetricsJson = rejected.Count == 0 ? null : JsonSerializer.Serialize(rejected, JsonDefaults.Options),
            });
            var device = await db.Devices.FindAsync([key.SiteId, key.DeviceId], ct);
            if (device is null)
            {
                device = new Device
                {
                    SiteId = key.SiteId, DeviceId = key.DeviceId, DeviceType = state.DeviceType,
                    DisplayName = state.DisplayName, Location = state.Location, FirstSeenAt = now,
                };
                db.Devices.Add(device);
            }
            if (kind.Advances()) (device.LastSessionId, device.LastSequence) = (m.SessionId, m.Sequence);
            device.LastReceivedAt = message.ReceivedAt;
            device.MessageCount++;
            (device.DuplicateCount, device.LateCount, device.InvalidMeasurementCount) = (counters.Duplicates, counters.Late, counters.InvalidMeasurements);
            (device.SequenceGapCount, device.MissingSampleCount, device.OutOfOrderSampleCount) = (counters.SequenceGaps, counters.MissingSamples, counters.OutOfOrderSamples);
            device.LastSequenceGapAt = counters.LastSequenceGapAt;
            if (isNewer)
            {
                device.LastSeenAt = timestamp;
                device.LatestMetricsJson = JsonSerializer.Serialize(metrics);
                device.MetricQualityJson = JsonSerializer.Serialize(quality);
                device.UnitsJson = JsonSerializer.Serialize(m.Units ?? []);
            }
            if (becameOnline)
                db.Events.Add(new EventLogEntry
                {
                    Timestamp = now, SiteId = key.SiteId, Category = "Device", EventType = "DeviceOnline", DeviceId = key.DeviceId,
                    Message = $"{state.DisplayName} is online (receiving telemetry)",
                });
            if (kind == SequenceKind.Gap)
                db.Events.Add(new EventLogEntry
                {
                    Timestamp = now, SiteId = key.SiteId, Category = "Telemetry", EventType = "SequenceGap", DeviceId = key.DeviceId,
                    Severity = AlertSeverity.Information,
                    Message = $"{skipped} sample(s) missing before sequence {m.Sequence} (they may still arrive late)",
                });

            var writeStarted = Stopwatch.GetTimestamp();
            try
            {
                await db.SaveChangesAsync(ct);
            }
            catch (DbUpdateException ex) when (ex.InnerException?.Message.Contains("UNIQUE", StringComparison.OrdinalIgnoreCase) == true)
            {
                CountDuplicate(state);
                return;
            }
            var writeTime = Stopwatch.GetElapsedTime(writeStarted);
            AppMetrics.DatabaseWrite.Observe(writeTime.TotalSeconds);
            health.DatabaseWriteMs.Add(now, writeTime.TotalMilliseconds);

            // Stored successfully: publish the new state to readers in one step.
            lock (state)
            {
                state.Counters = counters;
                if (kind.Advances()) (state.LastSessionId, state.LastSequence) = (m.SessionId, m.Sequence);
                state.FirstSeenAt ??= now;
                state.LastReceivedAt = message.ReceivedAt;
                state.MessageCount++;
                if (isNewer)
                {
                    state.LastSeenAt = timestamp;
                    state.Metrics = metrics;
                    state.Quality = quality;
                    state.Units = m.Units ?? [];
                }
                if (isLive)
                {
                    state.Online = true;
                    state.LastLiveAt = timestamp;
                    state.CommunicationStatus = "online";
                }
            }
        }

        AppMetrics.TelemetryMessages.WithLabels(key.SiteId, state.DeviceType).Inc();
        foreach (var r in rejected.Values) AppMetrics.InvalidMeasurements.WithLabels(key.SiteId, key.DeviceId, r.Reason).Inc();
        if (kind == SequenceKind.Gap)
        {
            AppMetrics.SequenceGaps.WithLabels(key.SiteId, key.DeviceId).Inc();
            AppMetrics.MissingSamples.WithLabels(key.SiteId, key.DeviceId).Inc(skipped);
        }

        if (isLive)
        {
            if (becameOnline)
            {
                logger.LogInformation("Device {Device} online", key);
                AppMetrics.SetOnline(key, state.DeviceType, true);
            }
            // Alert rules see only the trusted values of this sample. A rule whose input is invalid or
            // missing is skipped, so a broken sensor can neither raise nor resolve an equipment alert.
            var snapshot = new DeviceSnapshot(key, state.DeviceType, good) { Rejected = rejected };
            AppMetrics.RecordTelemetry(snapshot, timestamp);
            await alerts.EvaluateTelemetryAsync(snapshot, ct);
        }
        else
        {
            // Stored as history, but never used as live state or for alert evaluation.
            AppMetrics.TelemetryLate.WithLabels(key.SiteId).Inc();
        }
        var elapsed = Stopwatch.GetElapsedTime(started);
        AppMetrics.IngestionDuration.Observe(elapsed.TotalSeconds);
        health.ProcessingMs.Add(now, elapsed.TotalMilliseconds);
    }

    private void CountDuplicate(DeviceState state)
    {
        lock (state) state.Counters = state.Counters with { Duplicates = state.Counters.Duplicates + 1 }; // persisted with the next sample
        AppMetrics.TelemetryDuplicates.WithLabels(state.Key.SiteId).Inc();
    }

    /// <summary>Poll duration (measured by the gateway) and sample age when the backend received it.</summary>
    private void RecordTransport(DeviceKey key, string deviceType, TelemetryMessage m, DateTime timestamp, DateTime receivedAt)
    {
        var windows = health.For(key);
        // Two clocks are involved: a gateway clock running ahead would give a negative age, reported as 0.
        var age = Math.Max(0, (receivedAt - timestamp).TotalSeconds);
        AppMetrics.SampleAge.WithLabels(key.SiteId).Observe(age);
        windows.SampleAgeMs.Add(receivedAt, age * 1000);
        if (m.PollDurationMs is >= 0 and <= 60_000)
        {
            AppMetrics.PollDuration.WithLabels(key.SiteId, deviceType).Observe(m.PollDurationMs.Value / 1000);
            windows.PollMs.Add(receivedAt, m.PollDurationMs.Value);
        }
    }

    private void ProcessDeviceStatus(Site site, string deviceId, InboundMqttMessage message)
    {
        if (message.Retain) return;
        if (Deserialize<DeviceStatusMessage>(site, message) is not { } status) return;
        if (status.SiteId != site.SiteId || status.GatewayId != site.GatewayId || status.DeviceId != deviceId
            || store.Find(new DeviceKey(site.SiteId, deviceId)) is not { } state)
        {
            Reject(site.SiteId, "device_mismatch");
            return;
        }
        if (status.Status is not ("online" or "offline")) return;
        var reason = status.Reason is { Length: > 200 } ? status.Reason[..200] : status.Reason;
        lock (state)
            state.CommunicationStatus = status.Status == "online" ? "online" : $"gateway reports offline: {reason}";
        logger.LogInformation("Gateway reports {Device} {Status}: {Reason}", state.Key, status.Status, reason);
    }

    /// <summary>
    /// Only records the status. The StaleDeviceMonitor is the single place that raises and resolves the alert:
    /// with two owners, a gateway that returned between two monitor ticks left its alert open forever.
    /// </summary>
    private void ProcessGatewayAvailability(Site site, InboundMqttMessage message)
    {
        if (Deserialize<GatewayAvailabilityMessage>(site, message) is not { } availability) return;
        if (availability.SiteId != site.SiteId || availability.GatewayId != site.GatewayId)
        {
            Reject(site.SiteId, "gateway_mismatch");
            return;
        }
        if (availability.Status is not ("online" or "offline")) return;
        var online = availability.Status == "online";
        var changed = sites.For(site.SiteId).GatewayOnline != online;
        sites.Update(site.SiteId, s => s with { GatewayOnline = online, GatewayChangedAt = changed ? Now() : s.GatewayChangedAt });
        AppMetrics.GatewayOnline.WithLabels(site.SiteId, site.GatewayId).Set(online ? 1 : 0);
        if (changed)
            logger.Log(online ? LogLevel.Information : LogLevel.Warning, "Gateway {SiteId}/{GatewayId} is {Status}", site.SiteId, site.GatewayId, availability.Status);
    }

    private async Task ProcessStateAsync(Site site, string source, InboundMqttMessage message)
    {
        if (message.Payload.Length > 65_536 || Deserialize<JsonElement?>(site, message) is not { ValueKind: JsonValueKind.Object } state) return;
        if (!state.TryGetProperty("siteId", out var siteId) || siteId.ValueKind != JsonValueKind.String || siteId.GetString() != site.SiteId)
        {
            Reject(site.SiteId, "site_mismatch");
            return;
        }
        // The gateway names itself in its state. A simulator has no ID of its own: topic and site identify it.
        if (source == site.GatewayId
            && (!state.TryGetProperty("gatewayId", out var gatewayId) || gatewayId.ValueKind != JsonValueKind.String || gatewayId.GetString() != site.GatewayId))
        {
            Reject(site.SiteId, "gateway_mismatch");
            return;
        }
        sites.Update(site.SiteId, s => source == "simulator"
            ? s with { SimulatorState = state, SimulatorStateAt = message.ReceivedAt }
            : s with { GatewayState = state, GatewayStateAt = message.ReceivedAt });
        await commands.ConfirmAsync(site.SiteId, source, state);
    }

    private DateTime Now() => clock.GetUtcNow().UtcDateTime;

    private void Reject(string? siteId, string reason) =>
        AppMetrics.TelemetryErrors.WithLabels(inventory.Find(siteId)?.SiteId ?? "unknown", reason).Inc();

    private T? Deserialize<T>(Site site, InboundMqttMessage message)
    {
        try { return JsonSerializer.Deserialize<T>(message.Payload, JsonDefaults.Options); }
        catch (JsonException) { Reject(site.SiteId, "invalid_json"); return default; }
    }
}
