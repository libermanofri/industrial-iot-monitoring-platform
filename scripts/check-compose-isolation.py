#!/usr/bin/env python3
"""Check the RESOLVED Compose configuration before anything is started.

Reads `docker compose config --format json` from stdin, so .env files, exported variables and override
files are included. Fails when the project could touch version 1 or expose something it should not.

usage: docker compose config --format json | check-compose-isolation.py [--disposable] [--allow-running]
  --disposable     additionally require a throwaway project name (used by verify-v2.sh)
  --allow-running  do not require the host ports to be free
"""
from __future__ import annotations

import json
import socket
import subprocess
import sys

V1_PROJECT = "industrial-iot-monitoring-platform"
V1_PORTS = {3100, 3101, 8080, 9091, 9094}
PUBLISHED = {"frontend": 8443, "grafana": 3000}  # exactly one host port each, to this container port


def docker(*args: str) -> set[str]:
    return set(subprocess.run(["docker", *args], capture_output=True, text=True, check=True).stdout.split())


def port_is_free(address: str, port: int) -> bool:
    with socket.socket() as s:
        s.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
        try:
            s.bind((address, port))
            return True
        except OSError:
            return False


def host_ports(port: dict) -> range:
    """Host ports of one published binding. Compose allows a range; an empty range means a random port."""
    first, _, last = str(port.get("published") or "").partition("-")
    return range(int(first), int(last or first) + 1) if first and int(first) else range(0)


def overlap(a: str, b: str) -> bool:
    """Do two bind addresses claim the same port? A wildcard address claims it on every interface."""
    return a == b or bool({a, b} & {"0.0.0.0", "::", ""})


def port_problems(services: dict, allow_running: bool) -> list[str]:
    """Every single published binding is checked, also several of the same service."""
    found, claimed = [], []
    count = dict.fromkeys(PUBLISHED, 0)
    for service, s in services.items():
        for port in s.get("ports") or []:
            address, target, protocol = port.get("host_ip") or "0.0.0.0", port.get("target"), port.get("protocol") or "tcp"
            numbers = host_ports(port)
            label = f"{service} port {port['published'] if numbers else '(random)'} -> {target}/{protocol}"
            if service not in PUBLISHED or target != PUBLISHED[service] or protocol != "tcp":
                found.append(f"{label}: unexpected published port")
            else:
                count[service] += 1
                if count[service] > 1:
                    found.append(f"{label}: additional binding, one is expected")
            if len(numbers) != 1:
                found.append(f"{label}: exactly one fixed host port is required")
            if address != "127.0.0.1":
                found.append(f"{label}: published on {address}, not only on this computer")
            for number in numbers:
                if number in V1_PORTS:
                    found.append(f"{label}: {number} is a default port of version 1")
                for other, other_address, other_number, other_protocol in claimed:
                    if (number, protocol) == (other_number, other_protocol) and overlap(address, other_address):
                        found.append(f"{label}: host port {number} is already used by {other}")
                claimed.append((service, address, number, protocol))
                if not allow_running and not port_is_free("127.0.0.1", number):
                    found.append(f"{label}: host port {number} is already in use")
    found += [f"{service} is not published" for service, n in count.items() if n == 0]
    return found


def problems(config: dict, disposable: bool, allow_running: bool, v1_volumes: set[str]) -> list[str]:
    """Pure check of a resolved configuration, except for the test whether host ports are free."""
    found = []
    name, services = config["name"], config["services"]
    if name == V1_PROJECT:
        found.append("the project name is the one of version 1 (check COMPOSE_PROJECT_NAME)")
    if disposable and not name.startswith("iiot-v2-verify-"):
        found.append(f"'{name}' is not a disposable project name")

    for kind in ("volumes", "networks"):
        for key, item in (config.get(kind) or {}).items():
            if item.get("external") or not item["name"].startswith(f"{name}_"):
                found.append(f"{kind[:-1]} '{key}' resolves to '{item['name']}', outside this project")
    shared = v1_volumes & {v["name"] for v in (config.get("volumes") or {}).values()}
    if shared:
        found.append(f"volumes of version 1 would be used: {sorted(shared)}")

    for service, s in services.items():
        if s.get("container_name"):
            found.append(f"{service}: a fixed container name prevents parallel projects")
        if s.get("privileged") or s.get("network_mode") == "host":
            found.append(f"{service}: privileged mode or host network")
        for mount in s.get("volumes", []):
            if mount["type"] == "bind" and (not mount.get("read_only") or "/deploy/" not in mount["source"]):
                found.append(f"{service}: unexpected bind mount {mount['source']}")
            if mount.get("source") == "credentials" and service != "credentials-init" and not mount.get("volume", {}).get("subpath"):
                found.append(f"{service}: mounts the credentials of all services")
    return found + port_problems(services, allow_running)


if __name__ == "__main__":
    config = json.load(sys.stdin)
    v1 = {v for v in docker("volume", "ls", "-q") if v.startswith(f"{V1_PROJECT}_")}
    issues = problems(config, "--disposable" in sys.argv, "--allow-running" in sys.argv, v1)
    for issue in issues:
        print(f"  problem: {issue}")
    if not issues:
        print(f"  project {config['name']}: {len(config['services'])} services, own volumes and networks, no overlap with version 1")
    sys.exit(1 if issues else 0)
