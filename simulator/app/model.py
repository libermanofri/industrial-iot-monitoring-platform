"""Physical model of a small critical-infrastructure site (demo-compressed time).

Power path:   utility mains ──┐
                              ├─ ATS ─> electrical panel ─┬─> UPS ─> IT load + camera
              generator ──────┘                           └─> HVAC + misc loads

Relationships that the model enforces:
* The panel is fed by mains, or by the generator after an automatic transfer.
* The UPS input follows the panel voltage; without input it discharges its battery.
* HVAC is NOT on the UPS: without panel power, cooling stops and the room heats up.
* The camera is powered by the UPS output.
* The environmental sensor follows the room temperature with a thermal lag.
* Relative humidity falls as temperature rises (constant absolute humidity).

Timings are compressed so that a full failure sequence is visible in 30-90 s.
`speed` multiplies simulated time for even faster demos.
"""
from __future__ import annotations

import math
import random
from dataclasses import dataclass, field

# Generator controller states (also exposed as a Modbus register)
GEN_STANDBY, GEN_CRANKING, GEN_RUNNING, GEN_FAILED, GEN_COOLDOWN = range(5)
GEN_STATE_NAMES = {0: "standby", 1: "cranking", 2: "running", 3: "failed", 4: "cooldown"}

# Demo-compressed constants
GEN_START_DELAY_S = 5.0        # mains-loss confirmation before start attempt
GEN_CRANK_TIME_S = 4.0
GEN_COOLDOWN_S = 8.0
GEN_FUEL_BURN_PCT_S = 0.08
FUEL_LEAK_PCT_S = 2.5
FUEL_FULL_PCT = 86.0
UPS_CAPACITY_KW = 20.0
UPS_DISCHARGE_PCT_S_AT_50 = 1.2  # battery drain at 50 % load
UPS_RECHARGE_PCT_S = 0.8
UPS_FAULT_DRAIN_PCT_S = 2.0      # low-ups-battery scenario: failing battery string
UPS_RUNTIME_FULL_MIN_AT_45 = 40.0
PANEL_RATED_W = 20_000.0
OVERLOAD_EXTRA_W = 9_000.0
OVERLOAD_TRIP_S = 2.0
HVAC_COMPRESSOR_W = 4_500.0
HVAC_FAN_W = 600.0
MISC_LOAD_W = 1_200.0
UPS_CHARGER_W = 1_500.0
ROOM_MAX_C = 45.0
SETPOINT_C = 22.0
THERMOSTAT_BAND_C = 1.0
BASE_RH = 45.0
NOMINAL_V = 230.0

# sensor-out-of-range: readings that fit the register but are physically impossible for the device
OUT_OF_RANGE_READING = {
    "ups01": ("batteryPercentage", 150.0),
    "generator01": ("fuelLevel", 180.0),
    "hvac01": ("ambientTemperature", 250.0),
    "panel01": ("voltage", 900.0),
    "camera01": ("fps", 500.0),
    "sensor01": ("temperature", 250.0),
}
SENSOR_FAULT_DURATION_S = 120.0  # the fault clears itself (wall-clock time, not simulated time)

SCENARIOS = (
    "power-failure",
    "generator-start-failure",
    "hvac-failure",
    "device-communication-loss",
    "low-ups-battery",
    "low-generator-fuel",
    "camera-offline",
    "electrical-overload",
    "sensor-out-of-range",
    "reset",
)
DEVICE_SCENARIOS = frozenset({"device-communication-loss", "sensor-out-of-range"})


@dataclass
class Faults:
    mains_failure: bool = False
    generator_start_failure: bool = False
    hvac_failure: bool = False
    ups_battery_fault: bool = False
    fuel_leak: bool = False
    camera_offline: bool = False
    overload: bool = False
    comm_loss: set[str] = field(default_factory=set)
    sensor_faults: dict[str, float] = field(default_factory=dict)  # device ID -> remaining seconds

    def active_scenarios(self) -> list[str]:
        out = []
        if self.mains_failure and not self.generator_start_failure:
            out.append("power-failure")
        if self.generator_start_failure:
            out.append("generator-start-failure")
        if self.hvac_failure:
            out.append("hvac-failure")
        if self.comm_loss:
            out.append("device-communication-loss")
        if self.ups_battery_fault:
            out.append("low-ups-battery")
        if self.fuel_leak:
            out.append("low-generator-fuel")
        if self.camera_offline:
            out.append("camera-offline")
        if self.overload:
            out.append("electrical-overload")
        if self.sensor_faults:
            out.append("sensor-out-of-range")
        return out


class FacilityModel:
    def __init__(self, seed: int = 42, speed: float = 1.0) -> None:
        self.rng = random.Random(seed)
        self.speed = speed
        self.t = 0.0
        self.faults = Faults()
        # state variables
        self.battery_pct = 100.0
        self.gen_state = GEN_STANDBY
        self.gen_timer = 0.0
        self.gen_start_failure_latched = False
        self.gen_voltage = 0.0
        self.engine_temp = 35.0
        self.fuel_pct = FUEL_FULL_PCT
        self.operating_hours = 1523.4
        self.room_temp = 22.3
        self.sensor_temp = 23.0
        self.compressor_on = True
        self.overload_timer = 0.0
        self.overload_tripped = False
        self.mains_lost_for = 0.0
        self.values: dict[str, dict[str, float | bool]] = {}
        self.step(0.0)  # compute initial register values

    # ------------------------------------------------------------------ commands
    def apply_scenario(self, scenario: str, device_id: str | None = None) -> str:
        f = self.faults
        if scenario == "power-failure":
            f.mains_failure = True
        elif scenario == "generator-start-failure":
            # A start failure only shows when the generator is asked to start,
            # so this scenario also triggers a mains failure.
            f.generator_start_failure = True
            f.mains_failure = True
            # A generator still running (e.g. in cooldown right after a previous outage) would
            # simply pick the load up again. Stop it so the scenario always shows a failed start.
            if self.gen_state in (GEN_CRANKING, GEN_RUNNING, GEN_COOLDOWN):
                self.gen_state, self.gen_timer = GEN_STANDBY, 0.0
        elif scenario == "hvac-failure":
            f.hvac_failure = True
        elif scenario == "device-communication-loss":
            f.comm_loss.add(device_id or "sensor01")
        elif scenario == "low-ups-battery":
            f.ups_battery_fault = True
        elif scenario == "low-generator-fuel":
            f.fuel_leak = True
        elif scenario == "camera-offline":
            f.camera_offline = True
        elif scenario == "electrical-overload":
            f.overload = True
        elif scenario == "sensor-out-of-range":
            f.sensor_faults[device_id or "sensor01"] = SENSOR_FAULT_DURATION_S
        elif scenario == "reset":
            self.reset()
        else:
            raise ValueError(f"unknown scenario '{scenario}'")
        return scenario

    def reset(self) -> None:
        """Clear all faults. Physical quantities recover gradually (no jumps),
        except fuel, which is refilled (a fuel delivery)."""
        self.faults = Faults()
        self.gen_start_failure_latched = False
        if self.gen_state == GEN_FAILED:
            self.gen_state = GEN_STANDBY
        self.fuel_pct = max(self.fuel_pct, FUEL_FULL_PCT)
        self.overload_tripped = False
        self.overload_timer = 0.0

    # ------------------------------------------------------------------ physics
    def _noise(self, sigma: float) -> float:
        return self.rng.gauss(0.0, sigma)

    def step(self, real_dt: float) -> None:
        dt = real_dt * self.speed
        self.t += dt
        f = self.faults
        f.sensor_faults = {d: left - real_dt for d, left in f.sensor_faults.items() if left > real_dt}
        mains_ok = not f.mains_failure

        # --- generator controller (automatic start on mains loss)
        self.mains_lost_for = 0.0 if mains_ok else self.mains_lost_for + dt
        self.gen_timer += dt
        if self.gen_state == GEN_STANDBY:
            if not mains_ok and self.mains_lost_for >= GEN_START_DELAY_S and not self.gen_start_failure_latched:
                self.gen_state, self.gen_timer = GEN_CRANKING, 0.0
        elif self.gen_state == GEN_CRANKING:
            if self.gen_timer >= GEN_CRANK_TIME_S:
                if f.generator_start_failure or self.fuel_pct < 1.0:
                    self.gen_state, self.gen_timer = GEN_FAILED, 0.0
                    self.gen_start_failure_latched = True
                else:
                    self.gen_state, self.gen_timer = GEN_RUNNING, 0.0
        elif self.gen_state == GEN_RUNNING:
            if mains_ok:
                self.gen_state, self.gen_timer = GEN_COOLDOWN, 0.0
            elif self.fuel_pct <= 0.0:
                self.gen_state, self.gen_timer = GEN_FAILED, 0.0
        elif self.gen_state == GEN_COOLDOWN:
            if not mains_ok:
                self.gen_state, self.gen_timer = GEN_RUNNING, 0.0
            elif self.gen_timer >= GEN_COOLDOWN_S:
                self.gen_state, self.gen_timer = GEN_STANDBY, 0.0
        elif self.gen_state == GEN_FAILED:
            if mains_ok and not self.gen_start_failure_latched:
                self.gen_state = GEN_STANDBY

        engine_running = self.gen_state in (GEN_RUNNING, GEN_COOLDOWN)
        target_v = NOMINAL_V if engine_running else 0.0
        # voltage ramps up within ~2 s after start, drops immediately on stop
        if target_v > self.gen_voltage:
            self.gen_voltage = min(target_v, self.gen_voltage + 115.0 * dt)
        else:
            self.gen_voltage = target_v
        engine_target = 82.0 if engine_running else 35.0
        self.engine_temp += (engine_target - self.engine_temp) * min(1.0, dt / 20.0)
        if engine_running:
            self.fuel_pct -= GEN_FUEL_BURN_PCT_S * dt
            self.operating_hours += dt * 60.0 / 3600.0  # demo: 1 s running = 1 min
        if f.fuel_leak:
            self.fuel_pct = max(5.0, self.fuel_pct - FUEL_LEAK_PCT_S * dt)
        self.fuel_pct = max(0.0, self.fuel_pct)

        # --- supply to the main distribution panel (via ATS)
        gen_supplying = self.gen_state == GEN_RUNNING and self.gen_voltage > 200.0
        if mains_ok:
            panel_v = NOMINAL_V + 1.2 * math.sin(self.t / 37.0) + self._noise(0.3)
            freq = 50.0 + self._noise(0.01)
        elif gen_supplying:
            panel_v = self.gen_voltage - 1.0 + self._noise(1.0)
            freq = 49.9 + self._noise(0.06)
        else:
            panel_v, freq = 0.0, 0.0
        panel_powered = panel_v > 180.0

        # --- UPS
        it_load_kw = 9.0 + 0.35 * math.sin(self.t / 23.0) + self._noise(0.05)
        load_pct = it_load_kw / UPS_CAPACITY_KW * 100.0
        on_battery = not panel_powered
        charging = False
        if on_battery:
            self.battery_pct -= UPS_DISCHARGE_PCT_S_AT_50 * (load_pct / 50.0) * dt
        elif f.ups_battery_fault:
            self.battery_pct = max(8.0, self.battery_pct - UPS_FAULT_DRAIN_PCT_S * dt)
        elif self.battery_pct < 100.0:
            self.battery_pct += UPS_RECHARGE_PCT_S * dt
            charging = True
        self.battery_pct = max(0.0, min(100.0, self.battery_pct))
        ups_output_ok = panel_powered or self.battery_pct > 0.5
        ups_out_v = (NOMINAL_V + self._noise(0.15) - (0.5 if on_battery else 0.0)) if ups_output_ok else 0.0

        # --- HVAC (thermostat with hysteresis) and room thermal model
        hvac_powered = panel_powered
        cooling_active = hvac_powered and not f.hvac_failure
        if not cooling_active:
            self.compressor_on = False
        elif self.room_temp > SETPOINT_C + THERMOSTAT_BAND_C:
            self.compressor_on = True
        elif self.room_temp < SETPOINT_C - THERMOSTAT_BAND_C:
            self.compressor_on = False
        heat_gain = 0.28 * (it_load_kw / 9.0) * (ROOM_MAX_C - self.room_temp) / 23.0
        if not ups_output_ok:
            heat_gain *= 0.1  # IT load is off: room barely heats
        cooling = (0.40 + 0.02 * (self.room_temp - SETPOINT_C)) if self.compressor_on else 0.0
        self.room_temp += (heat_gain - cooling) * dt
        self.sensor_temp += (self.room_temp + 0.8 - self.sensor_temp) * min(1.0, dt / 5.0)

        # --- electrical panel load
        power_w = 0.0
        if panel_powered:
            power_w = (it_load_kw * 1000.0 / 0.94 + (UPS_CHARGER_W if charging else 0.0)
                       + (HVAC_FAN_W if hvac_powered else 0.0)
                       + (HVAC_COMPRESSOR_W if self.compressor_on else 0.0)
                       + MISC_LOAD_W + (OVERLOAD_EXTRA_W if f.overload else 0.0)
                       + self._noise(60.0))
        if power_w > PANEL_RATED_W:
            self.overload_timer += dt
        else:
            self.overload_timer = 0.0
        self.overload_tripped = self.overload_timer >= OVERLOAD_TRIP_S
        current_a = power_w / panel_v if panel_powered else 0.0

        # --- assemble register values
        self._panel = dict(voltage=panel_v, current=current_a, powerWatts=power_w,
                           mainsAvailable=mains_ok, overload=self.overload_tripped, frequency=freq)
        self._ups = dict(on_battery=on_battery, load_pct=load_pct, ups_out_v=ups_out_v,
                         panel_v=panel_v, mains_ok=mains_ok, ups_output_ok=ups_output_ok)
        self._hvac = dict(cooling_active=cooling_active, hvac_powered=hvac_powered)
        self._compute_outputs(dt)

    def _compute_outputs(self, dt: float) -> None:
        f = self.faults
        u = self._ups
        if not u["ups_output_ok"]:
            status = 3
        elif self.battery_pct < 20.0:
            status = 2
        elif u["on_battery"]:
            status = 1
        else:
            status = 0
        runtime = self.battery_pct / 100.0 * UPS_RUNTIME_FULL_MIN_AT_45 * (45.0 / max(u["load_pct"], 1.0))
        rh = BASE_RH * math.exp(-0.06 * (self.room_temp - SETPOINT_C))
        cam_online = u["ups_output_ok"] and not f.camera_offline
        self.values = {
            "ups01": dict(inputVoltage=u["panel_v"], outputVoltage=u["ups_out_v"],
                          batteryPercentage=self.battery_pct, loadPercentage=u["load_pct"],
                          runtimeRemainingMinutes=runtime, onBattery=u["on_battery"],
                          mainsAvailable=u["mains_ok"], statusCode=status),
            "generator01": dict(running=self.gen_state in (GEN_RUNNING, GEN_COOLDOWN),
                                fuelLevel=self.fuel_pct, engineTemperature=self.engine_temp,
                                outputVoltage=self.gen_voltage, operatingHours=self.operating_hours,
                                startFailure=self.gen_start_failure_latched, stateCode=self.gen_state),
            "hvac01": dict(ambientTemperature=self.room_temp + self._noise(0.05),
                           humidity=rh + self._noise(0.2),
                           coolingActive=self._hvac["cooling_active"],
                           compressorRunning=self.compressor_on,
                           temperatureSetpoint=SETPOINT_C,
                           faultCode=1 if f.hvac_failure else (0 if self._hvac["hvac_powered"] else 2)),
            "panel01": self._panel,
            "camera01": dict(online=cam_online,
                             latencyMs=(18.0 + abs(self._noise(3.0))) if cam_online else 0.0,
                             streamActive=cam_online,
                             fps=(25.0 - abs(self._noise(0.15))) if cam_online else 0.0),
            "sensor01": dict(temperature=self.sensor_temp + self._noise(0.05),
                             humidity=rh + 2.0 + self._noise(0.3), available=True),
        }

    def measured_values(self, device_id: str) -> dict[str, float | bool]:
        """What the device's instruments report. A sensor fault corrupts one reading here, in the
        measurement path; the physical model itself keeps running normally."""
        values = self.values[device_id]
        if device_id in self.faults.sensor_faults:
            name, reading = OUT_OF_RANGE_READING[device_id]
            return {**values, name: reading}
        return values

    def state_summary(self) -> dict:
        return {
            "activeScenarios": self.faults.active_scenarios(),
            "communicationLossDevices": sorted(self.faults.comm_loss),
            "sensorFaultDevices": sorted(self.faults.sensor_faults),
            "mainsAvailable": not self.faults.mains_failure,
            "generatorState": GEN_STATE_NAMES[self.gen_state],
            "upsBatteryPercentage": round(self.battery_pct, 1),
            "roomTemperature": round(self.room_temp, 1),
            "speed": self.speed,
        }
