# Test Results

Results from the verification runs on 2026-12-21, plus the re-run after adding Prometheus alerting on 2026-12-22. The environment was Windows + WSL2 Ubuntu 22.04, Docker 29.9.3 and Compose v5.7.0, with 8 logical CPUs and 7.65 GB RAM. Every result below comes from an actual execution. Re-run them with the commands shown.

## Unit tests: `./scripts/run-unit-tests.sh`

| Suite | Framework | Result |
|---|---|---|
| simulator (register encoding, physics scenarios) | pytest 9.2 | **14 passed** |
| gateway (register decoding, scaling, profiles) | pytest 9.2 | **10 passed** |
| backend (alert rules, lifecycle, ingestion, stale detection, gateway availability, Alertmanager webhook) | xUnit 2.9.3, in-memory SQLite, manual clock | **43 passed** |
| Prometheus alerting rules (4 test groups, 12 rules) + Prometheus and Alertmanager config checks | promtool / amtool | **passed** |

## Smoke test: `./scripts/smoke-test.sh` (acceptance criteria 1–10)

**31 / 31 checks passed.** The run covers:

* all 8 long-running services healthy
* a raw Modbus FC04 read of unit 1 returning `[2306, 2301, 1000, 446, 40, 0, 1, 0]`
* MQTT telemetry received from the broker with decoded engineering units
* 6 devices online in the backend, with message counts increasing
* SQLite history (150 rows for hvac01 in 5 min)
* readiness, overview and OpenAPI endpoints
* the Prometheus target up, with `sum(industrial_device_online) = 6`
* 12 alerting rules loaded and healthy, Prometheus connected to Alertmanager, no platform alert firing, the webhook rejecting requests without a token (401)
* the Grafana datasource and dashboard provisioned
* **all 36 dashboard panel queries returning data**
* the React UI and its API proxy

## End-to-end test: `./tests/e2e/failure-and-recovery.sh` (criteria 11–15)

**45 / 45 checks passed** (about 7 minutes). Measured timings:

| Scenario | Observation |
|---|---|
| Power failure | MainsPowerFailure Critical after 3 s; UpsOnBattery raised; generator took the load after 8 s; one correlated "Power supply disruption" incident; acknowledged alert stayed open; no duplicate alerts |
| Recovery | All power alerts resolved 8 s after reset; incident resolved; alert history shows the acknowledgement and resolution times |
| Generator start failure | GeneratorStartFailure Critical after 11 s; UpsBatteryLow Warning after a further 56 s, **escalated to Critical** 11 s later (same alert ID); de-escalated to Warning 11 s after reset; all alerts resolved 25 s later |
| Prometheus alerting | During the start failure, `SiteCriticalAlertsOpen` was firing in Prometheus and its notification was in the backend event log (via Alertmanager → webhook); after recovery the resolution was logged too |
| Communication loss (sensor01) | Offline after 13 s; Critical TelemetryMissing; the other 5 devices kept reporting; the stale series was removed from `/metrics` and marked stale in Prometheus within 2 s; back online 2 s after reset, alert resolved 7 s later |
| Broker restart | Backend reconnected after 2 s; telemetry flowing again; no open alerts afterwards |
| Gateway restart | Gateway online again after 2 s (LWT/availability); all devices online; no open alerts after 7 s |
| `docker compose down` + `up` | Backend ready after 3 s; 57 resolved alerts, 268 events and 585 pre-restart ups01 telemetry rows all preserved |

## Additional manual verification

* **The remaining scenarios through the full pipeline.** `low-ups-battery`, `low-generator-fuel`, `camera-offline` and `electrical-overload` were triggered together. After 50 s the open alerts were UpsBatteryLow Critical (11.7 %), GeneratorFuelLow Critical (9.5 %), ElectricalOverload Critical (25.4 kW) and CameraStreamUnavailable Warning. All resolved within 44 s of reset.
* **API validation.**

  | Request | Response |
  |---|---|
  | Unknown scenario | 400 |
  | Invalid `deviceId` | 400 |
  | Acknowledging an unknown alert | 404 |
  | Telemetry window over 24 h | 400 |

* **Guided demo.** `DEMO_AUTO=1 ./scripts/demo.sh` ran all 4 steps with the expected alerts.
* **Visual UI check.** Headless Chromium (Playwright 1.66.1 container) loaded every page and saved the screenshots in `docs/screenshots/`. No browser console errors and no failed requests were reported (navigation aborts excluded).
* **Resource usage (steady state).** About 250 MB RAM total for the 7 original containers; Alertmanager adds about 30 MB. The backend uses about 100 MB, and the simulator uses under 3 % CPU.

* **Inhibition (manual).** `docker compose stop iot-gateway`: after about 30 s Prometheus fired `IotGatewayOffline` and six `DeviceOffline` alerts; Alertmanager delivered only `IotGatewayOffline` and marked the six `DeviceOffline` alerts as suppressed. All resolved after `docker compose start iot-gateway`.

## Defects found by testing and fixed

| Found by | Defect | Fix |
|---|---|---|
| e2e run 1 | `GatewayOffline` never auto-resolved. Its recovery timer only advanced when an availability message arrived, and the gateway sends just one on reconnect. | The stale monitor re-evaluates gateway availability every second. Regression test `Gateway_offline_raises_critical_and_resolves_after_it_returns` added. |
| e2e run 3 | Race in the test: Prometheus only marks a removed series stale at the next scrape. | Check `/metrics` directly, then wait (bounded) for Prometheus. |
| Grafana screenshot review | The "Generator" stat showed STANDBY while the generator had FAILED (it was based on the `running` flag). | New metric `industrial_generator_state` with all 5 states mapped. |
| Screenshot review | The `UpsOnBattery` description kept the runtime estimate from when the alert was raised. | The description no longer includes the changing value. |
| Live alerting test | The first draft of the bridge rules matched `severity="Critical"`, but the backend exports lowercase `critical`, so `SiteCriticalAlertsOpen` never fired. | Fixed the label value; added promtool rule tests that use the exact exported labels (verified to fail on the old rule). |
| e2e (after the alerting change) | `generator-start-failure` triggered a few seconds after recovering from a power failure did not fail: the generator was still in cooldown and simply took the load again. The scenario was timing-dependent. | The scenario stops a running generator first, so it always demonstrates a failed start. Regression test `test_generator_start_failure_during_cooldown_still_fails_to_start` (verified to fail without the fix). |
| Build | `.dockerignore` patterns only matched at the root, so local `obj/` leaked into the image build. | Changed to `**/bin/` and `**/obj/`. |
