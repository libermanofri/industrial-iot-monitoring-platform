#!/usr/bin/env python3
"""End-to-end acceptance test against a running stack.

Every effect travels the real path: HTTPS request -> MQTT command -> simulator or gateway -> Modbus ->
MQTT -> backend. The sites run different scenarios at the same time, so the run is short and at the
same time proves that they do not influence each other. All waits are bounded.

It restarts services and starts maintenance windows: use it with the disposable stack of
scripts/verify-v2.sh. Phases can be selected:  acceptance.py scenarios outage restart
"""
from __future__ import annotations

import json
import sys
import threading
import time

from platform_client import Report, Session, compose, prometheus, run_python

report = Report()
check, wait, hold = report.check, report.wait, report.hold
admin = Session("admin")
operator = Session("operator")
viewer = Session("viewer")


class SiteView:
    """Read helpers for one site."""

    def __init__(self, site: str, session: Session = admin) -> None:
        self.site, self.session, self.base = site, session, f"/api/sites/{site}"

    def get(self, path: str):
        return self.session.get(f"{self.base}/{path}")

    def alerts(self) -> dict[tuple[str, str], dict]:
        return {(a["deviceId"], a["alertType"]): a for a in self.get("alerts/active")}

    def is_open(self, alert_type: str, severity: str | None = None) -> bool:
        return any(t == alert_type and severity in (None, a["severity"]) for (_, t), a in self.alerts().items())

    def events(self, event_type: str) -> list[dict]:
        return [e for e in self.get("events?pageSize=300")["items"] if e["eventType"] == event_type]

    def device(self, device: str) -> dict:
        return self.get(f"devices/{device}")

    def counters(self, device: str) -> dict:
        return next(d["counters"] for d in self.get("telemetry-health")["devices"] if d["deviceId"] == device)

    def simulation(self) -> tuple[list[str], list[str]]:
        state = self.get("simulation/state")
        return state["simulator"]["activeScenarios"], [f["scenario"] for f in state["gateway"]["faults"]]

    def trigger(self, scenario: str, device: str | None = None) -> str:
        """Send a command and wait until the site confirms that it was applied."""
        status, body = self.session.call("POST", f"{self.base}/simulation/{scenario}{f'?deviceId={device}' if device else ''}")
        label = f"{scenario}{f' on {device}' if device else ''}"
        if status != 202:
            raise RuntimeError(f"{label} returned HTTP {status}")
        wait(self.site, f"{label}: site confirmed the command", 10,
             lambda: self.get(f"simulation/commands/{body['commandId']}")["status"] == "Applied")
        return body["commandId"]


site01, site02, site03 = SiteView("site01"), SiteView("site02"), SiteView("site03")
haifa = SiteView("site02", operator)
site02_reset = threading.Event()


# ---------------------------------------------------------------------------- physical and telemetry scenarios
def scenario_site01() -> None:
    """Generator start failure with escalation and the Prometheus chain, then an impossible sensor value."""
    s = site01
    s.trigger("generator-start-failure")
    wait("site01", "Critical GeneratorStartFailure", 30, lambda: s.is_open("GeneratorStartFailure", "Critical"))
    site02_reset.wait(60)
    check("isolation", "resetting site02 did not reset site01", lambda: "generator-start-failure" in s.simulation()[0])
    wait("site01", "UpsBatteryLow escalated to Critical", 90, lambda: s.is_open("UpsBatteryLow", "Critical"))
    battery = [e["eventType"] for e in reversed(s.get("events?pageSize=300")["items"]) if "UpsBatteryLow" in e["message"]]
    check("site01", "it was raised once as Warning and escalated in place", lambda: battery[:2] == ["AlertRaised", "AlertEscalated"])
    wait("site01", "Prometheus -> Alertmanager -> webhook notification in the site's event log", 60,
         lambda: any("[SiteCriticalAlertsOpen] site01" in e["message"] for e in s.events("PrometheusAlertFiring")))
    s.trigger("reset")
    wait("site01", "all alerts resolved after recovery", 120, lambda: not s.alerts())

    s.trigger("sensor-out-of-range", "ups01")
    invalid = lambda: s.device("ups01")["quality"]["batteryPercentage"]  # noqa: E731
    wait("quality", "battery of 150 % is flagged as invalid", 10, lambda: invalid()["validity"] == "Invalid" and invalid()["rejectedValue"] == 150)
    d = s.device("ups01")
    check("quality", "last good value and time are kept while the device stays live",
          lambda: 0 <= d["metrics"]["batteryPercentage"] <= 100 and d["quality"]["batteryPercentage"]["lastGoodAt"] and d["freshness"] == "Live")
    check("quality", "MeasurementInvalid raised instead of an equipment alert",
          lambda: s.is_open("MeasurementInvalid", "Warning") and not s.is_open("UpsBatteryLow"))
    check("quality", "site health is Warning, untrusted value is not shown as current",
          lambda: (o := s.get("overview"))["health"] == "Warning" and o["power"]["upsBatteryPercentage"] is None)
    check("quality", "rejected value is stored separately in the history",
          lambda: (p := s.get("devices/ups01/telemetry?limit=1")["points"][0])["rejected"]["batteryPercentage"]["reason"] == "out_of_range" and "batteryPercentage" not in p["metrics"])
    wait("quality", "Prometheus counted invalid measurements of this device only", 20, lambda: {
        (r["metric"]["site_id"], r["metric"]["device_id"]) for r in prometheus("sum by (site_id, device_id) (industrial_invalid_measurements_total) > 0")} == {("site01", "ups01")})
    s.trigger("reset")
    wait("quality", "valid reading returns and the alert resolves", 25, lambda: invalid()["validity"] == "Good" and not s.alerts())


def scenario_site02() -> None:
    """Power failure handled by the Haifa operator, the remaining physical faults, then three transport faults at once."""
    s = haifa
    s.trigger("power-failure")
    wait("site02", "Critical MainsPowerFailure", 20, lambda: s.is_open("MainsPowerFailure", "Critical"))
    wait("isolation", "site01 and site02 have separate open power incidents", 30, lambda: all(
        [i["title"] for i in v.get("incidents?status=Open")["items"]].count("Power supply disruption") == 1 for v in (site01, site02)))
    wait("site02", "generator takes the load", 30, lambda: s.get("overview")["power"]["source"] == "generator")
    alert = next(a for (_, t), a in s.alerts().items() if t == "MainsPowerFailure")
    check("site02", "operator acknowledges as the authenticated user",
          lambda: operator.call("POST", f"/api/sites/site02/alerts/{alert['id']}/acknowledge", {"acknowledgedBy": "someone else"})[1]["acknowledgedBy"] == "operator")
    check("site02", "acknowledged alert stays open", lambda: s.alerts()[("panel01", "MainsPowerFailure")]["status"] == "Acknowledged")
    s.trigger("reset")
    site02_reset.set()
    wait("site02", "all alerts resolved after recovery", 60, lambda: not s.alerts())
    check("site02", "UPS went to battery and the incident is resolved with its history", lambda: any(
        i["status"] == "Resolved" and {"MainsPowerFailure", "UpsOnBattery", "GeneratorRunning"} <= {a["alertType"] for a in i["alerts"]}
        for i in s.get("incidents")["items"]))

    for scenario in ("low-ups-battery", "low-generator-fuel", "camera-offline", "electrical-overload"):
        s.trigger(scenario)
    expected = {("UpsBatteryLow", "Critical"), ("GeneratorFuelLow", "Critical"), ("CameraStreamUnavailable", "Warning"), ("ElectricalOverload", "Critical")}
    wait("site02", "low battery, low fuel, camera and overload alerts at their final severity", 90,
         lambda: expected <= {(t, a["severity"]) for (_, t), a in s.alerts().items()})
    s.trigger("reset")
    wait("site02", "all four recover", 90, lambda: not s.alerts())

    before = {d: s.counters(d) for d in ("ups01", "sensor01", "hvac01")}
    s.trigger("duplicate-telemetry", "ups01")
    s.trigger("missing-samples", "sensor01")
    s.trigger("delayed-telemetry", "hvac01")
    wait("quality", "duplicates are counted", 20, lambda: s.counters("ups01")["duplicates"] >= before["ups01"]["duplicates"] + 3)
    points = s.get("devices/ups01/telemetry?minutes=2")["points"]
    check("quality", "each duplicated sample is stored exactly once", lambda: len(points) == len({(p["sessionId"], p["sequence"]) for p in points}))
    wait("quality", "skipped sequence numbers are detected as gaps", 25, lambda: s.counters("sensor01")["sequenceGaps"] >= before["sensor01"]["sequenceGaps"] + 2)
    wait("quality", "device with delayed data becomes offline", 25, lambda: not s.device("hvac01")["online"])
    count = s.device("hvac01")["messageCount"]
    hold("quality", "old samples keep arriving but never make it live", 8, lambda: not s.device("hvac01")["online"])
    check("quality", "the late samples were stored as history", lambda: s.device("hvac01")["messageCount"] > count and s.counters("hvac01")["late"] > before["hvac01"]["late"])
    check("quality", "the faults did not touch other devices", lambda: all(s.device(d)["online"] for d in ("ups01", "sensor01", "panel01"))
          and s.counters("ups01")["sequenceGaps"] == before["ups01"]["sequenceGaps"])
    s.trigger("reset")
    check("quality", "reset cleared physical and telemetry faults", lambda: s.simulation() == ([], []))
    wait("quality", "device is live again and all alerts are resolved", 30, lambda: s.device("hvac01")["online"] and not s.alerts())


def scenario_site03() -> None:
    """HVAC failure up to a critical (but valid) temperature, then maintenance of the sensor."""
    s = site03
    s.trigger("hvac-failure")
    wait("site03", "valid dangerous temperature raises a Critical alert", 90, lambda: s.is_open("HighTemperature", "Critical"))
    check("site03", "that measurement is trusted", lambda: s.device("hvac01")["quality"]["ambientTemperature"]["validity"] == "Good")
    s.trigger("reset")
    wait("site03", "room cools down and alerts resolve", 120, lambda: not s.alerts())

    path = "/api/sites/site03/devices/sensor01/maintenance"
    body = {"durationMinutes": 1, "reason": "Replace probe"}
    check("maintenance", "refused for operator and viewer", lambda: (operator.status("POST", path, body), viewer.status("POST", path, body)) == (403, 403))
    check("maintenance", "started by the administrator", lambda: admin.status("POST", path, body) == 200)
    started = time.monotonic()
    s.trigger("device-communication-loss", "sensor01")
    s.trigger("camera-offline")
    wait("maintenance", "device goes offline and is shown in maintenance", 25, lambda: not (d := s.device("sensor01"))["online"] and d["maintenance"]["startedBy"] == "admin")
    wait("maintenance", "unrelated fault is still alerted", 15, lambda: s.is_open("CameraStreamUnavailable"))
    hold("maintenance", "expected communication alert is withheld", max(1, 55 - (time.monotonic() - started)), lambda: not s.is_open("TelemetryMissing"))
    check("maintenance", "the outage itself is recorded", lambda: any("in maintenance" in e["message"] for e in s.events("DeviceOffline")))
    wait("maintenance", "persistent outage is alerted after the window expired", 20, lambda: ("sensor01", "TelemetryMissing") in s.alerts())
    s.trigger("reset")
    wait("maintenance", "everything recovers", 30, lambda: not s.alerts() and s.device("sensor01")["online"])


def scenario_access() -> None:
    """Permissions, checked while the sites are busy (so that there is something to hide)."""
    wait("access", "critical alert open in site01", 40, lambda: site01.is_open("MainsPowerFailure"))
    foreign = site01.alerts()[("panel01", "MainsPowerFailure")]["id"]
    anonymous = Session()
    reads = ["overview", "devices", "devices/ups01/telemetry", "alerts/active", "alerts/history", "incidents", "events", "telemetry-health", "maintenance", "simulation/state"]
    check("access", "anonymous requests: 401", lambda: {anonymous.status("GET", p) for p in ["/api/sites", "/api/fleet/overview", "/api/audit", "/openapi/v1.json", "/swagger/index.html"]
                                                       + [f"/api/sites/site01/{r}" for r in reads]} == {401})
    check("access", "operator cannot read other sites: 403", lambda: {operator.status("GET", f"/api/sites/{s}/{r}") for s in ("site01", "site03") for r in reads} == {403})
    check("access", "operator cannot use a foreign alert ID in the own site: 404", lambda: operator.status("POST", f"/api/sites/site02/alerts/{foreign}/acknowledge") == 404)
    check("access", "operator cannot simulate in another site: 403", lambda: operator.status("POST", "/api/sites/site01/simulation/reset") == 403)
    fleet = operator.get("/api/fleet/overview")
    check("access", "operator's fleet totals contain only site02", lambda: ([s["siteId"] for s in fleet["sites"]], fleet["totals"]["sites"], fleet["totals"]["devices"]) == (["site02"], 1, 6))
    check("access", "viewer reads every site but cannot change anything", lambda: {viewer.status("GET", f"/api/sites/{s}/overview") for s in ("site01", "site02", "site03")} == {200}
          and {viewer.status("POST", p) for p in (f"/api/sites/site01/alerts/{foreign}/acknowledge", "/api/sites/site01/simulation/reset")} == {403})
    check("access", "audit log is for administrators", lambda: (viewer.status("GET", "/api/audit"), operator.status("GET", "/api/audit"), admin.status("GET", "/api/audit")) == (403, 403, 200))
    check("access", "denied attempts are audited with the real user", lambda: any(
        a["userName"] == "operator" and a["siteId"] == "site01" and "simulation/reset" in a["resource"] for a in admin.get("/api/audit?outcome=Denied&pageSize=200")["items"]))


def audit_trail() -> None:
    entries = admin.get("/api/audit?pageSize=200&siteId=site02")["items"]
    by_command: dict[str, set] = {}
    for a in entries:
        if a["commandId"]:
            by_command.setdefault(a["commandId"], set()).add((a["userName"], a["outcome"]))
    check("audit", "each command has a submitted entry of the user and a confirmation", lambda: len(by_command) >= 8 and all(
        v == {("operator", "Submitted"), ("system", "Confirmed")} for v in by_command.values()))
    check("audit", "acknowledgement names the operator", lambda: any(a["action"] == "AlertAcknowledge" and a["userName"] == "operator" for a in entries))
    actions = [a["action"] for a in admin.get("/api/audit?siteId=site03&pageSize=200")["items"]]
    check("audit", "maintenance start and expiration are recorded", lambda: {"MaintenanceStart", "MaintenanceExpired"} <= set(actions))


# ---------------------------------------------------------------------------- gateway outage, transport security
MQTT_PROBE = r"""
import json, ssl, sys, threading, time
import paho.mqtt.client as mqtt
own, foreign, gateway = sys.argv[1:4]
got, ready = [], threading.Event()
c = mqtt.Client(mqtt.CallbackAPIVersion.VERSION2, client_id="probe", protocol=mqtt.MQTTv5)
c.tls_set(ca_certs="/run/credentials/ca.crt", tls_version=ssl.PROTOCOL_TLS_CLIENT)
c.username_pw_set(f"gateway_{own}", open("/run/credentials/mqtt_password").read().strip())
c.on_connect = lambda *a: ready.set()
c.on_message = lambda _c, _u, m: got.append(m.topic)
c.connect("mosquitto", 8883); c.loop_start(); assert ready.wait(5)
c.subscribe([(f"industrial/{foreign}/#", 1), (f"industrial/{own}/simulator/state", 1), (f"industrial/{own}/simulator/commands", 1)])
results = {}
c.on_publish = lambda _c, _u, mid, code, _p: results.__setitem__(mid, str(code))
topics = {"own telemetry": f"industrial/{own}/ups01/telemetry", "foreign telemetry": f"industrial/{foreign}/ups01/telemetry",
          "foreign availability": f"industrial/{foreign}/gateway01/availability", "own simulator command": f"industrial/{own}/simulator/commands",
          "foreign simulator command": f"industrial/{foreign}/simulator/commands"}
mids = {n: c.publish(t, json.dumps({"probe": n}), qos=1).mid for n, t in topics.items()}
time.sleep(5)
print(json.dumps({"publish": {n: results.get(m) for n, m in mids.items()}, "received": sorted(set(got))}))
"""

TLS_PROBE = r"""
import json, socket, ssl, sys, time
import paho.mqtt.client as mqtt
def attempt(host, ca, password=None):
    c = mqtt.Client(mqtt.CallbackAPIVersion.VERSION2, client_id="probe", protocol=mqtt.MQTTv5)
    codes = []
    c.on_connect = lambda _c, _u, _f, code, _p: codes.append(str(code))
    c.tls_set(ca_certs=ca, tls_version=ssl.PROTOCOL_TLS_CLIENT)
    c.username_pw_set("monitor", password or "wrong")
    try:
        c.connect(host, 8883); c.loop_start(); time.sleep(1.5); c.loop_stop()
        return "accepted: " + str(codes)
    except ssl.SSLCertVerificationError as e:
        return "certificate: " + e.verify_message
    except OSError as e:
        return type(e).__name__
ca = "/run/credentials/ca.crt"
def port(p):
    try: socket.create_connection(("mosquitto", p), 2).close(); return "open"
    except OSError as e: return type(e).__name__
plain = socket.create_connection(("mosquitto", 8883), 3); plain.settimeout(3)
plain.sendall(bytes([0x10, 13, 0, 4]) + b"MQTT" + bytes([4, 2, 0, 60, 0, 1]) + b"x")
try: answer = plain.recv(16)
except OSError: answer = b""
print(json.dumps({"wrong name": attempt(socket.gethostbyname("mosquitto"), ca), "unknown CA": attempt("mosquitto", None),
                  "wrong password": attempt("mosquitto", ca), "port 1883": port(1883), "plaintext on 8883": answer[:1] == b"\x20"}))
"""

MODBUS_PROBE = r"""
import json, socket, sys
def probe(host):
    try: socket.create_connection((host, 1502), 2).close(); return "open"
    except OSError as e: return type(e).__name__
print(json.dumps({h: probe(h) for h in sys.argv[1:]}))
"""


def gateway_outage() -> None:
    """Stop one gateway; use its (now free) account to try to cross the site boundary."""
    before = site01.device("ups01")["messageCount"]
    compose("stop", "-t", "3", "gateway-site03")
    wait("outage", "site03 is Offline", 25, lambda: site03.get("overview")["health"] == "Offline")
    check("outage", "the other sites stay Healthy", lambda: [s["health"] for s in admin.get("/api/fleet/overview")["sites"][:2]] == ["Healthy"] * 2)
    wait("outage", "critical alerts stay visible on the offline site's card", 25, lambda: (c := admin.get("/api/fleet/overview")["sites"][2])["health"] == "Offline" and c["criticalAlerts"] > 0)

    seen: list[str] = []
    monitor = threading.Thread(target=lambda: seen.append(compose("run", "--rm", "-T", "--no-deps", "mqtt-monitor", "industrial/#", "-W", "12", check=False).stdout))
    monitor.start()
    time.sleep(3)
    probe = json.loads(run_python("gateway-site03", MQTT_PROBE, "site03", "site01", "gateway03", running=False))
    monitor.join()
    published = probe["publish"]
    check("mqtt acl", "positive control: gateway may publish telemetry of its own site", lambda: published["own telemetry"] == "Success" and '{"probe": "own telemetry"}' in seen[0])
    denied = [n for n in published if n != "own telemetry"]
    check("mqtt acl", "publishing for another site and any simulator command is refused", lambda: {published[n] for n in denied} == {"Not authorized"})
    check("mqtt acl", "a consumer of all topics did not receive any refused message", lambda: not any(f'"probe": "{n}"' in seen[0] for n in denied))
    check("mqtt acl", "subscribing to another site or to commands delivers nothing", lambda: probe["received"] == [])
    check("mqtt acl", "site01 kept receiving its own telemetry", lambda: site01.device("ups01")["messageCount"] > before)
    wait("outage", "Prometheus fires IotGatewayOffline for site03 only", 60, lambda: [
        r["metric"]["site_id"] for r in prometheus('ALERTS{alertname="IotGatewayOffline",alertstate="firing"}')] == ["site03"])
    compose("start", "gateway-site03")
    wait("outage", "site03 recovers completely", 60, lambda: site03.get("overview")["health"] == "Healthy")
    wait("outage", "new gateway session was not counted as a gap", 5, lambda: site03.counters("panel01")["sequenceGaps"] == 0)


def transport_security() -> None:
    tls = json.loads(run_python("gateway-site01", TLS_PROBE))
    check("tls", "certificate for another host name is refused", lambda: "certificate: " in tls["wrong name"] and "mismatch" in tls["wrong name"].lower())
    check("tls", "certificate of an unknown authority is refused", lambda: tls["unknown CA"].startswith("certificate: "))
    check("tls", "wrong password is refused", lambda: "Not authorized" in tls["wrong password"] or "Bad user name" in tls["wrong password"])
    check("tls", "there is no plaintext MQTT", lambda: tls["port 1883"] != "open" and tls["plaintext on 8883"] is False)

    broker = compose("exec", "-T", "gateway-site01", "python", "-c", "import socket; print(socket.gethostbyname('mosquitto'))").stdout.strip()
    log = compose("run", "--rm", "-T", "--no-deps", "-e", f"Mqtt__Host={broker}", "-e", "Database__Path=/tmp/probe.db", "-e", "Auth__KeysDirectory=/tmp/keys",
                  "--entrypoint", "sh", "backend-api", "-c", "dotnet IndustrialMonitoring.Api.dll > /tmp/log 2>&1 & for i in $(seq 120); do "
                  "grep -q 'MQTT connect' /tmp/log && break; sleep 0.5; done; grep 'MQTT connect' /tmp/log", check=False).stdout
    check("tls", ".NET client also refuses a certificate with the wrong name", lambda: "MQTT connection to" in log and "certificate" in log.lower() and "MQTT connected" not in log)

    hosts = ("modbus-site01", "modbus-site02", "simulator-site01", "simulator-site02", "simulator-site03")
    modbus = json.loads(run_python("gateway-site01", MODBUS_PROBE, *hosts))
    check("network", "gateway reaches only the Modbus server of its own site", lambda: modbus["modbus-site01"] == "open" and "open" not in (modbus["modbus-site02"], modbus["simulator-site02"], modbus["simulator-site03"]))
    backend = compose("exec", "-T", "backend-api", "bash", "-c", "for s in 1 2 3; do timeout 2 bash -c \"</dev/tcp/simulator-site0$s/1502\" 2>/dev/null && echo open; done; true").stdout
    check("network", "Modbus is not reachable over the messaging network", lambda: "open" not in backend)
    grafana = compose("exec", "-T", "grafana", "cat", "/run/credentials/admin_password").stdout.strip()
    others = compose("exec", "-T", "gateway-site01", "ls", "/run/credentials").stdout.split()
    check("credentials", "a gateway sees only its own password and the public CA certificate", lambda: sorted(others) == ["ca.crt", "mqtt_password"] and len(grafana) > 20)


# ---------------------------------------------------------------------------- restart and persistence
def restart_and_persistence() -> None:
    wait("restart", "clean state before the restart", 60, lambda: admin.get("/api/fleet/overview")["totals"]["openAlerts"] == 0)
    check("restart", "maintenance started before the restart", lambda: admin.status(
        "POST", "/api/sites/site02/devices/camera01/maintenance", {"durationMinutes": 5, "reason": "Lens cleaning"}) == 200)
    history = lambda: {s.site: (s.get("alerts/history?pageSize=1")["totalCount"], s.get("events?pageSize=1")["totalCount"]) for s in (site01, site02, site03)}  # noqa: E731
    before, audit_before = history(), admin.get("/api/audit?pageSize=1")["totalCount"]
    passwords = compose("exec", "-T", "backend-api", "sh", "-c", "cat /run/credentials/user_*").stdout

    def outages() -> int:
        return sum(len(s.events("AlertRaised")) for s in (site01, site02, site03))

    raised = outages()
    compose("stop", "-t", "5", "mosquitto")
    fleet = lambda: admin.get("/api/fleet/overview")  # noqa: E731
    wait("restart", "broker down: no site is reported Healthy, although devices were online a moment ago", 10,
         lambda: not site01.get("overview")["mqttConnected"] and fleet()["totals"]["healthySites"] == 0
         and {s["health"] for s in fleet()["sites"]} <= {"Unknown", "Offline"} and all(s["healthReason"] for s in fleet()["sites"]))
    ready = lambda: compose("exec", "-T", "backend-api", "curl", "-s", "-o", "/dev/null", "-w", "%{http_code}", "http://127.0.0.1:8080/health/ready").stdout.strip()  # noqa: E731
    check("restart", "broker down: the backend is alive but not ready", lambda: ready() == "503")
    compose("start", "mosquitto")
    wait("restart", "reconnected: the sites are Unknown until the backend can judge them again", 30,
         lambda: site01.get("overview")["mqttConnected"] and fleet()["totals"]["healthySites"] == 0 and fleet()["totals"]["unknownSites"] > 0)
    wait("restart", "broker restart: all clients reconnect, all sites Healthy", 60, lambda: site01.get("overview")["mqttConnected"]
         and admin.get("/api/fleet/overview")["totals"]["healthySites"] == 3)

    hold("restart", "broker restart raised no alert", 5, lambda: outages() == raised)
    check("restart", "the backend is ready again", lambda: ready() == "200")
    command = site02.trigger("reset")

    compose("down", "-t", "5")
    compose("up", "-d", "--wait", "--wait-timeout", "110")
    wait("restart", "down/up: all 18 devices online again", 60, lambda: admin.get("/api/fleet/overview")["totals"]["onlineDevices"] == 18)
    check("restart", "session survived the restart (persistent keys)", lambda: admin.get("/api/auth/me")["userName"] == "admin")
    check("restart", "passwords were not regenerated and still work", lambda: passwords == compose(
        "exec", "-T", "backend-api", "sh", "-c", "cat /run/credentials/user_*").stdout and Session("viewer").status("GET", "/api/sites") == 200)
    after = history()
    check("restart", f"alert and event history kept {before}", lambda: all(after[s][i] >= before[s][i] for s in before for i in (0, 1)))
    check("restart", "audit log kept", lambda: admin.get("/api/audit?pageSize=1")["totalCount"] >= audit_before)
    check("restart", "maintenance is still active", lambda: site02.device("camera01")["maintenance"]["reason"] == "Lens cleaning")
    check("restart", "administrator ends it early", lambda: admin.status("DELETE", "/api/sites/site02/devices/camera01/maintenance") == 204)
    # the tracker is in memory on purpose: the dashboard ends a pending command as Unconfirmed on this answer
    check("restart", "a command from before the restart is unknown, not pending forever", lambda: admin.status("GET", f"/api/sites/site02/simulation/commands/{command}") == 404)
    logs = compose("logs", "backend-api").stdout
    check("restart", "second start applied no migration and created no account", lambda: "0 migration(s) applied" in logs and "Created demo account" not in logs)
    # stopping the gateways may have raised GatewayOffline while the backend was still running; that is correct
    wait("restart", "alerts caused by the shutdown resolve", 30, lambda: admin.get("/api/fleet/overview")["totals"]["openAlerts"] == 0)
    hold("restart", "no alert after the restart, also beyond the warm-up", 20, lambda: admin.get("/api/fleet/overview")["totals"]["openAlerts"] == 0)


def secrets_not_logged() -> None:
    logs = compose("logs", "--no-log-prefix").stdout
    values = compose("run", "--rm", "-T", "--no-deps", "--entrypoint", "sh", "credentials-init", "-c",
                     "cd /credentials && for f in $(find . -name '*password' -o -name '*token'); do cat $f; echo; done").stdout.split()
    check("credentials", f"none of the {len(set(values))} generated secrets appears in any container log", lambda: len(set(values)) >= 14 and not any(v in logs for v in values))


PHASES = {
    "scenarios": lambda: (report.run_parallel(scenario_site01, scenario_site02, scenario_site03, scenario_access), audit_trail()),
    "outage": lambda: report.run_parallel(gateway_outage, transport_security),
    "restart": lambda: (secrets_not_logged(), restart_and_persistence()),
}

if __name__ == "__main__":
    for phase in sys.argv[1:] or PHASES:
        print(f"==> {phase}", flush=True)
        PHASES[phase]()
    print(f"\n{report.passed} passed, {len(report.failures)} failed in {time.monotonic() - report.started:.0f} s")
    for failure in report.failures:
        print(f"  - {failure}")
    sys.exit(1 if report.failures or not report.passed else 0)
