#!/usr/bin/env bash
# End-to-end failure/recovery test against the running stack (acceptance criteria 11-15).
# Every effect travels the real path: REST -> MQTT command -> simulator model -> Modbus ->
# gateway -> MQTT -> backend. Takes ~6-8 minutes. All waits are bounded.
#   ./tests/e2e/failure-and-recovery.sh            full run
#   SKIP_RESTART=1 ./tests/e2e/failure-and-recovery.sh   skip restart/persistence sections
source "$(dirname "$0")/../../scripts/lib.sh"

open_alert() { # open_alert TYPE [SEVERITY]
  py_true "any(a['alertType']=='$1' and ('${2:-}'=='' or a['severity']=='${2:-}') for a in d)" "$API/api/alerts/active"
}
no_open_alerts() { py_true "len(d) == 0" "$API/api/alerts/active"; }
prom_firing() { py_true "any(a['labels']['alertname']=='$1' and a['state']=='firing' for a in d['data']['alerts'])" "$PROM/api/v1/alerts"; }
prom_events() { # number of event log entries of TYPE for Prometheus alert NAME
  jget "$API/api/events?category=Prometheus&pageSize=500" "sum(e['eventType']=='$1' and e['message'].startswith('[$2]') for e in d['items'])"
}
alert_id() { jget "$API/api/alerts/active" "next(a['id'] for a in d if a['alertType']=='$1')"; }

info "Precondition: reset simulation and wait for a clean state"
wait_until "backend ready" 90 py_true "d['status']=='Healthy'" "$API/health/ready"
wait_until "simulator state received" 30 curl -fsS --max-time 5 "$API/api/simulation/state"
post "$API/api/simulation/reset" >/dev/null
wait_until "no open alerts" 150 no_open_alerts
wait_until "all devices online" 30 py_true "d['devices']['online'] == 6" "$API/api/overview"

# --------------------------------------------------------------------------------------------
info "11. Power failure triggers the expected incident"
check "POST /api/simulation/power-failure accepted" post "$API/api/simulation/power-failure"
wait_until "Critical MainsPowerFailure raised" 20 open_alert MainsPowerFailure Critical
wait_until "UPS switches to battery (UpsOnBattery alert)" 20 open_alert UpsOnBattery Warning
wait_until "generator starts and takes the load (power source = generator)" 30 py_true "d['power']['source'] == 'generator'" "$API/api/overview"
check "correlated 'Power supply disruption' incident is open" py_true \
  "any(i['title']=='Power supply disruption' and i['status']=='Open' and any(a['alertType']=='MainsPowerFailure' for a in i['alerts']) for i in d['items'])" "$API/api/incidents"
check "Prometheus shows mains unavailable" py_true "float(d['data']['result'][0]['value'][1]) == 0" "$PROM/api/v1/query?query=max(industrial_mains_available)"
id=$(alert_id MainsPowerFailure)
check "acknowledge MainsPowerFailure" post -H 'Content-Type: application/json' -d '{"acknowledgedBy":"e2e-test"}' "$API/api/alerts/$id/acknowledge"
check "acknowledged alert stays open (fault not falsely resolved)" py_true \
  "any(a['id']=='$id' and a['status']=='Acknowledged' and a['resolvedAt'] is None for a in d)" "$API/api/alerts/active"
check "repeated polling did not duplicate alerts (1 open MainsPowerFailure)" py_true \
  "sum(a['alertType']=='MainsPowerFailure' for a in d) == 1" "$API/api/alerts/active"

info "13a. Recovery resolves the power alerts"
post "$API/api/simulation/reset" >/dev/null
wait_until "all power alerts resolved" 60 no_open_alerts
check "MainsPowerFailure is in history with a resolution time" py_true \
  "any(a['id']=='$id' and a['resolvedAt'] and a['acknowledgedAt'] for a in d['items'])" "$API/api/alerts/history?pageSize=50"
check "incident resolved" py_true "d['items'][0]['status']=='Resolved'" "$API/api/incidents?pageSize=1"

# --------------------------------------------------------------------------------------------
info "11b. Generator start failure: UPS discharges, battery alert escalates Warning -> Critical"
post "$API/api/simulation/generator-start-failure" >/dev/null
wait_until "Critical GeneratorStartFailure raised" 30 open_alert GeneratorStartFailure Critical
wait_until "UpsBatteryLow Warning (< 30 %)" 120 open_alert UpsBatteryLow Warning
batt_id=$(alert_id UpsBatteryLow)
wait_until "UpsBatteryLow escalated to Critical (< 15 %)" 60 open_alert UpsBatteryLow Critical
check "escalation updated the same alert (no duplicate)" test "$(alert_id UpsBatteryLow)" = "$batt_id"
wait_until "Prometheus rule SiteCriticalAlertsOpen firing" 60 prom_firing SiteCriticalAlertsOpen
wait_until "Alertmanager delivered it to the backend event log (webhook)" 60 \
  py_true "any(e['eventType']=='PrometheusAlertFiring' and e['message'].startswith('[SiteCriticalAlertsOpen]') for e in d['items'])" \
  "$API/api/events?category=Prometheus&pageSize=50"
resolved_before=$(prom_events PrometheusAlertResolved SiteCriticalAlertsOpen)
resolution_logged() { (( $(prom_events PrometheusAlertResolved SiteCriticalAlertsOpen) > resolved_before )); }
post "$API/api/simulation/reset" >/dev/null
wait_until "battery recovers: UpsBatteryLow de-escalates to Warning" 60 open_alert UpsBatteryLow Warning
wait_until "all alerts resolved after recovery (hysteresis + recovery delay)" 120 no_open_alerts
wait_until "resolution delivered by Alertmanager (PrometheusAlertResolved)" 90 \
  resolution_logged

# --------------------------------------------------------------------------------------------
info "12. Communication loss triggers a stale/offline alert"
post "$API/api/simulation/device-communication-loss?deviceId=sensor01" >/dev/null
wait_until "sensor01 offline in the API" 25 py_true "d['status']=='offline' and d['metricsAreLive'] is False" "$API/api/devices/sensor01"
wait_until "Critical TelemetryMissing for sensor01" 10 open_alert TelemetryMissing Critical
check "other devices keep reporting (5 online)" py_true "d['devices']['online'] == 5" "$API/api/overview"
check "stale value series removed from backend /metrics" bash -c "! curl -fsS --max-time 5 '$API/metrics' | grep -q 'industrial_temperature_celsius{device_id=\"sensor01\"}'"
wait_until "Prometheus marks the series stale (next scrape)" 20 py_true "len(d['data']['result']) == 0" "$PROM/api/v1/query?query=industrial_temperature_celsius%7Bdevice_id%3D%22sensor01%22%7D"

info "13b. Recovery resolves the communication alert"
post "$API/api/simulation/reset" >/dev/null
wait_until "sensor01 back online" 20 py_true "d['online']" "$API/api/devices/sensor01"
wait_until "TelemetryMissing resolved" 30 no_open_alerts

if [[ "${SKIP_RESTART:-0}" != "1" ]]; then
# --------------------------------------------------------------------------------------------
info "14. Restarting services demonstrates automatic recovery"
docker compose restart mosquitto >/dev/null 2>&1
pass "MQTT broker restarted"
wait_until "backend reconnected to MQTT" 60 py_true "d['mqttConnected']" "$API/api/overview"
wait_until "telemetry flows again (6 devices online)" 60 py_true "d['devices']['online'] == 6" "$API/api/overview"
c1=$(jget "$API/api/devices/panel01" "d['messageCount']"); sleep 5
check "panel01 message count increasing after broker restart" py_true "d['messageCount'] > $c1" "$API/api/devices/panel01"
docker compose restart iot-gateway >/dev/null 2>&1
pass "IoT gateway restarted"
wait_until "gateway reported online again" 30 py_true "d['gatewayOnline'] is True" "$API/api/overview"
wait_until "all devices online after gateway restart" 30 py_true "d['devices']['online'] == 6" "$API/api/overview"
wait_until "no open alerts after recovery" 60 no_open_alerts

# --------------------------------------------------------------------------------------------
info "15. Historical data survives a normal stack restart (docker compose down / up, volumes kept)"
before_alerts=$(jget "$API/api/alerts/history?pageSize=1" "d['totalCount']")
before_events=$(jget "$API/api/events?pageSize=1" "d['totalCount']")
window_from=$(date -u -d '-20 minutes' +%Y-%m-%dT%H:%M:%SZ); window_to=$(date -u +%Y-%m-%dT%H:%M:%SZ)
before_rows=$(jget "$API/api/devices/ups01/telemetry?from=$window_from&to=$window_to&limit=2000" "d['count']")
echo "     before: $before_alerts resolved alerts, $before_events events, $before_rows ups01 rows in window"
docker compose down >/dev/null 2>&1
docker compose up -d >/dev/null 2>&1
wait_until "backend ready after restart" 120 py_true "d['status']=='Healthy'" "$API/health/ready"
wait_until "devices online after restart" 60 py_true "d['devices']['online'] == 6" "$API/api/overview"
check "alert history preserved ($before_alerts resolved alerts)" py_true "d['totalCount'] >= $before_alerts" "$API/api/alerts/history?pageSize=1"
check "event log preserved" py_true "d['totalCount'] >= $before_events" "$API/api/events?pageSize=1"
check "telemetry from before the restart still queryable ($before_rows rows)" py_true "d['count'] >= $before_rows" \
  "$API/api/devices/ups01/telemetry?from=$window_from&to=$window_to&limit=2000"
fi

summary
