namespace IndustrialMonitoring.Api.Options;

/// <summary>MQTT broker connection settings (section "Mqtt").</summary>
public sealed class MqttOptions
{
    public const string Section = "Mqtt";
    public string Host { get; set; } = "localhost";
    public int Port { get; set; } = 1883;
    public string Username { get; set; } = "backend";
    /// <summary>Path to a file containing the password (preferred over Password).</summary>
    public string? PasswordFile { get; set; }
    public string? Password { get; set; }
    public string SiteId { get; set; } = "site01";
    public string ClientId { get; set; } = "backend-api";
    /// <summary>Persistent MQTT session lifetime so QoS 1 messages are queued during backend restarts.</summary>
    public uint SessionExpirySeconds { get; set; } = 3600;
    public int MaxReconnectDelaySeconds { get; set; } = 30;
}

public sealed class DatabaseOptions
{
    public const string Section = "Database";
    public string Path { get; set; } = "industrial-monitoring.db";
}

/// <summary>Freshness, retention and ingestion settings (section "Monitoring").</summary>
public sealed class MonitoringOptions
{
    public const string Section = "Monitoring";
    /// <summary>A device without fresh telemetry for this long is offline (TelemetryMissing alert).</summary>
    public int StaleAfterSeconds { get; set; } = 10;
    /// <summary>Messages older than this on arrival are stored as history but not treated as live state.</summary>
    public int MaxLiveMessageAgeSeconds { get; set; } = 10;
    /// <summary>Messages timestamped further in the future than this are rejected (clock skew guard).</summary>
    public int MaxClockSkewSeconds { get; set; } = 30;
    public int TelemetryRetentionHours { get; set; } = 24;
    public int EventRetentionDays { get; set; } = 7;
}

/// <summary>Configurable demo thresholds for the alert engine (section "AlertRules").</summary>
public sealed class AlertRuleOptions
{
    public const string Section = "AlertRules";
    public double UpsBatteryWarningPercent { get; set; } = 30;
    public double UpsBatteryCriticalPercent { get; set; } = 15;
    public double UpsBatteryHysteresisPercent { get; set; } = 5;
    public double GeneratorFuelWarningPercent { get; set; } = 20;
    public double GeneratorFuelCriticalPercent { get; set; } = 10;
    public double GeneratorFuelHysteresisPercent { get; set; } = 3;
    public double TemperatureWarningCelsius { get; set; } = 30;
    public double TemperatureCriticalCelsius { get; set; } = 35;
    public double TemperatureHysteresisCelsius { get; set; } = 1;
    /// <summary>A condition must stay clear this long before its alert auto-resolves (anti-flapping).</summary>
    public int RecoveryDelaySeconds { get; set; } = 5;
}

/// <summary>Alertmanager webhook receiver (section "Alertmanager").</summary>
public sealed class AlertmanagerOptions
{
    public const string Section = "Alertmanager";
    /// <summary>File holding the bearer token Alertmanager must send. Without it the webhook is disabled.</summary>
    public string? WebhookTokenFile { get; set; }
}
