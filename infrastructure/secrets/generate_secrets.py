"""One-shot init job: generate local credentials into the `local-secrets` volume.

Existing files are never overwritten, so credentials are stable across restarts.
Nothing here is committed to Git; delete the volume to rotate everything.
"""
import os
import secrets
from pathlib import Path

target = Path(os.getenv("SECRETS_DIR", "/secrets"))
target.mkdir(parents=True, exist_ok=True)
names = ["grafana_admin_password", "mqtt_gateway_password", "mqtt_backend_password",
         "mqtt_simulator_password", "mqtt_monitor_password", "alertmanager_webhook_token"]
for name in names:
    path = target / name
    if path.exists() and path.read_text().strip():
        print(f"keeping existing {name}")
        continue
    path.write_text(secrets.token_urlsafe(24))
    print(f"generated {name}")
    # readable by the unprivileged service users of the other containers
    path.chmod(0o444)
