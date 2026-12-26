import json
from datetime import datetime, timezone
from types import SimpleNamespace

import pytest

from app import telemetry_faults as tf
from app.command_guard import CommandGuard
from app.main import MqttPublisher, handle_command

DEVICES = frozenset({"sensor01", "ups01"})


class Clock:
    now = 1000.0

    def __call__(self) -> float:
        return self.now


@pytest.fixture
def clock():
    return Clock()


@pytest.fixture
def faults(clock):
    return tf.TelemetryFaults(clock)


def poll(faults, clock, count, device="sensor01", start=1, step=2.0):
    """Simulate `count` poll cycles; returns the published sequences per cycle."""
    cycles = []
    for i in range(count):
        cycles.append([m["sequence"] for m in faults.process(device, {"sequence": start + i, "timestamp": clock.now})])
        clock.now += step
    return cycles


def test_without_faults_every_message_passes_once(faults, clock):
    assert poll(faults, clock, 4) == [[1], [2], [3], [4]]


def test_duplicate_publishes_the_identical_message_twice_for_one_device_only(faults, clock):
    faults.apply(tf.DUPLICATE, "sensor01")
    first, second = faults.process("sensor01", {"sequence": 1, "timestamp": 5})
    assert first == second == {"sequence": 1, "timestamp": 5}
    assert poll(faults, clock, 1, device="ups01") == [[1]]


def test_missing_samples_drops_every_third_sequence(faults, clock):
    faults.apply(tf.MISSING, "sensor01")
    assert poll(faults, clock, 7) == [[1], [2], [], [4], [5], [], [7]]


def test_delayed_messages_keep_content_and_order_and_arrive_late(faults, clock):
    faults.apply(tf.DELAYED, "sensor01")
    assert poll(faults, clock, 8) == [[]] * 8  # first release is due after 15 s
    released = faults.process("sensor01", {"sequence": 9, "timestamp": clock.now})
    assert released == [{"sequence": 1, "timestamp": 1000.0}]  # original timestamp, now 16 s old


def test_reset_releases_held_messages_in_order_before_the_live_one(faults, clock):
    faults.apply(tf.DELAYED, "sensor01")
    poll(faults, clock, 3)
    faults.reset()
    assert poll(faults, clock, 2, start=4) == [[1, 2, 3, 4], [5]]
    assert faults.summary() == []


@pytest.mark.parametrize("scenario", tf.FAULT_SCENARIOS)
def test_faults_end_by_themselves(faults, clock, scenario):
    faults.apply(scenario, "sensor01")
    assert [f["scenario"] for f in faults.summary()] == [scenario]
    clock.now += tf.DURATION_S
    assert faults.summary() == []
    assert poll(faults, clock, 3) == [[1], [2], [3]]


def test_held_messages_are_released_while_the_device_is_silent(faults, clock):
    faults.apply(tf.DELAYED, "sensor01")
    poll(faults, clock, 1)
    clock.now += tf.DELAY_S
    assert [m["sequence"] for m in faults.process("sensor01", None)] == [1]


def command(**overrides) -> dict:
    return {"commandId": "c1", "siteId": "site02", "scenario": tf.DUPLICATE, "deviceId": "ups01",
            "issuedAt": datetime.now(timezone.utc).isoformat(), **overrides}


def test_commands_are_validated_applied_once_and_confirmed(faults):
    guard = CommandGuard("site02", frozenset(tf.SCENARIOS), DEVICES)
    assert handle_command(command(), faults, guard) is True
    assert handle_command(command(), faults, guard) is False
    assert [(f["scenario"], f["deviceId"]) for f in faults.summary()] == [(tf.DUPLICATE, "ups01")]
    assert guard.recent[-1]["result"] == "applied"


@pytest.mark.parametrize("overrides", [
    {"siteId": "site01"}, {"scenario": "power-failure"}, {"deviceId": "ups99"}, {"issuedAt": None},
])
def test_foreign_or_unknown_commands_are_rejected(faults, overrides):
    guard = CommandGuard("site02", frozenset(tf.SCENARIOS), DEVICES)
    handle_command(command(**overrides), faults, guard)
    assert faults.summary() == []
    assert guard.recent[-1]["result"] == "rejected"


def test_non_object_payload_is_rejected(faults):
    guard = CommandGuard("site02", frozenset(tf.SCENARIOS), DEVICES)
    handle_command(["not", "a", "command"], faults, guard)
    assert guard.recent[-1]["result"] == "rejected"


WRONG_TYPES = [[], ["ups01"], {}, {"a": 1}, 7, 1.5, True]


@pytest.mark.parametrize("field", ["scenario", "deviceId", "siteId", "commandId", "issuedAt"])
@pytest.mark.parametrize("value", WRONG_TYPES)
def test_wrong_field_types_are_rejected_without_an_exception(faults, field, value):
    guard = CommandGuard("site02", frozenset(tf.SCENARIOS), DEVICES)
    assert handle_command(command(**{field: value}), faults, guard) is True
    assert guard.recent[-1]["result"] == "rejected"
    assert faults.summary() == []
    json.dumps(list(guard.recent))  # the confirmation can still be published


def test_processing_continues_after_malformed_messages(faults):
    """The MQTT callback runs on paho's network thread: an exception would end all command processing."""
    published = []
    publisher = SimpleNamespace(faults=faults, guard=CommandGuard("site02", frozenset(tf.SCENARIOS), DEVICES),
                                publish_state=lambda: published.append(1))
    deliver = lambda payload: MqttPublisher._on_message(publisher, None, None, SimpleNamespace(retain=False, payload=payload))  # noqa: E731
    for payload in (b"{not json", b"\xff\xfe", b"[" * 200_000, b"null", b"[1, 2]", json.dumps(command(commandId="bad", scenario=[tf.DUPLICATE])).encode()):
        deliver(payload)
    assert faults.summary() == []

    valid = json.dumps(command(commandId="good")).encode()
    deliver(valid)
    deliver(valid)  # redelivery
    assert [(f["scenario"], f["deviceId"]) for f in faults.summary()] == [(tf.DUPLICATE, "ups01")]
    assert [c["result"] for c in publisher.guard.recent if c["commandId"] == "good"] == ["applied"]
    assert len(published) == 4  # null, list, bad and good; not the duplicate
