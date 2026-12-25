#!/usr/bin/env bash
# Unit tests and static checks for all services, executed in Docker (no local SDKs needed).
# The suites are independent and run in parallel. --no-cache-filter re-runs tests even when nothing changed.
# --output type=cacheonly skips exporting the test images: only the result of the build stage matters.
#   ./scripts/run-unit-tests.sh                 everything
#   ./scripts/run-unit-tests.sh gateway rules   selected suites: simulator gateway backend frontend rules
set -uo pipefail
cd "$(dirname "$0")/.."
suites=("$@"); [[ $# -gt 0 ]] || suites=(simulator gateway backend frontend rules)
logs="$(mktemp -d)"; trap 'rm -rf "$logs"' EXIT

run_suite() {
  case "$1" in
    simulator|gateway|backend) docker build --output type=cacheonly --progress=plain --no-cache-filter test --target test "$1" ;;
    frontend) docker build --output type=cacheonly --progress=plain --no-cache-filter build --target build frontend ;;  # type check + production build
    rules)
      local prom am
      prom=$(awk '/image: prom\/prometheus/ {print $2; exit}' compose.yaml)
      am=$(awk '/image: prom\/alertmanager/ {print $2; exit}' compose.yaml)
      docker run --rm --entrypoint promtool -v "$PWD":/repo:ro -w /repo/tests/prometheus "$prom" test rules industrial-alerts.test.yml \
        && docker run --rm --entrypoint promtool -v "$PWD/deploy/prometheus":/etc/prometheus:ro "$prom" check config /etc/prometheus/prometheus.yml \
        && docker run --rm --entrypoint amtool -v "$PWD/deploy/alertmanager":/cfg:ro "$am" check-config /cfg/alertmanager.yml ;;
    *) echo "unknown suite '$1'"; return 2 ;;
  esac
}

declare -A pids
for s in "${suites[@]}"; do run_suite "$s" > "$logs/$s" 2>&1 & pids[$s]=$!; done
status=0
for s in "${suites[@]}"; do
  if wait "${pids[$s]}"; then
    detail=$(grep -oE "[0-9]+ passed|Passed: +[0-9]+|\bpass [0-9]+|[0-9]+ rules found|built in [0-9.]+m?s" "$logs/$s" | sort -u | paste -sd, -)
    echo "PASS $s (${detail:-ok})"
  else
    status=1
    echo "FAIL $s"
    grep -E "FAILED|\[FAIL\]|error|Error|exp:|got:" "$logs/$s" | sort -u | head -30 | sed 's/^/     /'
  fi
done
exit $status
