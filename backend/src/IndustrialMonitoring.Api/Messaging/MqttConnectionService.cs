using System.Buffers;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using IndustrialMonitoring.Api.Monitoring;
using IndustrialMonitoring.Api.Options;
using IndustrialMonitoring.Api.Processing;
using Microsoft.Extensions.Options;
using MQTTnet;
using MQTTnet.Formatter;
using MQTTnet.Protocol;

namespace IndustrialMonitoring.Api.Messaging;

public interface IMqttPublisher
{
    bool IsConnected { get; }
    Task PublishJsonAsync<T>(string topic, T payload, CancellationToken ct);
}

/// <summary>
/// Owns the single MQTT connection of the backend.
/// * Supervises the connection and reconnects with exponential backoff (1 s .. 30 s).
/// * Uses an MQTT 5 persistent session (clean start = false) so the broker queues QoS 1
///   telemetry while the backend restarts; late messages are handled by the ingestion rules.
/// * Received messages are written to a bounded channel. Awaiting the write applies
///   backpressure: the PUBACK is only sent once the message has been queued.
/// </summary>
public sealed class MqttConnectionService(
    IOptions<MqttOptions> options,
    Channel<InboundMqttMessage> channel,
    SiteStatusStore site,
    TimeProvider clock,
    ILogger<MqttConnectionService> logger) : BackgroundService, IMqttPublisher
{
    private readonly MqttOptions _options = options.Value;
    private readonly IMqttClient _client = new MqttClientFactory().CreateMqttClient();

    public bool IsConnected => _client.IsConnected;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _client.ApplicationMessageReceivedAsync += OnMessageAsync;
        _client.DisconnectedAsync += e =>
        {
            if (site.MqttConnected)
                logger.LogWarning("MQTT disconnected: {Reason}", e.ReasonString ?? e.Reason.ToString());
            site.MqttConnected = false;
            site.MqttConnectedSince = null;
            AppMetrics.MqttConnected.Set(0);
            return Task.CompletedTask;
        };

        var delay = TimeSpan.FromSeconds(1);
        while (!stoppingToken.IsCancellationRequested)
        {
            if (!_client.IsConnected)
            {
                try
                {
                    await ConnectAndSubscribeAsync(stoppingToken);
                    delay = TimeSpan.FromSeconds(1);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.LogWarning("MQTT connection to {Host}:{Port} failed ({Error}); retrying in {Delay}s",
                        _options.Host, _options.Port, ex.Message, delay.TotalSeconds);
                    await Task.Delay(delay, stoppingToken);
                    delay = TimeSpan.FromSeconds(Math.Min(delay.TotalSeconds * 2, _options.MaxReconnectDelaySeconds));
                    continue;
                }
            }
            await Task.Delay(TimeSpan.FromSeconds(1), stoppingToken);
        }
    }

    private async Task ConnectAndSubscribeAsync(CancellationToken ct)
    {
        var password = _options.Password;
        if (!string.IsNullOrEmpty(_options.PasswordFile) && File.Exists(_options.PasswordFile))
            password = (await File.ReadAllTextAsync(_options.PasswordFile, ct)).Trim();

        var connectOptions = new MqttClientOptionsBuilder()
            .WithTcpServer(_options.Host, _options.Port)
            .WithProtocolVersion(MqttProtocolVersion.V500)
            .WithClientId($"{_options.ClientId}-{_options.SiteId}")
            .WithCredentials(_options.Username, password)
            .WithCleanStart(false)
            .WithSessionExpiryInterval(_options.SessionExpirySeconds)
            .WithKeepAlivePeriod(TimeSpan.FromSeconds(15))
            .WithTimeout(TimeSpan.FromSeconds(5))
            .Build();

        var result = await _client.ConnectAsync(connectOptions, ct);
        if (result.ResultCode != MqttClientConnectResultCode.Success)
            throw new InvalidOperationException($"broker refused connection: {result.ResultCode}");

        var site_ = _options.SiteId;
        var subscribe = new MqttClientSubscribeOptionsBuilder()
            .WithTopicFilter($"industrial/{site_}/+/telemetry", MqttQualityOfServiceLevel.AtLeastOnce)
            .WithTopicFilter($"industrial/{site_}/+/status", MqttQualityOfServiceLevel.AtLeastOnce)
            .WithTopicFilter($"industrial/{site_}/+/availability", MqttQualityOfServiceLevel.AtLeastOnce)
            .WithTopicFilter($"industrial/{site_}/simulator/state", MqttQualityOfServiceLevel.AtLeastOnce)
            .Build();
        await _client.SubscribeAsync(subscribe, ct);

        site.MqttConnected = true;
        site.MqttConnectedSince = clock.GetUtcNow().UtcDateTime;
        AppMetrics.MqttConnected.Set(1);
        AppMetrics.MqttReconnects.Inc();
        logger.LogInformation("MQTT connected to {Host}:{Port} (session present: {SessionPresent}), subscribed to industrial/{Site}/#",
            _options.Host, _options.Port, result.IsSessionPresent, site_);
    }

    private async Task OnMessageAsync(MqttApplicationMessageReceivedEventArgs e)
    {
        var msg = e.ApplicationMessage;
        var inbound = new InboundMqttMessage(msg.Topic, msg.Payload.ToArray(), msg.Retain, msg.Dup, clock.GetUtcNow().UtcDateTime);
        await channel.Writer.WriteAsync(inbound);
    }

    public async Task PublishJsonAsync<T>(string topic, T payload, CancellationToken ct)
    {
        if (!_client.IsConnected)
            throw new InvalidOperationException("MQTT broker is not connected");
        var message = new MqttApplicationMessageBuilder()
            .WithTopic(topic)
            .WithPayload(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(payload, JsonDefaults.Options)))
            .WithContentType("application/json")
            .WithQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce)
            .WithRetainFlag(false)
            .Build();
        var result = await _client.PublishAsync(message, ct);
        if (!result.IsSuccess)
            throw new InvalidOperationException($"publish failed: {result.ReasonCode}");
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken);
        if (_client.IsConnected)
            await _client.DisconnectAsync(new MqttClientDisconnectOptionsBuilder().Build(), cancellationToken);
        _client.Dispose();
    }
}
