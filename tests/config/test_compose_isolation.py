#!/usr/bin/env python3
"""Tests for scripts/check-compose-isolation.py with synthetic configurations. Starts nothing, needs no Docker."""
from __future__ import annotations

import copy
import importlib.util
import socket
import sys
import unittest
from pathlib import Path

sys.dont_write_bytecode = True
SCRIPT = Path(__file__).resolve().parents[2] / "scripts" / "check-compose-isolation.py"
spec = importlib.util.spec_from_file_location("check_compose_isolation", SCRIPT)
check = importlib.util.module_from_spec(spec)
spec.loader.exec_module(check)

NAME = "iiot-v2-verify-1"


def port(published: object, target: int, host_ip: str | None = "127.0.0.1", protocol: str = "tcp") -> dict:
    """One entry of `ports` as printed by `docker compose config --format json`."""
    entry = {"mode": "ingress", "target": target, "protocol": protocol}
    if published is not None:
        entry["published"] = str(published)
    if host_ip is not None:
        entry["host_ip"] = host_ip
    return entry


def valid() -> dict:
    return {
        "name": NAME,
        "services": {
            "frontend": {"ports": [port(3443, 8443)], "volumes": [
                {"type": "volume", "source": "credentials", "target": "/run/credentials", "volume": {"subpath": "frontend"}}]},
            "grafana": {"ports": [port(3444, 3000)], "volumes": [
                {"type": "bind", "source": "/work/deploy/grafana/dashboards", "target": "/d", "read_only": True}]},
            "backend-api": {},
            "credentials-init": {"volumes": [{"type": "volume", "source": "credentials", "target": "/credentials"}]},
        },
        "volumes": {"credentials": {"name": f"{NAME}_credentials"}},
        "networks": {"edge": {"name": f"{NAME}_edge"}},
    }


class IsolationTest(unittest.TestCase):
    def setUp(self) -> None:
        self.config = valid()
        self.services = self.config["services"]

    def problems(self, allow_running: bool = True, disposable: bool = True, v1_volumes: frozenset = frozenset()) -> list[str]:
        before = copy.deepcopy(self.config)
        found = check.problems(self.config, disposable, allow_running, set(v1_volumes))
        self.assertEqual(before, self.config)
        return found

    def assert_problem(self, *fragments: str, **options) -> None:
        found = self.problems(**options)
        for fragment in fragments:
            self.assertTrue(any(fragment in p for p in found), f"'{fragment}' not in {found}")

    def test_valid_configuration_has_no_problem(self) -> None:
        self.assertEqual([], self.problems())

    def test_v1_port_is_found_in_every_position(self) -> None:
        for ports in ([port(8080, 8443), port(3443, 8443)], [port(3443, 8443), port(8080, 8443)]):
            self.services["frontend"]["ports"] = ports
            self.assert_problem("8080 is a default port of version 1", "additional binding")

    def test_every_default_port_of_version_1_is_refused(self) -> None:
        for number in (3100, 3101, 8080, 9091, 9094):
            self.services["frontend"]["ports"] = [port(number, 8443)]
            self.assert_problem(f"{number} is a default port of version 1")

    def test_same_host_port_for_two_services(self) -> None:
        self.services["grafana"]["ports"] = [port(3443, 3000)]
        self.assert_problem("host port 3443 is already used by frontend")

    def test_wildcard_address_overlaps_loopback(self) -> None:
        for address in ("0.0.0.0", "::", None):
            self.services["grafana"]["ports"] = [port(3443, 3000, address)]
            self.assert_problem("already used by frontend", "not only on this computer")

    def test_second_binding_on_another_address(self) -> None:
        self.services["frontend"]["ports"].append(port(3443, 8443, "192.168.1.10"))
        self.assert_problem("published on 192.168.1.10", "additional binding")

    def test_additional_free_port_is_still_unexpected(self) -> None:
        self.services["frontend"]["ports"].append(port(5555, 8443))
        self.assert_problem("frontend port 5555 -> 8443/tcp: additional binding")
        self.services["frontend"]["ports"][1] = port(5555, 8081)
        self.assert_problem("frontend port 5555 -> 8081/tcp: unexpected published port")

    def test_unexpected_service_or_protocol(self) -> None:
        self.services["backend-api"]["ports"] = [port(5000, 8080)]
        self.assert_problem("backend-api port 5000 -> 8080/tcp: unexpected published port")
        self.services["frontend"]["ports"] = [port(3443, 8443, protocol="udp")]
        self.assert_problem("8443/udp: unexpected published port", "frontend is not published")

    def test_port_ranges_and_random_ports(self) -> None:
        self.services["frontend"]["ports"] = [port("8079-8081", 8443)]
        self.assert_problem("exactly one fixed host port", "8080 is a default port of version 1")
        for random in (None, "", 0):
            self.services["frontend"]["ports"] = [port(random, 8443)]
            self.assert_problem("(random) -> 8443/tcp: exactly one fixed host port")

    def test_required_service_must_be_published(self) -> None:
        del self.services["grafana"]["ports"]
        self.assert_problem("grafana is not published")

    def test_occupied_port_is_reported_unless_the_stack_may_be_running(self) -> None:
        with socket.socket() as s:
            s.bind(("127.0.0.1", 0))
            s.listen()
            self.services["frontend"]["ports"] = [port(s.getsockname()[1], 8443)]
            self.services["grafana"]["ports"] = []
            self.assert_problem("already in use", allow_running=False)
            self.assertFalse(any("in use" in p for p in self.problems(allow_running=True)))

    def test_project_name(self) -> None:
        self.config["name"] = "my-project"
        self.assert_problem("not a disposable project name")
        self.config["name"] = check.V1_PROJECT
        self.assert_problem("is the one of version 1", disposable=False)

    def test_volumes_and_networks_belong_to_the_project(self) -> None:
        foreign = f"{check.V1_PROJECT}_backend-data"
        self.config["volumes"]["data"] = {"name": foreign}
        self.assert_problem("outside this project", "volumes of version 1 would be used", v1_volumes=frozenset({foreign}))
        self.config = valid()
        self.config["networks"]["edge"]["external"] = True
        self.assert_problem("network 'edge'")

    def test_mounts_privileges_and_container_names(self) -> None:
        self.services["backend-api"].update(privileged=True, container_name="backend", volumes=[
            {"type": "volume", "source": "credentials", "target": "/run/credentials"},
            {"type": "bind", "source": "/work/deploy/config", "target": "/config"},
            {"type": "bind", "source": "/work/infrastructure", "target": "/i", "read_only": True}])
        self.assert_problem("privileged mode", "fixed container name", "credentials of all services",
                            "unexpected bind mount /work/deploy/config", "unexpected bind mount /work/infrastructure")


if __name__ == "__main__":
    unittest.main()
