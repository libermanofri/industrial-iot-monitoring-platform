# Technical Demonstration (3–5 minutes)

A repeatable script for showing the platform. Every effect you show is produced by the real pipeline: REST command → MQTT → simulator physics → Modbus TCP → gateway → MQTT → backend → UI/Grafana.

## Before the demo (2 minutes, off-camera)

```bash
docker compose up -d --build        # if not running
./scripts/smoke-test.sh             # expect "All 25 checks passed."
./scripts/reset-demo.sh             # clean state: no open alerts
```

Open three browser tabs:

1. React dashboard: http://localhost:3100 (Overview)
2. Grafana: http://localhost:3101 ("Industrial IoT – Site Overview", refreshes every 5 s)
3. Swagger UI: http://localhost:8080/swagger

Optionally, a terminal with live MQTT traffic:

```bash
docker compose exec mosquitto sh -c 'mosquitto_sub -u monitor -P "$(cat /run/local-secrets/mqtt_monitor_password)" -t "industrial/site01/+/telemetry" -v'
```

## Step 1: the architecture (30 s)

Show the Mermaid diagram in the README. Key sentence: *"Six simulated devices expose real Modbus registers. A Python gateway polls them every 2 seconds and publishes normalised JSON over MQTT with QoS 1. The C# backend consumes it, stores history in SQLite, evaluates alert rules and exposes REST and Prometheus metrics."*

**Expected:** Overview shows 6/6 devices online, power source "Utility mains", 0 critical alerts.

## Step 2: show the wire (30 s)

* In the MQTT terminal, point at `sequence`, the UTC `timestamp` and the decoded engineering units.
* Optionally read raw registers to show the scaling (2306 → 230.6 V):

```bash
docker compose exec iot-gateway python -c "from pymodbus.client import ModbusTcpClient as C; c=C('device-simulator',port=1502); c.connect(); print(c.read_input_registers(0,count=8,device_id=1).registers)"
```

## Step 3: power failure (60–90 s)

Simulation Control → **Mains power failure** → Trigger (or `curl -X POST localhost:8080/api/simulation/power-failure`).

| Time | Expected |
|---|---|
| 0–3 s | Power source "UPS battery"; **MainsPowerFailure (Critical)**, **UpsOnBattery (Warning)**, HVAC cooling stopped (no power) |
| ~10 s | Generator "running", source "Generator", panel voltage back at ~229 V; GeneratorRunning (Information) |
| ~15–20 s | UpsOnBattery and HvacCoolingFailure auto-resolve (5 s recovery delay); battery recharging |
| Grafana | Voltage panel shows the drop to 0 V and the generator ramp; UPS battery dip; mains stat turns red "FAILED" |

Then:

* **Alerts & Incidents → Active:** press **Acknowledge** on MainsPowerFailure. It changes to *Acknowledged* but stays open: *"acknowledging never resolves the fault."*
* **Incidents tab:** one "Power supply disruption" incident correlating the alerts.

## Step 4: escalation (optional, 90 s)

Trigger **Generator start failure** (after a reset). The generator fails to crank, so the UPS keeps discharging and the room heats.

**Expected:** GeneratorStartFailure (Critical). UpsBatteryLow appears as Warning at about 60 s and **escalates to Critical** at about 75 s. It is the same alert (same ID), with the escalation recorded in the event log.

## Step 5: communication loss (45 s)

Trigger **Device communication loss** for `sensor01`.

**Expected:** within ~10–12 s the device shows **Offline**, a **TelemetryMissing (Critical)** alert appears, the device detail shows "last known values" (greyed), and Grafana's connectivity timeline turns red for sensor01. The gateway log shows Modbus timeouts for that unit only, while the other five devices keep reporting:

```bash
docker compose logs --since 1m iot-gateway | grep sensor01
```

## Step 6: recovery (45 s)

Press **Reset to normal operation**.

**Expected:** sensor01 is back online within ~2 s. Battery and temperature recover gradually, alerts resolve automatically, and incidents close with durations. The **Alert history** tab shows start, acknowledgement, resolution and duration.

## Step 7: resilience (optional, 60 s)

```bash
docker compose restart mosquitto     # broker outage
```

**Expected:** MQTT pills turn red briefly, then the backend and gateway reconnect automatically and telemetry resumes. There are no false "TelemetryMissing" alerts, because stale alerts are suppressed while the backend itself is disconnected.

## Step 8: platform alerting with Prometheus and Alertmanager (optional, 90 s)

```bash
docker compose stop iot-gateway       # simulate an edge gateway failure
```

**Expected:**
1. The backend raises GatewayOffline and the dashboard's Gateway pill turns red.
2. After about 30 s, Prometheus (http://localhost:9091/alerts) shows **IotGatewayOffline** plus six **DeviceOffline** alerts firing.
3. Alertmanager (http://localhost:9094) shows the six DeviceOffline alerts as **suppressed** (inhibited by the root cause). Only IotGatewayOffline is delivered, and it appears in **Alerts & Incidents → Event log** with category `Prometheus`.

Talking point: equipment alerts live in the backend (they need acknowledgement, incidents and history); Prometheus watches the pipeline from outside, because a failing component cannot report its own failure.

```bash
docker compose start iot-gateway      # recovery: alerts resolve, resolution is logged
```

## Fully automated alternative

```bash
./scripts/demo.sh            # guided, press Enter between steps
DEMO_AUTO=1 ./scripts/demo.sh
```

## Reset after the demo

```bash
./scripts/reset-demo.sh
```
