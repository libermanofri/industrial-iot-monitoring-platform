using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading.Channels;
using IndustrialMonitoring.Api.Domain;
using IndustrialMonitoring.Api.Messaging;
using IndustrialMonitoring.Api.Monitoring;
using IndustrialMonitoring.Api.Options;
using IndustrialMonitoring.Api.Processing;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Logging.Abstractions;
using MQTTnet;
using MQTTnet.Diagnostics.PacketInspection;
using MQTTnet.Packets;
using Xunit;

namespace IndustrialMonitoring.Api.Tests;

/// <summary>Ready means connected AND subscribed to everything. The TLS connection itself is covered by the end-to-end test.</summary>
public sealed class MqttConnectionTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("iiot-mqtt-").FullName;
    private readonly SiteStatusStore _sites = new(TestHost.Inventory);
    private readonly FakeMqttClient _client = new();
    private readonly MqttConnectionService _service;
    private static readonly CancellationToken Ct = CancellationToken.None;

    public MqttConnectionTests()
    {
        using var key = ECDsa.Create();
        var ca = new CertificateRequest("CN=test", key, HashAlgorithmName.SHA256).CreateSelfSigned(DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddDays(1));
        File.WriteAllText(Path.Combine(_directory, "ca.crt"), ca.ExportCertificatePem());
        File.WriteAllText(Path.Combine(_directory, "password"), "secret");
        _service = new MqttConnectionService(
            Microsoft.Extensions.Options.Options.Create(new MqttOptions { PasswordFile = Path.Combine(_directory, "password"), CaFile = Path.Combine(_directory, "ca.crt") }),
            Channel.CreateUnbounded<InboundMqttMessage>(), TestHost.Inventory, _sites, TimeProvider.System, NullLogger<MqttConnectionService>.Instance, _client);
    }

    /// <summary>Every consumer of the link state must give the same answer.</summary>
    private async Task AssertReady(bool expected)
    {
        Assert.Equal(expected, _service.IsConnected);
        Assert.Equal(expected, _sites.Broker.Connected);
        Assert.Equal(expected ? 1 : 0, AppMetrics.MqttConnected.Value);
        var health = await new MqttHealthCheck(_service).CheckHealthAsync(new HealthCheckContext(), Ct);
        Assert.Equal(expected ? HealthStatus.Healthy : HealthStatus.Unhealthy, health.Status);
    }

    [Fact]
    public async Task Ready_after_every_topic_of_every_site_was_granted()
    {
        await AssertReady(false);
        await _service.EnsureReadyAsync(Ct);
        await AssertReady(true);
        Assert.Equal(15, Assert.Single(_client.Subscribed).Count); // 5 topics x 3 sites
        Assert.Contains("industrial/site02/gateway02/state", _client.Subscribed[0]);
        await _service.EnsureReadyAsync(Ct); // nothing left to do
        Assert.Equal((1, 1), (_client.Connects, _client.Subscribed.Count));
    }

    [Theory]
    [InlineData(MqttClientSubscribeResultCode.NotAuthorized)]
    [InlineData(MqttClientSubscribeResultCode.UnspecifiedError)]
    [InlineData(MqttClientSubscribeResultCode.GrantedQoS0)] // a downgrade could lose telemetry
    public async Task Partial_rejection_is_not_ready_and_only_the_missing_topic_is_requested_again(MqttClientSubscribeResultCode code)
    {
        _client.Answer = topic => topic == "industrial/site03/+/telemetry" ? code : MqttClientSubscribeResultCode.GrantedQoS1;
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => _service.EnsureReadyAsync(Ct));
        Assert.Contains("1 of 15", error.Message);
        Assert.Contains("site03/+/telemetry", error.Message);
        Assert.True(_client.IsConnected);
        await AssertReady(false);
        Assert.False(_sites.CanJudgeFreshness(DateTime.UtcNow.AddHours(1), 20)); // silence of site03 would mean nothing
        await Assert.ThrowsAsync<InvalidOperationException>(() => _service.PublishJsonAsync("t", new { }, Ct));

        _client.Answer = _ => MqttClientSubscribeResultCode.GrantedQoS1;
        await _service.EnsureReadyAsync(Ct);
        await AssertReady(true);
        Assert.Equal(1, _client.Connects); // recovered on the open connection
        Assert.Equal(["industrial/site03/+/telemetry"], _client.Subscribed[1]);
    }

    [Fact]
    public async Task Complete_rejection_is_not_ready()
    {
        _client.Answer = _ => MqttClientSubscribeResultCode.NotAuthorized;
        await Assert.ThrowsAsync<InvalidOperationException>(() => _service.EnsureReadyAsync(Ct));
        await AssertReady(false);
    }

    [Fact]
    public async Task Lost_connection_ends_readiness_and_all_topics_are_subscribed_again()
    {
        await _service.StartAsync(Ct);
        await WaitUntil(() => _service.IsConnected);
        await _client.DropAsync();
        await AssertReady(false);
        await WaitUntil(() => _service.IsConnected);
        Assert.Equal((2, 2), (_client.Connects, _client.Subscribed.Count));
        Assert.Equal(15, _client.Subscribed[1].Count);
        await _service.StopAsync(Ct);
    }

    [Fact]
    public async Task Supervisor_survives_library_timeouts_and_retries_with_backoff()
    {
        var failures = 2;
        _client.BeforeSubscribe = () => failures-- > 0 ? throw new OperationCanceledException("library timeout") : Task.CompletedTask;
        await _service.StartAsync(Ct);
        await WaitUntil(() => _client.Subscribed.Count == 1);
        await AssertReady(false);
        await WaitUntil(() => _service.IsConnected); // after 1 s + 2 s
        Assert.Equal((1, 3), (_client.Connects, _client.Subscribed.Count));
        await _service.StopAsync(Ct);
    }

    [Fact]
    public async Task Stop_during_a_pending_subscription_is_clean()
    {
        _client.BeforeSubscribe = () => Task.Delay(Timeout.Infinite, _client.LastToken);
        await _service.StartAsync(Ct);
        await WaitUntil(() => _client.Subscribed.Count == 1);
        await _service.StopAsync(Ct).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(_service.ExecuteTask!.IsCompleted);
        Assert.False(_service.ExecuteTask.IsFaulted);
        await AssertReady(false);
        Assert.True(_client.Disposed);
    }

    private static async Task WaitUntil(Func<bool> condition)
    {
        for (var i = 0; i < 200 && !condition(); i++) await Task.Delay(50);
        Assert.True(condition());
    }

    public void Dispose() => Directory.Delete(_directory, recursive: true);
}

/// <summary>Answers like a broker, without a network.</summary>
public sealed class FakeMqttClient : IMqttClient
{
    public Func<string, MqttClientSubscribeResultCode> Answer { get; set; } = _ => MqttClientSubscribeResultCode.GrantedQoS1;
    public Func<Task> BeforeSubscribe { get; set; } = () => Task.CompletedTask;
    public List<List<string>> Subscribed { get; } = [];
    public int Connects { get; private set; }
    public bool Disposed { get; private set; }
    public CancellationToken LastToken { get; private set; }
    public bool IsConnected { get; private set; }
    public MqttClientOptions Options { get; private set; } = null!;

    public event Func<MqttClientDisconnectedEventArgs, Task>? DisconnectedAsync;
#pragma warning disable CS0067 // required by the interface, not used here
    public event Func<MqttApplicationMessageReceivedEventArgs, Task>? ApplicationMessageReceivedAsync;
    public event Func<MqttClientConnectedEventArgs, Task>? ConnectedAsync;
    public event Func<MqttClientConnectingEventArgs, Task>? ConnectingAsync;
    public event Func<InspectMqttPacketEventArgs, Task>? InspectPacketAsync;
#pragma warning restore CS0067

    public Task<MqttClientConnectResult> ConnectAsync(MqttClientOptions options, CancellationToken cancellationToken = default)
    {
        Connects++;
        Options = options;
        IsConnected = true;
        return Task.FromResult(new MqttClientConnectResult());
    }

    public async Task<MqttClientSubscribeResult> SubscribeAsync(MqttClientSubscribeOptions options, CancellationToken cancellationToken = default)
    {
        LastToken = cancellationToken;
        Subscribed.Add([.. options.TopicFilters.Select(f => f.Topic)]);
        await BeforeSubscribe();
        return new MqttClientSubscribeResult(1, [.. options.TopicFilters.Select(f => new MqttClientSubscribeResultItem(f, Answer(f.Topic)))], null, []);
    }

    /// <summary>The network fails.</summary>
    public async Task DropAsync()
    {
        IsConnected = false;
        if (DisconnectedAsync is { } handler)
            await handler(new MqttClientDisconnectedEventArgs(true, null, MqttClientDisconnectReason.UnspecifiedError, null, [], null));
    }

    public Task DisconnectAsync(MqttClientDisconnectOptions options, CancellationToken cancellationToken = default) => DropAsync();
    public Task PingAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task<MqttClientPublishResult> PublishAsync(MqttApplicationMessage message, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    public Task SendEnhancedAuthenticationExchangeDataAsync(MqttEnhancedAuthenticationExchangeData data, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    public Task<MqttClientUnsubscribeResult> UnsubscribeAsync(MqttClientUnsubscribeOptions options, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    public void Dispose() => Disposed = true;
}
