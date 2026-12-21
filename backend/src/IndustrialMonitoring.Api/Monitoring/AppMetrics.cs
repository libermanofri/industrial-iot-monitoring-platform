using IndustrialMonitoring.Api.Alerts;
using Prometheus;

namespace IndustrialMonitoring.Api.Monitoring;

/// <summary>
/// Prometheus metrics. Labels are bounded: device_id/device_type come from the fixed site
/// inventory, severity and alert_type from code constants, reason from a fixed set.
/// </summary>
public static class AppMetrics
{
    private static readonly string[] DeviceLabels = ["device_id", "device_type"];
    private static readonly string[] IdLabel = ["device_id"];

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
        "Open (active or acknowledged) alerts by severity", new GaugeConfiguration { LabelNames = ["severity"] });
    public static readonly Counter AlertsRaised = Metrics.CreateCounter("industrial_alerts_raised_total",
        "Alerts raised", new CounterConfiguration { LabelNames = ["severity", "alert_type"] });
    public static readonly Counter TelemetryMessages = Metrics.CreateCounter("industrial_telemetry_messages_total",
        "Accepted telemetry messages", new CounterConfiguration { LabelNames = ["device_type"] });
    public static readonly Counter TelemetryErrors = Metrics.CreateCounter("industrial_telemetry_errors_total",
        "Rejected or failed MQTT messages", new CounterConfiguration { LabelNames = ["reason"] });
    public static readonly Counter TelemetryDuplicates = Metrics.CreateCounter("industrial_telemetry_duplicates_total",
        "Duplicate telemetry deliveries ignored (QoS 1 redelivery)");
    public static readonly Counter TelemetryLate = Metrics.CreateCounter("industrial_telemetry_late_total",
        "Telemetry stored as history only because it arrived too late to be live state");
    public static readonly Histogram IngestionDuration = Metrics.CreateHistogram("industrial_telemetry_ingestion_duration_seconds",
        "Time to validate, persist and evaluate one telemetry message",
        new HistogramConfiguration { Buckets = Histogram.ExponentialBuckets(0.001, 2, 12) });
    public static readonly Gauge MqttConnected = Metrics.CreateGauge("industrial_mqtt_connected", "1 if the backend is connected to the MQTT broker");
    public static readonly Counter MqttReconnects = Metrics.CreateCounter("industrial_mqtt_reconnects_total", "Successful MQTT (re)connections");
    public static readonly Gauge GatewayOnline = Metrics.CreateGauge("industrial_gateway_online",
        "1 if the IoT gateway reports online (MQTT LWT based)", new GaugeConfiguration { LabelNames = ["gateway_id"] });

    private static readonly Gauge[] ValueGauges =
    [
        UpsBattery, UpsInputVoltage, UpsOutputVoltage, UpsLoad, UpsOnBattery, UpsRuntime, GeneratorRunning, GeneratorState, GeneratorFuel,
        GeneratorEngineTemp, GeneratorVoltage, Temperature, Humidity, CoolingActive, PowerConsumption, PanelVoltage,
        PanelCurrent, MainsAvailable, Overload, CameraFps, CameraLatency,
    ];

    public static void RecordTelemetry(DeviceSnapshot s, DateTime timestamp)
    {
        DeviceLastSeen.WithLabels(s.DeviceId, s.DeviceType).Set(new DateTimeOffset(timestamp).ToUnixTimeMilliseconds() / 1000.0);
        void Set(Gauge g, double? v) { if (v is { } value) g.WithLabels(s.DeviceId).Set(value); }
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

    public static void SetOnline(string deviceId, string deviceType, bool online)
    {
        DeviceOnline.WithLabels(deviceId, deviceType).Set(online ? 1 : 0);
        if (!online)
            foreach (var g in ValueGauges) g.RemoveLabelled(deviceId);
    }
}
