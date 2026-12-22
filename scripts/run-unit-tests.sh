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

# Prometheus alerting rules (promtool unit tests) and Alertmanager configuration,
# using the same images as compose.yaml.
echo "==> monitoring rules"
prom_image=$(awk '/image: prom\/prometheus/ {print $2; exit}' compose.yaml)
am_image=$(awk '/image: prom\/alertmanager/ {print $2; exit}' compose.yaml)
if docker run --rm --entrypoint promtool -v "$PWD":/repo:ro -w /repo/tests/prometheus "$prom_image" \
     test rules industrial-alerts.test.yml >/tmp/promtool.$$ 2>&1 \
   && docker run --rm --entrypoint promtool -v "$PWD/infrastructure/prometheus":/etc/prometheus:ro "$prom_image" \
     check config /etc/prometheus/prometheus.yml >>/tmp/promtool.$$ 2>&1 \
   && docker run --rm --entrypoint amtool -v "$PWD/infrastructure/alertmanager":/cfg:ro "$am_image" \
     check-config /cfg/alertmanager.yml >>/tmp/promtool.$$ 2>&1; then
  grep -E "rules found|SUCCESS" /tmp/promtool.$$ | sed 's/^ */  /' | sort -u
  echo "  monitoring rules: OK"
else
  sed 's/^/  /' /tmp/promtool.$$ | head -40
  echo "  monitoring rules: FAILED"; status=1
fi
rm -f /tmp/promtool.$$
exit $status
