using System.Buffers;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using IndustrialMonitoring.Api.Domain;
using IndustrialMonitoring.Api.Monitoring;
using IndustrialMonitoring.Api.Options;
using IndustrialMonitoring.Api.Processing;
using Microsoft.Extensions.Options;
using MQTTnet;
using MQTTnet.Formatter;
using MQTTnet.Protocol;
using Stopwatch = System.Diagnostics.Stopwatch;

namespace IndustrialMonitoring.Api.Messaging;

public interface IMqttPublisher
{
    /// <summary>Connected, and every required subscription is active.</summary>
    bool IsConnected { get; }
    Task PublishJsonAsync<T>(string topic, T payload, CancellationToken ct);
}

/// <summary>
/// Owns the single MQTT connection of the backend, which serves all sites.
/// * TLS only: the broker certificate must chain to the local CA and match the broker host name.
/// * Supervises connection and subscriptions, and retries with exponential backoff (1 s .. 30 s).
/// * Ready means more than connected: the broker must have granted every required subscription. Until then
///   <see cref="SiteStatusStore.Broker"/> stays disconnected. Readiness check, site health and the
///   Prometheus gauge all follow that one value. If only subscriptions fail, the open connection is
///   kept and only the missing ones are requested again.
/// * Uses an MQTT 5 persistent session (clean start = false) so the broker queues QoS 1
///   telemetry while the backend restarts; late messages are handled by the ingestion rules.
/// * Received messages are written to a bounded channel. Awaiting the write applies
///   backpressure: the PUBACK is only sent once the message has been queued.
/// </summary>
public sealed class MqttConnectionService(
    IOptions<MqttOptions> options,
    Channel<InboundMqttMessage> channel,
    SiteInventory inventory,
    SiteStatusStore sites,
    TimeProvider clock,
    ILogger<MqttConnectionService> logger,
    IMqttClient? client = null) : BackgroundService, IMqttPublisher
{
    private readonly MqttOptions _options = options.Value;
    private readonly IMqttClient _client = client ?? new MqttClientFactory().CreateMqttClient(); // replaced in tests only
    private readonly HashSet<string> _granted = []; // subscriptions confirmed on the current connection

    /// <summary>Exact topics per configured site, matching the broker ACL.</summary>
    internal IReadOnlyList<string> RequiredTopics { get; } =
    [
        .. from site in inventory.All
           from topic in new[] { "+/telemetry", "+/status", $"{site.GatewayId}/availability", $"{site.GatewayId}/state", "simulator/state" }
           select $"industrial/{site.SiteId}/{topic}",
    ];

    public bool IsConnected => sites.Broker.Connected && _client.IsConnected;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _client.ApplicationMessageReceivedAsync += OnMessageAsync;
        _client.DisconnectedAsync += e =>
        {
            if (sites.Broker.Connected)
                logger.LogWarning("MQTT disconnected: {Reason}", e.ReasonString ?? e.Reason.ToString());
            SetNotReady();
            return Task.CompletedTask;
        };

        var delay = TimeSpan.FromSeconds(1);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await EnsureReadyAsync(stoppingToken);
                delay = TimeSpan.FromSeconds(1);
            }
            // The library reports its own timeouts as cancellation too: only a requested stop may end the loop.
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                SetNotReady();
                logger.LogWarning("MQTT connection to {Host}:{Port} failed ({Error}); retrying in {Delay}s",
                    _options.Host, _options.Port, ex.Message, delay.TotalSeconds);
                await Task.Delay(delay, stoppingToken);
                delay = TimeSpan.FromSeconds(Math.Min(delay.TotalSeconds * 2, _options.MaxReconnectDelaySeconds));
                continue;
            }
            await Task.Delay(TimeSpan.FromSeconds(1), stoppingToken);
        }
    }

    /// <summary>One supervision step: does whatever is missing, nothing when the link is ready. Throws when it cannot be made ready.</summary>
    internal async Task EnsureReadyAsync(CancellationToken ct)
    {
        if (IsConnected) return;
        var sessionPresent = false;
        if (!_client.IsConnected)
        {
            SetNotReady();
            _granted.Clear();
            sessionPresent = await ConnectAsync(ct);
        }
        await SubscribeMissingAsync(ct);

        sites.Broker = new BrokerLink(true, clock.GetUtcNow().UtcDateTime);
        AppMetrics.MqttConnected.Set(1);
        if (!_client.IsConnected) // lost between the acknowledgement and the lines above
        {
            SetNotReady();
            throw new InvalidOperationException("connection lost while subscribing");
        }
        AppMetrics.MqttReconnects.Inc();
        logger.LogInformation("MQTT connected to {Host}:{Port} over TLS (session present: {SessionPresent}), {Count} subscriptions active for {Sites} sites",
            _options.Host, _options.Port, sessionPresent, _granted.Count, inventory.All.Count);
    }

    private void SetNotReady()
    {
        sites.Broker = new BrokerLink(false, null);
        AppMetrics.MqttConnected.Set(0);
    }

    /// <summary>Requests the subscriptions that are not active yet. The broker answers each one separately.</summary>
    private async Task SubscribeMissingAsync(CancellationToken ct)
    {
        var missing = RequiredTopics.Where(t => !_granted.Contains(t)).ToList();
        if (missing.Count == 0) return;
        var subscribe = new MqttClientSubscribeOptionsBuilder();
        foreach (var topic in missing) subscribe.WithTopicFilter(topic, MqttQualityOfServiceLevel.AtLeastOnce);

        var result = await _client.SubscribeAsync(subscribe.Build(), ct);
        // QoS 0 would silently lose telemetry during a restart, so a downgrade is not accepted either.
        foreach (var item in result.Items.Where(i => i.ResultCode is MqttClientSubscribeResultCode.GrantedQoS1 or MqttClientSubscribeResultCode.GrantedQoS2))
            _granted.Add(item.TopicFilter.Topic);

        var refused = missing.Where(t => !_granted.Contains(t))
            .Select(t => $"{t}: {result.Items.FirstOrDefault(i => i.TopicFilter.Topic == t)?.ResultCode.ToString() ?? "no answer"}").ToList();
        if (refused.Count > 0)
            throw new InvalidOperationException($"{refused.Count} of {RequiredTopics.Count} subscriptions not granted: {string.Join(", ", refused.Take(5))}");
    }

    private async Task<bool> ConnectAsync(CancellationToken ct)
    {
        var password = (await File.ReadAllTextAsync(_options.PasswordFile, ct)).Trim();
        var connectOptions = BuildConnectOptions(_options, password, LoadCertificateAuthority(_options.CaFile));

        var result = await _client.ConnectAsync(connectOptions, ct);
        if (result.ResultCode != MqttClientConnectResultCode.Success)
            throw new InvalidOperationException($"broker refused connection: {result.ResultCode}");
        return result.IsSessionPresent;
    }

    internal static MqttClientOptions BuildConnectOptions(MqttOptions options, string password, X509Certificate2Collection trustedCas) =>
        new MqttClientOptionsBuilder()
            .WithTcpServer(options.Host, options.Port)
            .WithProtocolVersion(MqttProtocolVersion.V500)
            .WithClientId(options.Username)
            .WithCredentials(options.Username, password)
            .WithTlsOptions(tls => tls
                .UseTls()
                .WithTargetHost(options.Host)
                .WithSslProtocols(SslProtocols.Tls12 | SslProtocols.Tls13)
                .WithTrustChain(trustedCas) // replaces the system CAs; host name verification stays on
                .WithRevocationMode(X509RevocationMode.NoCheck)) // a local CA publishes no revocation list
            .WithCleanStart(false)
            .WithSessionExpiryInterval(options.SessionExpirySeconds)
            .WithKeepAlivePeriod(TimeSpan.FromSeconds(15))
            .WithTimeout(TimeSpan.FromSeconds(5))
            .Build();

    private static X509Certificate2Collection LoadCertificateAuthority(string path)
    {
        var certificates = new X509Certificate2Collection();
        certificates.ImportFromPemFile(path);
        return certificates.Count > 0 ? certificates : throw new InvalidOperationException($"No certificate found in {path}");
    }

    private async Task OnMessageAsync(MqttApplicationMessageReceivedEventArgs e)
    {
        var msg = e.ApplicationMessage;
        var inbound = new InboundMqttMessage(msg.Topic, msg.Payload.ToArray(), msg.Retain, msg.Dup, clock.GetUtcNow().UtcDateTime, Stopwatch.GetTimestamp());
        await channel.Writer.WriteAsync(inbound);
        AppMetrics.QueueDepth.Set(channel.Reader.Count);
    }

    public async Task PublishJsonAsync<T>(string topic, T payload, CancellationToken ct)
    {
        if (!IsConnected)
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
