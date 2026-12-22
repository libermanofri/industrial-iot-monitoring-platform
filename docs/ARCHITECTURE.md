# Architecture

## 1. Overview

```mermaid
flowchart LR
    subgraph field["Field layer (simulated)"]
        SIM["device-simulator<br/>Python · PyModbus server<br/>physics model, 6 unit IDs"]
    end
    subgraph edge["Edge layer"]
        GW["iot-gateway<br/>Python · PyModbus client<br/>+ Paho MQTT"]
    end
    subgraph msg["Messaging"]
        MQ[("mosquitto<br/>MQTT 5 broker<br/>ACLs, persistence")]
    end
    subgraph core["Application layer"]
        API["backend-api<br/>ASP.NET Core (.NET 10)<br/>MQTTnet · EF Core"]
        DB[("SQLite<br/>volume backend-data")]
    end
    subgraph obs["Observability & UI"]
        PROM["prometheus<br/>alert rules"]
        AM["alertmanager"]
        GRAF["grafana"]
        UI["frontend<br/>React + nginx"]
    end

    SIM -- "Modbus TCP :1502<br/>FC04 every 2 s" --> GW
    GW -- "QoS 1 telemetry<br/>industrial/site01/+/telemetry" --> MQ
    MQ -- "subscribe (persistent session)" --> API
    API -- "QoS 1 command<br/>industrial/site01/simulator/commands" --> MQ
    MQ -- "command" --> SIM
    API --- DB
    PROM -- "scrape /metrics every 5 s" --> API
    GRAF -- "PromQL" --> PROM
    PROM -- "alerts" --> AM
    AM -- "webhook (Bearer)" --> API
    UI -- "REST /api (nginx proxy)" --> API
```

Every arrow is real network communication over the Compose network. No component reads another component's files or memory. The physical devices are the only simulated part.

## 2. Services and responsibilities

| Service | Responsibility | Talks to | Host port |
|---|---|---|---|
| `secrets-init` | One-shot job that generates random local credentials into the `local-secrets` volume (never overwritten, never in Git). | none | none |
| `mosquitto` | MQTT 5 broker with per-service accounts and ACLs (least privilege); persistent store for QoS 1 sessions. | all MQTT clients | none (internal) |
| `device-simulator` | Physical model of a small site (power path, UPS, generator controller, room thermal model, camera, sensor). Exposes it as a Modbus TCP server (unit IDs 1–6). Consumes simulation commands from MQTT and changes the *model*, never the telemetry. | gateway (Modbus), broker | none (internal) |
| `iot-gateway` | Polls each device over Modbus TCP every 2 s, decodes registers to engineering units, normalises them to JSON and publishes them with QoS 1. Detects failures (timeouts, refused connections), reconnects with backoff, reports availability through MQTT Last Will. | simulator, broker | none |
| `backend-api` | Subscribes to telemetry, validates, de-duplicates, persists to SQLite, keeps the latest device state, detects stale devices, evaluates alert rules, manages alerts and incidents, exposes REST + OpenAPI + `/metrics`, publishes simulation commands. | broker, SQLite | 8080 |
| `prometheus` | Scrapes `backend-api:8080/metrics` every 5 s (plus itself and Alertmanager), 7-day retention. Evaluates the alerting rules in `infrastructure/prometheus/rules`. | backend, alertmanager | 9091 → 9090 |
| `alertmanager` | Groups, inhibits and routes Prometheus alerts; delivers them to the backend webhook with a generated bearer token. | backend | 9094 → 9093 |
| `grafana` | Provisioned datasource and dashboard (files in `infrastructure/grafana`), anonymous read-only viewer, admin password from the secrets volume. | prometheus | 3101 → 3000 |
| `frontend` | React SPA served by nginx, which also reverse-proxies `/api` to the backend (same origin, so no CORS). | backend | 3100 → 8080 |

All host ports bind to `127.0.0.1` by default. MQTT and Modbus are not published at all.

## 3. Communication protocols

### Modbus TCP (simulator ⇄ gateway)
* Request/response, client (gateway) polls server (device). Function code 0x04 reads a contiguous block of input registers per device (8 registers or fewer, one request per device per cycle).
* **One TCP connection per device** in the gateway: a device that stops answering only delays its own poller thread.
* **Communication loss** is simulated faithfully. The simulator's server context raises `NoSuchIdException` for the unit ID, and with `ignore_missing_devices=True` PyModbus sends *no reply at all*, so the gateway sees a genuine request timeout, as it would with an unplugged RS-485 device.
* See [REGISTER_MAP.md](REGISTER_MAP.md) for addresses, types and scaling.

### MQTT (gateway → broker → backend, backend → broker → simulator)

| Topic | Publisher | QoS | Retained | Purpose |
|---|---|---|---|---|
| `industrial/{site}/{device}/telemetry` | gateway | 1 | no | Normalised telemetry |
| `industrial/{site}/{device}/status` | gateway | 1 | no | Device online/offline transitions with reason |
| `industrial/{site}/{gateway}/availability` | gateway (+ broker LWT) | 1 | **yes** | Gateway `online`, or `offline` via Last Will |
| `industrial/{site}/simulator/commands` | backend | 1 | no | Failure scenarios (simulated devices only) |
| `industrial/{site}/simulator/state` | simulator | 1 | **yes** | Current simulation state |

Telemetry payload (schema version 1):

```json
{
  "schemaVersion": 1, "siteId": "site01", "deviceId": "ups01", "deviceType": "ups",
  "gatewayId": "gateway01", "sessionId": "87e06a34548d", "sequence": 1234,
  "timestamp": "2026-12-21T18:00:00.123Z", "pollDurationMs": 1.3,
  "metrics": { "inputVoltage": 230.4, "batteryPercentage": 98.5, "onBattery": false, "status": "normal" },
  "units": { "inputVoltage": "V", "batteryPercentage": "%" }
}
```

## 4. Backend internals (.NET 10)

```mermaid
flowchart TB
    MQTT["MqttConnectionService<br/>(BackgroundService)<br/>connect · subscribe · reconnect"] -- "await WriteAsync<br/>(backpressure)" --> CH[["Channel&lt;InboundMqttMessage&gt;<br/>bounded 10 000"]]
    CH --> ING["TelemetryIngestionService<br/>(BackgroundService, single reader)"]
    ING -- validate · dedupe · persist --> DB[("AppDbContext<br/>EF Core + SQLite")]
    ING --> STORE["DeviceStateStore<br/>(singleton, latest state)"]
    ING --> AM["AlertManager<br/>(singleton, serialized)"]
    STALE["StaleDeviceMonitor<br/>(BackgroundService, 1 s)"] --> STORE
    STALE --> AM
    AM --> EVAL["AlertEvaluator<br/>(pure functions)"]
    AM --> DB
    CTRL["Controllers<br/>Devices · Alerts · Overview · Simulation"] --> STORE
    CTRL --> DB
    CTRL --> SIMS["SimulationService"] --> MQTT
    ING & AM & STALE --> MET["AppMetrics<br/>prometheus-net"]
```

**Ingestion rules** (`Processing/TelemetryIngestionService.cs`):
1. *Retained* telemetry is rejected. Telemetry is never published retained, so a retained copy is old by definition.
2. *Validation*: schema version, topic/payload device match, site, session/sequence, timestamp present and no more than 30 s in the future, 1–64 scalar metrics. Rejections increment `industrial_telemetry_errors_total{reason}`.
3. *Duplicates*: same gateway `sessionId` and `sequence` ≤ the last one stored is a QoS 1 redelivery, so it is skipped. A unique index on `(DeviceId, SessionId, Sequence)` is the final safety net. A new gateway session restarts the sequence safely.
4. *Late versus live*: a message older than 10 s on arrival (for example, queued in the broker while the backend restarted) is stored as **history** but never used as live state, never marks a device online and never evaluates alerts, because old data must not raise or resolve alerts about the present.
5. Live messages update the in-memory state, the `Devices` row, the Prometheus gauges, and then the alert engine.

**Stale detection** (`Monitoring/StaleDeviceMonitor.cs`): once per second, any device whose newest *source timestamp* is older than 10 s is marked offline, its Prometheus value series are removed (so Grafana never shows frozen values as live), and a Critical `TelemetryMissing` alert is reconciled. Stale alerts are **suppressed while the backend itself cannot judge**: during warm-up after startup and while its own MQTT connection is down.

## 5. Alert engine

* **Evaluation** (`Alerts/AlertEvaluator.cs`): pure functions from (device snapshot, currently open severities, thresholds) to a set of conditions. Thresholds live in `appsettings.json` / environment variables (`AlertRules__*`).
* **Hysteresis**: an open alert uses a relaxed clear threshold. For example, battery Warning < 30 % stays open until > 35 %, and Critical < 15 % de-escalates only above 20 %.
* **Reconciliation** (`Alerts/AlertManager.cs`), per (device, alert type):
  * condition and no open alert: **raise**
  * condition with a different severity: **escalate/de-escalate in place** (escalation clears an acknowledgement, because the new level needs attention)
  * no condition: start the **recovery timer**; resolve when the condition has stayed clear for `RecoveryDelaySeconds` (5 s)
* **Deduplication** is enforced twice: by the reconciler, and by a filtered unique index `(DeviceId, AlertType) WHERE Status <> 'Resolved'`.
* **Acknowledge** only changes status/acknowledger. It never resolves the alert.
* **Incident correlation**: alerts in the same domain share one open incident. The domains are *power* (mains, UPS, generator, HVAC stopped by lost power), *cooling* and *communication*. Other alerts get their own incident. An incident resolves when all its alerts are resolved.
* All alert mutations pass through one `SemaphoreSlim`, because ingestion, the stale monitor and API requests run concurrently.

| Alert type | Device | Severity | Condition |
|---|---|---|---|
| MainsPowerFailure | panel01 | Critical | `mainsAvailable == false` |
| ElectricalOverload | panel01 | Critical | `overload == true` |
| UpsOnBattery | ups01 | Warning | `onBattery == true` |
| UpsBatteryLow | ups01 | Warning / Critical | < 30 % / < 15 % (hysteresis 5 %) |
| UpsOutputOff | ups01 | Critical | status code 3 |
| GeneratorRunning | generator01 | Information | generator supplying the site |
| GeneratorStartFailure | generator01 | Critical | `startFailure == true` |
| GeneratorFuelLow | generator01 | Warning / Critical | < 20 % / < 10 % (hysteresis 3 %) |
| HvacCoolingFailure | hvac01 | Warning | `coolingActive == false` |
| HighTemperature | hvac01, sensor01 | Warning / Critical | > 30 °C / > 35 °C (hysteresis 1 °C) |
| SensorFault | sensor01 | Warning | `available == false` |
| CameraStreamUnavailable | camera01 | Warning | offline or stream down |
| TelemetryMissing | any device | Critical | no fresh telemetry for 10 s |
| GatewayOffline | gateway01 | Critical | gateway LWT `offline` |

### 5.1 Prometheus alerting (platform health)

The backend engine above owns every equipment/site alert. Prometheus owns what the backend cannot reliably report about itself, so no threshold is defined in two places.

| Rule | Expression (summary) | For | Severity |
|---|---|---|---|
| BackendApiDown | `up{job="backend-api"} == 0` | 30 s | critical |
| BackendMqttDisconnected | `industrial_mqtt_connected == 0` | 30 s | critical |
| IotGatewayOffline | `industrial_gateway_online == 0` (MQTT LWT) | 30 s | critical |
| TelemetryPipelineStalled | `sum(rate(industrial_telemetry_messages_total[1m])) == 0` | 1 m | critical |
| TelemetryRejections | rejected messages > 0.05/s | 2 m | warning |
| TelemetryIngestionSlow | p95 ingestion > 250 ms | 5 m | warning |
| MqttConnectionFlapping | > 3 reconnects in 15 min | | warning |
| ScrapeTargetDown | any other target down | 1 m | warning |
| AlertNotificationsFailing | Alertmanager delivery failures | 5 m | warning |
| DeviceOffline | `industrial_device_online == 0` | 30 s | warning |
| SiteCriticalAlertsOpen | `industrial_active_alerts{severity="critical"} > 0` (bridge from the backend engine) | 15 s | critical |
| SiteWarningsUnresolved | warnings open for 10 min | 10 m | warning |

**Alertmanager** (`infrastructure/alertmanager/alertmanager.yml`):
* groups by `alertname` and `layer`; critical alerts are sent with no group wait
* **inhibits** symptoms while their root cause fires: `IotGatewayOffline` suppresses `DeviceOffline` and `TelemetryPipelineStalled`; `BackendMqttDisconnected` also suppresses `IotGatewayOffline`; `BackendApiDown` suppresses `AlertNotificationsFailing`
* delivers to `POST /api/integrations/alertmanager`

The backend checks the bearer token in constant time (`CryptographicOperations.FixedTimeEquals`) and writes each alert's firing/resolved transition once to the event log (category `Prometheus`). Repeated group notifications are de-duplicated by fingerprint, status and start time. Without a token file the endpoint answers 503.

**Known gap:** if the backend itself is down, the notification about it cannot be delivered to the backend. It stays visible in Prometheus and Alertmanager. A production setup adds an independent channel (e-mail or on-call) for `layer="platform"` alerts.

**Tests:** `tests/prometheus/industrial-alerts.test.yml` (promtool) feeds series with the exact labels the backend exports. A first draft of the rules used `severity="Critical"` while the backend exports lowercase `critical`; the rule never fired, and the live test exposed it. These tests now guard against that class of mistake.

## 6. Data model (SQLite)

| Table | Content | Notes |
|---|---|---|
| `Devices` | One row per device: type, display name, last seen (source timestamp), last session/sequence, latest metrics JSON | Reloaded into memory at startup |
| `Telemetry` | Every accepted sample: device, timestamp, session, sequence, metrics JSON | Index (DeviceId, Timestamp); unique (DeviceId, SessionId, Sequence); 24 h retention |
| `Alerts` | Lifecycle fields: severity, peak severity, status, triggered/acknowledged/resolved, recovery timer | Filtered unique index for dedup; never deleted |
| `Incidents` | Correlation key, title, max severity, start/resolution | |
| `Events` | Audit log: alert lifecycle, device online/offline, simulation commands, Prometheus alerts delivered by Alertmanager | 7-day retention |

The schema is created from the EF Core model on first start (`Database.EnsureCreatedAsync()` in `Program.cs`) and SQLite runs in WAL mode. **Trade-off:** `EnsureCreated` cannot evolve an existing schema. For a production system, switch to EF Core migrations (`dotnet ef migrations add Initial` and `Database.MigrateAsync()`).

## 7. Simulation model and time compression

The simulator runs a deterministic (seeded) physics model at 2 Hz. Its timings are compressed so that each scenario is visible within 30–90 s, and `SIM_SPEED` multiplies time further.

* **Power failure**: the panel loses mains, so UPS input drops to 0 V and the UPS discharges at about 1.2 %/s × load/50 %. HVAC (not on UPS) stops. After 5 s the generator cranks for 4 s, the voltage ramps up, the ATS transfers, and the UPS returns to mains mode and recharges. When mains is restored, the generator runs an 8 s cooldown and returns to standby.
* **Generator start failure**: the same sequence, but cranking ends in `failed`, so the UPS keeps discharging (Warning at about 60 s, Critical at about 75 s) and the output switches off when the battery is empty, which takes the camera offline too. If the engine is still running when the scenario starts (for example in cooldown right after a previous outage), it is stopped first, so the scenario always demonstrates a failed start.
* **HVAC failure**: the compressor faults, and the room heats as `0.28 °C/s × (45 − T)/23`, crossing 30 °C in about 35 s and 35 °C in about 70 s. After reset the compressor pulls the room back to the 22 °C setpoint.
* **Reset** clears faults, but physical quantities recover gradually (the battery recharges, the room cools). Alerts therefore resolve naturally as the values cross the hysteresis thresholds. History is never deleted.

## 8. Design decisions and trade-offs

| Decision | Why | Trade-off |
|---|---|---|
| Gateway as a separate service | Mirrors real edge architecture: protocol translation close to the devices, backend protocol-agnostic. | One more hop. |
| MQTT between edge and backend | Decoupling, fan-out, QoS, LWT; tolerant of intermittent links. | Broker is a dependency (mitigated with reconnects and persistence). |
| QoS 1 + idempotent consumer | At-least-once is cheap and robust; dedup by session+sequence makes it effectively-once. | Requires sequence tracking. |
| Persistent MQTT session for the backend | Telemetry produced while the backend restarts is not lost (stored as history). | Late data must be distinguished from live data (implemented). |
| `Channel<T>` between MQTT callback and processing | MQTT client thread is never blocked by DB I/O; bounded queue gives backpressure. | In-memory buffer is lost on crash (broker redelivers unacknowledged QoS 1). |
| SQLite | Zero-ops, embedded, transactional; perfect for a single-node demo. | Single writer; not for multi-instance or high-volume time series (use PostgreSQL/TimescaleDB). |
| In-memory latest state + DB | Fast API reads; DB is the source of truth after restart. | Single backend instance only. |
| Polling from the React UI (2–3 s) | Simple and robust. | SignalR/WebSockets would reduce latency and load. |
| Alert rules in code, thresholds in config | Type-safe, testable, explainable. | New rule types require a deployment. |
| Two alerting layers (backend engine + Prometheus) | Stateful site alerts need acknowledgement, incidents and history; pipeline failures must be detected from outside the backend. | Two places to look (bridged by `SiteCriticalAlertsOpen` and the event log). |

## 9. Implementation phases (as executed)

1. Core communication: simulator, gateway, broker, telemetry verified on the wire.
2. Backend: MQTT subscription, SQLite persistence, device state, alert engine, simulation commands, unit tests.
3. Monitoring: Prometheus scrape config, provisioned Grafana datasource and dashboard, verified panel queries.
4. Frontend: React dashboard, device views, alert management, simulation controls.
5. Verification: smoke test, end-to-end failure/recovery test, documentation.
