#!/usr/bin/env bash
# Unit tests for all services, executed inside Docker build stages (no local SDKs needed).
# --no-cache-filter forces the test stage to re-run even when nothing changed.
set -uo pipefail
cd "$(dirname "$0")/.."
status=0
for svc in simulator gateway backend; do
  echo "==> $svc"
  log=$(docker build --progress=plain --no-cache-filter test --target test "$svc" 2>&1)
  rc=$?
  echo "$log" | grep -E "[0-9]+ passed|[0-9]+ failed|Total tests:|Passed: [0-9]+|Failed: [0-9]+|error CS|FAILED" | sed 's/^#[0-9]* [0-9.]* /  /' | tail -5
  if (( rc != 0 )); then echo "  ${svc}: FAILED (exit $rc)"; status=1; else echo "  ${svc}: OK"; fi
done
exit $status
