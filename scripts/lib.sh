#!/usr/bin/env bash
# Shared helpers for the project scripts. Requires: docker compose, curl, python3 (stdlib only).
#
# The scripts act on the stack of this directory. The verification run points them to a disposable
# stack instead with IIOT_ENV_FILE (project name, ports, image prefix).
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
cd "$ROOT"
ENV_FILE="${IIOT_ENV_FILE:-.env}"
if [[ -f "$ENV_FILE" ]]; then set -a; source "$ENV_FILE"; set +a; fi

compose() {
  if [[ -f "$ENV_FILE" ]]; then docker compose --env-file "$ENV_FILE" "$@"; else docker compose "$@"; fi
}

BASE="https://localhost:${HTTPS_PORT:-3443}"
GRAFANA="https://localhost:${GRAFANA_HTTPS_PORT:-3444}"
SITE="${SITE:-site01}"

if [[ -t 1 ]]; then G=$'\e[32m'; R=$'\e[31m'; Y=$'\e[33m'; B=$'\e[1m'; N=$'\e[0m'; else G=""; R=""; Y=""; B=""; N=""; fi
PASSED=0; FAILED=0; FAILURES=()

info()  { echo "${B}==>${N} $*"; }
pass()  { PASSED=$((PASSED + 1)); echo "  ${G}PASS${N} $*"; }
fail()  { FAILED=$((FAILED + 1)); FAILURES+=("$*"); echo "  ${R}FAIL${N} $*"; }

# --- session: certificate authority, cookies and passwords live in a private temporary directory
WORK="$(mktemp -d)"
trap 'rm -rf "$WORK"' EXIT

fetch_ca() { compose exec -T frontend cat /run/credentials/ca.crt > "$WORK/ca.crt"; }

web() { curl -sS --max-time 15 --cacert "$WORK/ca.crt" "$@"; }

login() { # login USER -> later calls of api/post use this session
  local user=$1
  [[ -s "$WORK/ca.crt" ]] || fetch_ca
  JAR="$WORK/$user.jar"
  # the password goes from the container through a pipe, never through a command line or a file in the project
  compose exec -T backend-api cat "/run/credentials/user_${user}_password" \
    | python3 -c 'import json,sys; print(json.dumps({"userName": sys.argv[1], "password": sys.stdin.read().strip()}))' "$user" \
    | send POST /api/auth/login -d @- > /dev/null
}

send() { # send METHOD PATH [curl options] -> state-changing request with a fresh antiforgery token
  local method=$1 path=$2; shift 2
  local token
  token=$(web -f -b "$JAR" -c "$JAR" "$BASE/api/auth/antiforgery" | python3 -c 'import json,sys; print(json.load(sys.stdin)["token"])')
  web -f -b "$JAR" -c "$JAR" -X "$method" -H "X-CSRF-TOKEN: $token" -H 'Content-Type: application/json' "$@" "$BASE$path"
}

post() { send POST "$@"; }
api()  { web -f -b "$JAR" "$BASE$1"; }

evaluate() { python3 -c "import json,sys; d=json.load(sys.stdin); r=eval(sys.argv[1]); print(r if not isinstance(r,(dict,list)) else json.dumps(r))" "$1"; }

# jget PATH 'python expression using d'  -> prints the expression result
jget() { api "$1" | evaluate "$2"; }

# py_true 'python boolean expression using d' PATH
py_true() { [[ "$(jget "$2" "$1")" == "True" ]]; }

# Prometheus is not published; query it inside its container
prom() { compose exec -T prometheus wget -qO- "http://127.0.0.1:9090$1"; }
prom_true() { [[ "$(prom "$2" | evaluate "$1")" == "True" ]]; }

# check "description" command...   -> PASS/FAIL without aborting the script
check() {
  local desc="$1"; shift
  if "$@" >/dev/null 2>&1; then pass "$desc"; else fail "$desc"; fi
}

# wait_until "description" TIMEOUT_SECONDS command...  -> polls every second, bounded
wait_until() {
  local desc="$1" timeout="$2"; shift 2
  local start=$SECONDS
  while (( SECONDS - start < timeout )); do
    if "$@" >/dev/null 2>&1; then pass "$desc (${B}$((SECONDS - start)) s${N})"; return 0; fi
    sleep 1
  done
  fail "$desc (timed out after ${timeout} s)"
  return 0  # recorded as a failure; keep going so the summary shows every result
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
