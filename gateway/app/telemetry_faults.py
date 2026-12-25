"""Controlled telemetry faults, injected between decoding and publishing.

They reproduce transport problems, so the backend has to detect them exactly as it would detect
real ones. Nothing is altered inside a message: values, timestamps and sequence numbers stay as
measured. Every fault acts on one device, is deterministic and ends by itself.
"""
from __future__ import annotations

import threading
import time
from collections import deque
from collections.abc import Callable
from datetime import datetime, timedelta, timezone

DUPLICATE, DELAYED, MISSING = "duplicate-telemetry", "delayed-telemetry", "missing-samples"
FAULT_SCENARIOS = (DUPLICATE, DELAYED, MISSING)
SCENARIOS = (*FAULT_SCENARIOS, "reset")

DURATION_S = 60.0    # every fault ends after this time
DELAY_S = 15.0       # longer than the backend's 10 s "live" window
SKIP_EVERY = 3       # missing-samples drops every third sample
MAX_HELD = 200       # hard limit for delayed messages per device


class TelemetryFaults:
    """Thread-safe: commands arrive on the MQTT thread, each device has its own poller thread."""

    def __init__(self, clock: Callable[[], float] = time.monotonic) -> None:
        self._clock = clock
        self._lock = threading.Lock()
        self._until: dict[tuple[str, str], float] = {}         # (scenario, device) -> end time
        self._samples: dict[str, int] = {}                     # samples seen by missing-samples
        self._held: dict[str, deque[tuple[float, dict]]] = {}  # delayed messages: (due, payload)

    def apply(self, scenario: str, device_id: str) -> None:
        if scenario not in FAULT_SCENARIOS:
            raise ValueError(f"unknown telemetry fault '{scenario}'")
        with self._lock:
            self._until[(scenario, device_id)] = self._clock() + DURATION_S
            if scenario == MISSING:
                self._samples[device_id] = 0

    def reset(self) -> None:
        """End all faults. Held messages are released, in order, with the next poll."""
        with self._lock:
            self._until.clear()

    def _active(self, scenario: str, device_id: str) -> bool:
        return self._until.get((scenario, device_id), 0.0) > self._clock()

    def process(self, device_id: str, payload: dict | None) -> list[dict]:
        """Messages to publish now for this poll cycle. `payload` is None when the poll failed."""
        with self._lock:
            now = self._clock()
            held = self._held.setdefault(device_id, deque(maxlen=MAX_HELD))
            if payload is not None and not self._skip(device_id):
                copies = 2 if self._active(DUPLICATE, device_id) else 1
                held.extend([(now + DELAY_S, payload)] * copies)
            delaying = self._active(DELAYED, device_id)
            released = []
            while held and (not delaying or held[0][0] <= now):
                released.append(held.popleft()[1])
            return released

    def _skip(self, device_id: str) -> bool:
        if not self._active(MISSING, device_id):
            return False
        self._samples[device_id] = self._samples.get(device_id, 0) + 1
        return self._samples[device_id] % SKIP_EVERY == 0

    def summary(self) -> list[dict]:
        with self._lock:
            now, utc = self._clock(), datetime.now(timezone.utc)
            return [{"scenario": s, "deviceId": d,
                     "expiresAt": (utc + timedelta(seconds=end - now)).isoformat(timespec="seconds")}
                    for (s, d), end in sorted(self._until.items()) if end > now]
