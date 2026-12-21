"""Device profiles: how to read and decode each field device.

This mirrors the register map in docs/REGISTER_MAP.md. In a real deployment
this would be loaded from configuration per device model.
"""
from __future__ import annotations

from dataclasses import dataclass, field


@dataclass(frozen=True)
class RegisterDef:
    name: str
    address: int
    dtype: str  # uint16 | int16 | uint32 | bool
    scale: float = 1.0
    unit: str = ""
    decimals: int = 1
    enum: dict[int, str] = field(default_factory=dict)  # optional code -> label

    @property
    def size(self) -> int:
        return 2 if self.dtype == "uint32" else 1


@dataclass(frozen=True)
class DeviceProfile:
    device_id: str
    device_type: str
    unit_id: int
    registers: tuple[RegisterDef, ...]

    @property
    def block_size(self) -> int:
        return max(r.address + r.size for r in self.registers)


UPS_STATUS = {0: "normal", 1: "on_battery", 2: "battery_low", 3: "output_off"}
GEN_STATE = {0: "standby", 1: "cranking", 2: "running", 3: "failed", 4: "cooldown"}
HVAC_FAULT = {0: "none", 1: "compressor_fault", 2: "no_power"}

PROFILES: tuple[DeviceProfile, ...] = (
    DeviceProfile("ups01", "ups", 1, (
        RegisterDef("inputVoltage", 0, "uint16", 10, "V"),
        RegisterDef("outputVoltage", 1, "uint16", 10, "V"),
        RegisterDef("batteryPercentage", 2, "uint16", 10, "%"),
        RegisterDef("loadPercentage", 3, "uint16", 10, "%"),
        RegisterDef("runtimeRemainingMinutes", 4, "uint16", 1, "min", 0),
        RegisterDef("onBattery", 5, "bool"),
        RegisterDef("mainsAvailable", 6, "bool"),
        RegisterDef("statusCode", 7, "uint16", enum=UPS_STATUS),
    )),
    DeviceProfile("generator01", "generator", 2, (
        RegisterDef("running", 0, "bool"),
        RegisterDef("fuelLevel", 1, "uint16", 10, "%"),
        RegisterDef("engineTemperature", 2, "int16", 10, "°C"),
        RegisterDef("outputVoltage", 3, "uint16", 10, "V"),
        RegisterDef("operatingHours", 4, "uint32", 10, "h"),
        RegisterDef("startFailure", 6, "bool"),
        RegisterDef("stateCode", 7, "uint16", enum=GEN_STATE),
    )),
    DeviceProfile("hvac01", "hvac", 3, (
        RegisterDef("ambientTemperature", 0, "int16", 10, "°C"),
        RegisterDef("humidity", 1, "uint16", 10, "%"),
        RegisterDef("coolingActive", 2, "bool"),
        RegisterDef("compressorRunning", 3, "bool"),
        RegisterDef("temperatureSetpoint", 4, "int16", 10, "°C"),
        RegisterDef("faultCode", 5, "uint16", enum=HVAC_FAULT),
    )),
    DeviceProfile("panel01", "electrical_panel", 4, (
        RegisterDef("voltage", 0, "uint16", 10, "V"),
        RegisterDef("current", 1, "uint16", 10, "A"),
        RegisterDef("powerWatts", 2, "uint32", 1, "W", 0),
        RegisterDef("mainsAvailable", 4, "bool"),
        RegisterDef("overload", 5, "bool"),
        RegisterDef("frequency", 6, "uint16", 100, "Hz", 2),
    )),
    DeviceProfile("camera01", "ip_camera", 5, (
        RegisterDef("online", 0, "bool"),
        RegisterDef("latencyMs", 1, "uint16", 1, "ms", 0),
        RegisterDef("streamActive", 2, "bool"),
        RegisterDef("fps", 3, "uint16", 10, "fps"),
    )),
    DeviceProfile("sensor01", "environmental_sensor", 6, (
        RegisterDef("temperature", 0, "int16", 10, "°C"),
        RegisterDef("humidity", 1, "uint16", 10, "%"),
        RegisterDef("available", 2, "bool"),
    )),
)


def decode_register(reg: RegisterDef, words: list[int]) -> float | int | bool:
    """Decode the raw 16-bit words of one register into an engineering value."""
    if reg.dtype == "bool":
        return words[0] != 0
    if reg.dtype == "uint16":
        raw = words[0]
    elif reg.dtype == "int16":
        raw = words[0] - 0x10000 if words[0] & 0x8000 else words[0]
    elif reg.dtype == "uint32":
        raw = (words[0] << 16) | words[1]
    else:
        raise ValueError(f"unsupported dtype {reg.dtype}")
    if reg.enum or reg.scale == 1 and reg.decimals == 0:
        return int(raw)
    value = raw / reg.scale
    return round(value, reg.decimals) if reg.decimals else int(round(value))


def decode_block(profile: DeviceProfile, words: list[int]) -> dict[str, float | int | bool | str]:
    """Decode a full register block into named metrics (plus enum labels)."""
    if len(words) < profile.block_size:
        raise ValueError(f"{profile.device_id}: expected {profile.block_size} registers, got {len(words)}")
    metrics: dict[str, float | int | bool | str] = {}
    for reg in profile.registers:
        value = decode_register(reg, words[reg.address:reg.address + reg.size])
        metrics[reg.name] = value
        if reg.enum:
            label_key = reg.name[:-4] if reg.name.endswith("Code") else reg.name + "Label"
            metrics[label_key] = reg.enum.get(int(value), "unknown")
    return metrics


def units_for(profile: DeviceProfile) -> dict[str, str]:
    return {r.name: r.unit for r in profile.registers if r.unit}
