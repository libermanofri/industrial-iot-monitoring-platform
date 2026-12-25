"""Small client for the acceptance tests: HTTPS sessions, docker compose and a thread-safe report.

Python standard library only. The stack under test is selected by IIOT_ENV_FILE, see scripts/lib.sh.
"""
from __future__ import annotations

import http.cookiejar
import json
import os
import ssl
import subprocess
import threading
import time
import urllib.error
import urllib.parse
import urllib.request
from pathlib import Path

ROOT = Path(__file__).resolve().parents[2]
ENV_FILE = Path(os.environ.get("IIOT_ENV_FILE", ROOT / ".env"))


def read_env() -> dict[str, str]:
    if not ENV_FILE.exists():
        return {}
    lines = (line.strip() for line in ENV_FILE.read_text().splitlines())
    return dict(line.split("=", 1) for line in lines if line and not line.startswith("#"))


BASE = f"https://localhost:{read_env().get('HTTPS_PORT', '3443')}"


def compose(*args: str, stdin: str | None = None, check: bool = True, timeout: float = 120) -> subprocess.CompletedProcess:
    env_file = ["--env-file", str(ENV_FILE)] if ENV_FILE.exists() else []
    result = subprocess.run(["docker", "compose", *env_file, *args], cwd=ROOT, input=stdin, text=True, capture_output=True, timeout=timeout)
    if check and result.returncode:
        raise RuntimeError(f"docker compose {' '.join(args[:3])} failed: {result.stderr.strip()[-400:]}")
    return result


def run_python(service: str, code: str, *args: str, running: bool = True, timeout: float = 60) -> str:
    """Run a script inside a service container (or in a one-off copy of it) and return its output."""
    if running:
        return compose("exec", "-T", service, "python", "-", *args, stdin=code, timeout=timeout).stdout.strip()
    return compose("run", "--rm", "-T", "--no-deps", service, "python", "-", *args, stdin=code, timeout=timeout).stdout.strip()


def prometheus(query: str) -> list[dict]:
    url = f"http://127.0.0.1:9090/api/v1/query?{urllib.parse.urlencode({'query': query})}"
    return json.loads(compose("exec", "-T", "prometheus", "wget", "-qO-", url).stdout)["data"]["result"]


class Session:
    """One signed-in browser: keeps cookies, verifies the server certificate, sends the antiforgery token."""

    _ca: str | None = None

    def __init__(self, user: str | None = None) -> None:
        if Session._ca is None:
            Session._ca = compose("exec", "-T", "frontend", "cat", "/run/credentials/ca.crt").stdout
        context = ssl.create_default_context(cadata=Session._ca)
        self._opener = urllib.request.build_opener(
            urllib.request.HTTPSHandler(context=context), urllib.request.HTTPCookieProcessor(http.cookiejar.CookieJar()))
        if user:
            password = compose("exec", "-T", "backend-api", "cat", f"/run/credentials/user_{user}_password").stdout.strip()
            status, _ = self.call("POST", "/api/auth/login", {"userName": user, "password": password})
            if status != 200:
                raise RuntimeError(f"login of {user} failed with HTTP {status}")

    def call(self, method: str, path: str, body: object = None) -> tuple[int, object]:
        headers = {"Accept": "application/json"}
        if method != "GET":
            token = self.get("/api/auth/antiforgery")
            headers |= {token["headerName"]: token["token"], "Content-Type": "application/json"}
        data = None if body is None else json.dumps(body).encode()
        try:
            with self._opener.open(urllib.request.Request(BASE + path, data, headers, method=method), timeout=15) as res:
                raw = res.read()
                return res.status, json.loads(raw) if raw else None
        except urllib.error.HTTPError as e:
            return e.code, None

    def get(self, path: str) -> object:
        status, body = self.call("GET", path)
        if status != 200:
            raise RuntimeError(f"GET {path} returned HTTP {status}")
        return body

    def status(self, method: str, path: str, body: object = None) -> int:
        return self.call(method, path, body)[0]


class Report:
    """Collects results from parallel scenarios. A condition that raises counts as not (yet) true."""

    def __init__(self) -> None:
        self._lock = threading.Lock()
        self.passed = 0
        self.failures: list[str] = []
        self.started = time.monotonic()

    def result(self, area: str, name: str, ok: bool, detail: str = "") -> bool:
        with self._lock:
            print(f"  {'PASS' if ok else 'FAIL'} [{time.monotonic() - self.started:5.0f}s] {area}: {name}{f' ({detail})' if detail else ''}", flush=True)
            if ok:
                self.passed += 1
            else:
                self.failures.append(f"{area}: {name}{f' ({detail})' if detail else ''}")
        return ok

    def check(self, area: str, name: str, condition) -> bool:
        try:
            return self.result(area, name, bool(condition()))
        except Exception as e:  # noqa: BLE001 - every error is a failed check, reported with its message
            return self.result(area, name, False, f"{type(e).__name__}: {e}"[:300])

    def wait(self, area: str, name: str, timeout: float, condition) -> bool:
        start, error = time.monotonic(), ""
        while time.monotonic() - start < timeout:
            try:
                if condition():
                    return self.result(area, name, True, f"{time.monotonic() - start:.0f} s")
                error = ""
            except Exception as e:  # noqa: BLE001
                error = f", last error {type(e).__name__}: {e}"[:300]
            time.sleep(0.7)
        return self.result(area, name, False, f"timed out after {timeout:.0f} s{error}")

    def hold(self, area: str, name: str, seconds: float, condition) -> bool:
        """The condition must stay true for the whole period."""
        end = time.monotonic() + seconds
        while time.monotonic() < end:
            try:
                if not condition():
                    return self.result(area, name, False, "did not hold")
            except Exception as e:  # noqa: BLE001
                return self.result(area, name, False, f"{type(e).__name__}: {e}"[:300])
            time.sleep(0.7)
        return self.result(area, name, True, f"held {seconds:.0f} s")

    def run_parallel(self, *scenarios) -> None:
        def guarded(scenario) -> None:
            try:
                scenario()
            except Exception as e:  # noqa: BLE001 - an aborted scenario must never look like a passed one
                self.result(scenario.__name__, "scenario completed", False, f"{type(e).__name__}: {e}"[:300])

        threads = [threading.Thread(target=guarded, args=(s,)) for s in scenarios]
        for t in threads:
            t.start()
        for t in threads:
            t.join()
