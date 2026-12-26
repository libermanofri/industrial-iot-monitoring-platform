"""One-shot init job: site-aware credentials, broker ACL and local certificates.

Runs before every other service on each `docker compose up` and is idempotent:
* existing passwords, tokens and the certificate authority are never replaced;
* server certificates are reissued by the same CA only when they are missing, about to
  expire, or no longer match the expected host names;
* the broker account list and ACL are always regenerated from the site inventory.

Layout of the `credentials` volume (each service mounts only its own directory):
  ca/                    CA private key, never mounted by a long-running service
  mosquitto/             broker certificate + key, account passwords, ACL
  backend/               MQTT password, webhook token, demo user passwords, CA certificate
  gateway_<site>/        MQTT password, CA certificate     (one directory per site)
  simulator_<site>/      MQTT password, CA certificate     (one directory per site)
  monitor/               read-only diagnostic MQTT account, CA certificate
  frontend/, grafana/    HTTPS certificate + key, (grafana) admin password
  alertmanager/          webhook token
"""
from __future__ import annotations

import json
import os
import re
import secrets
import subprocess
import sys
import tempfile
from pathlib import Path

ROOT = Path(os.getenv("CREDENTIALS_DIR", "/credentials"))
SITES_FILE = Path(os.getenv("SITES_FILE", "/config/sites.json"))
CA_DAYS = 3650
SERVER_DAYS = 397
RENEW_BEFORE_SECONDS = 30 * 24 * 3600

# Unprivileged user of each image; files are readable by that user only.
UID = {"ca": 0, "mosquitto": 0, "frontend": 0, "backend": 1654, "python": 10001,
       "monitor": 1883, "grafana": 472, "alertmanager": 65534}

SITE_ID = re.compile(r"^[a-z][a-z0-9]{1,31}$")
SITE_KEYS = {"siteId", "name", "gatewayId"}
RESERVED_IDS = {"simulator"}  # used as a topic segment


def load_sites(path: Path) -> list[dict]:
    """Read and validate the inventory. Any ambiguity stops the whole start-up."""
    sites = json.loads(path.read_text(encoding="utf-8")).get("sites")
    if not isinstance(sites, list) or not sites:
        raise ValueError("'sites' must be a non-empty list")
    for site in sites:
        if not isinstance(site, dict) or set(site) != SITE_KEYS:
            raise ValueError(f"every site needs exactly {sorted(SITE_KEYS)}: {site}")
        for key in ("siteId", "gatewayId"):
            if not isinstance(site[key], str) or not SITE_ID.match(site[key]) or site[key] in RESERVED_IDS:
                raise ValueError(f"invalid {key}: {site[key]!r}")
        if not isinstance(site["name"], str) or not site["name"].strip():
            raise ValueError(f"site {site['siteId']} needs a name")
    for key in ("siteId", "gatewayId", "name"):
        values = [s[key] for s in sites]
        if len(set(values)) != len(values):
            raise ValueError(f"duplicate {key} in the site inventory")
    return sites


def build_acl(sites: list[dict]) -> str:
    """Exact per-site topic permissions. Anything not listed is denied by the broker."""
    lines = ["# Generated from the site inventory at start-up; do not edit."]
    for s in sites:
        base = f"industrial/{s['siteId']}"
        lines += ["", f"user gateway_{s['siteId']}",
                  f"topic write {base}/+/telemetry",
                  f"topic write {base}/+/status",
                  f"topic write {base}/{s['gatewayId']}/availability",
                  f"topic write {base}/{s['gatewayId']}/state",
                  f"topic read {base}/{s['gatewayId']}/commands",
                  "", f"user simulator_{s['siteId']}",
                  f"topic read {base}/simulator/commands",
                  f"topic write {base}/simulator/state"]
    lines += ["", "user backend"]
    for s in sites:
        base = f"industrial/{s['siteId']}"
        lines += [f"topic read {base}/+/telemetry", f"topic read {base}/+/status",
                  f"topic read {base}/{s['gatewayId']}/availability",
                  f"topic read {base}/{s['gatewayId']}/state", f"topic read {base}/simulator/state",
                  f"topic write {base}/simulator/commands",
                  f"topic write {base}/{s['gatewayId']}/commands"]
    lines += ["", "# read-only diagnostics: measurements and state, never commands", "user monitor"]
    lines += [f"topic read industrial/+/+/{leaf}" for leaf in ("telemetry", "status", "availability", "state")]
    lines += ["", "# container health check", "user healthcheck", "topic read $SYS/broker/uptime", ""]
    return "\n".join(lines)


def write(path: Path, content: bytes | str, uid: int, mode: int = 0o400) -> None:
    """Atomic replace with final ownership, so a reader never sees a partial or open file."""
    data = content.encode() if isinstance(content, str) else content
    if path.exists() and path.read_bytes() == data:
        os.chown(path, uid, uid)
        path.chmod(mode)
        return
    tmp = path.with_name(f".{path.name}.tmp")
    tmp.unlink(missing_ok=True)
    fd = os.open(tmp, os.O_WRONLY | os.O_CREAT | os.O_EXCL, 0o600)
    with os.fdopen(fd, "wb") as fh:
        fh.write(data)
    os.chown(tmp, uid, uid)
    tmp.chmod(mode)
    tmp.replace(path)


def directory(name: str, uid: int) -> Path:
    path = ROOT / name
    path.mkdir(parents=True, exist_ok=True)
    os.chown(path, uid, uid)
    path.chmod(0o500)
    return path


def secret(path: Path, uid: int) -> str:
    """Return the existing value, or generate one on first start."""
    if path.exists() and path.read_text().strip():
        return path.read_text().strip()
    value = secrets.token_urlsafe(24)
    write(path, value, uid)
    print(f"generated {path.relative_to(ROOT)}")
    return value


def openssl(*args: str) -> str:
    result = subprocess.run(["openssl", *args], capture_output=True, text=True)
    if result.returncode:
        raise RuntimeError(f"openssl {args[0]} failed: {result.stderr.strip()}")
    return result.stdout


def ensure_ca() -> Path:
    ca = directory("ca", UID["ca"])
    key, cert = ca / "ca.key", ca / "ca.crt"
    if key.exists() and cert.exists():
        return ca
    # Name constraints limit the damage if this key ever leaks: a client that enforces them rejects
    # certificates for any other host name. Not every client applies constraints of a trusted ROOT,
    # so they are a second line of defence; the key itself must stay protected (docs/SECURITY.md).
    with tempfile.TemporaryDirectory() as tmp:
        t = Path(tmp)
        openssl("ecparam", "-genkey", "-name", "prime256v1", "-noout", "-out", str(t / "ca.key"))
        openssl("req", "-x509", "-new", "-sha256", "-key", str(t / "ca.key"), "-days", str(CA_DAYS),
                "-subj", "/O=Industrial IoT Monitoring (local demo)/CN=Industrial IoT Local CA",
                "-addext", "basicConstraints=critical,CA:TRUE,pathlen:0",
                "-addext", "keyUsage=critical,keyCertSign,cRLSign",
                "-addext", "nameConstraints=critical,permitted;DNS:localhost,permitted;DNS:mosquitto,"
                           "permitted;IP:127.0.0.0/255.0.0.0",
                "-out", str(t / "ca.crt"))
        write(key, (t / "ca.key").read_bytes(), UID["ca"])
        write(cert, (t / "ca.crt").read_bytes(), UID["ca"], 0o444)
    print("generated local certificate authority")
    return ca


def certificate_is_current(ca: Path, cert: Path, sans: list[str]) -> bool:
    if not cert.exists():
        return False
    try:
        openssl("x509", "-in", str(cert), "-noout", "-checkend", str(RENEW_BEFORE_SECONDS))
        openssl("verify", "-CAfile", str(ca / "ca.crt"), str(cert))
        text = openssl("x509", "-in", str(cert), "-noout", "-ext", "subjectAltName")
    except RuntimeError:
        return False
    found = {e.strip().replace("IP Address:", "IP:") for e in text.splitlines()[-1].split(",")}
    return found == set(sans)


def ensure_server_certificate(ca: Path, target: Path, name: str, sans: list[str], uid: int) -> None:
    key, cert = target / "server.key", target / "server.crt"
    if key.exists() and certificate_is_current(ca, cert, sans):
        return
    with tempfile.TemporaryDirectory() as tmp:
        t = Path(tmp)
        (t / "ext").write_text("basicConstraints=critical,CA:FALSE\nkeyUsage=critical,digitalSignature\n"
                               f"extendedKeyUsage=serverAuth\nsubjectAltName={','.join(sans)}\n")
        openssl("ecparam", "-genkey", "-name", "prime256v1", "-noout", "-out", str(t / "k"))
        openssl("req", "-new", "-key", str(t / "k"), "-subj", f"/CN={name}", "-out", str(t / "csr"))
        openssl("x509", "-req", "-sha256", "-in", str(t / "csr"), "-CA", str(ca / "ca.crt"), "-CAkey", str(ca / "ca.key"),
                "-set_serial", f"0x{secrets.token_hex(16)}", "-days", str(SERVER_DAYS),
                "-extfile", str(t / "ext"), "-out", str(t / "crt"))
        write(key, (t / "k").read_bytes(), uid)
        write(cert, (t / "crt").read_bytes(), uid, 0o444)
    print(f"issued server certificate for {name} ({', '.join(sans)})")


def main() -> None:
    sites = load_sites(SITES_FILE)
    ROOT.mkdir(parents=True, exist_ok=True)
    ca = ensure_ca()
    ca_cert = (ca / "ca.crt").read_bytes()

    # --- MQTT accounts: the client's copy lives in its own directory, the broker gets the list
    accounts: dict[str, str] = {}
    clients = [("backend", "backend", UID["backend"]), ("monitor", "monitor", UID["monitor"])]
    for s in sites:
        clients += [(f"gateway_{s['siteId']}",) * 2 + (UID["python"],),
                    (f"simulator_{s['siteId']}",) * 2 + (UID["python"],)]
    for account, folder, uid in clients:
        path = directory(folder, uid)
        accounts[account] = secret(path / "mqtt_password", uid)
        write(path / "ca.crt", ca_cert, uid, 0o444)

    broker = directory("mosquitto", UID["mosquitto"])
    accounts["healthcheck"] = secret(broker / "healthcheck_password", UID["mosquitto"])
    write(broker / "accounts", "".join(f"{u}:{p}\n" for u, p in accounts.items()), UID["mosquitto"])
    write(broker / "acl", build_acl(sites), UID["mosquitto"])
    write(broker / "ca.crt", ca_cert, UID["mosquitto"], 0o444)
    ensure_server_certificate(ca, broker, "mosquitto", ["DNS:mosquitto", "DNS:localhost"], UID["mosquitto"])

    # --- HTTPS entry points
    for folder in ("frontend", "grafana"):
        path = directory(folder, UID[folder])
        write(path / "ca.crt", ca_cert, UID[folder], 0o444)
        ensure_server_certificate(ca, path, "localhost", ["DNS:localhost", "IP:127.0.0.1"], UID[folder])
    secret(ROOT / "grafana" / "admin_password", UID["grafana"])

    # --- service token shared by exactly two services, and the demo user passwords
    backend = ROOT / "backend"
    token = secret(backend / "alertmanager_webhook_token", UID["backend"])
    write(directory("alertmanager", UID["alertmanager"]) / "webhook_token", token, UID["alertmanager"])
    for user in ("admin", "operator", "viewer"):
        secret(backend / f"user_{user}_password", UID["backend"])
    print(f"credentials ready for {len(sites)} sites: {', '.join(s['siteId'] for s in sites)}")


if __name__ == "__main__":
    try:
        main()
    except (ValueError, RuntimeError, OSError) as exc:
        sys.exit(f"initialization failed: {exc}")
