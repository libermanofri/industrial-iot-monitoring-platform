#!/usr/bin/env bash
# Complete verification of version 2 from a fresh checkout. Requires docker compose, curl and python3.
#
#   ./scripts/verify-v2.sh                 everything (~8 min plus the first image build)
#   KEEP=1 ./scripts/verify-v2.sh          keep the test stack for inspection afterwards
#
# Unit tests and image builds run in parallel, then a disposable stack with its own project name, ports,
# images, volumes and generated credentials is tested end to end and removed again. Other containers,
# including a running version 1, are never touched.
set -uo pipefail
cd "$(dirname "$0")/.."

id="$(date +%s | tail -c 6)$RANDOM"
project="iiot-v2-verify-$id"
work="$(mktemp -d)"
declare -a names results seconds
if [[ -t 1 ]]; then G=$'\e[32m'; R=$'\e[31m'; Y=$'\e[33m'; B=$'\e[1m'; N=$'\e[0m'; else G=""; R=""; Y=""; B=""; N=""; fi

free_port() { python3 -c 'import socket; s=socket.socket(); s.bind(("127.0.0.1",0)); print(s.getsockname()[1])'; }
export IIOT_ENV_FILE="$work/verify.env"
# Exported variables would override the env file and could redirect the test to another project.
unset COMPOSE_PROJECT_NAME COMPOSE_FILE COMPOSE_PROFILES IMAGE_PREFIX HTTPS_PORT GRAFANA_HTTPS_PORT BIND_ADDRESS SIM_SPEED STALE_AFTER_SECONDS POLL_INTERVAL_S
cat > "$IIOT_ENV_FILE" <<ENV
COMPOSE_PROJECT_NAME=$project
IMAGE_PREFIX=$project
HTTPS_PORT=$(free_port)
GRAFANA_HTTPS_PORT=$(free_port)
SIM_SPEED=2
ENV
stack() { docker compose --env-file "$IIOT_ENV_FILE" "$@"; }

started=0
cleanup() {
  if (( started )); then
    if [[ "${KEEP:-0}" == 1 ]]; then
      cp "$IIOT_ENV_FILE" "/tmp/$project.env"
      echo "Stack kept. Remove it with: docker compose --env-file /tmp/$project.env down -v"
    else
      stack --profile tools down -v --remove-orphans > /dev/null 2>&1
      docker image rm "$project"/{device-simulator,iot-gateway,backend-api,frontend}:local > /dev/null 2>&1
    fi
  fi
  rm -rf "$work"
}
trap cleanup EXIT

record() { names+=("$1"); results+=("$2"); seconds+=("$3"); }

step() { # step NAME command... -> runs it, shows its output, records PASS/FAIL
  local name=$1 start=$SECONDS; shift
  echo; echo "${B}### $name${N}"
  if "$@"; then record "$name" PASS $((SECONDS - start)); else record "$name" FAIL $((SECONDS - start)); return 1; fi
}

skip() { record "$1" SKIPPED 0; }

v1_state() { # identity and start time of everything that is not ours
  docker ps -a --format '{{.ID}} {{.Names}} {{.Label "com.docker.compose.project"}}' | grep -v "$project" | awk '{print $1}' \
    | xargs -r docker inspect --format '{{.Name}} {{.Id}} {{.State.Status}} {{.State.StartedAt}}' | grep industrial-iot-monitoring-platform | grep -v 'platform-v2' | sort
  docker volume ls -q | grep '^industrial-iot-monitoring-platform_' | sort
}

configuration() {
  cmp simulator/app/command_guard.py gateway/app/command_guard.py || { echo "  command_guard.py differs between simulator and gateway"; return 1; }
  python3 tests/config/test_compose_isolation.py || return 1
  docker compose --env-file .env.example -f compose.yaml -f compose.diagnostics.yaml config -q || return 1
  docker compose --env-file .env.example config --format json | python3 scripts/check-compose-isolation.py --allow-running || return 1
  stack config --format json | python3 scripts/check-compose-isolation.py --disposable
}

build_stack() { stack build > "$work/build.log" 2>&1 || { tail -30 "$work/build.log"; return 1; }; }

start_stack() {
  stack up -d --wait --wait-timeout 180 > "$work/up.log" 2>&1 && return 0
  tail -15 "$work/up.log"; stack ps -a; stack logs --tail 20 | tail -60
  return 1
}

v1_untouched() {
  v1_state > "$work/v1.after"
  diff "$work/v1.before" "$work/v1.after" || { echo "  version 1 changed during the run (by this script or by you)"; return 1; }
  echo "  $(wc -l < "$work/v1.before") containers and volumes of version 1 are unchanged"
}

v1_state > "$work/v1.before"
START=$SECONDS
echo "Disposable project: $project"
if step "Configuration and isolation" configuration; then
  # independent of each other: unit suites (parallel inside) and the images of the test stack
  build_start=$SECONDS
  build_stack > "$work/build.out" 2>&1 & build_pid=$!
  step "Unit tests, migrations, type check, Prometheus rules" ./scripts/run-unit-tests.sh || true
  echo; echo "${B}### Image build${N}"
  if wait "$build_pid"; then record "Image build" PASS $((SECONDS - build_start)); else
    cat "$work/build.out"; record "Image build" FAIL $((SECONDS - build_start)); fi

  started=1
  if [[ "${results[-1]}" == PASS ]] && step "Fresh installation starts" start_stack; then
    step "Smoke test" ./scripts/smoke-test.sh || true
    step "Site scenarios, telemetry quality, maintenance, access, audit" python3 tests/e2e/acceptance.py scenarios || true
    step "Site outage, MQTT ACL, TLS, network isolation" python3 tests/e2e/acceptance.py outage || true
    step "Restart and persistence" python3 tests/e2e/acceptance.py restart || true
  else
    for s in "Smoke test" "Site scenarios" "Site outage and transport security" "Restart and persistence"; do skip "$s"; done
  fi
else
  for s in "Unit tests" "Image build" "End-to-end tests"; do skip "$s"; done
fi
step "Version 1 environment untouched" v1_untouched || true

echo; echo "${B}Summary (${project}, $((SECONDS - START)) s)${N}"
failed=0
for i in "${!names[@]}"; do
  case "${results[$i]}" in PASS) c=$G ;; SKIPPED) c=$Y; failed=1 ;; *) c=$R; failed=1 ;; esac
  printf '  %s%-8s%s %-66s %4s s\n' "$c" "${results[$i]}" "$N" "${names[$i]}" "${seconds[$i]}"
done
if (( failed )); then echo "${R}${B}Verification failed. A skipped required check counts as a failure.${N}"; exit 1; fi
echo "${G}${B}All required checks passed.${N}"
