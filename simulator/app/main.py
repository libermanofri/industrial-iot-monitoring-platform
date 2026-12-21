"""Device simulator: a Modbus TCP server exposing six simulated field devices.

* One Modbus TCP endpoint (port 1502) with one unit ID per device, like a
  Modbus TCP gateway in front of an RS-485 bus.
* A physics model updates the register values every 0.5 s.
* Failure scenarios arrive as JSON commands on an MQTT command topic. They
  change the *physical model*; telemetry then flows through the normal
  Modbus -> gateway -> MQTT -> backend path.
* "device-communication-loss" makes one unit ID stop answering (the client
  sees a timeout), exactly like an unplugged device behind a gateway.
"""
from __future__ import annotations

import asyncio
import json
import logging
import os
import queue
import time
import uuid
from datetime import datetime, timezone

import paho.mqtt.client as mqtt
from pymodbus.datastore import ModbusDeviceContext, ModbusSequentialDataBlock, ModbusServerContext
from pymodbus.exceptions import NoSuchIdException
from pymodbus.server import ModbusTcpServer

from .logging_setup import setup_logging
from .model import SCENARIOS, FacilityModel
from .registers import DEVICE_MAPS, DEVICES_BY_ID, encode_device

log = logging.getLogger("simulator")

SITE_ID = os.getenv("SITE_ID", "site01")
MODBUS_PORT = int(os.getenv("MODBUS_PORT", "1502"))
MQTT_HOST = os.getenv("MQTT_HOST", "mosquitto")
MQTT_PORT = int(os.getenv("MQTT_PORT", "1883"))
MQTT_USER = os.getenv("MQTT_USERNAME", "simulator")
MQTT_PASSWORD_FILE = os.getenv("MQTT_PASSWORD_FILE", "/run/local-secrets/mqtt_simulator_password")
SIM_SPEED = float(os.getenv("SIM_SPEED", "1.0"))
SIM_SEED = int(os.getenv("SIM_SEED", "42"))
TICK_S = 0.5
COMMAND_MAX_AGE_S = 60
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
        block = encode_device(dev, model.values[dev.device_id])
        # bypass the fault-injecting __getitem__: the device keeps "measuring"
        ModbusServerContext.__getitem__(ctx, dev.unit_id).setValues(4, 0, block)


def read_secret(path: str) -> str | None:
    try:
        with open(path, encoding="utf-8") as fh:
            return fh.read().strip()
    except OSError:
        return None


class CommandListener:
    """MQTT client (paho network thread) feeding commands into a thread-safe queue."""

    def __init__(self) -> None:
        self.commands: queue.Queue[dict] = queue.Queue()
        self.client = mqtt.Client(mqtt.CallbackAPIVersion.VERSION2,
                                  client_id=f"simulator-{SITE_ID}-{uuid.uuid4().hex[:6]}",
                                  protocol=mqtt.MQTTv311, clean_session=True)
        password = read_secret(MQTT_PASSWORD_FILE)
        if password:
            self.client.username_pw_set(MQTT_USER, password)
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
            self.commands.put(json.loads(msg.payload))
        except (ValueError, UnicodeDecodeError):
            log.warning("ignoring malformed command payload")

    def publish_state(self, state: dict) -> None:
        self.client.publish(STATE_TOPIC, json.dumps(state), qos=1, retain=True)


def handle_command(cmd: dict, model: FacilityModel, ctx: FaultInjectingServerContext,
                   seen: dict[str, float]) -> dict | None:
    command_id = str(cmd.get("commandId", ""))
    scenario = cmd.get("scenario")
    device_id = cmd.get("deviceId")
    if not command_id or scenario not in SCENARIOS:
        log.warning("rejecting invalid command %s", cmd)
        return {"commandId": command_id, "scenario": scenario, "result": "rejected"}
    if command_id in seen:  # QoS 1 may redeliver: commands are idempotent by ID
        log.info("duplicate command %s ignored", command_id)
        return None
    seen[command_id] = time.monotonic()
    try:
        issued = datetime.fromisoformat(str(cmd.get("issuedAt")).replace("Z", "+00:00"))
        if (datetime.now(timezone.utc) - issued).total_seconds() > COMMAND_MAX_AGE_S:
            log.warning("stale command %s ignored", command_id)
            return {"commandId": command_id, "scenario": scenario, "result": "expired"}
    except ValueError:
        return {"commandId": command_id, "scenario": scenario, "result": "rejected"}
    if scenario == "device-communication-loss":
        device_id = device_id or "sensor01"
        if device_id not in DEVICES_BY_ID:
            return {"commandId": command_id, "scenario": scenario, "result": "rejected"}
    model.apply_scenario(scenario, device_id)
    ctx.unreachable = {DEVICES_BY_ID[d].unit_id for d in model.faults.comm_loss}
    log.info("scenario applied: %s%s", scenario, f" ({device_id})" if device_id else "")
    return {"commandId": command_id, "scenario": scenario, "deviceId": device_id, "result": "applied"}


async def simulation_loop(model: FacilityModel, ctx: FaultInjectingServerContext,
                          listener: CommandListener) -> None:
    seen: dict[str, float] = {}
    last_command: dict | None = None
    last_state_pub = 0.0
    last = time.monotonic()
    while True:
        await asyncio.sleep(TICK_S)
        changed = False
        while not listener.commands.empty():
            result = handle_command(listener.commands.get_nowait(), model, ctx, seen)
            if result:
                last_command = {**result, "at": datetime.now(timezone.utc).isoformat()}
                changed = True
        now = time.monotonic()
        model.step(now - last)
        last = now
        write_registers(ctx, model)
        # expire remembered command IDs after 10 minutes
        for cid in [c for c, ts in seen.items() if now - ts > 600]:
            del seen[cid]
        if changed or now - last_state_pub >= 5.0:
            listener.publish_state({**model.state_summary(), "lastCommand": last_command,
                                    "timestamp": datetime.now(timezone.utc).isoformat()})
            last_state_pub = now


async def main() -> None:
    setup_logging()
    model = FacilityModel(seed=SIM_SEED, speed=SIM_SPEED)
    ctx = build_context()
    write_registers(ctx, model)
    listener = CommandListener()
    listener.start()
    server = ModbusTcpServer(ctx, address=("0.0.0.0", MODBUS_PORT), ignore_missing_devices=True)
    log.info("Modbus TCP server listening on :%s (units %s), speed x%s", MODBUS_PORT,
             [d.unit_id for d in DEVICE_MAPS], SIM_SPEED)
    await asyncio.gather(server.serve_forever(), simulation_loop(model, ctx, listener))


if __name__ == "__main__":
    asyncio.run(main())
