# Five-minute demonstration

Every effect is produced by the real pipeline: command → MQTT → simulator or gateway → Modbus / MQTT → backend → dashboard.

## Preparation

```bash
docker compose up -d --build
./scripts/reset-demo.sh            # waits until no alert is open
./scripts/show-credentials.sh
```

Open https://localhost:3443 in one window as `admin`, and in a private window as `operator`.

## 1. One facility fails (60 s) — `admin`

*Haifa Data Center* → **Simulation Control** → *Generator start failure* → **Trigger**.

| Look at | Expected |
|---|---|
| Feedback line | *Submitted*, then *Applied* after about a second, with the command ID |
| **Fleet** after ~5 s | Haifa *Critical*, power source *UPS battery*, battery falling. Tel Aviv and Beer Sheva stay *Healthy* |
| Haifa → **Alerts & Incidents** → *Incidents* | One *Power supply disruption* with all related alerts |
| ~12 s | `GeneratorStartFailure` (Critical); without it, the generator would take the load now |

**Point:** three sites use identical device IDs, yet state, alerts and incidents never mix.

## 2. Different people, different rights (45 s) — `operator`

| Do | Expected |
|---|---|
| Look at **Fleet** | Only Haifa. The totals count 6 devices, not 18 |
| Change the address to `#/sites/site01/overview` | Refused; the API answers 403 |
| **Alerts & Incidents** → **Acknowledge** on `MainsPowerFailure` | Shows *by operator*; the alert stays open, because the fault still exists |

**Point:** the backend decides, not the menu.

## 3. Failure or bad sensor? (45 s) — `admin`, Haifa

**Simulation Control** → *Sensor out of range* for `sensor01`, then **Devices** → *Environmental Sensor*.

**Expected:** the temperature tile shows the last good value, and below it *Invalid: 250 (out of range)* with the time of the last good reading. The alert is `MeasurementInvalid`, not `HighTemperature`. The device itself stays *Live*.

**Point:** validity, freshness and danger are three different questions.

## 4. Duplicates and gaps (45 s) — `admin`, Tel Aviv

Switch the site with the selector. Trigger *Duplicate telemetry* for `ups01` and *Missing samples* for `sensor01`, then open **Telemetry Health**.

**Expected:** *Duplicates* rises by one for every sample of `ups01`, while its message rate stays 0.5/s: each sample is stored once. *Gaps* rises for `sensor01` every six seconds. Nobody sets these counters; the backend detects the faults from session and sequence numbers.

## 5. Maintenance and audit (75 s) — `admin`, Beer Sheva

1. **Devices** → `sensor01` → 1 minute, reason *Replace probe* → **Start maintenance**.
2. **Simulation Control** → *Device communication loss* for `sensor01`, and *Camera offline*.
3. **Alerts & Incidents**: only the camera alert appears. The *Event log* shows the expected outage of the sensor.
4. After the minute, `TelemetryMissing` appears, because the outage persists.
5. **Audit Log**: every step with user, site and command ID; commands appear as *Submitted* and *Confirmed*.

## Clean up

```bash
./scripts/reset-demo.sh
```

## More to show

| Topic | How |
|---|---|
| Site outage | `docker compose stop gateway-site03`: Beer Sheva becomes *Offline*, the others stay *Healthy*. In Grafana, `IotGatewayOffline` fires after 30 s and suppresses six `DeviceOffline` alerts. `docker compose start gateway-site03` recovers it |
| Old data is not live | *Delayed telemetry* for `hvac01`: samples keep arriving (*Late* rises), but the device becomes *Stale* and offline |
| Data on the wire | `docker compose run --rm mqtt-monitor 'industrial/site02/ups01/telemetry'` |
| Broker outage | `docker compose restart mosquitto`: the MQTT indicator turns red for a few seconds and all sites become *Unknown* or *Offline*, never *Healthy*. Everything reconnects by itself, the sites are *Healthy* again after about 20 s, and no alert is raised |
| Terminal version | `./scripts/demo.sh` |
