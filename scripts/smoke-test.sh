#!/usr/bin/env bash
# Smoke test: verifies the running stack end to end (acceptance criteria 1-10). ~30-60 s.
# Usage: ./scripts/smoke-test.sh          (stack must be running: docker compose up -d --build)
source "$(dirname "$0")/lib.sh"

SERVICES=(mosquitto device-simulator iot-gateway backend-api prometheus alertmanager grafana frontend)

info "1. Containers are running and healthy"
for s in "${SERVICES[@]}"; do
  wait_until "$s healthy" 90 bash -c "docker compose ps --format '{{.Health}}' $s | grep -qx healthy"
done

info "2. Modbus TCP simulator answers register reads (FC04, unit 1 = ups01)"
regs=$(docker compose exec -T iot-gateway python -c "
from pymodbus.client import ModbusTcpClient
c = ModbusTcpClient('device-simulator', port=1502, timeout=2); c.connect()
r = c.read_input_registers(0, count=8, device_id=1); c.close()
print(r.registers if not r.isError() else 'ERROR')" 2>/dev/null || echo ERROR)
echo "     raw ups01 registers: $regs"
check "Modbus read returns 8 registers" python3 -c "import ast,sys; r=ast.literal_eval(sys.argv[1]); assert len(r)==8 and 2000 < r[0] < 2500" "$regs"

info "3+4. Gateway decodes values and publishes them to Mosquitto"
msg=$(mqtt_sub 'industrial/site01/ups01/telemetry' 1 10 || true)
echo "     ${msg:0:160}..."
check "MQTT telemetry message received from broker" test -n "$msg"
check "Payload contains decoded engineering units (inputVoltage ~230 V)" python3 -c "
import json,sys; p=json.loads(sys.argv[1].split(' ',1)[1]); v=p['metrics']['inputVoltage']; assert 200 < v < 250 and p['sequence'] > 0" "$msg"

info "5. Backend consumes telemetry"
wait_until "all 6 devices online in the backend" 30 py_true "sum(x['online'] for x in d) == 6" "$API/api/devices"
c1=$(jget "$API/api/devices/ups01" "d['messageCount']"); sleep 5; c2=$(jget "$API/api/devices/ups01" "d['messageCount']")
check "ups01 message count increases ($c1 -> $c2)" test "$c2" -gt "$c1"

info "6. SQLite stores telemetry history"
n=$(jget "$API/api/devices/hvac01/telemetry?minutes=5&limit=2000" "d['count']")
check "telemetry history for hvac01 in the last 5 min: $n rows" test "$n" -gt 2
check "SQLite database file exists in the backend-data volume" docker compose exec -T backend-api test -s /data/industrial-monitoring.db

info "7. REST API returns current device data"
check "GET /health/ready is Healthy" py_true "d['status'] == 'Healthy'" "$API/health/ready"
check "GET /api/overview has live power data" py_true "d['power']['panelVoltage'] is not None and d['devices']['total'] == 6" "$API/api/overview"
check "Swagger/OpenAPI document available" py_true "'/api/overview' in d['paths']" "$API/openapi/v1.json"

info "8. Prometheus scrapes the backend"
wait_until "backend-api target is up" 30 py_true "any(t['labels']['job']=='backend-api' and t['health']=='up' for t in d['data']['activeTargets'])" "$PROM/api/v1/targets"
check "industrial_device_online sums to 6" py_true "float(d['data']['result'][0]['value'][1]) == 6" "$PROM/api/v1/query?query=sum(industrial_device_online)"

info "8b. Prometheus alerting rules and Alertmanager"
check "alerting rules loaded and healthy (12 rules)" py_true \
  "sum(len(g['rules']) for g in d['data']['groups']) == 12 and all(r['health']=='ok' for g in d['data']['groups'] for r in g['rules'])" "$PROM/api/v1/rules"
check "Prometheus is connected to Alertmanager" py_true "len(d['data']['activeAlertmanagers']) == 1" "$PROM/api/v1/alertmanagers"
check "Alertmanager ready" curl -fsS --max-time 5 "$ALERTMANAGER/-/ready"
check "no platform alert firing in a healthy stack" py_true \
  "not [a for a in d['data']['alerts'] if a['state']=='firing' and a['labels'].get('layer')=='platform']" "$PROM/api/v1/alerts"
code=$(curl -s -o /dev/null -w '%{http_code}' -X POST -H 'Content-Type: application/json' -d '{"alerts":[]}' "$API/api/integrations/alertmanager")
check "webhook rejects requests without the bearer token (HTTP $code)" test "$code" = 401

info "9. Grafana is provisioned automatically"
check "Grafana healthy" py_true "d['database'] == 'ok'" "$GRAFANA/api/health"
check "Prometheus datasource works" py_true "d['status'] == 'OK'" "$GRAFANA/api/datasources/uid/prometheus/health"
check "dashboard 'industrial-overview' provisioned" py_true "any(x.get('uid') == 'industrial-overview' for x in d)" "$GRAFANA/api/search?query=Industrial"

info "10. Dashboards display real data"
empty=$(python3 - "$PROM" <<'PY'
import json, sys, urllib.request, urllib.parse
d = json.load(open("infrastructure/grafana/dashboards/industrial-overview.json"))
exprs = [t["expr"] for p in d["panels"] for t in p.get("targets", [])]
empty = [e for e in exprs if not json.load(urllib.request.urlopen(f"{sys.argv[1]}/api/v1/query?" + urllib.parse.urlencode({"query": e})))["data"]["result"]]
print(len(exprs), len(empty))
PY
)
read -r total_q empty_q <<< "$empty"
check "all $total_q Grafana panel queries return data ($empty_q empty)" test "$empty_q" -eq 0
check "React dashboard served" curl -fsS --max-time 5 "$FRONTEND/"
check "React dashboard proxies the API" py_true "d['devices']['online'] >= 1" "$FRONTEND/api/overview"

summary
