# Test results

Recorded on 2026-12-24 with `./scripts/verify-v2.sh` on Windows + WSL2 (Ubuntu 22.04), Docker 29.9.3, Compose 5.7.0, 8 logical CPUs, 7.65 GB RAM. Version 1 and an unrelated stack existed on the same computer. The end-to-end stack runs the physical model at double speed (`SIM_SPEED=2`).

## Complete run: 858 s, all required checks passed

The computer was busier than during earlier runs (load average around 10 on 8 CPUs), so the times are longer than usual.

| Step | Result | Time |
|---|---|---|
| Configuration and isolation (resolved names, volumes, mounts, ports), including 14 tests of the check itself | passed | 4 s |
| Unit suites, parallel | passed | 352 s |
| Image build, parallel to the unit suites | passed | 352 s |
| Fresh installation: 13 services from empty volumes | passed | 91 s |
| Smoke test | **38 / 38** | 107 s |
| Site scenarios, telemetry quality, maintenance, access, audit | **74 / 74** | 141 s |
| Site outage, MQTT ACL, TLS, network isolation | **19 / 19** | 51 s |
| Restart and persistence | **21 / 21** | 107 s |
| Version 1 containers and volumes unchanged | passed | 5 s |

| Unit suite | Result |
|---|---|
| Simulator (pytest) | 63 passed |
| Gateway (pytest) | 61 passed |
| Backend (xUnit): alert rules and lifecycle, recovery evidence, ingestion, quality, sessions and sequence, site health, MQTT readiness, isolation, maintenance, migrations, HTTP security | 160 passed |
| Frontend | 10 tests of the command confirmation, type check and production build passed |
| Compose isolation check (unittest) | 14 passed |
| Prometheus and Alertmanager | 14 rules, rule tests and configuration checks passed |

## Acceptance criteria

| Criterion | Where it is checked |
|---|---|
| Three sites, 18 devices, identical device, session and sequence numbers | Smoke test; `Same_device_session_and_sequence_in_different_sites_do_not_collide` |
| Simultaneous incidents stay separate; reset affects one site | Scenarios in all three sites at the same time |
| One site fails, the others stay healthy | Gateway of `site03` stopped |
| Fresh database, idempotent start, data survives `down` / `up` | Restart phase; `DatabaseTests` |
| Anonymous, viewer and cross-site access refused; totals limited | Access checks; `ApiSecurityTests` |
| Unauthorized MQTT publication and subscription prevented | Real gateway account of `site03` used against `site01`; a consumer of all topics confirms non-delivery |
| Wrong certificate name, unknown CA, wrong password, plaintext refused | Python and .NET clients |
| Modbus reachable only from the gateway of the site | Connection attempts from another gateway and from the backend |
| Invalid values, valid critical values, duplicates, gaps, late data | All four telemetry faults end to end; HVAC failure up to the critical temperature |
| Delayed packets of any earlier gateway session never disturb the active one | `SessionCursorTests` |
| An alert recovers only on observed evidence, not on elapsed time | `RecoveryEvidenceTests` |
| No site is Healthy while the backend is disconnected or warming up | Broker stopped and started in the restart phase; `SiteHealthApiTests` |
| MQTT is ready only with every subscription granted | `MqttConnectionTests` with a simulated client; readiness 503 / 200 around the broker outage |
| Maintenance: restricted, persistent, expected alert withheld, others visible, evaluated after expiry | Scenario in `site03`, restart phase, `MaintenanceTests` |
| Eight physical failures, recovery, escalation, acknowledgement, incidents | Site scenarios |
| Prometheus → Alertmanager → event log of the site | Generator start failure in `site01` |

## Browser check (manual run, not part of the script)

Headless Chromium (Playwright 1.66 container) against the stack of a complete verification run, 21 / 21 checks:

* Invalid reading of a metric without any earlier valid value, metric that is never sent, and device without data. For these three states the API answer was modified in the browser, because the simulated gateways always deliver a valid value first. A real invalid reading was checked as well.
* Command feedback: *Applied*; *Unconfirmed* after 15 s without an answer; pending command across a real backend restart; unknown command. One request per click, no overlapping status requests.
* Broker stopped: no site *Healthy* in the fleet and on the site page; *Unknown* during the warm-up, then *Healthy*.
* Site switching with a held-back response of the previous site; sign-out with a pending command; no JavaScript errors.

An earlier run (20 / 20 checks) covered login error, maintenance, audit filter, restricted views, lost session and phone width. Except for `devices-invalid.png`, the screenshots in `docs/screenshots/` come from that run. Also run by hand at that time: `demo.sh`, `show-credentials.sh`, `export-ca.sh`, the diagnostics override, and the commands of the CI configuration job.

## Defects found by testing and fixed

| Found by | Defect | Fix |
|---|---|---|
| Restart phase | A gateway that disconnected and returned within one second could leave its `GatewayOffline` alert open forever: ingestion raised the alert, but the monitor only resolved alerts it had seen itself. Version 1 has the same race | The monitor is the only owner of this alert |
| Restart phase | A broker restart raised `GatewayOffline` for every site, because Mosquitto publishes all last wills while shutting down | 3 s grace period and the warm-up after reconnecting |
| Queue metrics | Messages waited ~300 ms on average, because every commit waited ~31 ms for the disk | `synchronous=NORMAL`; afterwards ~2 ms for both |
| Host reboot | Docker Desktop could not restore single-file mounts, so some containers did not start | Version 2 mounts directories |
| Independent review | A delayed packet of an older gateway session replaced the active session, and current readings were then ignored | The source time decides which session is active |
| Independent review | The recovery delay continued during outages, so the first good reading afterwards resolved an alert. The same applied to `TelemetryMissing` and `GatewayOffline` during a broker outage | An outage, a restart or a gap restarts the delay |
| Independent review | An invalid metric counted as recovered when it was merely absent | Recovery per metric, with valid values of that metric |
| Independent review | Sites stayed *Healthy* on cached data while the backend was disconnected | *Unknown* whenever the backend cannot judge |
| Independent review | Rejected subscriptions were ignored; a command with a list as `scenario` raised an exception; a second published port could hide the first from the isolation check; the dashboard polled forever for a command lost in a restart | See the tests above |
| Rule tests | First faults were invisible to `rate()`, because counters appeared with the value 1 | Known series are created with 0 at start |

## Not verified

* The GitHub Actions workflow has not run on GitHub yet; its commands were run locally.
* A broker that refuses a subscription was simulated in unit tests only: Mosquitto acknowledges subscriptions even if its ACL filters them.
* Trusting the CA in a browser was not tested, nor how different clients treat name constraints of a root certificate. Certificate verification was tested with curl, Python and .NET.
* Long-term behaviour (days), other operating systems and slower computers.
