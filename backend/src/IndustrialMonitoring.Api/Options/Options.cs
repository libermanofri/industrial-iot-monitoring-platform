namespace IndustrialMonitoring.Api.Options;

/// <summary>MQTT broker connection settings (section "Mqtt"). The connection always uses verified TLS.</summary>
public sealed class MqttOptions
{
    public const string Section = "Mqtt";
    public string Host { get; set; } = "localhost";
    public int Port { get; set; } = 8883;
    /// <summary>Account name, also used as the client ID (the broker enforces this).</summary>
    public string Username { get; set; } = "backend";
    /// <summary>File containing the password.</summary>
    public string PasswordFile { get; set; } = "/run/credentials/mqtt_password";
    /// <summary>PEM file of the only certificate authority trusted for the broker.</summary>
    public string CaFile { get; set; } = "/run/credentials/ca.crt";
    /// <summary>Persistent MQTT session lifetime so QoS 1 messages are queued during backend restarts.</summary>
    public uint SessionExpirySeconds { get; set; } = 3600;
    public int MaxReconnectDelaySeconds { get; set; } = 30;
}

/// <summary>Freshness, retention and ingestion settings (section "Monitoring").</summary>
public sealed class MonitoringOptions
{
    public const string Section = "Monitoring";
    /// <summary>A device without fresh telemetry for this long is offline (TelemetryMissing alert).</summary>
    public int StaleAfterSeconds { get; set; } = 10;
    /// <summary>After (re)connecting to the broker, wait this long before reporting missing telemetry or gateways.</summary>
    public int WarmupSeconds { get; set; } = 20;
    /// <summary>A gateway must stay offline this long before it counts as an outage.</summary>
    public int GatewayOfflineGraceSeconds { get; set; } = 3;
    /// <summary>Messages older than this on arrival are stored as history but not treated as live state.</summary>
    public int MaxLiveMessageAgeSeconds { get; set; } = 10;
    /// <summary>Messages timestamped further in the future than this are rejected (clock skew guard).</summary>
    public int MaxClockSkewSeconds { get; set; } = 30;
    public int TelemetryRetentionHours { get; set; } = 24;
    public int EventRetentionDays { get; set; } = 7;
    public int AuditRetentionDays { get; set; } = 90;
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

/// <summary>User sessions and login protection (section "Auth").</summary>
public sealed class AuthOptions
{
    public const string Section = "Auth";
    /// <summary>Directory with the generated user_{name}_password files, read only when an account is created.</summary>
    public string CredentialsDirectory { get; set; } = "/run/credentials";
    /// <summary>Data protection keys. Persisted so that sessions survive a restart.</summary>
    public string KeysDirectory { get; set; } = "/data/keys";
    /// <summary>Absolute session lifetime. It does not slide: dashboard polling would keep it alive forever.</summary>
    public int SessionHours { get; set; } = 8;
    public int MaxFailedLogins { get; set; } = 5;
    public int LockoutMinutes { get; set; } = 5;
    /// <summary>Login requests allowed per client address and minute.</summary>
    public int LoginRequestsPerMinute { get; set; } = 30;
}
