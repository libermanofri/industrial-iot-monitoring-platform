import pytest

from app.model import GEN_COOLDOWN, GEN_FAILED, GEN_RUNNING, GEN_STANDBY, FacilityModel
from app.registers import DEVICES_BY_ID, Register, encode_device, encode_value


def run(model: FacilityModel, seconds: float, dt: float = 0.5) -> None:
    for _ in range(int(seconds / dt)):
        model.step(dt)


# ---------------------------------------------------------------- encoding
def test_encode_scaled_uint16():
    assert encode_value(Register("v", 0, "uint16", 10), 230.04) == [2300]


def test_encode_int16_negative_uses_twos_complement():
    assert encode_value(Register("t", 0, "int16", 10), -5.5) == [0xFFC9]


def test_encode_uint32_is_high_word_first():
    assert encode_value(Register("p", 0, "uint32", 1), 70000) == [0x0001, 0x1170]


def test_encode_clamps_out_of_range():
    assert encode_value(Register("v", 0, "uint16", 10), -3) == [0]
    assert encode_value(Register("v", 0, "uint16", 10), 1e9) == [0xFFFF]


def test_encode_device_block_layout():
    gen = DEVICES_BY_ID["generator01"]
    block = encode_device(gen, {"running": True, "operatingHours": 1523.4, "stateCode": 2})
    assert len(block) == gen.block_size == 8
    assert block[0] == 1
    assert (block[4] << 16 | block[5]) == 15234
    assert block[7] == 2


# ---------------------------------------------------------------- model
def test_normal_operation_is_stable():
    m = FacilityModel(seed=1)
    run(m, 60)
    assert m.values["panel01"]["mainsAvailable"] is True
    assert 225 < m.values["ups01"]["inputVoltage"] < 235
    assert m.values["ups01"]["onBattery"] is False
    assert 20.0 < m.room_temp < 24.5
    assert m.gen_state == GEN_STANDBY


def test_power_failure_generator_takes_over_and_ups_recovers():
    m = FacilityModel(seed=1)
    run(m, 5)
    m.apply_scenario("power-failure")
    run(m, 3)
    assert m.values["ups01"]["onBattery"] is True
    assert m.values["ups01"]["inputVoltage"] == 0.0
    assert m.values["panel01"]["mainsAvailable"] is False
    run(m, 15)  # start delay + cranking + voltage ramp
    assert m.gen_state == GEN_RUNNING
    assert m.values["ups01"]["onBattery"] is False
    assert m.values["panel01"]["voltage"] > 220
    battery_low_point = m.battery_pct
    run(m, 10)
    assert m.battery_pct > battery_low_point  # recharging on generator power


def test_generator_start_failure_keeps_ups_discharging():
    m = FacilityModel(seed=1)
    m.apply_scenario("generator-start-failure")
    run(m, 20)
    assert m.gen_state == GEN_FAILED
    assert m.values["generator01"]["startFailure"] is True
    b1 = m.battery_pct
    run(m, 10)
    assert m.battery_pct < b1 - 5
    run(m, 60)
    assert m.battery_pct < 15  # critical battery reachable within ~90 s


def test_generator_start_failure_during_cooldown_still_fails_to_start():
    # regression: triggered a few seconds after recovering from a power failure, the engine was
    # still in cooldown and simply took the load again instead of demonstrating a failed start
    m = FacilityModel(seed=1)
    m.apply_scenario("power-failure")
    run(m, 15)
    assert m.gen_state == GEN_RUNNING
    m.apply_scenario("reset")
    run(m, 3)
    assert m.gen_state == GEN_COOLDOWN
    m.apply_scenario("generator-start-failure")
    run(m, 20)
    assert m.gen_state == GEN_FAILED
    assert m.values["generator01"]["startFailure"] is True


def test_hvac_failure_heats_room_and_recovers_after_reset():
    m = FacilityModel(seed=1)
    m.apply_scenario("hvac-failure")
    run(m, 40)
    assert m.room_temp > 30
    run(m, 40)
    assert m.room_temp > 35
    m.apply_scenario("reset")
    run(m, 60)
    assert m.room_temp < 29


def test_reset_restores_mains_and_clears_latched_generator_failure():
    m = FacilityModel(seed=1)
    m.apply_scenario("generator-start-failure")
    run(m, 20)
    m.apply_scenario("reset")
    run(m, 1)
    assert m.values["generator01"]["startFailure"] is False
    assert m.values["panel01"]["mainsAvailable"] is True
    assert m.faults.active_scenarios() == []


def test_overload_trips_after_delay():
    m = FacilityModel(seed=1)
    m.apply_scenario("electrical-overload")
    run(m, 1)
    assert m.values["panel01"]["overload"] is False
    run(m, 3)
    assert m.values["panel01"]["overload"] is True
    assert m.values["panel01"]["powerWatts"] > 20_000


def test_unknown_scenario_rejected():
    with pytest.raises(ValueError):
        FacilityModel().apply_scenario("open-the-pod-bay-doors")


def test_communication_loss_tracks_device():
    m = FacilityModel()
    m.apply_scenario("device-communication-loss", "camera01")
    assert m.faults.comm_loss == {"camera01"}
    assert "device-communication-loss" in m.faults.active_scenarios()
