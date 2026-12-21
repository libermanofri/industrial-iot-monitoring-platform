"""Container health check: the main loop refreshes a heartbeat file while all pollers run."""
import os
import sys
import time
from pathlib import Path

path = Path(os.getenv("HEARTBEAT_FILE", "/tmp/gateway-heartbeat"))
try:
    age = time.time() - float(path.read_text())
except (OSError, ValueError):
    sys.exit(1)
sys.exit(0 if age < 15 else 1)
