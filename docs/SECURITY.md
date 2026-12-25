# Security

This is a demonstration platform that runs on one computer. It applies the controls a real installation would need, and it states openly where it stops. See [Limitations](#limitations).

## Users and permissions

Three accounts are created on the first start. There is no registration and no user administration.

| Account | Role | Sites | Can do |
|---|---|---|---|
| `viewer` | Viewer | all | Read fleet, devices, telemetry, alerts, incidents and events |
| `operator` | Operator | `site02` (Haifa) | Read, acknowledge alerts, start and reset simulations, in Haifa only |
| `admin` | Admin | all | Everything above, plus maintenance, audit log, API documentation and shared platform status |

```bash
./scripts/show-credentials.sh      # generated passwords of the running stack
```

The passwords exist in the `credentials` volume only. They are read once, when an account is created, so a restart never resets a password. Deleting only the `credentials` volume therefore leaves the old password hashes in the database; use `docker compose down -v` to start over with both.

### How a request is authorized

1. **Session.** ASP.NET Core Identity checks the password and issues an encrypted cookie. It is `Secure`, `HttpOnly`, `SameSite=Strict` and has the `__Host-` prefix. It expires after 8 hours and does not slide, because a polling dashboard would otherwise keep it alive forever.
2. **Role and site.** Every site route contains the site: `/api/sites/{siteId}/...`. One authorization policy checks the role *and* that the session includes exactly this site (`Security/SiteAccess.cs`).
3. **Data.** Queries filter by the site of the route. An alert ID of another site is simply *not found*, even with a valid ID. Fleet totals start from the permitted sites, so they never include others.
4. **Antiforgery.** Every state-changing request needs a token from `GET /api/auth/antiforgery` in the `X-CSRF-TOKEN` header.

| Situation | Answer |
|---|---|
| No session | 401 |
| Role or site not permitted (also for a site that does not exist) | 403, audited |
| Resource of another site addressed under a permitted site | 404 |
| Missing or wrong antiforgery token | 400 |

Endpoints without an explicit rule require a signed-in user (fallback policy). The routes of version 1 without a site (`/api/overview`, `/api/devices`, ...) no longer exist.

**Login protection.** Five wrong passwords lock an account for five minutes, and one address may send 30 login requests per minute. Unknown user, wrong password and locked account give the same answer.

## Audit log

`GET /api/audit` (administrators) and the *Audit Log* page show logins, logouts, denied requests, acknowledgements, simulation commands and maintenance. It is separate from the operational event log.

* The user always comes from the session. The API has no field for a user name.
* A simulation command produces two entries with the same command ID: `Submitted` by the user, and `Confirmed` or `Rejected` by `system` when the site answered.
* Passwords, cookies and tokens are never written. A login name that does not exist is stored as `(unknown user)`, because people sometimes type a password into that field.
* Entries are kept for 90 days.

## Certificates and HTTPS

`credentials-init` creates a local certificate authority on the first start and issues certificates for `localhost` / `127.0.0.1` (dashboard, Grafana) and `mosquitto` (broker). Server certificates are valid for 397 days and are reissued automatically by `docker compose up` when less than 30 days remain; run `docker compose restart mosquitto frontend grafana` afterwards.

The browser shows a warning until you trust the CA. Nothing in this project changes your trust store.

**Before you trust it.** This CA is meant for local development on one computer. A trusted root certificate affects more than this project: whoever holds its private key can issue certificates that your browser may accept. Therefore:

* **Prefer trust limited to one client.** Command-line tools and scripts can use the file directly, for example `curl --cacert iiot-local-ca.crt`; all scripts here do that. For the dashboard, a separate browser profile (Firefox keeps its own certificate store per profile) is better than the store of the whole system.
* **Protect the private key.** It exists only in the `credentials` volume (`ca/ca.key`, mode 0400) and is not mounted by any long-running service. Do not copy it. If it may have leaked, remove the CA from every trust store and create a new one with `docker compose down -v`, which also deletes all data.
* **Remove the trust when you no longer need it**, at the latest when you delete the project.

To trust it yourself:

```bash
./scripts/export-ca.sh             # writes iiot-local-ca.crt and prints its fingerprint
```

| System | Import `iiot-local-ca.crt` into |
|---|---|
| Windows (Chrome, Edge) | `certmgr.msc` → Trusted Root Certification Authorities, or `certutil -user -addstore Root iiot-local-ca.crt` |
| macOS | Keychain Access → login → *Always Trust* |
| Linux (Chrome) | `certutil -d sql:$HOME/.pki/nssdb -A -t C,, -n iiot-local -i iiot-local-ca.crt` |
| Firefox | Settings → Certificates → View Certificates → Authorities → Import |

To remove it, delete *Industrial IoT Local CA* in the same place (Windows: `certutil -user -delstore Root "Industrial IoT Local CA"`; Linux: `certutil -d sql:$HOME/.pki/nssdb -D -n iiot-local`).

The CA certificate carries critical *name constraints* for `localhost`, `mosquitto` and `127.0.0.0/8`. A client that enforces them rejects a certificate of this CA for any other host. This reduces the damage of a leaked key, but it is no guarantee: clients differ in whether they apply constraints found in a trusted root certificate itself, and some ignore them.

`Strict-Transport-Security` is deliberately not sent: browsers apply it to every port of `localhost`, which would break other local projects.

## MQTT

* The only listener is TLS on 8883. Clients verify the chain against the local CA and the broker host name. There is no plaintext port.
* Every service has its own account, one per site. The client ID always equals the account (`use_username_as_clientid`), so an account cannot take over the session of another one.
* The ACL is generated from `deploy/config/sites.json`. Everything not listed is denied.

| Account | May publish | May receive |
|---|---|---|
| `gateway_<site>` | `industrial/<site>/+/telemetry`, `+/status`, `<gateway>/availability`, `<gateway>/state` | `<gateway>/commands` |
| `simulator_<site>` | `industrial/<site>/simulator/state` | `simulator/commands` |
| `backend` | `simulator/commands` and `<gateway>/commands` of every site | telemetry, status, availability and state of every site |
| `monitor` | nothing | telemetry, status, availability and state (never commands) |
| `healthcheck` | nothing | `$SYS/broker/uptime` |

Mosquitto accepts a subscription without permission but never delivers a message for it. The acceptance test therefore checks what a consumer actually receives.

The backend checks the acknowledgement of every subscription and reports itself as ready only when all are granted.

The backend does not rely on the broker alone: topic, payload and inventory must agree on site, gateway, device and device type, otherwise the message is rejected and counted.

## Networks

See the [network diagram](ARCHITECTURE.md#network-isolation). In short: only two HTTPS ports are published, both on 127.0.0.1. Each site has its own Modbus network, and the simulator's Modbus server binds to that interface only, although the simulator is connected to the messaging network too.

| Interface | Access |
|---|---|
| Dashboard and API | HTTPS, session required |
| Swagger UI, OpenAPI | administrators |
| Grafana | HTTPS, its own generated login, no anonymous access (it shows all sites) |
| Prometheus, Alertmanager | not published; `compose.diagnostics.yaml` publishes them on 127.0.0.1 when needed |
| `/metrics`, `/health` | internal networks only; nginx answers 404 |
| Alertmanager webhook | internal network plus bearer token; nginx answers 404 |

## Secrets

Each container mounts only its own directory of the `credentials` volume, readable by its own user (mode 0400). The CA key is not mounted by any long-running service. `git` never sees a generated secret; `.gitignore` covers keys, certificates, databases and `.env`.

## Limitations

* Between nginx, the backend and the monitoring services, HTTP stays unencrypted inside internal Docker networks.
* MQTT uses passwords, not client certificates.
* Secrets and the cookie encryption keys are stored unencrypted in Docker volumes. Whoever controls Docker on this computer controls the platform.
* Logout deletes the cookie. A copy stolen earlier stays valid until it expires (at most 8 hours).
* The account lockout can be abused to lock out a known user for five minutes at a time.
* The certificates are valid on this computer only. Publishing the platform to a network needs real certificates and host names.
* Modbus TCP has no authentication by design; isolation of the network segment is the only protection, as in real installations.
