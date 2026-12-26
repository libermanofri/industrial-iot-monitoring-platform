"""Device simulator: a Modbus TCP server exposing the six simulated field devices of ONE site.

* One Modbus TCP endpoint (port 1502) with one unit ID per device, like a
  Modbus TCP gateway in front of an RS-485 bus.
* A physics model updates the register values every 0.5 s.
* Failure scenarios arrive as JSON commands on an MQTT command topic. They
  change the *physical model*; telemetry then flows through the normal
  Modbus -> gateway -> MQTT -> backend path.
* "device-communication-loss" makes one unit ID stop answering (the client
  sees a timeout), exactly like an unplugged device behind a gateway.
* The container is attached to the shared messaging network as well, so the Modbus
  server binds only to the interface of its site's own Modbus network.
"""
from __future__ import annotations

import asyncio
import json
import logging
import os
import queue
import socket
import ssl
import time
from datetime import datetime, timezone

import paho.mqtt.client as mqtt
from pymodbus.datastore import ModbusDeviceContext, ModbusSequentialDataBlock, ModbusServerContext
from pymodbus.exceptions import NoSuchIdException
from pymodbus.server import ModbusTcpServer

from .command_guard import CommandGuard
from .logging_setup import setup_logging
from .model import DEVICE_SCENARIOS, SCENARIOS, FacilityModel
from .registers import DEVICE_MAPS, DEVICES_BY_ID, encode_device

log = logging.getLogger("simulator")

SITE_ID = os.getenv("SITE_ID", "site01")
MODBUS_BIND_HOST = os.getenv("MODBUS_BIND_HOST", "127.0.0.1")
MODBUS_PORT = int(os.getenv("MODBUS_PORT", "1502"))
MQTT_HOST = os.getenv("MQTT_HOST", "mosquitto")
MQTT_PORT = int(os.getenv("MQTT_PORT", "8883"))
MQTT_CA_FILE = os.getenv("MQTT_CA_FILE", "/run/credentials/ca.crt")
MQTT_PASSWORD_FILE = os.getenv("MQTT_PASSWORD_FILE", "/run/credentials/mqtt_password")
SIM_SPEED = float(os.getenv("SIM_SPEED", "1.0"))
SIM_SEED = int(os.getenv("SIM_SEED", "42"))
TICK_S = 0.5
MQTT_ACCOUNT = f"simulator_{SITE_ID}"  # account and client ID are the same (enforced by the broker)
COMMAND_TOPIC = f"industrial/{SITE_ID}/simulator/commands"
STATE_TOPIC = f"industrial/{SITE_ID}/simulator/state"


class FaultInjectingServerContext(ModbusServerContext):
    """Server context that can make individual unit IDs unreachable."""

    def __init__(self, devices: dict[int, ModbusDeviceContext]):
        super().__init__(devices=devices, single=False)
        self.unreachable: set[int] = set()

    def __getitem__(self, device_id):
        if device_id in self.unreachable:
            raise NoSuchIdException(f"unit {device_id} unreachable (simulated)")
        return super().__getitem__(device_id)


def build_context() -> FaultInjectingServerContext:
    devices = {}
    for dev in DEVICE_MAPS:
        # pymodbus adds 1 to the protocol address internally, hence block start = 1
        ir = ModbusSequentialDataBlock(1, [0] * dev.block_size)
        devices[dev.unit_id] = ModbusDeviceContext(ir=ir)
    return FaultInjectingServerContext(devices)


def write_registers(ctx: FaultInjectingServerContext, model: FacilityModel) -> None:
    for dev in DEVICE_MAPS:
        block = encode_device(dev, model.measured_values(dev.device_id))
        # bypass the fault-injecting __getitem__: the device keeps "measuring"
        ModbusServerContext.__getitem__(ctx, dev.unit_id).setValues(4, 0, block)


def resolve_bind_address(host: str, attempts: int = 10) -> str:
    """Address of this container on the Modbus network (the alias exists only there)."""
    for attempt in range(1, attempts + 1):
        try:
            return socket.gethostbyname(host)
        except OSError:
            if attempt == attempts:
                raise
            time.sleep(1)
    raise AssertionError("unreachable")


class CommandListener:
    """MQTT client (paho network thread) feeding commands into a thread-safe queue."""

    def __init__(self) -> None:
        self.commands: queue.Queue[object] = queue.Queue(maxsize=100)
        self.client = mqtt.Client(mqtt.CallbackAPIVersion.VERSION2, client_id=MQTT_ACCOUNT,
                                  protocol=mqtt.MQTTv311, clean_session=True)
        # Verifies the broker certificate chain against the local CA and the host name.
        self.client.tls_set(ca_certs=MQTT_CA_FILE, cert_reqs=ssl.CERT_REQUIRED, tls_version=ssl.PROTOCOL_TLS_CLIENT)
        with open(MQTT_PASSWORD_FILE, encoding="utf-8") as fh:
            self.client.username_pw_set(MQTT_ACCOUNT, fh.read().strip())
        self.client.reconnect_delay_set(min_delay=1, max_delay=15)
        self.client.on_connect = self._on_connect
        self.client.on_disconnect = self._on_disconnect
        self.client.on_message = self._on_message

    def start(self) -> None:
        self.client.connect_async(MQTT_HOST, MQTT_PORT, keepalive=30)
        self.client.loop_start()

    def _on_connect(self, client, userdata, flags, reason_code, properties):
        if reason_code.is_failure:
            log.error("MQTT connect refused: %s", reason_code)
            return
        log.info("MQTT connected to %s:%s, subscribing to %s", MQTT_HOST, MQTT_PORT, COMMAND_TOPIC)
        client.subscribe(COMMAND_TOPIC, qos=1)

    def _on_disconnect(self, client, userdata, flags, reason_code, properties):
        log.warning("MQTT disconnected (%s); paho will reconnect", reason_code)

    def _on_message(self, client, userdata, msg):
        if msg.retain:
            log.warning("ignoring retained command message")
            return
        try:
            self.commands.put_nowait(json.loads(msg.payload))
        except (ValueError, RecursionError):  # includes invalid UTF-8 and absurd nesting
            log.warning("ignoring malformed command payload")
        except queue.Full:
            log.warning("command queue full; command dropped")

    def publish_state(self, state: dict) -> None:
        self.client.publish(STATE_TOPIC, json.dumps(state), qos=1, retain=True)


def handle_command(cmd: object, model: FacilityModel, ctx: FaultInjectingServerContext, guard: CommandGuard) -> bool:
    """Apply one command. Returns False for duplicates (nothing to report)."""
    result = guard.check(cmd)
    if result is None:
        log.info("duplicate command ignored")
        return False
    if result == "ok":
        scenario = cmd["scenario"]
        # these scenarios act on one device; the others always affect the whole site
        device_id = (cmd.get("deviceId") or "sensor01") if scenario in DEVICE_SCENARIOS else None
        model.apply_scenario(scenario, device_id)
        ctx.unreachable = {DEVICES_BY_ID[d].unit_id for d in model.faults.comm_loss}
        log.info("scenario applied: %s%s", scenario, f" ({device_id})" if device_id else "")
        result = "applied"
    else:
        log.warning("command not applied: %s", result)
    guard.record(cmd, result)
    return True


async def simulation_loop(model: FacilityModel, ctx: FaultInjectingServerContext,
                          listener: CommandListener, guard: CommandGuard) -> None:
    last_state_pub = 0.0
    last = time.monotonic()
    while True:
        await asyncio.sleep(TICK_S)
        changed = False
        while not listener.commands.empty():
            changed |= handle_command(listener.commands.get_nowait(), model, ctx, guard)
        now = time.monotonic()
        model.step(now - last)
        last = now
        write_registers(ctx, model)
        if changed or now - last_state_pub >= 5.0:
            listener.publish_state({**model.state_summary(), "siteId": SITE_ID,
                                    "lastCommand": guard.recent[-1] if guard.recent else None,
                                    "recentCommands": list(guard.recent),
                                    "timestamp": datetime.now(timezone.utc).isoformat()})
            last_state_pub = now


async def main() -> None:
    setup_logging()
    model = FacilityModel(seed=SIM_SEED, speed=SIM_SPEED)
    ctx = build_context()
    write_registers(ctx, model)
    listener = CommandListener()
    listener.start()
    guard = CommandGuard(SITE_ID, frozenset(SCENARIOS), frozenset(DEVICES_BY_ID))
    address = resolve_bind_address(MODBUS_BIND_HOST)
    server = ModbusTcpServer(ctx, address=(address, MODBUS_PORT), ignore_missing_devices=True)
    log.info("site %s: Modbus TCP server listening on %s:%s only (units %s), speed x%s", SITE_ID, address, MODBUS_PORT,
             [d.unit_id for d in DEVICE_MAPS], SIM_SPEED)
    await asyncio.gather(server.serve_forever(), simulation_loop(model, ctx, listener, guard))


if __name__ == "__main__":
    asyncio.run(main())
