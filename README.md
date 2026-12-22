# Industrial IoT Monitoring Platform

A containerised, end-to-end monitoring platform for a **critical-infrastructure site** (UPS, standby generator, HVAC, electrical distribution, CCTV and environmental sensing). It uses real **Modbus TCP** and **MQTT** communication, a **C# / .NET 10** backend with alerting and incident management, **Prometheus + Grafana** observability and a **React** operations dashboard.

> **Simulated hardware, real software.** The field devices are a Python physics model behind a real Modbus TCP server. Everything after that is functional software doing what it would do with physical equipment: protocol polling, decoding, MQTT transport, validation, persistence, alerting, metrics and dashboards.

![React dashboard during a generator start failure](docs/screenshots/overview-incident.png)

## Contents
[Problem](#problem-statement) · [Architecture](#architecture) · [Stack](#technology-stack) · [Quick start](#installation-and-startup) · [Try it: two scenarios](#try-it-two-scenarios) · [URLs](#dashboard-access) · [Devices & registers](#device-inventory) · [MQTT](#mqtt-topic-structure) · [API](#rest-api) · [Alerting](#alerting-two-layers) · [Scenarios](#simulation-scenarios) · [Testing](#testing) · [Troubleshooting](#troubleshooting) · [Design](#design-decisions) · [Security](#security-considerations) · [Limitations](#current-limitations) · [Future](#future-improvements)

## Problem statement

Facilities such as data centres, telecom sites and hospitals depend on a chain of electromechanical systems: utility mains, an automatic transfer switch, a standby generator, UPS systems, cooling and security systems. These devices speak industrial protocols (typically Modbus) and live on isolated OT networks. Operators need one place that answers questions like these:

* *Is the site on mains, generator or battery right now? How long until the battery is empty?*
* *Is the server room overheating because the HVAC failed or because it lost power?*
* *Has a device stopped reporting, or is it genuinely healthy?*
* *Which alerts belong to the same incident, and when did it start and end?*

## Project objectives

* Integrate physical-infrastructure concepts (power path, UPS behaviour, generator start sequence, thermal behaviour) with modern software engineering.
* Use real industrial communication: Modbus TCP polling and register decoding, then MQTT publish/subscribe with QoS, Last Will and duplicate handling.
* Build a clean ASP.NET Core backend: dependency injection, `BackgroundService`, EF Core, async I/O, structured logging, validation and OpenAPI.
* Implement credible alerting: deduplication, escalation, hysteresis, recovery delay, acknowledgement and incident correlation.
* Provide observability (Prometheus metrics, provisioned Grafana) and an operator UI.
* Make failures **demonstrable and repeatable** through interactive scenarios that travel the real data path.

## Architecture

```mermaid
flowchart LR
    SIM["device-simulator<br/>Python · PyModbus<br/>6 Modbus unit IDs"] -- "Modbus TCP :1502<br/>poll every 2 s" --> GW["iot-gateway<br/>Python · PyModbus + Paho"]
    GW -- "MQTT QoS 1<br/>telemetry / status / LWT" --> MQ[("Mosquitto 2<br/>ACLs")]
    MQ -- "subscribe" --> API["backend-api<br/>ASP.NET Core .NET 10<br/>MQTTnet · EF Core"]
    API -- "simulation commands" --> MQ
    MQ -- "commands" --> SIM
    API --- DB[("SQLite")]
    PROM["Prometheus<br/>12 alert rules"] -- "scrape /metrics 5 s" --> API
    PROM -- "firing / resolved" --> AM["Alertmanager<br/>group · inhibit"]
    AM -- "webhook (Bearer token)" --> API
    GRAF["Grafana"] --> PROM
    UI["React + nginx"] -- "/api" --> API
```

**Data flow:** the simulator's physics model updates input registers. The gateway reads them (FC04), decodes and scales them, and publishes JSON to `industrial/site01/{device}/telemetry` with QoS 1. The backend validates, de-duplicates and stores each message, updates the live device state and metrics, and evaluates alert rules. The React UI polls the REST API, and Prometheus scrapes `/metrics` for Grafana. Prometheus also evaluates alert rules for the health of the pipeline itself; Alertmanager groups and inhibits them and delivers them to the backend event log. Simulation commands go the other way (REST → MQTT → simulator) and change the **physical model**, never the telemetry.

Details: **[docs/ARCHITECTURE.md](docs/ARCHITECTURE.md)**.

## Technology stack

| Layer | Technology (pinned) |
|---|---|
| Device simulator | Python 3.12, PyModbus 3.11.4 (async Modbus TCP server), Paho MQTT 2.2.0 |
| IoT gateway | Python 3.12, PyModbus 3.11.4 client, Paho MQTT 2.2.0, JSON structured logging |
| Broker | Eclipse Mosquitto 2.0.20 (auth + ACLs + persistence) |
| Backend | C# 14 / .NET 10, ASP.NET Core Web API, MQTTnet 5.2, EF Core 10 + SQLite, Microsoft.AspNetCore.OpenApi + Swagger UI, prometheus-net 8.2.1 |
| Tests | pytest 9.2, xUnit 2.9.3, bash/curl end-to-end scripts |
| Monitoring | Prometheus 2.51.0 (+ alerting rules, promtool-tested), Alertmanager 0.27.0, Grafana 10.4.2 (provisioned) |
| Frontend | React 19, TypeScript 5.9, Vite 8, Tailwind CSS 4, Recharts 3, nginx 1.27 |
| Infrastructure | Docker, Docker Compose v2, multi-stage builds, named volumes, health checks |

## Installation and startup

**Requirements:** Docker Engine or Docker Desktop with Compose v2. Nothing else: no .NET SDK, Python, Node.js or databases on the host. The test scripts use `curl` and `python3` (standard library only).

```bash
git clone https://github.com/libermanofri/industrial-iot-monitoring-platform.git && cd industrial-iot-monitoring-platform
cp .env.example .env        # optional: change ports, simulation speed, ...
docker compose up -d --build
./scripts/smoke-test.sh     # verifies the whole pipeline (~1 min)
```

The first build takes a few minutes (it restores NuGet and npm packages). Credentials are generated automatically on first start.

```bash
docker compose ps                    # status of all services
docker compose logs -f iot-gateway   # follow a service
docker compose stop                  # stop (keeps containers + data)
docker compose down                  # remove containers (keeps data volumes)
docker compose down -v               # remove everything incl. history and credentials
```

## Try it: two scenarios

Open the dashboard (http://localhost:3100) and check that it shows 6 devices online, power source *Utility mains* and no open alerts. If not, run `./scripts/reset-demo.sh` first. Trigger each scenario from **Simulation Control** or with the `curl` command, then watch **Overview** and **Alerts & Incidents**. Times are approximate and assume a fully charged UPS battery.

### 1. Power failure, generator works

```bash
curl -X POST localhost:8080/api/simulation/power-failure
```

| Time | What to look at |
|---|---|
| ~3 s | Power source changes to *UPS battery* and UPS input voltage drops to 0 V. Alerts: `MainsPowerFailure` (Critical), `UpsOnBattery` and `HvacCoolingFailure` (Warning; the HVAC is not UPS-backed) |
| 5–10 s | Generator goes from *Standby* to *Cranking*; the battery drops to about 90 % |
| ~10–13 s | Generator *Running*, power source *Generator*, battery recharging, cooling back on |
| ~20 s | `UpsOnBattery` and `HvacCoolingFailure` resolve on their own. `MainsPowerFailure` stays open, because the mains are still down |

**What it shows:** the backup chain works, so the load never loses power. The **Incidents** tab groups all four alerts into one *Power supply disruption* incident.

Before the next scenario, run `./scripts/reset-demo.sh`. It restores the mains and waits until all alerts have resolved.

### 2. Power failure, generator fails to start

```bash
curl -X POST localhost:8080/api/simulation/generator-start-failure
```

| Time | What to look at |
|---|---|
| ~3 s | Same start as scenario 1: the site runs on the UPS battery |
| ~12 s | Generator *Failed*, `GeneratorStartFailure` (Critical). The power source stays *UPS battery* |
| ~40 s | No cooling, so the room passes 30 °C: `HighTemperature` (Warning, then Critical above 35 °C at ~70 s) |
| ~65–80 s | `UpsBatteryLow` opens as Warning (< 30 %), then the same alert **escalates** to Critical (< 15 %) |
| ~95 s | Battery empty: `UpsOutputOff` (Critical), power source *No supply*, and the camera goes offline because the UPS feeds it |

**What it shows:** one failed component cascades through power, cooling and security. Run `./scripts/reset-demo.sh` and watch the alerts clear gradually as the battery recharges and the room cools.

### Following the flow

A trigger never writes a value or an alert directly. It changes the simulated equipment, and the result comes back through the full pipeline:

`REST → MQTT command → simulator → Modbus registers → gateway → MQTT telemetry → backend → alerts → dashboard / Grafana`

| Stage | Where to see it |
|---|---|
| Command received | **Simulation Control** → *Last command: applied* |
| Telemetry on the wire | `mosquitto_sub` command under [MQTT topic structure](#mqtt-topic-structure); look at `inputVoltage` and `batteryPercentage` of `ups01` |
| Alert lifecycle | **Alerts & Incidents** → *Active alerts*, *Incidents*, *Event log* |
| Trends | Grafana (http://localhost:3101): voltages, UPS battery, temperature |

A longer guided walkthrough is in [docs/DEMO.md](docs/DEMO.md).

## Dashboard access

| What | URL | Credentials |
|---|---|---|
| React operations dashboard | http://localhost:3100 | none (localhost only) |
| Grafana dashboard | http://localhost:3101 | anonymous read-only; admin: `admin` / see below |
| Backend Swagger UI | http://localhost:8080/swagger | none |
| OpenAPI document | http://localhost:8080/openapi/v1.json | |
| Backend metrics | http://localhost:8080/metrics | |
| Prometheus (alerts: `/alerts`) | http://localhost:9091 | |
| Alertmanager | http://localhost:9094 | |

```bash
# Grafana admin password (generated on first start, stored in the local-secrets volume)
docker compose exec grafana cat /run/local-secrets/grafana_admin_password
```

Ports are configurable in `.env`. Prometheus defaults to **9091** and Alertmanager to **9094**, because 9090 and 9093 are commonly taken by another local monitoring stack.

## Screenshots

Captured from the running stack with headless Chromium (Playwright), during a `generator-start-failure` scenario plus a `device-communication-loss` of `sensor01`.

| | |
|---|---|
| ![Overview, normal operation](docs/screenshots/overview-normal.png) **Overview**: normal operation; the charts show earlier test scenarios and a gap during a stack restart | ![Active alerts](docs/screenshots/alerts-active.png) **Active alerts**: escalated battery alert, acknowledged mains failure that stays open |
| ![Incidents](docs/screenshots/incidents.png) **Incidents**: correlated power, cooling and communication incidents with durations | ![Device offline](docs/screenshots/devices-offline.png) **Devices**: communication loss; last known values are explicitly marked as not current |
| ![Simulation control](docs/screenshots/simulation.png) **Simulation Control**: scenarios, current state, last command result | ![Grafana](docs/screenshots/grafana.png) **Grafana**: provisioned dashboard during the outage |
| ![Prometheus alerts](docs/screenshots/prometheus-alerts.png) **Prometheus**: alert rules during a `sensor01` communication loss | ![Grafana alerting row](docs/screenshots/grafana-prometheus-alerting.png) **Grafana**: Prometheus alerting row (firing, suppressed, webhook deliveries, rule list) |

## Device inventory

| ID | Device | Type | Modbus unit | Location | Power source |
|---|---|---|---|---|---|
| `ups01` | UPS 01 (20 kVA) | ups | 1 | Electrical room | Panel (mains/generator), battery |
| `generator01` | Diesel Generator 01 | generator | 2 | Generator yard | n/a |
| `hvac01` | CRAC Unit 01 | hvac | 3 | Server room | Panel (**not** UPS-backed) |
| `panel01` | Main Distribution Panel | electrical_panel | 4 | Electrical room | Mains or generator via ATS |
| `camera01` | IP Camera, Main Entrance | ip_camera | 5 | Main entrance | UPS output |
| `sensor01` | Environmental Sensor, Cold Aisle | environmental_sensor | 6 | Server room | n/a |

### Modbus register map (summary)

All telemetry is read with **FC04 (input registers)** from `device-simulator:1502`, with one unit ID per device. `raw = value × scale`, and `uint32` values are high word first. The full table with types and notes is in **[docs/REGISTER_MAP.md](docs/REGISTER_MAP.md)**.

| Unit | Addr 0 | 1 | 2 | 3 | 4 | 5 | 6 | 7 |
|---|---|---|---|---|---|---|---|---|
| 1 UPS | inputV ×10 | outputV ×10 | battery % ×10 | load % ×10 | runtime min | onBattery | mains | status |
| 2 Generator | running | fuel % ×10 | engine °C ×10 (int16) | outputV ×10 | hours ×10 (u32 hi) | (u32 lo) | startFailure | state |
| 3 HVAC | temp °C ×10 (int16) | RH % ×10 | coolingActive | compressor | setpoint ×10 | fault | | |
| 4 Panel | V ×10 | A ×10 | W (u32 hi) | (u32 lo) | mains | overload | Hz ×100 | |
| 5 Camera | online | latency ms | stream | fps ×10 | | | | |
| 6 Sensor | temp °C ×10 (int16) | RH % ×10 | available | | | | | |

## MQTT topic structure

```
industrial/{siteId}/{deviceId}/telemetry      gateway -> backend    QoS 1, not retained
industrial/{siteId}/{deviceId}/status         gateway -> backend    QoS 1, device online/offline + reason
industrial/{siteId}/{gatewayId}/availability  gateway -> backend    QoS 1, retained, Last Will = offline
industrial/{siteId}/simulator/commands        backend -> simulator  QoS 1, not retained
industrial/{siteId}/simulator/state           simulator -> backend  QoS 1, retained
```

Watch the live traffic with the read-only `monitor` account:

```bash
docker compose exec mosquitto sh -c 'mosquitto_sub -u monitor -P "$(cat /run/local-secrets/mqtt_monitor_password)" -t "industrial/#" -v'
```

## REST API

| Method | Path | Description |
|---|---|---|
| GET | `/health` · `/health/ready` | Liveness · readiness (SQLite + MQTT) |
| GET | `/api/overview` | Site summary: device counts, alert counts, power source, battery, generator, temperatures, recent incidents |
| GET | `/api/devices` · `/api/devices/{id}` | Devices with live status, last-seen time and latest values (`metricsAreLive` = false when offline) |
| GET | `/api/devices/{id}/telemetry?minutes=15&limit=500` | History in a bounded window (`from`/`to`, max 24 h, max 2000 points) |
| GET | `/api/alerts?status=&severity=&deviceId=&page=` | All alerts, paged |
| GET | `/api/alerts/active` · `/api/alerts/history` | Open alerts · resolved alerts (paged) |
| POST | `/api/alerts/{id}/acknowledge` | Acknowledge (does **not** resolve) |
| GET | `/api/incidents` | Correlated incidents with their alerts |
| GET | `/api/events` | Audit/event log, paged |
| GET | `/api/simulation/scenarios` · `/api/simulation/state` | Scenario list · current simulator state |
| POST | `/api/simulation/{scenario}` | Trigger a scenario (`reset` included); `?deviceId=` for communication loss |
| GET | `/metrics` | Prometheus metrics |
| POST | `/api/integrations/alertmanager` | Alertmanager webhook receiver (`Authorization: Bearer` token from the local-secrets volume); writes firing/resolved Prometheus alerts to the event log |

```bash
curl -s localhost:8080/api/overview | python3 -m json.tool
curl -s "localhost:8080/api/devices/ups01/telemetry?minutes=5&limit=3"
curl -s -X POST localhost:8080/api/simulation/power-failure
curl -s localhost:8080/api/alerts/active
curl -s -X POST localhost:8080/api/alerts/<id>/acknowledge -H 'Content-Type: application/json' -d '{"acknowledgedBy":"alice"}'
curl -s -X POST "localhost:8080/api/simulation/device-communication-loss?deviceId=camera01"
curl -s -X POST localhost:8080/api/simulation/reset
```

Exported metrics include `industrial_device_online`, `industrial_device_last_seen_timestamp_seconds`, `industrial_ups_battery_percent`, `industrial_ups_input_voltage_volts`, `industrial_ups_output_voltage_volts`, `industrial_generator_running`, `industrial_generator_state`, `industrial_generator_fuel_percent`, `industrial_temperature_celsius`, `industrial_humidity_percent`, `industrial_power_consumption_watts`, `industrial_active_alerts{severity}`, `industrial_telemetry_messages_total`, `industrial_telemetry_errors_total{reason}`, `industrial_telemetry_duplicates_total` and `industrial_mqtt_connected`, plus an ingestion-latency histogram. Labels are bounded (device IDs, severities, fixed reasons).

## Alerting: two layers

Alerts are split by what each layer can actually know, and no threshold is defined twice.

| Layer | Where | Covers | Why there |
|---|---|---|---|
| Site / equipment alerts | Backend alert engine (C#) | Mains failure, UPS battery, generator, temperature, overload, camera, device communication loss | Needs state: acknowledgement that does not resolve, hysteresis, recovery delay, escalation, incident correlation, history in SQLite |
| Platform health | Prometheus rules → Alertmanager | Backend down, backend ↔ MQTT disconnected, gateway offline (LWT), telemetry pipeline stalled, rejected/slow ingestion, MQTT flapping, scrape targets down, failing notifications | The backend cannot reliably report its own failure ("who watches the watcher") |
| Bridge | Prometheus rule | `SiteCriticalAlertsOpen` (≥ 1 critical site alert for 15 s), `SiteWarningsUnresolved` (warnings open > 10 min) | Lets site alerts use Alertmanager routing (in production: e-mail, Teams/Slack, on-call) |

Rules: [`infrastructure/prometheus/rules/industrial-alerts.yml`](infrastructure/prometheus/rules/industrial-alerts.yml), with promtool unit tests in [`tests/prometheus/`](tests/prometheus/industrial-alerts.test.yml). Routing: [`infrastructure/alertmanager/alertmanager.yml`](infrastructure/alertmanager/alertmanager.yml).

* **Delivery:** Alertmanager sends notifications to a local webhook in the backend, authenticated with a generated bearer token. They appear in the dashboard under **Alerts & Incidents → Event log** (category `Prometheus`). No external service is needed. Repeated notifications are logged only when an alert's state changes.
* **Inhibition:** while `IotGatewayOffline` or `BackendMqttDisconnected` fires, the resulting `DeviceOffline` and `TelemetryPipelineStalled` symptoms are suppressed, so one root-cause notification arrives instead of seven.
* **Try it:** stop the gateway with `docker compose stop iot-gateway`. After about 30 s, Prometheus `/alerts` shows `IotGatewayOffline` plus six `DeviceOffline` alerts, and Alertmanager (http://localhost:9094) delivers only `IotGatewayOffline`; the others are marked suppressed. Restart it with `docker compose start iot-gateway`.

Note: the Prometheus **Alerts** page only lists rules evaluated by Prometheus. Equipment alerts are on the React Alerts page and in Grafana, or in Prometheus as the metric `industrial_active_alerts`.

## Simulation scenarios

Trigger them from the **Simulation Control** page, with `curl`, or with `./scripts/demo.sh`. Every scenario is a validated MQTT command to the simulator. Its effect returns through Modbus → gateway → MQTT → backend.

| Scenario | What happens physically | Expected alerts (approx. time) |
|---|---|---|
| `power-failure` | Mains lost → UPS on battery, HVAC stops → generator cranks after 5 s, runs at ~10 s, ATS transfers, UPS recharges | MainsPowerFailure (Critical), UpsOnBattery (Warning, resolves ~20 s), HvacCoolingFailure (Warning, resolves), GeneratorRunning (Info) – all in one **power incident** |
| `generator-start-failure` | Mains lost **and** generator fails to crank → UPS keeps discharging, room heats | + GeneratorStartFailure (Critical), UpsBatteryLow Warning (~65 s) → **escalates** to Critical (~80 s), HighTemperature |
| `hvac-failure` | Compressor fault → temperature rises | HvacCoolingFailure (Warning), HighTemperature Warning > 30 °C (~35 s) → Critical > 35 °C (~70 s) |
| `device-communication-loss` | Chosen unit ID stops answering Modbus (default `sensor01`) | TelemetryMissing (Critical) after 10 s; device shown offline, values marked "last known" |
| `low-ups-battery` | Failing battery string drains while on mains | UpsBatteryLow Warning → Critical |
| `low-generator-fuel` | Fuel leak, 2.5 %/s | GeneratorFuelLow Warning < 20 % → Critical < 10 % |
| `camera-offline` | Camera goes offline | CameraStreamUnavailable (Warning) |
| `electrical-overload` | +9 kW load, panel > 20 kW for 2 s | ElectricalOverload (Critical) |
| `reset` | Clears all faults. Values recover **gradually** (battery recharges, room cools); fuel is refilled | Alerts auto-resolve after hysteresis + 5 s recovery delay; history is kept |

Scenarios can be combined, and the seeded model makes them repeatable. `SIM_SPEED` in `.env` accelerates the model. To wait for a clean state, run `./scripts/reset-demo.sh`.

## Testing

| Level | Command | What it covers |
|---|---|---|
| Unit (Python) | `docker build --target test simulator` / `gateway` | Register encoding/decoding and scaling, int16/uint32, enums, scenario physics (power failure sequence, start failure, HVAC heating/recovery, overload trip, reset) |
| Unit + integration (.NET) | `docker build --target test backend` | Alert thresholds and hysteresis, deduplication, escalation/de-escalation, recovery delay, acknowledgement semantics, incident correlation, telemetry validation, duplicate/retained/late messages, stale detection and its suppression (in-memory SQLite, controllable clock) |
| Alert rules | `promtool test rules` (in `run-unit-tests.sh`) | Prometheus rules against the exact label shapes the backend exports (`for:` durations, recovery, annotations); `promtool check config` and `amtool check-config` |
| All unit tests | `./scripts/run-unit-tests.sh` | All of the above |
| Smoke | `./scripts/smoke-test.sh` | Acceptance criteria 1–10 against the running stack (Modbus read, MQTT on the wire, backend ingestion, SQLite history, REST, Prometheus targets, alert rules loaded and Alertmanager connected, webhook authentication, Grafana provisioning, every dashboard query returns data, UI + proxy) |
| End-to-end | `./tests/e2e/failure-and-recovery.sh` | Criteria 11–15: power failure incident + acknowledgement, start failure with Warning→Critical escalation and recovery, the Prometheus → Alertmanager → webhook chain (firing and resolved), communication loss, broker and gateway restarts with automatic recovery, history surviving `docker compose down`/`up` (~7 min) |

Results recorded during development are in [docs/TEST_RESULTS.md](docs/TEST_RESULTS.md).

## Troubleshooting

| Symptom | Check |
|---|---|
| A port is in use | `ss -ltn \| grep 3100` and change it in `.env` (e.g. `PROMETHEUS_PORT=9092`), then `docker compose up -d` |
| Devices offline | `docker compose logs iot-gateway` (timeouts or refused connections per device); `docker compose ps device-simulator` |
| No data in the backend | `curl localhost:8080/health/ready` (MQTT status); watch the broker with `mosquitto_sub` (see above); `docker compose logs mosquitto` for auth/ACL denials |
| Prometheus "Alerts" page empty | Expected in a healthy stack: it shows Prometheus rules only (inactive = green). Make sure you opened **9091**, not another Prometheus on 9090. Equipment alerts are on the React Alerts page |
| Grafana panels empty | Prometheus → Status → Targets (`backend-api` must be UP); `curl localhost:8080/metrics \| grep industrial_` |
| Values frozen | They shouldn't be: offline devices lose their Prometheus series and the UI marks values "last known". Check `GET /api/devices/{id}` → `communicationStatus` |
| Reset doesn't clear alerts immediately | Expected: values recover gradually and alerts resolve after hysteresis plus a 5 s recovery delay (`./scripts/reset-demo.sh` waits for it) |
| Start from scratch | `docker compose down -v && docker compose up -d --build` (deletes history and credentials) |

Modbus diagnostics from inside the network:

```bash
docker compose exec iot-gateway python -c "from pymodbus.client import ModbusTcpClient as C; c=C('device-simulator',port=1502); c.connect(); print(c.read_input_registers(0,count=8,device_id=1).registers)"
```

## Design decisions

* **Separate gateway:** protocol translation stays at the edge, so the backend only knows MQTT and JSON. A real Raspberry Pi with an RS-485 HAT could run the same gateway.
* **One Modbus connection per device:** a dead device never stalls healthy ones.
* **QoS 1 + idempotent consumer:** at-least-once delivery, made effectively-once by `sessionId` + `sequence` deduplication and a unique DB index.
* **Live vs. history:** late or retained data is kept as history but never presented as current state or used to raise or resolve alerts.
* **Alert lifecycle in one place:** a pure evaluator (easy to test) plus a serialized reconciler (dedup, escalation, recovery delay, incidents).
* **Never show stale data as healthy:** offline devices' metrics are withdrawn from Prometheus, returned as `metricsAreLive: false`, and shown as "last known" in the UI.
* **SQLite + EF Core:** zero operations for a single node. Swapping in PostgreSQL is a provider change.

More in [docs/ARCHITECTURE.md § Design decisions](docs/ARCHITECTURE.md#8-design-decisions-and-trade-offs).

## Security considerations

* All published ports bind to **127.0.0.1**. MQTT and Modbus are **not published** at all (internal Docker network only).
* MQTT: `allow_anonymous false`, with **one account per service and topic ACLs** (the gateway can only publish telemetry, the simulator can only read commands, the monitor account is read-only).
* Credentials are **generated on first start** (`secrets-init`) into a Docker volume and are never committed. `.env` is git-ignored.
* Containers run as **non-root** (Python services and backend), with no privileged mode and memory limits on every service.
* Simulation commands are validated against an allow-list of scenarios and devices, and they control **simulated devices only**.
* Not production-hardened: no TLS on MQTT/HTTP, no API authentication, and Grafana anonymous viewer is enabled for the demo. Modbus TCP itself has no authentication; real deployments isolate it in OT network segments.

## Current limitations

* Hardware is simulated. Register maps are realistic but not those of a specific vendor.
* Single site, single gateway, single backend instance (in-memory latest state, SQLite single writer).
* `EnsureCreated` instead of EF Core migrations, so schema changes need a fresh volume.
* The UI polls every 2–5 s (no push updates). There is no authentication or user management.
* Time is compressed in the simulator (fast battery drain, accelerated operating hours).
* Alert rules are code with configurable thresholds, not user-editable at runtime. Alertmanager only notifies the local backend webhook (no e-mail/SMS/on-call integration is configured), and it runs as a single instance.

## Future improvements

* Real hardware: Raspberry Pi gateway with RS-485/Modbus RTU, vendor register profiles loaded from configuration.
* MQTT over TLS with client certificates, API authentication (OIDC) and role-based acknowledgement.
* PostgreSQL/TimescaleDB, EF Core migrations, downsampling for long-term history.
* SignalR push to the UI, real notification channels in Alertmanager (e-mail, Teams/Slack, on-call), maintenance windows.
* OpenTelemetry tracing across services.
* Multi-site topics and a fleet view; deployment to AWS (IoT Core or MQTT on ECS, ECS/EKS for services, RDS).

## Repository layout

```
simulator/        Python Modbus TCP device simulator (physics model, command listener) + tests
gateway/          Python IoT gateway (Modbus client -> MQTT) + tests
backend/          ASP.NET Core API (src/) and xUnit tests (tests/)
frontend/         React + TypeScript + Tailwind dashboard, nginx config
infrastructure/   mosquitto (config, ACL, entrypoint), prometheus (+ alert rules), alertmanager, grafana provisioning + dashboard, secrets generator
scripts/          smoke-test.sh, demo.sh, reset-demo.sh, run-unit-tests.sh
tests/e2e/        end-to-end failure and recovery test
tests/prometheus/ promtool unit tests for the alerting rules
docs/             ARCHITECTURE.md, REGISTER_MAP.md, DEMO.md, TEST_RESULTS.md, screenshots/
compose.yaml      the whole stack
```
