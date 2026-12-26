#!/usr/bin/env bash
# Smoke test: verifies the running stack end to end (~30 s).
# Usage: ./scripts/smoke-test.sh          (stack must be running: docker compose up -d --build)
source "$(dirname "$0")/lib.sh"
SITES=(site01 site02 site03)
SERVICES=(mosquitto simulator-site0{1,2,3} gateway-site0{1,2,3} backend-api prometheus alertmanager grafana frontend)

info "1. Containers are running and healthy"
healthy() { [[ "$(compose ps --format '{{.Health}}' "$1")" == healthy ]]; }
for s in "${SERVICES[@]}"; do wait_until "$s healthy" 90 healthy "$s"; done
login admin

info "2. Each gateway reads its own Modbus TCP simulator (FC04, unit 1 = ups01)"
modbus_read() {
  compose exec -T "gateway-$1" python -c "
from pymodbus.client import ModbusTcpClient
c = ModbusTcpClient('modbus-$1', port=1502, timeout=2); c.connect()
r = c.read_input_registers(0, count=8, device_id=1).registers; c.close()
assert len(r) == 8 and 2000 < r[0] < 2500, r"
}
for s in "${SITES[@]}"; do check "$s: Modbus read returns plausible registers" modbus_read "$s"; done

info "3. Telemetry crosses the broker over TLS"
msg=$(compose run --rm -T --no-deps mqtt-monitor 'industrial/site02/ups01/telemetry' -C 1 -W 10 2>/dev/null || true)
echo "     ${msg:0:150}..."
check "payload identifies site, gateway and device, with decoded engineering units" python3 -c "
import json,sys; p=json.loads(sys.argv[1].split(' ',1)[1])
assert (p['siteId'], p['gatewayId'], p['deviceId']) == ('site02', 'gateway02', 'ups01') and 200 < p['metrics']['inputVoltage'] < 250 and p['sequence'] > 0" "$msg"

info "4. Backend: fleet, live state and history"
wait_until "18 of 18 devices online in 3 sites" 40 py_true "(d['totals']['sites'], d['totals']['devices'], d['totals']['onlineDevices']) == (3, 18, 18)" /api/fleet/overview
wait_until "every site is Healthy" 40 py_true "d['totals']['healthySites'] == 3" /api/fleet/overview
for s in "${SITES[@]}"; do
  check "$s: history stored, overview has live power data" py_true \
    "d['power']['panelVoltage'] is not None and d['siteId'] == '$s' and d['lastTelemetryAt'] is not None" "/api/sites/$s/overview"
done
n=$(jget "/api/sites/site03/devices/hvac01/telemetry?minutes=5&limit=2000" "d['count']")
check "telemetry history of site03/hvac01: $n rows" test "$n" -gt 2
sample_interval() { # median distance of the newest samples: independent of how long the stack has been running
  jget "/api/sites/site01/devices/ups01/telemetry?limit=9" "(lambda t: round(sorted((b-a) % 60 for a,b in zip(t,t[1:]))[len(t)//2-1], 3))([float(p['timestamp'][17:].rstrip('Z')) for p in d['points']])"
}
interval=$(sample_interval)
check "devices are sampled every 2 s (median $interval s)" python3 -c "assert 1.8 <= float('$interval') <= 2.3"
check "readiness: database and broker" bash -c "$(declare -f compose); ENV_FILE='$ENV_FILE'; compose exec -T backend-api curl -fsS http://127.0.0.1:8080/health/ready"
check "OpenAPI document available to administrators" py_true "'/api/sites/{siteId}/overview' in d['paths']" /openapi/v1.json

info "5. HTTPS entry point"
status() { web -o /dev/null -w '%{http_code}' "$@"; }
check "dashboard is served with security headers" bash -c "curl -sSI --cacert '$WORK/ca.crt' '$BASE/' | grep -qi '^content-security-policy:'"
check "anonymous API request: 401" test "$(status "$BASE/api/fleet/overview")" = 401
check "metrics are not reachable from outside" test "$(status "$BASE/metrics")" = 404
check "service webhook is not reachable from outside" test "$(status -X POST "$BASE/api/integrations/alertmanager")" = 404
check "plain http is redirected to https" test "$(curl -s -o /dev/null -w '%{http_code}' "http://localhost:${HTTPS_PORT:-3443}/")" = 308

info "6. Prometheus, Alertmanager and Grafana"
wait_until "backend target is up" 30 prom_true "any(t['labels']['job']=='backend-api' and t['health']=='up' for t in d['data']['activeTargets'])" /api/v1/targets
check "all alerting rules loaded and healthy (14)" prom_true \
  "sum(len(g['rules']) for g in d['data']['groups']) == 14 and all(r['health']=='ok' for g in d['data']['groups'] for r in g['rules'])" /api/v1/rules
check "Prometheus is connected to Alertmanager" prom_true "len(d['data']['activeAlertmanagers']) == 1" /api/v1/alertmanagers
wait_until "18 device series, 6 per site" 20 prom_true "sorted(float(r['value'][1]) for r in d['data']['result']) == [6.0, 6.0, 6.0]" "/api/v1/query?query=sum%20by%20(site_id)%20(industrial_device_online)"
check "Grafana refuses anonymous access" test "$(status "$GRAFANA/api/search")" = 401
graf() { web -f -u "admin:$(compose exec -T grafana cat /run/credentials/admin_password)" "$GRAFANA$1"; }
check "Grafana datasource works" bash -c "[[ '$(graf /api/datasources/uid/prometheus/health | evaluate "d['status']")' == OK ]]"
check "dashboard is provisioned" bash -c "[[ '$(graf '/api/search?query=Industrial' | evaluate "any(x.get('uid')=='industrial-overview' for x in d)")' == True ]]"
# all panel queries in one container call: one process per query would take most of the test time
python3 - > "$WORK/queries" <<'PY'
import json, urllib.parse
d = json.load(open("deploy/grafana/dashboards/industrial-overview.json"))
for p in d["panels"]:
    for t in p.get("targets", []):
        print("http://127.0.0.1:9090/api/v1/query?" + urllib.parse.urlencode({"query": t["expr"].replace("$site", ".*")}))
PY
panel_queries() {
  compose exec -T prometheus sh -c 'while read -r u; do wget -qO- "$u" || echo "{}"; echo; done' < "$WORK/queries" \
    | python3 -c "
import json,sys
r=[json.loads(l) for l in sys.stdin if l.strip()]
empty=[i for i,x in enumerate(r) if not x.get('data',{}).get('result')]
print(len(r), 'queries,', len(empty), 'empty', empty); sys.exit(bool(empty) or not r)"
}
wait_until "every dashboard query returns data" 60 panel_queries

summary
