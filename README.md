# Industrial IoT Monitoring Platform

One operations view for several **critical-infrastructure facilities**: UPS, standby generator, cooling, electrical distribution, camera and environmental sensing. The platform uses real **Modbus TCP** and **MQTT over TLS**, a **C# / .NET 10** backend with alerting, incidents, users and permissions, **Prometheus + Grafana** observability and a **React** dashboard.

> **Simulated hardware, real software.** The field devices are a Python physics model behind a real Modbus TCP server. Everything after that is functional software doing what it would do with physical equipment.

![Fleet overview during a generator failure in one facility](docs/screenshots/fleet-incident.png)

**Version 2** monitors three independent facilities with 18 devices. New compared with version 1: fleet view, users with roles and site access, audit log, TLS on every external and MQTT connection, isolated networks, telemetry quality checks, telemetry fault simulation, maintenance mode, database migrations and one verification command.

## Contents
[Quick start](#quick-start) · [Try it](#try-it) · [Screenshots](#screenshots) · [Architecture](#architecture) · [Sites and devices](#sites-and-devices) · [Users](#users-and-permissions) · [API](#rest-api) · [Alerting](#alerting) · [Simulation](#simulation-scenarios) · [Testing](#testing) · [Troubleshooting](#troubleshooting) · [Limitations](#current-limitations)

| Document | Content |
|---|---|
| [Architecture](docs/ARCHITECTURE.md) | Services, data flow, networks, alert engine, design decisions |
| [Security](docs/SECURITY.md) | Accounts, authorization, audit, certificates, MQTT ACL, limitations |
| [Telemetry quality](docs/TELEMETRY_QUALITY.md) | Valid ranges, sequence gaps, freshness, fault simulation, metrics |
| [Database](docs/DATABASE.md) | Schema, migrations, startup checks, version 1 separation |
| [Demo guide](docs/DEMO.md) | Five-minute walkthrough |
| [Register map](docs/REGISTER_MAP.md) | Modbus registers |
| [Test results](docs/TEST_RESULTS.md) | Recorded verification runs |

## Problem statement

Data centres, telecom sites and hospitals depend on a chain of electromechanical systems that speak industrial protocols and live on isolated networks. A team that operates several of them needs to answer:

* *Which site needs attention now, and are the others really healthy or just silent?*
* *Is this a failed generator or a broken sensor?*
* *Which alerts belong to the same incident?*
* *Who acknowledged it, and who started that command?*

## Quick start

**Requirements:** Docker Engine 26+ or a current Docker Desktop, with Compose 2.26+. The scripts also use `curl` and `python3` (standard library only).

```bash
git clone https://github.com/libermanofri/industrial-iot-monitoring-platform.git && cd industrial-iot-monitoring-platform
docker compose up -d --build       # the first build takes a few minutes
./scripts/show-credentials.sh      # generated demo passwords
```

| What | URL | Login |
|---|---|---|
| Dashboard | https://localhost:3443 | `admin`, `operator` or `viewer` |
| Swagger UI | https://localhost:3443/swagger | sign in to the dashboard as `admin` first |
| Grafana | https://localhost:3444 | `admin` with its own generated password |

Passwords, tokens and certificates are generated on the first start. The browser warns about the certificate until you [trust the local CA](docs/SECURITY.md#certificates-and-https); this project never changes your trust store.

```bash
./scripts/smoke-test.sh            # checks the running stack (~1 min)
docker compose stop                # stop; `start` continues
docker compose down                # remove containers, keep data
docker compose down -v             # remove everything, including history and passwords
```

Ports and other settings: copy `.env.example` to `.env`. Version 2 can run next to version 1; see [Database](docs/DATABASE.md#version-1).

## Try it

Sign in as `admin` and open **Fleet**.

1. **One site fails.** Choose *Haifa Data Center* → **Simulation Control** → *Generator start failure*. The feedback changes from *Submitted* to *Applied* when the site confirms. The Haifa card becomes *Critical*; the other two stay *Healthy*. In **Alerts & Incidents**, one *Power supply disruption* incident collects the alerts.
2. **A sensor lies.** Trigger *Sensor out of range* for `sensor01`. **Devices** shows the rejected value, the reason and the last good value. No temperature alert is raised, because the reading is not evidence of heat.
3. **Reset** the site. Values recover gradually and the alerts resolve by themselves.

A trigger never writes a value or an alert. It changes the simulated equipment, and the result returns through the whole pipeline:

`HTTPS → MQTT command → simulator → Modbus registers → gateway → MQTT telemetry → validation → alerts → dashboard`

[docs/DEMO.md](docs/DEMO.md) has a five-minute walkthrough; `./scripts/demo.sh` runs a guided version in the terminal.

## Screenshots

Captured from the running stack with headless Chromium.

| | |
|---|---|
| ![Devices with an invalid reading](docs/screenshots/devices-invalid.png) **Devices**: an impossible sensor value is rejected; the last good value and its time stay visible | ![Telemetry health](docs/screenshots/telemetry-health.png) **Telemetry Health**: rate, delays, gaps, duplicates and late samples per device |
| ![Simulation control](docs/screenshots/simulation.png) **Simulation Control**: physical failures and telemetry faults, with confirmation from the site | ![Audit log](docs/screenshots/audit-log.png) **Audit Log**: submitted and confirmed commands, logins, maintenance |
| ![Site overview](docs/screenshots/overview-incident.png) **Site overview** during a generator failure | ![Operator view](docs/screenshots/fleet-operator.png) **Operator**: sees Haifa only, also in the totals |
| ![Incidents](docs/screenshots/incidents.png) **Incidents**: correlated alerts of one site | ![Grafana](docs/screenshots/grafana.png) **Grafana**: all sites, for administrators |

## Architecture

```mermaid
flowchart LR
    subgraph S1["site01 Tel Aviv"]
        SIM1["simulator"] -- "Modbus TCP" --> GW1["gateway01"]
    end
    subgraph S2["site02 Haifa"]
        SIM2["simulator"] -- "Modbus TCP" --> GW2["gateway02"]
    end
    subgraph S3["site03 Beer Sheva"]
        SIM3["simulator"] -- "Modbus TCP" --> GW3["gateway03"]
    end
    GW1 & GW2 & GW3 -- "telemetry" --> MQ[("Mosquitto<br/>TLS 8883, ACL per site")]
    MQ <--> API["backend-api<br/>ASP.NET Core"]
    API --- DB[("SQLite")]
    PROM["Prometheus"] -- "scrape" --> API
    PROM --> AM["Alertmanager"] -- "webhook" --> API
    GRAF["Grafana"] --> PROM
    UI["nginx + React<br/>HTTPS 3443"] -- "/api" --> API
```

The three sites use the same two images with different configuration. A gateway polls six devices every 2 s, decodes the registers and publishes JSON with QoS 1. The backend checks identity and quality, removes duplicates, stores the sample, updates the live state and evaluates alert rules. Commands travel the other way to exactly one site (not drawn for clarity).

| Layer | Technology |
|---|---|
| Simulator, gateway | Python 3.12, PyModbus 3.11, Paho MQTT 2.2 |
| Broker | Eclipse Mosquitto 2.0 |
| Backend | C# 14 / .NET 10, ASP.NET Core Identity, EF Core 10 + SQLite, MQTTnet 5 |
| Frontend | React 19, TypeScript, Tailwind CSS 4, Recharts, nginx |
| Monitoring | Prometheus, Alertmanager, Grafana (provisioned) |
| Tests | xUnit, pytest, promtool, Python acceptance suite |

## Sites and devices

| Site | Facility | Gateway |
|---|---|---|
| `site01` | Tel Aviv Data Center | `gateway01` |
| `site02` | Haifa Data Center | `gateway02` |
| `site03` | Beer Sheva Data Center | `gateway03` |

Every site has the same six devices: `ups01`, `generator01`, `hvac01`, `panel01`, `camera01`, `sensor01`. The device ID alone is ambiguous on purpose. A device is always identified by **(site, device)**: in topics, database keys, caches, incidents, metrics and URLs.

**Adding a site** needs no code: one entry in `deploy/config/sites.json` (it drives the backend, the broker accounts and the ACL), plus a simulator, a gateway and a network in `compose.yaml`, copied from an existing site.

### Site health

One state per site; the first match wins:

| State | When |
|---|---|
| Offline | The gateway has reported offline |
| Unknown | The backend cannot judge: not connected to the broker, or connected for less than 20 s |
| Offline / Unknown | No device delivers fresh data: Offline if the site has reported before, otherwise Unknown |
| Critical | At least one critical alert is open |
| Warning | A warning is open, a device is offline, or a reading is invalid |
| Healthy | All devices deliver fresh, valid data |

Silence is never reported as healthy, and neither are devices that were online before the backend lost its connection. Open critical alerts stay visible on the card of an offline or unknown site.

## MQTT topics

```
industrial/{site}/{device}/telemetry      gateway -> backend     QoS 1, not retained
industrial/{site}/{device}/status         gateway -> backend     device online/offline with reason
industrial/{site}/{gateway}/availability  gateway -> backend     retained, Last Will = offline
industrial/{site}/{gateway}/commands      backend -> gateway     telemetry faults
industrial/{site}/{gateway}/state         gateway -> backend     retained, active faults, command results
industrial/{site}/simulator/commands      backend -> simulator   physical scenarios, sensor fault
industrial/{site}/simulator/state         simulator -> backend   retained, simulation state, command results
```

Watch live traffic with the read-only account (one connection at a time):

```bash
docker compose run --rm mqtt-monitor 'industrial/site02/+/telemetry'
```

## Users and permissions

| Account | Sites | Read | Acknowledge, simulate | Maintenance, audit |
|---|---|---|---|---|
| `viewer` | all | ✓ | | |
| `operator` | Haifa only | ✓ | ✓ | |
| `admin` | all | ✓ | ✓ | ✓ |

The backend enforces this for every request; the UI only hides what would be refused. Details: [docs/SECURITY.md](docs/SECURITY.md).

## REST API

All paths need a session. `{site}` is one of the user's sites.

| Method | Path | Role |
|---|---|---|
| POST | `/api/auth/login`, `/api/auth/logout` | |
| GET | `/api/auth/me`, `/api/auth/antiforgery` | |
| GET | `/api/sites`, `/api/fleet/overview` | any, limited to own sites |
| GET | `/api/sites/{site}/overview` | any |
| GET | `/api/sites/{site}/devices`, `.../devices/{device}`, `.../devices/{device}/telemetry` | any |
| GET | `/api/sites/{site}/telemetry-health` | any |
| GET | `/api/sites/{site}/alerts/active`, `.../alerts/history`, `.../incidents`, `.../events` | any |
| POST | `/api/sites/{site}/alerts/{id}/acknowledge` | Operator, Admin |
| GET | `/api/sites/{site}/simulation/scenarios`, `.../state`, `.../commands/{commandId}` | any |
| POST | `/api/sites/{site}/simulation/{scenario}?deviceId=` | Operator, Admin |
| GET | `/api/sites/{site}/maintenance` | any |
| POST, DELETE | `/api/sites/{site}/devices/{device}/maintenance` | Admin |
| GET | `/api/audit`, `/api/infrastructure/status`, `/api/infrastructure/events` | Admin |

Example with `curl` (a changing request needs the antiforgery token):

```bash
T=$(mktemp -d); ./scripts/export-ca.sh "$T/ca.crt"     # certificate and session cookie stay out of the project
C="curl -s --cacert $T/ca.crt -b $T/jar -c $T/jar"; U=https://localhost:3443/api
token() { $C $U/auth/antiforgery | python3 -c 'import json,sys; print(json.load(sys.stdin)["token"])'; }
read -rsp "operator password: " P; echo
$C -H "X-CSRF-TOKEN: $(token)" -H 'Content-Type: application/json' -d "{\"userName\":\"operator\",\"password\":\"$P\"}" $U/auth/login
$C $U/fleet/overview | python3 -m json.tool
$C -X POST -H "X-CSRF-TOKEN: $(token)" $U/sites/site02/simulation/power-failure
rm -r "$T"
```

## Alerting

| Layer | Where | Covers |
|---|---|---|
| Equipment and data | Backend alert engine | Power, battery, generator, temperature, overload, camera, missing or invalid telemetry. Needs state: acknowledgement, hysteresis, recovery delay, escalation, incidents |
| Platform | Prometheus rules → Alertmanager | Backend down, broker disconnected, gateway offline, pipeline stalled, queue growing, skipped samples. The backend cannot reliably report its own failure |

No threshold is defined twice. Alertmanager suppresses symptoms of a known cause, per site: an outage of one gateway does not hide problems elsewhere. It delivers to a backend webhook, and the notification appears in the event log of the affected site. The complete rule list is in [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md#5-alerting).

## Simulation scenarios

Each command affects one site only. Times are for normal speed (`SIM_SPEED=1`).

| Physical failure | What happens |
|---|---|
| `power-failure` | UPS on battery, generator starts after ~10 s and takes the load |
| `generator-start-failure` | The generator fails; battery Warning at ~65 s, Critical at ~80 s; the room heats up |
| `hvac-failure` | Temperature passes 30 °C (Warning, ~35 s) and 35 °C (Critical, ~70 s) |
| `device-communication-loss` | One device stops answering Modbus; offline after ~10 s |
| `low-ups-battery`, `low-generator-fuel` | Warning, then Critical |
| `camera-offline`, `electrical-overload` | Warning; Critical |

| Telemetry fault | What must happen |
|---|---|
| `sensor-out-of-range` | Value flagged, last good value kept, no equipment alert |
| `duplicate-telemetry` | Counted, stored once |
| `delayed-telemetry` | Old samples stored as history; the device does not look live |
| `missing-samples` | Sequence gaps detected |

`reset` clears both kinds for one site. Telemetry faults end by themselves after 60 or 120 s.

## Maintenance mode

An administrator can put one device into maintenance for 1, 5, 15 or 30 minutes with a reason. Only the expected *no telemetry* alert of this device is withheld. Data collection continues, the outage is recorded, equipment alerts still fire, and alerts that were already open stay open. When the window ends or expires, also while the backend was down, the condition is evaluated again.

## Testing

```bash
./scripts/verify-v2.sh             # everything, in a disposable stack
```

| Part | Content |
|---|---|
| `./scripts/run-unit-tests.sh` | Simulator, gateway, backend (including the HTTP pipeline with real authentication and migrations), type check and build of the frontend, Prometheus rules |
| `tests/config/test_compose_isolation.py` | The check of ports, volumes, networks and mounts itself, with synthetic configurations |
| `./scripts/smoke-test.sh` | Health, Modbus, TLS, history, HTTPS, every Grafana query |
| `tests/e2e/acceptance.py` | Failures in all sites at once, telemetry faults, maintenance, permissions, audit, MQTT ACL, TLS, network isolation, restart and persistence |

`verify-v2.sh` uses its own project name, ports, images, volumes and credentials, checks the resolved configuration first, removes only what it created, and compares the version 1 containers before and after. A skipped check counts as a failure. GitHub Actions runs the unit suites and configuration checks.

## Troubleshooting

| Symptom | Check |
|---|---|
| Port in use | Change `HTTPS_PORT` or `GRAFANA_HTTPS_PORT` in `.env`, then `docker compose up -d` |
| A site is offline | `docker compose logs gateway-site02 simulator-site02` |
| Everything is unknown | Normal for 20 s after a start. Later: `docker compose logs backend-api mosquitto` (certificate, password or refused subscription) |
| Login fails after `docker volume rm ..._credentials` | The accounts keep their old passwords; start over with `docker compose down -v` |
| Account locked | Wait five minutes |
| Backend stops with "Database ... was left unchanged" | The volume belongs to another version; see [Database](docs/DATABASE.md) |
| Prometheus or Alertmanager UI needed | `docker compose -f compose.yaml -f compose.diagnostics.yaml up -d`, then http://localhost:9191 and http://localhost:9194 |
| Alerts remain after a reset | Expected: values recover gradually, then the 5 s recovery delay applies |

## Current limitations

* Simulated hardware with compressed time; the register maps are realistic but not those of a vendor.
* One backend instance and one SQLite file. The queue between MQTT and database is in memory.
* Sites and accounts are configuration; there is no administration interface for them.
* A gateway buffers in memory only, so a longer broker outage together with a gateway restart loses samples.
* Alertmanager notifies the backend only. If the backend is down, its own failure is visible only in Prometheus and Grafana.
* Local certificates; see also the [security limitations](docs/SECURITY.md#limitations).

## Future improvements

Push updates (SignalR), durable buffering in the gateway, MQTT client certificates, single sign-on (OIDC), downsampling and long-term storage, import of version 1 history, real notification channels, and a gateway on real hardware (RS-485/Modbus RTU).

## Repository layout

```
simulator/  gateway/     Python services, one image each, configured per site
backend/                 ASP.NET Core API (src/) and tests (tests/)
frontend/                React application and nginx configuration
deploy/                  site inventory, credential generator, Mosquitto, Prometheus, Alertmanager, Grafana
scripts/                 verification, demo, credentials
tests/                   acceptance suite (e2e/) and Prometheus rule tests
compose.yaml             the whole stack
infrastructure/          configuration files of version 1 (not used by version 2)
```

## Author

Ofri Liberman

- GitHub: https://github.com/libermanofri
- LinkedIn: https://linkedin.com/in/ofriliberman
