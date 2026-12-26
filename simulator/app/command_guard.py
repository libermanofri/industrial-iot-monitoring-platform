"""Validation of control commands received over MQTT.

The same file is used by the simulator and the gateway (two independently built images);
scripts/verify-v2.sh checks that both copies stay identical.
"""
from __future__ import annotations

import time
from collections import deque
from datetime import datetime, timedelta, timezone

MAX_AGE_S = 60
MAX_CLOCK_SKEW_S = 30
REMEMBER_IDS_S = 600
MAX_REMEMBERED = 1000


class CommandGuard:
    """Accepts a command only if it is addressed to this site, known, fresh and not a duplicate."""

    def __init__(self, site_id: str, scenarios: frozenset[str], devices: frozenset[str]) -> None:
        self.site_id = site_id
        self.scenarios = scenarios
        self.devices = devices
        self.recent: deque[dict] = deque(maxlen=10)  # published in the state message as confirmation
        self._seen: dict[str, float] = {}

    def check(self, cmd: object) -> str | None:
        """Return 'ok', 'rejected' or 'expired'; None means a duplicate that must be ignored."""
        if not isinstance(cmd, dict):
            return "rejected"
        command_id = cmd.get("commandId")
        if not isinstance(command_id, str) or not 1 <= len(command_id) <= 64:
            return "rejected"
        now = time.monotonic()
        self._seen = {c: t for c, t in self._seen.items() if now - t < REMEMBER_IDS_S}
        if command_id in self._seen:  # QoS 1 may redeliver: commands are idempotent by ID
            return None
        if len(self._seen) >= MAX_REMEMBERED:
            return "rejected"
        self._seen[command_id] = now

        # Types first: a list or object is not hashable, so looking it up in a set would raise.
        scenario, device_id, issued_at = cmd.get("scenario"), cmd.get("deviceId"), cmd.get("issuedAt")
        if cmd.get("siteId") != self.site_id or not isinstance(scenario, str) or scenario not in self.scenarios:
            return "rejected"
        if device_id is not None and (not isinstance(device_id, str) or device_id not in self.devices):
            return "rejected"
        if not isinstance(issued_at, str):
            return "rejected"
        try:
            age = datetime.now(timezone.utc) - datetime.fromisoformat(issued_at.replace("Z", "+00:00"))
        except (ValueError, TypeError, OverflowError):  # TypeError: timestamp without a time zone
            return "rejected"
        if age > timedelta(seconds=MAX_AGE_S):
            return "expired"
        if age < timedelta(seconds=-MAX_CLOCK_SKEW_S):
            return "rejected"
        return "ok"

    def record(self, cmd: object, result: str) -> None:
        """Remember the outcome so the next state message can confirm it to the backend."""
        def text(key: str) -> str | None:
            value = cmd.get(key) if isinstance(cmd, dict) else None
            return value[:64] if isinstance(value, str) else None

        self.recent.append({"commandId": text("commandId"), "scenario": text("scenario"),
                            "deviceId": text("deviceId"), "result": result,
                            "at": datetime.now(timezone.utc).isoformat()})
