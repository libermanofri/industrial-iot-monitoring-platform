"""Modbus register map of the simulated devices (the "vendor documentation").

All telemetry is exposed as Modbus *input registers* (function code 0x04),
0-based protocol addresses, one 16-bit word per register unless the type is
uint32 (two words, big-endian word order: high word first).

Scaled values are stored as integers: raw = round(value * scale).
The gateway keeps its own copy of this map (gateway/app/device_profiles.py),
just as a real gateway is configured from a vendor's register documentation.
"""
from __future__ import annotations

from dataclasses import dataclass


@dataclass(frozen=True)
class Register:
    name: str
    address: int
    dtype: str  # "uint16" | "int16" | "uint32" | "bool"
    scale: float = 1.0
    unit: str = ""

    @property
    def size(self) -> int:
        return 2 if self.dtype == "uint32" else 1


@dataclass(frozen=True)
class DeviceMap:
    device_id: str
    device_type: str
    unit_id: int
    registers: tuple[Register, ...]

    @property
    def block_size(self) -> int:
        return max(r.address + r.size for r in self.registers)


DEVICE_MAPS: tuple[DeviceMap, ...] = (
    DeviceMap("ups01", "ups", 1, (
        Register("inputVoltage", 0, "uint16", 10, "V"),
        Register("outputVoltage", 1, "uint16", 10, "V"),
        Register("batteryPercentage", 2, "uint16", 10, "%"),
        Register("loadPercentage", 3, "uint16", 10, "%"),
        Register("runtimeRemainingMinutes", 4, "uint16", 1, "min"),
        Register("onBattery", 5, "bool"),
        Register("mainsAvailable", 6, "bool"),
        Register("statusCode", 7, "uint16"),  # 0 normal, 1 on battery, 2 battery low, 3 output off
    )),
    DeviceMap("generator01", "generator", 2, (
        Register("running", 0, "bool"),
        Register("fuelLevel", 1, "uint16", 10, "%"),
        Register("engineTemperature", 2, "int16", 10, "°C"),
        Register("outputVoltage", 3, "uint16", 10, "V"),
        Register("operatingHours", 4, "uint32", 10, "h"),
        Register("startFailure", 6, "bool"),
        Register("stateCode", 7, "uint16"),  # 0 standby, 1 cranking, 2 running, 3 failed, 4 cooldown
    )),
    DeviceMap("hvac01", "hvac", 3, (
        Register("ambientTemperature", 0, "int16", 10, "°C"),
        Register("humidity", 1, "uint16", 10, "%"),
        Register("coolingActive", 2, "bool"),
        Register("compressorRunning", 3, "bool"),
        Register("temperatureSetpoint", 4, "int16", 10, "°C"),
        Register("faultCode", 5, "uint16"),  # 0 none, 1 compressor fault, 2 no power
    )),
    DeviceMap("panel01", "electrical_panel", 4, (
        Register("voltage", 0, "uint16", 10, "V"),
        Register("current", 1, "uint16", 10, "A"),
        Register("powerWatts", 2, "uint32", 1, "W"),
        Register("mainsAvailable", 4, "bool"),
        Register("overload", 5, "bool"),
        Register("frequency", 6, "uint16", 100, "Hz"),
    )),
    DeviceMap("camera01", "ip_camera", 5, (
        Register("online", 0, "bool"),
        Register("latencyMs", 1, "uint16", 1, "ms"),
        Register("streamActive", 2, "bool"),
        Register("fps", 3, "uint16", 10, "fps"),
    )),
    DeviceMap("sensor01", "environmental_sensor", 6, (
        Register("temperature", 0, "int16", 10, "°C"),
        Register("humidity", 1, "uint16", 10, "%"),
        Register("available", 2, "bool"),
    )),
)

DEVICES_BY_ID = {d.device_id: d for d in DEVICE_MAPS}


def _clamp(v: int, lo: int, hi: int) -> int:
    return max(lo, min(hi, v))


def encode_value(reg: Register, value: float | bool) -> list[int]:
    """Encode an engineering value into one or two 16-bit register words."""
    if reg.dtype == "bool":
        return [1 if value else 0]
    raw = int(round(float(value) * reg.scale))
    if reg.dtype == "uint16":
        return [_clamp(raw, 0, 0xFFFF)]
    if reg.dtype == "int16":
        raw = _clamp(raw, -0x8000, 0x7FFF)
        return [raw & 0xFFFF]  # two's complement
    if reg.dtype == "uint32":
        raw = _clamp(raw, 0, 0xFFFFFFFF)
        return [(raw >> 16) & 0xFFFF, raw & 0xFFFF]
    raise ValueError(f"unsupported dtype {reg.dtype}")


def encode_device(device: DeviceMap, values: dict[str, float | bool]) -> list[int]:
    """Build the full input-register block for a device from named values."""
    block = [0] * device.block_size
    for reg in device.registers:
        words = encode_value(reg, values.get(reg.name, 0))
        block[reg.address:reg.address + len(words)] = words
    return block
