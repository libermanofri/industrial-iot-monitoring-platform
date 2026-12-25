"""IoT gateway of one site: polls Modbus TCP devices and publishes normalized telemetry to MQTT.

Design:
* One poller thread and one Modbus TCP connection per device, so a device
  that stops answering (timeouts) never delays polling of healthy devices.
* Telemetry is published with QoS 1, never retained. Each message carries a
  gateway session ID + per-device sequence number for duplicate detection,
  and a UTC timestamp of the moment the registers were read.
* Device online/offline transitions are published on a status topic.
* Gateway availability uses a retained "online" message plus an MQTT
  Last Will and Testament ("offline") that the broker publishes if the
  gateway disappears without a clean disconnect.
* MQTT uses TLS with certificate and host name verification, and the site's own account.
* The gateway accepts only telemetry fault commands for its own site (see telemetry_faults.py)
  and confirms them on a retained state topic. It never writes to a device.
"""
from __future__ import annotations

import json
import logging
import os
import signal
import ssl
import threading
import time
import uuid
from datetime import datetime, timezone
from pathlib import Path

import paho.mqtt.client as mqtt
from pymodbus.client import ModbusTcpClient
from pymodbus.exceptions import ModbusException

from .command_guard import CommandGuard
from .device_profiles import PROFILES, DeviceProfile, decode_block, units_for
from .logging_setup import setup_logging
from .telemetry_faults import SCENARIOS, TelemetryFaults

log = logging.getLogger("gateway")

SITE_ID = os.getenv("SITE_ID", "site01")
GATEWAY_ID = os.getenv("GATEWAY_ID", "gateway01")
MODBUS_HOST = os.getenv("MODBUS_HOST", "modbus-site01")
MODBUS_PORT = int(os.getenv("MODBUS_PORT", "1502"))
MODBUS_TIMEOUT_S = float(os.getenv("MODBUS_TIMEOUT_S", "1.0"))
POLL_INTERVAL_S = float(os.getenv("POLL_INTERVAL_S", "2.0"))
OFFLINE_AFTER_FAILURES = int(os.getenv("OFFLINE_AFTER_FAILURES", "2"))
MAX_BACKOFF_S = float(os.getenv("MAX_BACKOFF_S", "10"))
MQTT_HOST = os.getenv("MQTT_HOST", "mosquitto")
MQTT_PORT = int(os.getenv("MQTT_PORT", "8883"))
MQTT_CA_FILE = os.getenv("MQTT_CA_FILE", "/run/credentials/ca.crt")
MQTT_PASSWORD_FILE = os.getenv("MQTT_PASSWORD_FILE", "/run/credentials/mqtt_password")
MQTT_ACCOUNT = f"gateway_{SITE_ID}"  # account and client ID are the same (enforced by the broker)
HEARTBEAT_FILE = Path(os.getenv("HEARTBEAT_FILE", "/tmp/gateway-heartbeat"))
AVAILABILITY_TOPIC = f"industrial/{SITE_ID}/{GATEWAY_ID}/availability"
COMMAND_TOPIC = f"industrial/{SITE_ID}/{GATEWAY_ID}/commands"
STATE_TOPIC = f"industrial/{SITE_ID}/{GATEWAY_ID}/state"
DEFAULT_FAULT_DEVICE = "sensor01"


def utc_now_iso() -> str:
    return datetime.now(timezone.utc).isoformat(timespec="milliseconds").replace("+00:00", "Z")


class MqttPublisher:
    def __init__(self, faults: TelemetryFaults) -> None:
        self.faults = faults
        self.guard = CommandGuard(SITE_ID, frozenset(SCENARIOS), frozenset(p.device_id for p in PROFILES))
        self.connected = threading.Event()
        self.client = mqtt.Client(mqtt.CallbackAPIVersion.VERSION2, client_id=MQTT_ACCOUNT,
                                  protocol=mqtt.MQTTv311, clean_session=True)
        # Verifies the broker certificate chain against the local CA and the host name.
        self.client.tls_set(ca_certs=MQTT_CA_FILE, cert_reqs=ssl.CERT_REQUIRED, tls_version=ssl.PROTOCOL_TLS_CLIENT)
        with open(MQTT_PASSWORD_FILE, encoding="utf-8") as fh:
            self.client.username_pw_set(MQTT_ACCOUNT, fh.read().strip())
        self.client.will_set(AVAILABILITY_TOPIC, self._availability("offline"), qos=1, retain=True)
        self.client.reconnect_delay_set(min_delay=1, max_delay=15)
        # bounded buffer while the broker is unreachable (store-and-forward)
        self.client.max_queued_messages_set(2000)
        self.client.on_connect = self._on_connect
        self.client.on_disconnect = self._on_disconnect
        self.client.on_message = self._on_message

    @staticmethod
    def _availability(status: str) -> str:
        return json.dumps({"gatewayId": GATEWAY_ID, "siteId": SITE_ID, "status": status, "timestamp": utc_now_iso()})

    def start(self) -> None:
        self.client.connect_async(MQTT_HOST, MQTT_PORT, keepalive=15)
        self.client.loop_start()

    def stop(self) -> None:
        self.client.publish(AVAILABILITY_TOPIC, self._availability("offline"), qos=1, retain=True).wait_for_publish(2)
        self.client.disconnect()
        self.client.loop_stop()

    def _on_connect(self, client, userdata, flags, reason_code, properties):
        if reason_code.is_failure:
            log.error("MQTT connection refused: %s", reason_code, extra={"event": "mqtt_refused"})
            return
        self.connected.set()
        log.info("MQTT connected to %s:%s", MQTT_HOST, MQTT_PORT, extra={"event": "mqtt_connected"})
        client.publish(AVAILABILITY_TOPIC, self._availability("online"), qos=1, retain=True)
        client.subscribe(COMMAND_TOPIC, qos=1)
        self.publish_state()

    def _on_disconnect(self, client, userdata, flags, reason_code, properties):
        self.connected.clear()
        log.warning("MQTT disconnected (%s); buffering and reconnecting", reason_code,
                    extra={"event": "mqtt_disconnected"})

    def _on_message(self, client, userdata, msg):
        if msg.retain:
            log.warning("ignoring retained command message")
            return
        try:
            command = json.loads(msg.payload)
        except (ValueError, RecursionError):  # includes invalid UTF-8 and absurd nesting
            log.warning("ignoring malformed command payload")
            return
        if handle_command(command, self.faults, self.guard):
            self.publish_state()

    def publish_state(self) -> None:
        """Active telemetry faults and the outcome of recent commands (confirmation for the backend)."""
        recent = list(self.guard.recent)
        self.client.publish(STATE_TOPIC, json.dumps({
            "siteId": SITE_ID, "gatewayId": GATEWAY_ID, "faults": self.faults.summary(),
            "lastCommand": recent[-1] if recent else None, "recentCommands": recent, "timestamp": utc_now_iso(),
        }), qos=1, retain=True)

    def publish(self, topic: str, payload: dict) -> None:
        info = self.client.publish(topic, json.dumps(payload, separators=(",", ":")), qos=1, retain=False)
        if info.rc not in (mqtt.MQTT_ERR_SUCCESS, mqtt.MQTT_ERR_NO_CONN):
            log.warning("publish to %s failed rc=%s", topic, info.rc)


def handle_command(command: object, faults: TelemetryFaults, guard: CommandGuard) -> bool:
    """Apply one telemetry fault command. Returns False for duplicates (nothing to report)."""
    result = guard.check(command)
    if result is None:
        return False
    if result == "ok":
        if command["scenario"] == "reset":
            faults.reset()
        else:
            faults.apply(command["scenario"], command.get("deviceId") or DEFAULT_FAULT_DEVICE)
        log.info("telemetry fault command applied: %s", command["scenario"], extra={"event": "command_applied"})
        result = "applied"
    else:
        log.warning("command not applied: %s", result, extra={"event": "command_refused"})
    guard.record(command, result)
    return True


class DevicePoller(threading.Thread):
    def __init__(self, profile: DeviceProfile, publisher: MqttPublisher, faults: TelemetryFaults, session_id: str,
                 stop: threading.Event):
        super().__init__(name=f"poll-{profile.device_id}", daemon=True)
        self.profile = profile
        self.publisher = publisher
        self.faults = faults
        self.session_id = session_id
        self.stop_event = stop
        self.sequence = 0
        self.failures = 0
        self.online: bool | None = None  # unknown until the first poll
        self.last_success = 0.0
        self.client = ModbusTcpClient(MODBUS_HOST, port=MODBUS_PORT, timeout=MODBUS_TIMEOUT_S, retries=1)
        base = f"industrial/{SITE_ID}/{profile.device_id}"
        self.telemetry_topic, self.status_topic = f"{base}/telemetry", f"{base}/status"

    def run(self) -> None:
        while not self.stop_event.is_set():
            started = time.monotonic()
            delay = POLL_INTERVAL_S
            try:
                self.poll_once()
            except (ModbusException, OSError, ValueError) as exc:
                delay = self.on_failure(exc)
                self.publish_telemetry(None)  # held messages are still due while the device is silent
            elapsed = time.monotonic() - started
            self.stop_event.wait(max(0.0, delay - elapsed))
        self.client.close()

    def poll_once(self) -> None:
        p = self.profile
        if not self.client.connected and not self.client.connect():
            raise ConnectionError(f"cannot connect to {MODBUS_HOST}:{MODBUS_PORT}")
        t0 = time.monotonic()
        read_at = utc_now_iso()
        rr = self.client.read_input_registers(0, count=p.block_size, device_id=p.unit_id)
        if rr.isError():
            raise ModbusException(f"exception response: {rr}")
        metrics = decode_block(p, rr.registers)
        self.sequence += 1
        self.publish_telemetry({
            "schemaVersion": 1,
            "siteId": SITE_ID,
            "deviceId": p.device_id,
            "deviceType": p.device_type,
            "gatewayId": GATEWAY_ID,
            "sessionId": self.session_id,
            "sequence": self.sequence,
            "timestamp": read_at,
            "pollDurationMs": round((time.monotonic() - t0) * 1000, 1),
            "metrics": metrics,
            "units": units_for(p),
        })
        self.failures = 0
        self.last_success = time.monotonic()
        if self.online is not True:
            self.set_online(True, "polling ok")

    def publish_telemetry(self, payload: dict | None) -> None:
        for message in self.faults.process(self.profile.device_id, payload):
            self.publisher.publish(self.telemetry_topic, message)

    def on_failure(self, exc: Exception) -> float:
        self.failures += 1
        reason = f"{type(exc).__name__}: {exc}"
        if self.failures == 1 or self.failures % 10 == 0:
            log.warning("poll failed (%d consecutive): %s", self.failures, reason,
                        extra={"device_id": self.profile.device_id, "event": "poll_failed"})
        if self.failures >= OFFLINE_AFTER_FAILURES and self.online is not False:
            self.set_online(False, reason)
        # Drop the TCP connection after any failure so a late reply can never be
        # matched to the next request; reconnecting is cheap.
        self.client.close()
        if isinstance(exc, ConnectionError):
            # exponential backoff when the endpoint is unreachable: 2, 4, 8, 10 s
            return min(MAX_BACKOFF_S, POLL_INTERVAL_S * 2 ** min(self.failures - 1, 4))
        return POLL_INTERVAL_S  # unit timeout: keep normal cadence to detect recovery fast

    def set_online(self, online: bool, reason: str) -> None:
        self.online = online
        status = "online" if online else "offline"
        log.log(logging.INFO if online else logging.ERROR, "device %s (%s)", status, reason,
                extra={"device_id": self.profile.device_id, "event": f"device_{status}"})
        self.publisher.publish(self.status_topic, {
            "siteId": SITE_ID, "deviceId": self.profile.device_id, "gatewayId": GATEWAY_ID,
            "status": status, "reason": reason, "consecutiveFailures": self.failures,
            "timestamp": utc_now_iso(),
        })


def main() -> None:
    setup_logging()
    stop = threading.Event()
    signal.signal(signal.SIGTERM, lambda *_: stop.set())
    signal.signal(signal.SIGINT, lambda *_: stop.set())
    session_id = uuid.uuid4().hex[:12]
    faults = TelemetryFaults()
    publisher = MqttPublisher(faults)
    publisher.start()
    pollers = [DevicePoller(p, publisher, faults, session_id, stop) for p in PROFILES]
    log.info("gateway %s/%s starting session %s: %d devices at %s:%s every %.1fs", SITE_ID, GATEWAY_ID, session_id,
             len(pollers), MODBUS_HOST, MODBUS_PORT, POLL_INTERVAL_S)
    for poller in pollers:
        poller.start()
    last_summary = time.monotonic()
    while not stop.wait(5.0):
        if all(t.is_alive() for t in pollers):
            HEARTBEAT_FILE.write_text(str(time.time()))
        publisher.publish_state()
        if time.monotonic() - last_summary >= 60:
            last_summary = time.monotonic()
            log.info("summary: mqtt=%s online=%s", publisher.connected.is_set(),
                     [p.profile.device_id for p in pollers if p.online], extra={"event": "summary"})
    log.info("shutting down")
    for poller in pollers:
        poller.join(timeout=5)
    publisher.stop()


if __name__ == "__main__":
    main()
