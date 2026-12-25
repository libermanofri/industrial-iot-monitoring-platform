using IndustrialMonitoring.Api.Alerts;
using IndustrialMonitoring.Api.Domain;
using IndustrialMonitoring.Api.Processing;
using Prometheus;

namespace IndustrialMonitoring.Api.Monitoring;

/// <summary>
/// Prometheus metrics. Labels are bounded: site_id, gateway_id, device_id and device_type come from the
/// configured inventory, severity, alert_type and reason from code constants. Session IDs, command IDs
/// and message texts are never used as labels.
/// </summary>
public static class AppMetrics
{
    private static readonly string[] DeviceLabels = ["site_id", "device_id", "device_type"];
    private static readonly string[] IdLabel = ["site_id", "device_id"];

    private static Gauge DeviceGauge(string name, string help) =>
        Metrics.CreateGauge(name, help, new GaugeConfiguration { LabelNames = IdLabel });

    public static readonly Gauge DeviceOnline = Metrics.CreateGauge("industrial_device_online",
        "1 if the device delivered fresh telemetry within the stale window, else 0", new GaugeConfiguration { LabelNames = DeviceLabels });
    public static readonly Gauge DeviceLastSeen = Metrics.CreateGauge("industrial_device_last_seen_timestamp_seconds",
        "Unix time of the newest telemetry sample (source timestamp)", new GaugeConfiguration { LabelNames = DeviceLabels });

    // Device values. Removed when a device goes stale so dashboards never show frozen values as live.
    public static readonly Gauge UpsBattery = DeviceGauge("industrial_ups_battery_percent", "UPS battery state of charge");
    public static readonly Gauge UpsInputVoltage = DeviceGauge("industrial_ups_input_voltage_volts", "UPS input voltage");
    public static readonly Gauge UpsOutputVoltage = DeviceGauge("industrial_ups_output_voltage_volts", "UPS output voltage");
    public static readonly Gauge UpsLoad = DeviceGauge("industrial_ups_load_percent", "UPS load");
    public static readonly Gauge UpsOnBattery = DeviceGauge("industrial_ups_on_battery", "1 if the UPS is running on battery");
    public static readonly Gauge UpsRuntime = DeviceGauge("industrial_ups_runtime_remaining_minutes", "Estimated UPS backup runtime");
    public static readonly Gauge GeneratorRunning = DeviceGauge("industrial_generator_running", "1 if the generator engine is running");
    public static readonly Gauge GeneratorState = DeviceGauge("industrial_generator_state", "Generator controller state: 0 standby, 1 cranking, 2 running, 3 failed, 4 cooldown");
    public static readonly Gauge GeneratorFuel = DeviceGauge("industrial_generator_fuel_percent", "Generator fuel level");
    public static readonly Gauge GeneratorEngineTemp = DeviceGauge("industrial_generator_engine_temperature_celsius", "Generator engine temperature");
    public static readonly Gauge GeneratorVoltage = DeviceGauge("industrial_generator_output_voltage_volts", "Generator output voltage");
    public static readonly Gauge Temperature = DeviceGauge("industrial_temperature_celsius", "Measured air temperature");
    public static readonly Gauge Humidity = DeviceGauge("industrial_humidity_percent", "Measured relative humidity");
    public static readonly Gauge CoolingActive = DeviceGauge("industrial_hvac_cooling_active", "1 if HVAC cooling is active");
    public static readonly Gauge PowerConsumption = DeviceGauge("industrial_power_consumption_watts", "Active power at the distribution panel");
    public static readonly Gauge PanelVoltage = DeviceGauge("industrial_panel_voltage_volts", "Distribution panel voltage");
    public static readonly Gauge PanelCurrent = DeviceGauge("industrial_panel_current_amperes", "Distribution panel current");
    public static readonly Gauge MainsAvailable = DeviceGauge("industrial_mains_available", "1 if utility mains is available");
    public static readonly Gauge Overload = DeviceGauge("industrial_panel_overload", "1 if the panel reports an overload");
    public static readonly Gauge CameraFps = DeviceGauge("industrial_camera_fps", "Camera stream frame rate");
    public static readonly Gauge CameraLatency = DeviceGauge("industrial_camera_latency_seconds", "Camera network latency");

    public static readonly Gauge ActiveAlerts = Metrics.CreateGauge("industrial_active_alerts",
        "Open (active or acknowledged) alerts by severity", new GaugeConfiguration { LabelNames = ["site_id", "severity"] });
    public static readonly Counter AlertsRaised = Metrics.CreateCounter("industrial_alerts_raised_total",
        "Alerts raised", new CounterConfiguration { LabelNames = ["site_id", "severity", "alert_type"] });
    public static readonly Counter TelemetryMessages = Metrics.CreateCounter("industrial_telemetry_messages_total",
        "Accepted telemetry messages", new CounterConfiguration { LabelNames = ["site_id", "device_type"] });
    public static readonly Counter TelemetryErrors = Metrics.CreateCounter("industrial_telemetry_errors_total",
        "Rejected or failed MQTT messages", new CounterConfiguration { LabelNames = ["site_id", "reason"] });
    public static readonly Counter TelemetryDuplicates = Metrics.CreateCounter("industrial_telemetry_duplicates_total",
        "Telemetry ignored because the same session and sequence was already stored", new CounterConfiguration { LabelNames = ["site_id"] });
    public static readonly Counter TelemetryLate = Metrics.CreateCounter("industrial_telemetry_late_total",
        "Telemetry stored as history only because it arrived too late to be live state", new CounterConfiguration { LabelNames = ["site_id"] });
    public static readonly Counter InvalidMeasurements = Metrics.CreateCounter("industrial_invalid_measurements_total",
        "Measurements that failed validation", new CounterConfiguration { LabelNames = ["site_id", "device_id", "reason"] });
    public static readonly Counter SequenceGaps = Metrics.CreateCounter("industrial_telemetry_sequence_gaps_total",
        "Observed gaps in the sequence numbers of a gateway session", new CounterConfiguration { LabelNames = IdLabel });
    public static readonly Counter MissingSamples = Metrics.CreateCounter("industrial_telemetry_missing_samples_total",
        "Sequence numbers skipped by the observed gaps (some may arrive late)", new CounterConfiguration { LabelNames = IdLabel });
    public static readonly Histogram IngestionDuration = Metrics.CreateHistogram("industrial_telemetry_ingestion_duration_seconds",
        "Time to validate, persist and evaluate one telemetry message",
        new HistogramConfiguration { Buckets = Histogram.ExponentialBuckets(0.001, 2, 12) });
    public static readonly Histogram PollDuration = Metrics.CreateHistogram("industrial_modbus_poll_duration_seconds",
        "Modbus read duration measured by the gateway",
        new HistogramConfiguration { LabelNames = ["site_id", "device_type"], Buckets = Histogram.ExponentialBuckets(0.001, 2, 12) });
    public static readonly Histogram SampleAge = Metrics.CreateHistogram("industrial_telemetry_sample_age_seconds",
        "Time from reading the device to receipt by the backend (gateway processing, buffering, MQTT and clock offset)",
        new HistogramConfiguration { LabelNames = ["site_id"], Buckets = [0.005, 0.01, 0.025, 0.05, 0.1, 0.25, 0.5, 1, 2.5, 5, 10, 30, 60, 300] });
    public static readonly Gauge QueueDepth = Metrics.CreateGauge("industrial_ingestion_queue_depth",
        "Messages waiting in the in-process ingestion queue (capacity 10000)");
    public static readonly Histogram QueueWait = Metrics.CreateHistogram("industrial_ingestion_queue_wait_seconds",
        "Time a message waited in the ingestion queue",
        new HistogramConfiguration { Buckets = Histogram.ExponentialBuckets(0.0001, 4, 10) });
    public static readonly Histogram DatabaseWrite = Metrics.CreateHistogram("industrial_database_write_duration_seconds",
        "Time to store one telemetry sample in SQLite",
        new HistogramConfiguration { Buckets = Histogram.ExponentialBuckets(0.0005, 2, 12) });
    public static readonly Gauge DeviceMaintenance = Metrics.CreateGauge("industrial_device_maintenance",
        "1 while the device is in planned maintenance", new GaugeConfiguration { LabelNames = IdLabel });
    public static readonly Gauge MqttConnected = Metrics.CreateGauge("industrial_mqtt_connected", "1 if the backend is connected to the MQTT broker and all required subscriptions are active");
    public static readonly Counter MqttReconnects = Metrics.CreateCounter("industrial_mqtt_reconnects_total", "Times the MQTT link became ready (connected and subscribed)");
    public static readonly Gauge GatewayOnline = Metrics.CreateGauge("industrial_gateway_online",
        "1 if the IoT gateway reports online (MQTT LWT based)", new GaugeConfiguration { LabelNames = ["site_id", "gateway_id"] });

    private static readonly Gauge[] ValueGauges =
    [
        UpsBattery, UpsInputVoltage, UpsOutputVoltage, UpsLoad, UpsOnBattery, UpsRuntime, GeneratorRunning, GeneratorState, GeneratorFuel,
        GeneratorEngineTemp, GeneratorVoltage, Temperature, Humidity, CoolingActive, PowerConsumption, PanelVoltage,
        PanelCurrent, MainsAvailable, Overload, CameraFps, CameraLatency,
    ];

    /// <summary>
    /// Creates the rarely incremented counters with value 0. Prometheus cannot see the first increment of a
    /// series that starts at 1, so rate() and increase() would miss exactly the first fault.
    /// </summary>
    public static void Initialize(SiteInventory inventory)
    {
        foreach (var site in inventory.All)
        {
            TelemetryDuplicates.WithLabels(site.SiteId);
            TelemetryLate.WithLabels(site.SiteId);
        }
        foreach (var key in inventory.ExpectedDevices)
        {
            SequenceGaps.WithLabels(key.SiteId, key.DeviceId);
            MissingSamples.WithLabels(key.SiteId, key.DeviceId);
            foreach (var reason in new[] { TelemetryQuality.OutOfRange, TelemetryQuality.WrongType, TelemetryQuality.UnknownMetric })
                InvalidMeasurements.WithLabels(key.SiteId, key.DeviceId, reason);
            SetMaintenance(key, false);
        }
    }

    public static void RecordTelemetry(DeviceSnapshot s, DateTime timestamp)
    {
        DeviceLastSeen.WithLabels(s.Key.SiteId, s.Key.DeviceId, s.DeviceType).Set(new DateTimeOffset(timestamp).ToUnixTimeMilliseconds() / 1000.0);
        void Set(Gauge g, double? v)
        {
            if (v is { } value) g.WithLabels(s.Key.SiteId, s.Key.DeviceId).Set(value);
            else g.RemoveLabelled(s.Key.SiteId, s.Key.DeviceId); // invalid or missing: a gap is honest, a frozen value is not
        }
        double? Flag(string n) => s.Flag(n) is { } b ? (b ? 1 : 0) : null;
        switch (s.DeviceType)
        {
            case "ups":
                Set(UpsBattery, s.Number("batteryPercentage"));
                Set(UpsInputVoltage, s.Number("inputVoltage"));
                Set(UpsOutputVoltage, s.Number("outputVoltage"));
                Set(UpsLoad, s.Number("loadPercentage"));
                Set(UpsOnBattery, Flag("onBattery"));
                Set(UpsRuntime, s.Number("runtimeRemainingMinutes"));
                break;
            case "generator":
                Set(GeneratorRunning, Flag("running"));
                Set(GeneratorState, s.Number("stateCode"));
                Set(GeneratorFuel, s.Number("fuelLevel"));
                Set(GeneratorEngineTemp, s.Number("engineTemperature"));
                Set(GeneratorVoltage, s.Number("outputVoltage"));
                break;
            case "hvac":
                Set(Temperature, s.Number("ambientTemperature"));
                Set(Humidity, s.Number("humidity"));
                Set(CoolingActive, Flag("coolingActive"));
                break;
            case "environmental_sensor":
                Set(Temperature, s.Number("temperature"));
                Set(Humidity, s.Number("humidity"));
                break;
            case "electrical_panel":
                Set(PowerConsumption, s.Number("powerWatts"));
                Set(PanelVoltage, s.Number("voltage"));
                Set(PanelCurrent, s.Number("current"));
                Set(MainsAvailable, Flag("mainsAvailable"));
                Set(Overload, Flag("overload"));
                break;
            case "ip_camera":
                Set(CameraFps, s.Number("fps"));
                Set(CameraLatency, s.Number("latencyMs") / 1000.0);
                break;
        }
    }

    public static void SetOnline(DeviceKey key, string deviceType, bool online)
    {
        DeviceOnline.WithLabels(key.SiteId, key.DeviceId, deviceType).Set(online ? 1 : 0);
        if (!online)
            foreach (var g in ValueGauges) g.RemoveLabelled(key.SiteId, key.DeviceId);
    }

    public static void SetMaintenance(DeviceKey key, bool active) =>
        DeviceMaintenance.WithLabels(key.SiteId, key.DeviceId).Set(active ? 1 : 0);
}
