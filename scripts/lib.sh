#!/usr/bin/env bash
# Shared helpers for the project scripts. Requires: docker compose, curl, python3 (stdlib only).
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
cd "$ROOT"
if [[ -f .env ]]; then set -a; source .env; set +a; fi

API="http://localhost:${BACKEND_PORT:-8080}"
PROM="http://localhost:${PROMETHEUS_PORT:-9091}"
GRAFANA="http://localhost:${GRAFANA_PORT:-3101}"
ALERTMANAGER="http://localhost:${ALERTMANAGER_PORT:-9094}"
FRONTEND="http://localhost:${FRONTEND_PORT:-3100}"

if [[ -t 1 ]]; then G=$'\e[32m'; R=$'\e[31m'; Y=$'\e[33m'; B=$'\e[1m'; N=$'\e[0m'; else G=""; R=""; Y=""; B=""; N=""; fi
PASSED=0; FAILED=0; FAILURES=()

info()  { echo "${B}==>${N} $*"; }
pass()  { PASSED=$((PASSED + 1)); echo "  ${G}PASS${N} $*"; }
fail()  { FAILED=$((FAILED + 1)); FAILURES+=("$*"); echo "  ${R}FAIL${N} $*"; }

# jget URL 'python expression using d'  -> prints the expression result
jget() { curl -fsS --max-time 10 "$1" | python3 -c "import json,sys; d=json.load(sys.stdin); r=eval(sys.argv[1]); print(r if not isinstance(r,(dict,list)) else json.dumps(r))" "$2"; }

post() { curl -fsS --max-time 10 -X POST "$@"; }

# check "description" command...   -> PASS/FAIL without aborting the script
check() {
  local desc="$1"; shift
  if "$@" >/dev/null 2>&1; then pass "$desc"; else fail "$desc"; fi
}

# wait_until "description" TIMEOUT_SECONDS command...  -> polls every 2 s, bounded
wait_until() {
  local desc="$1" timeout="$2"; shift 2
  local start=$SECONDS
  while (( SECONDS - start < timeout )); do
    if "$@" >/dev/null 2>&1; then pass "$desc (${B}$((SECONDS - start)) s${N})"; return 0; fi
    sleep 2
  done
  fail "$desc (timed out after ${timeout} s)"
  return 0  # recorded as a failure; keep going so the summary shows every result
}

# py_true 'python boolean expression using d' URL
py_true() { [[ "$(jget "$2" "$1")" == "True" ]]; }

mqtt_sub() { # mqtt_sub TOPIC COUNT TIMEOUT -> prints messages, read-only 'monitor' account
  docker compose exec -T mosquitto sh -c \
    "mosquitto_sub -u monitor -P \"\$(cat /run/local-secrets/mqtt_monitor_password)\" -t '$1' -C $2 -W $3 -v"
}

summary() {
  echo
  if (( FAILED == 0 )); then
    echo "${G}${B}All ${PASSED} checks passed.${N}"
  else
    echo "${R}${B}${FAILED} check(s) failed, ${PASSED} passed:${N}"
    printf '  - %s\n' "${FAILURES[@]}"
    exit 1
  fi
}
