# Industrial IoT Monitoring Platform v2 — Delivery plan

**Status** — Implemented; see [Delivery status](#delivery-status). This document keeps the approved scope and acceptance criteria. The README and [test report](TEST_RESULTS.md) describe verified behavior.

**Goal** — Give one operations team a fleet view across three independent facilities. A Haifa operator can distinguish a real generator failure from a bad sensor reading. An administrator can trace the response and verify that other sites were unaffected.

## Delivery and data boundaries

Deliver the upgrade in one continuous implementation pass. Use the work order below to sequence dependencies. Run focused tests as changes land, fix failures, then run one integrated verification and submit one report for independent review. No approval gates between work items.

- Keep the existing Python services, PyModbus, Paho, Mosquitto, one ASP.NET Core backend, one SQLite database per installation, React, TypeScript, Nginx, Prometheus, Grafana, Alertmanager and Docker Compose. Keep the local demo usable without cloud accounts.
- Preserve V1 at Git revision `d66f097`. Work on `feature/v2-platform-upgrade`. Merge reviewed code into `main` through one pull request after verification. Git operations do not migrate Docker data.
- Give V2 a distinct Compose project name and project-scoped volumes for SQLite, MQTT, monitoring and secrets. Verify the resolved names, mounts and host ports, including environment overrides. Keep V1 volumes and credentials untouched. Avoid collisions with running V1 services.
- Use `docker compose up -d --build` for fresh V2 installs. Create a fresh V2 SQLite schema with an EF Core initial migration and snapshot. Apply pending migrations before ingestion. Preserve WAL, non-root runtime, state hydration and restart behavior. If a legacy or unexpected schema is supplied, fail safely with instructions to select a fresh V2 volume.
- V2 begins with new simulated history. No V1 conversion tool or schema adoption in this release. If history is needed later, treat import as a separate, validated operation on copies with explicit site mapping. To revisit V1, use the original revision and original Compose project. Do not point V1 at V2 storage or vice versa.
- Keep all repository text in English. Keep generated credentials, private keys, databases, local reports containing sensitive data and development prompts out of Git.

## Implementation order

### 1. Site identity, persistence and fleet view

Configure three sites with the same six local device IDs at each. Reuse the simulator and gateway images, with separate state, client IDs, credentials and Modbus endpoints. Reject duplicate or unknown site configurations.

| Site | Facility | Gateway |
|---|---|---|
| site01 | Tel Aviv Data Center | gateway01 |
| site02 | Haifa Data Center | gateway02 |
| site03 | Beer Sheva Data Center | gateway03 |

- Use `(SiteId, DeviceId)` throughout storage and memory. Include site in telemetry uniqueness, open-alert indexes, incident correlation, events, last-seen state, gateway availability, simulation state, metrics, alert rules and dashboard queries. Keep true infrastructure events global and restricted.
- Validate message topics against configured inventory and payload identity. Route commands to one site. Preserve existing QoS 1 deduplication, stale handling, recovery delay, hysteresis and incident lifecycle.
- Provide `GET /api/sites`, `GET /api/fleet/overview` and site-scoped operations under `/api/sites/{siteId}/...`. Update UI, OpenAPI, diagnostics and scripts together. Remove ambiguous routes or enforce equivalent authorization on any documented compatibility routes.
- Reuse existing site pages. Add fleet totals, per-site cards, site selection and status based on fresh measurements, gateway state and alerts. Distinguish Unknown, Offline, Critical, Warning and Healthy. Keep outstanding critical alerts visible during outages. Clear old site data on navigation and logout.

### 2. Identity, auditing and secure transport

Use ASP.NET Core Identity with the existing SQLite store, same-origin cookie sessions, HTTPS, antiforgery checks on browser mutations, login throttling, expiration and logout. Seed three demo users once with generated local credentials and document safe retrieval.

| Account | Role and scope | Allowed actions |
|---|---|---|
| viewer | Viewer, all sites | Read operational views |
| operator | Operator, Haifa only | Read, acknowledge, simulate and reset in Haifa |
| admin | Admin, all sites | Operator actions, maintenance and audit history |

- Enforce resource ownership in the API for individual IDs, lists, histories, counts and mutations. Anonymous protected API requests return 401. Deny unauthorized actions and avoid exposing cross-site records. Scope fleet and telemetry totals before aggregation.
- Audit authentication outcomes, denials, acknowledgements, simulation and maintenance actions. Record server-derived actor, UTC time, site, resource, outcome and command ID where available. Distinguish accepted commands from confirmed execution. Never log credentials, cookies or tokens.
- Use verified HTTPS at Nginx and MQTT over TLS on 8883. Generate persistent local certificates with correct hostnames and limited key access. Document trust setup and renewal. No automatic host trust changes or disabled certificate checks.
- Enforce per-site MQTT accounts and exact topic permissions, including any fault-control topics. Restrict each service to its own secrets. Keep Modbus reachable only on its site network, including when the simulator also connects to MQTT. Preserve service authentication for the Alertmanager webhook. Prevent API bypasses and restrict infrastructure dashboards, diagnostics and scrapes separately from user access.

### 3. Telemetry quality and controlled failures

- Validate metric types and configured ranges. Separate validity from freshness and operational alarms. Retain the last good value and timestamp per metric. Invalid data must not overwrite trusted readings or resolve equipment alerts. A valid but dangerous temperature must still trigger evaluation.
- Count observed sequence gaps per site, device and session. Document late arrivals and avoid double counting duplicates or treating a restart as loss. Preserve the existing distinction between historical storage and live state.
- Consume optional `pollDurationMs`. Reuse existing metrics for ingestion rate, duplicates, rejected and stale samples. Add bounded measurements for poll duration, sample age at receipt, queue depth and wait, processing and database duration. Document units, time windows and clock skew. Keep global infrastructure details restricted to authorized administrators.
- Add a compact Telemetry Health summary in React. Use Grafana for detailed trends and percentiles. Bound label cardinality to known sites, devices and fixed categories.

| Demo fault | Source | Evidence |
|---|---|---|
| Out-of-range sensor | Simulator | Invalid value flagged, last good preserved |
| Duplicate telemetry | Gateway | One stored sample, duplicate counter increases |
| Delayed telemetry | Gateway | Old measurement cannot revive stale state |
| Missing samples | Gateway | Known gap within one session |

Faults must be bounded, deterministic, scoped to a site and device, resettable and audited. Preserve existing scenarios. Keep healthy devices polling. Do not fabricate final alerts or metric values in the backend.

### 4. Maintenance and recovery

Allow administrators to start and end timed maintenance for one device with a reason, actor and UTC expiry. Support 1, 5, 15 and 30 minutes. Persist across restarts and display remaining time. Continue collecting measurements and recording faults. Suppress only explicitly expected communication notifications. Do not resolve active faults or hide unrelated critical hazards. Re-evaluate on expiry, manual end and startup using the existing time provider.

### 5. Verification and release evidence

Provide `./scripts/verify-v2.sh` as the single verification entry point. Reuse existing tests, build stages and monitoring checks. Use a disposable Compose project with unique ports and volumes. Check effective configuration before startup. Clean up only test-owned resources. Report individual pass, fail and skipped checks, and return a nonzero exit code for missing required evidence or failures.

| Acceptance area | Required proof |
|---|---|
| Installation and restart | Fresh schema, migrations and accounts initialize once. State and history survive restart. V1 is untouched. |
| Site isolation | All 18 devices appear. Reused device, session and sequence IDs do not collide. Concurrent outages create separate incidents. Reset and gateway failure affect one site only. |
| Access and audit | Anonymous access, viewer writes, cross-site IDs and unauthorized totals are blocked. Valid acknowledgements use the authenticated actor. Audit records contain no secrets. |
| Transport | Trusted clients connect. Wrong certificate identity and unauthorized MQTT traffic fail. Check consumer-side non-delivery and site network isolation. |
| Data quality | Exercise all four faults, realistic critical temperature, new session, late data and reset. Check persisted values, UI state and metric changes. |
| Maintenance | Expected suppression is visible. Other critical faults remain visible. A persistent fault resumes normal handling after expiry. |
| Regression | Existing physical failures and recovery, service health, frontend build, Prometheus rules, Grafana provisioning and Alertmanager integration still work. |

Add a lightweight GitHub Actions workflow for builds, unit tests and monitoring validation. Update README, architecture, demo guide, setup, API examples and test evidence in English. Capture real screenshots where available. State any remaining gaps.

## Delivery status

Evidence is a check of `./scripts/verify-v2.sh`, recorded in [TEST_RESULTS.md](TEST_RESULTS.md).

| Acceptance area | Status | Evidence |
|---|---|---|
| Installation and restart | Verified | Fresh start, `Restart and persistence`, `DatabaseTests`; comparison of the version 1 containers and volumes before and after |
| Site isolation | Verified | Parallel site scenarios, gateway outage, `SiteIsolationTests` |
| Access and audit | Verified | `ApiSecurityTests`, acceptance phase `access` and `audit` |
| Transport | Verified | Acceptance checks `mqtt acl`, `tls`, `network`, `credentials` |
| Data quality | Verified | All four faults end to end, `TelemetryQualityTests`, `SequenceTests` |
| Maintenance | Verified | Acceptance checks `maintenance`, `MaintenanceTests` (including restart and expiry while stopped) |
| Regression | Verified | Eight physical failures, Alertmanager delivery, all Grafana queries, rule tests |
| GitHub Actions | Prepared | The commands of the workflow were run locally. The workflow itself runs for the first time after a push |

Deviations from the plan:

* The configuration of version 2 lives in `deploy/`. The files in `infrastructure/` belong to version 1 and stay unchanged, because running version 1 containers mount them from the working directory. They can be removed once version 1 has its own checkout ([DATABASE.md](DATABASE.md#version-1)).
* Prometheus and Alertmanager are not published by default. `compose.diagnostics.yaml` publishes them on request.
* Two Prometheus rules were added: a growing ingestion queue and skipped samples.

## Five-minute demo

1. As admin, trigger generator start failure in Haifa. Check the fleet and show both other sites remain normal.
2. Show viewer restrictions and the Haifa operator's limited scope. Acknowledge an alert as the operator.
3. Trigger an invalid sensor value. Compare the rejected sample with its last good value.
4. Send a duplicate. Show a counter increase and a single persisted record.
5. As admin, put a sensor into timed maintenance, interrupt communication, inspect the audit trail and demonstrate recovery. Reset demo faults.

## Deferred work

Keep HTTP polling. Defer dynamic inventory management, account self-service, historical import, SignalR, downsampling, durable gateway buffering, mTLS, OIDC, distributed tracing, advanced anomaly detection and cloud deployment.
