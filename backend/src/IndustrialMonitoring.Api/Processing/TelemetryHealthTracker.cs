using System.Collections.Concurrent;
using IndustrialMonitoring.Api.Domain;

namespace IndustrialMonitoring.Api.Processing;

public sealed record WindowStats(int Count, double? Average, double? Max);

/// <summary>Count, average and maximum over the last 60 seconds, in one-second buckets (constant memory).</summary>
public sealed class RollingWindow
{
    public const int Seconds = 60;
    private readonly (long Second, int Count, double Sum, double Max)[] _buckets = new (long, int, double, double)[Seconds];

    public void Add(DateTime now, double value)
    {
        var second = now.Ticks / TimeSpan.TicksPerSecond;
        lock (_buckets)
        {
            ref var b = ref _buckets[second % Seconds];
            b = b.Second == second ? (second, b.Count + 1, b.Sum + value, Math.Max(b.Max, value)) : (second, 1, value, value);
        }
    }

    public WindowStats Read(DateTime now)
    {
        var oldest = now.Ticks / TimeSpan.TicksPerSecond - Seconds;
        lock (_buckets)
        {
            var current = _buckets.Where(b => b.Count > 0 && b.Second > oldest).ToList();
            var count = current.Sum(b => b.Count);
            return count == 0 ? new(0, null, null)
                : new(count, Math.Round(current.Sum(b => b.Sum) / count, 2), Math.Round(current.Max(b => b.Max), 2));
        }
    }
}

/// <summary>
/// Recent pipeline measurements for the Telemetry Health page. Prometheus holds the same signals for
/// long-term analysis; this in-process view lets the API apply site permissions.
/// </summary>
public sealed class TelemetryHealthTracker
{
    /// <summary>Per device: Modbus poll duration and sample age at receipt, in milliseconds.</summary>
    public sealed class DeviceWindows
    {
        public RollingWindow PollMs { get; } = new();
        public RollingWindow SampleAgeMs { get; } = new();
    }

    private readonly ConcurrentDictionary<DeviceKey, DeviceWindows> _devices = new();

    public RollingWindow QueueWaitMs { get; } = new();
    public RollingWindow ProcessingMs { get; } = new();
    public RollingWindow DatabaseWriteMs { get; } = new();

    public DeviceWindows For(DeviceKey key) => _devices.GetOrAdd(key, _ => new DeviceWindows());
}
