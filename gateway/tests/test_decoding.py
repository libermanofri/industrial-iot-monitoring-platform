import pytest

from app.device_profiles import PROFILES, RegisterDef, decode_block, decode_register

BY_ID = {p.device_id: p for p in PROFILES}


def test_scaled_uint16():
    assert decode_register(RegisterDef("v", 0, "uint16", 10), [2304]) == 230.4


def test_int16_negative_twos_complement():
    assert decode_register(RegisterDef("t", 0, "int16", 10), [0xFFC9]) == -5.5


def test_uint32_high_word_first():
    assert decode_register(RegisterDef("p", 0, "uint32", 1, decimals=0), [0x0001, 0x1170]) == 70000


def test_uint32_scaled():
    assert decode_register(RegisterDef("h", 0, "uint32", 10), [0, 15234]) == 1523.4


def test_bool():
    assert decode_register(RegisterDef("b", 0, "bool"), [1]) is True
    assert decode_register(RegisterDef("b", 0, "bool"), [0]) is False


def test_ups_block_with_enum_label():
    words = [2301, 2299, 985, 452, 39, 0, 1, 0]
    m = decode_block(BY_ID["ups01"], words)
    assert m["inputVoltage"] == 230.1
    assert m["batteryPercentage"] == 98.5
    assert m["runtimeRemainingMinutes"] == 39
    assert m["onBattery"] is False and m["mainsAvailable"] is True
    assert m["statusCode"] == 0 and m["status"] == "normal"


def test_generator_block():
    words = [1, 861, 820, 2300, 0, 15234, 0, 2]
    m = decode_block(BY_ID["generator01"], words)
    assert m["running"] is True
    assert m["fuelLevel"] == 86.1
    assert m["engineTemperature"] == 82.0
    assert m["operatingHours"] == 1523.4
    assert m["state"] == "running"


def test_unknown_enum_code_is_labelled_unknown():
    m = decode_block(BY_ID["hvac01"], [220, 450, 1, 1, 220, 9])
    assert m["fault"] == "unknown"


def test_short_block_rejected():
    with pytest.raises(ValueError):
        decode_block(BY_ID["panel01"], [2300, 10])


def test_profiles_have_unique_unit_ids_and_no_overlapping_registers():
    assert len({p.unit_id for p in PROFILES}) == len(PROFILES)
    for p in PROFILES:
        used = []
        for r in p.registers:
            used.extend(range(r.address, r.address + r.size))
        assert len(used) == len(set(used)), p.device_id
