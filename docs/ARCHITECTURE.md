# Architecture

## 1. Overview

```mermaid
flowchart LR
    subgraph site["One of three identical sites"]
        SIM["simulator-siteXX<br/>physics model<br/>Modbus server, units 1-6"]
        GW["gateway-siteXX<br/>Modbus client<br/>MQTT publisher"]
    end
    MQ[("mosquitto<br/>TLS, accounts and ACL per site")]
    subgraph core["Central application"]
        API["backend-api<br/>ASP.NET Core"]
        DB[("SQLite")]
        UI["frontend<br/>nginx + React"]
    end
    subgraph obs["Monitoring"]
        PROM["prometheus"]
        AM["alertmanager"]
        GRAF["grafana"]
    end
    SIM -- "Modbus TCP, FC04 every 2 s" --> GW
    GW -- "telemetry, status, state" --> MQ
    MQ -- "all sites" --> API
    API -- "commands for one site" --> MQ
    MQ -- "commands" --> SIM & GW
    API --- DB
    UI -- "/api over HTTP, internal" --> API
    PROM -- "/metrics" --> API
    PROM --> AM -- "webhook + token" --> API
    GRAF --> PROM
```

| Service | Responsibility |
|---|---|
| `credentials-init` | One-shot job: CA, certificates, passwords, broker accounts and ACL from the site inventory. Never overwrites a credential. |
| `simulator-site01..03` | Physical model of one facility, exposed as a Modbus TCP server. Applies physical scenarios and the sensor fault. |
| `gateway-site01..03` | Polls the six devices of its site, decodes registers, publishes JSON. Applies telemetry faults. Reports availability through an MQTT Last Will. |
| `mosquitto` | Broker for all sites; enforces which account may use which topic. |
| `backend-api` | Validation, quality, storage, live state, alerts, incidents, maintenance, users, audit, REST API, metrics. |
| `frontend` | TLS end point; serves the React application and forwards `/api`. |
| `prometheus`, `alertmanager`, `grafana` | Trends, platform alerts, notification routing. |

There is one central backend. A site has no backend of its own: it is a pair of simulator and gateway, configured through environment variables and `deploy/config/sites.json`.

## 2. Site identity and isolation

Every facility has a `ups01`. The key is therefore always the pair (site, device), in code `DeviceKey(SiteId, DeviceId)`.

| Where | How the site is part of the identity |
|---|---|
| MQTT | Second topic segment; accounts can only use the topics of their site |
| Ingestion | Topic, payload and inventory must agree on site, gateway, device and device type |
| Memory | `DeviceStateStore` is keyed by `DeviceKey`; gateway and simulator status per site |
| Database | Primary key of devices; part of the unique indexes for telemetry, open alerts and active maintenance |
| Incidents | The correlation key starts with the site, so simultaneous power failures stay separate incidents |
| Commands | Published to the topic of one site and carry the site ID, which the receiver checks |
| API | The site is in the route; the policy checks it, queries filter by it |
| Metrics | Label `site_id` |
| Frontend | The site is in the URL; switching remounts the page, which aborts pending requests and drops all state |

The inventory is validated at start-up by the init job and by the backend. A duplicate or malformed site, gateway or name stops the start.

### Network isolation

```mermaid
flowchart TB
    HOST(["Host, 127.0.0.1 only"])
    subgraph edge["edge"]
        FE["frontend :3443"]
        GR["grafana :3444"]
    end
    subgraph web["web (internal)"]
        BE["backend-api"]
    end
    subgraph monitoring["monitoring (internal)"]
        PR["prometheus"]
        AL["alertmanager"]
    end
    subgraph messaging["messaging (internal)"]
        MO["mosquitto :8883"]
        G1["gateway-site01"]
        G2["gateway-site02"]
    end
    subgraph m1["modbus-site01 (internal)"]
        S1["simulator-site01 :1502"]
    end
    subgraph m2["modbus-site02 (internal)"]
        S2["simulator-site02 :1502"]
    end
    HOST --> FE & GR
    FE --> BE
    GR --> PR --> BE
    PR --> AL --> BE
    BE --> MO
    G1 --> MO
    G2 --> MO
    G1 -- "Modbus" --> S1
    G2 -- "Modbus" --> S2
    S1 -. "MQTT only" .-> MO
    S2 -. "MQTT only" .-> MO
```

`site03` is built the same way. Each simulator is also connected to `messaging`, because it receives commands over MQTT. To keep Modbus out of that network, the simulator resolves the alias `modbus-<site>`, which exists only in its Modbus network, and binds the server to exactly that address. The gateway of another site can neither resolve nor reach it.

## 3. Telemetry flow

```mermaid
sequenceDiagram
    participant S as Simulator
    participant G as Gateway
    participant M as Mosquitto
    participant Q as Channel (10 000)
    participant I as TelemetryIngestionService
    participant D as SQLite
    participant A as AlertManager
    G->>S: read input registers (unit 1)
    S-->>G: 16-bit words
    G->>G: decode, scale, telemetry faults
    G->>M: industrial/site02/ups01/telemetry (QoS 1)
    M->>Q: deliver; acknowledged once queued
    Q->>I: one message at a time
    I->>I: envelope check, sequence check, quality check
    I->>D: sample + device state (one transaction)
    I->>I: publish new live state
    I->>A: trusted values only, if the sample is live
    A->>D: raise, escalate, resolve; incident
```

```json
{
  "schemaVersion": 1, "siteId": "site02", "gatewayId": "gateway02",
  "deviceId": "ups01", "deviceType": "ups",
  "sessionId": "87e06a34548d", "sequence": 1234,
  "timestamp": "2026-12-24T18:00:00.123Z", "pollDurationMs": 1.3,
  "metrics": { "inputVoltage": 230.4, "batteryPercentage": 98.5, "onBattery": false, "status": "normal" },
  "units": { "inputVoltage": "V", "batteryPercentage": "%" }
}
```

* **One reader.** A single service processes the queue in arrival order. That makes sequence checks simple and needs no locks around the decision. At nine messages per second it is mostly idle.
* **Backpressure.** The broker receives the acknowledgement after the message was queued. If the queue is full, the broker keeps the messages.
* **Ready means subscribed.** The backend requests the exact topics of every site and checks each acknowledgement. Until all of them are granted, the link counts as disconnected everywhere: readiness check, simulation commands, site health and `industrial_mqtt_connected` read the same value. If only subscriptions fail, the backend keeps the connection and requests just the missing ones again, with the same backoff as for reconnecting (1 to 30 s). Mosquitto acknowledges a subscription even if the ACL will filter its messages; that case shows up as missing telemetry.
* **Persistent session.** While the backend restarts, the broker queues telemetry. It arrives late and becomes history, not live state.
* **Stored first, then visible.** The in-memory state changes only after the database commit.

Validation, sequence handling and freshness are described in [TELEMETRY_QUALITY.md](TELEMETRY_QUALITY.md).

## 4. Command flow

```mermaid
sequenceDiagram
    actor O as operator
    participant N as nginx
    participant B as Backend
    participant M as Mosquitto
    participant S as Simulator site02
    O->>N: POST /api/sites/site02/simulation/power-failure
    N->>B: + forwarded address and scheme
    B->>B: session, role, site02 allowed, antiforgery token
    B->>B: known scenario, valid device
    B->>M: industrial/site02/simulator/commands (command ID)
    B->>B: audit: operator, Submitted
    B-->>O: 202 with command ID
    M->>S: command
    S->>S: site, scenario, age, duplicate check, then apply
    S->>M: industrial/site02/simulator/state (result per command ID)
    M->>B: state
    B->>B: audit: system, Confirmed
    O->>B: GET .../commands/{id}
    B-->>O: Applied
```

Physical scenarios and the sensor fault go to the simulator, transport faults to the gateway, `reset` to both. A command is *Applied* only when every addressed service has confirmed it, and *Unconfirmed* after 15 s without an answer. A confirmation counts only if topic, site and gateway ID of the state message agree.

The backend keeps pending commands in memory, because they live for seconds. After a backend restart the status request returns 404. The dashboard then ends the command as *Unconfirmed* and says that the site may still have applied it; it also stops by itself after 15 s if the server does not answer. It never sends a command again on its own. The audit log keeps the *Submitted* entry without a confirmation.

## 5. Alerting

**Backend engine** (`Alerts/`). A pure function turns trusted values into conditions; `AlertManager` compares them with the open alerts of the device.

* **Hysteresis:** battery Warning opens below 30 % and closes above 35 %.
* **Escalation in place:** Warning becomes Critical in the same alert and clears an acknowledgement.
* **Recovery delay:** a condition must be observed clear for 5 s without interruption. An outage or a restart [starts the delay again](TELEMETRY_QUALITY.md#recovery-needs-observation).
* **No evidence, no decision:** a rule with an invalid or missing input changes nothing.
* **Acknowledging** records who has seen an alert. It never resolves it.
* **Incidents:** alerts of the same site and domain (power, cooling, communication) share one incident, which closes with its last alert.

| Alert | Severity | Condition |
|---|---|---|
| MainsPowerFailure | Critical | Panel reports mains lost |
| ElectricalOverload | Critical | Panel reports overload |
| UpsOnBattery | Warning | UPS runs from battery |
| UpsBatteryLow | Warning / Critical | < 30 % / < 15 % |
| UpsOutputOff | Critical | UPS status 3 |
| GeneratorRunning | Information | Generator supplies the site |
| GeneratorStartFailure | Critical | Start failed |
| GeneratorFuelLow | Warning / Critical | < 20 % / < 10 % |
| HvacCoolingFailure | Warning | Cooling inactive |
| HighTemperature | Warning / Critical | > 30 °C / > 35 °C |
| SensorFault | Warning | Sensor self-diagnostic |
| CameraStreamUnavailable | Warning | Camera or stream down |
| MeasurementInvalid | Warning | A value failed validation; resolves when the same metric is valid again |
| TelemetryMissing | Critical | No fresh sample for 10 s |
| GatewayOffline | Critical | MQTT Last Will, offline for at least 3 s |

**Prometheus rules** (`deploy/prometheus/rules/`) watch the pipeline from outside:

| Rule | Condition | For |
|---|---|---|
| BackendApiDown | Backend not scraped | 30 s |
| BackendMqttDisconnected | No broker connection, or subscriptions incomplete | 30 s |
| IotGatewayOffline | Gateway offline, per site | 30 s |
| TelemetryPipelineStalled | No accepted sample, per site | 1 min |
| TelemetryRejections | > 0.05 rejected messages/s, per site | 2 min |
| TelemetryIngestionSlow | p95 processing > 250 ms | 5 min |
| IngestionQueueGrowing | > 1000 messages waiting | 1 min |
| MqttConnectionFlapping | > 3 connections in 15 min | |
| ScrapeTargetDown | Prometheus or Alertmanager down | 1 min |
| AlertNotificationsFailing | Webhook failures | 5 min |
| DeviceOffline | Device offline and not in maintenance | 30 s |
| TelemetrySequenceGaps | > 5 samples missing in 5 min, per device | |
| SiteCriticalAlertsOpen | Critical alert open in the backend engine | 15 s |
| SiteWarningsUnresolved | Warning open | 10 min |

Alertmanager groups by alert and site. `IotGatewayOffline` suppresses `DeviceOffline` and `TelemetryPipelineStalled` of the *same* site; `BackendMqttDisconnected` suppresses them for all.

## 6. Maintenance

`MaintenanceService` keeps the active windows in memory and in the database. `StaleDeviceMonitor` runs every second: it closes expired windows first and then evaluates every device. While a window is active, it does not raise a *new* `TelemetryMissing` alert. Nothing else asks for the maintenance state, so no other alert can be hidden. After a restart the windows are loaded before monitoring starts; one that expired meanwhile is closed by the first check.

## 7. Simulation model

The simulator runs a deterministic (seeded) physics model at 2 Hz. Its timings are compressed so that each scenario is visible within 30–90 s, and `SIM_SPEED` multiplies time further.

* **Power failure**: the panel loses mains, so UPS input drops to 0 V and the UPS discharges at about 1.2 %/s × load/50 %. HVAC (not on UPS) stops. After 5 s the generator cranks for 4 s, the voltage ramps up, the ATS transfers, and the UPS returns to mains mode and recharges. When mains is restored, the generator runs an 8 s cooldown and returns to standby.
* **Generator start failure**: the same sequence, but cranking ends in `failed`, so the UPS keeps discharging (Warning at about 65 s, Critical at about 80 s) and the output switches off when the battery is empty, which takes the camera offline too. If the engine is still running when the scenario starts (for example in cooldown right after a previous outage), it is stopped first, so the scenario always demonstrates a failed start.
* **HVAC failure**: the compressor faults, and the room heats as `0.28 °C/s × (45 − T)/23`, crossing 30 °C in about 35 s and 35 °C in about 70 s. After reset the compressor pulls the room back to the 22 °C setpoint.
* **Reset** clears faults, but physical quantities recover gradually (the battery recharges, the room cools). Alerts therefore resolve naturally as the values cross the hysteresis thresholds. History is never deleted.

## 8. Design decisions and trade-offs

| Decision | Why | Trade-off |
|---|---|---|
| One backend for all sites | One place for users, alerts and history | A backend outage affects the view of all sites, not the sites |
| Site inventory as a validated file | Broker ACL and backend cannot disagree; no administration screens | A new site needs a restart |
| Site in the route of every endpoint | Access is decided in one policy, before any controller code | Longer URLs |
| Cookie session instead of tokens in the browser | Same origin; scripts cannot read an `HttpOnly` cookie | Needs antiforgery tokens |
| Site access stored as claims | No database query per request | A changed permission becomes effective at the next revalidation (30 min) or login |
| Single-threaded ingestion | Order and duplicate checks are simple | One slow write delays everything; measured by the queue metrics |
| `synchronous=NORMAL` | Commit without waiting for the disk (~30 ms) | A power failure can lose the last commits |
| Source time decides which gateway session is active | No history of sessions, correct after any number of restarts | Relies on the gateway clock; a clock running ahead can delay a session change by at most the accepted 30 s |
| Rules skip invalid input | A broken sensor cannot clear a real alarm | The alarm stays until good data returns; `MeasurementInvalid` makes that visible |
| Confirmations through state messages | No additional topic or request/response protocol | Results are visible within a second or two, not immediately |
| Bind Modbus to one interface | Isolation without a second container per simulator | Depends on Docker name resolution at start |
| HTTP polling | Simple, robust, enough for 2 s data | More requests than a push channel |
| SQLite | No operation effort for one node | One writer, one backend instance |

## 9. Where to start reading

| Question | File |
|---|---|
| What happens to a sample? | `backend/src/.../Processing/TelemetryIngestionService.cs` |
| Is a value trusted? | `Processing/TelemetryQuality.cs`, `Processing/SequenceTracker.cs` |
| How do alerts live and die? | `Alerts/AlertEvaluator.cs`, `Alerts/AlertManager.cs` |
| Who may do what? | `Security/SiteAccess.cs`, `Security/SecuritySetup.cs`, `Controllers/SiteControllerBase.cs` |
| How is a command sent and confirmed? | `Simulation/SimulationService.cs`, `simulator/app/command_guard.py` |
| How are transport faults produced? | `gateway/app/telemetry_faults.py` |
| Where do credentials come from? | `deploy/init/initialize.py` |
| How does the UI switch sites? | `frontend/src/App.tsx`, `frontend/src/route.ts` |
