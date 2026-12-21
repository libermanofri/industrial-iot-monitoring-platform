#!/usr/bin/env bash
# Guided live demo (~4 min). Press Enter between steps, or run DEMO_AUTO=1 ./scripts/demo.sh
# Keep the React dashboard (http://localhost:3100) and Grafana (http://localhost:3101) open.
source "$(dirname "$0")/lib.sh"

step() { echo; echo "${B}${Y}### $*${N}"; [[ "${DEMO_AUTO:-0}" == "1" ]] || read -rp "    press Enter to run..." _; }
status() {
  jget "$API/api/overview" "f\"  power={d['power']['source']:<11} mains={d['power']['mainsAvailable']} gen={d['power']['generatorState']:<8} battery={d['power']['upsBatteryPercentage']}% room={d['environment']['roomTemperature']}°C alerts(open/crit)={d['alerts']['open']}/{d['alerts']['critical']}\""
}
watch_for() { local s=$1; for ((i = 0; i < s; i += 5)); do status; sleep 5; done; }
alerts() { jget "$API/api/alerts/active" "'\n'.join(f\"  {a['severity']:<11} {a['alertType']:<24} {a['deviceId']:<12} {a['status']:<12} {a['description']}\" for a in d) or '  (no open alerts)'"; }

info "Dashboard: $FRONTEND   Grafana: $GRAFANA   Swagger: $API/swagger"
status

step "1/4 Power failure: mains drops, UPS on battery, generator auto-starts after ~5 s"
post "$API/api/simulation/power-failure" >/dev/null; watch_for 25; alerts

step "2/4 Reset: mains restored, alerts auto-resolve after the recovery delay"
post "$API/api/simulation/reset" >/dev/null; watch_for 15; alerts

step "3/4 HVAC failure: cooling stops, temperature crosses 30 °C (warning) and 35 °C (critical)"
post "$API/api/simulation/hvac-failure" >/dev/null; watch_for 75; alerts

step "4/4 Communication loss of sensor01 (Modbus unit stops answering) + reset"
post "$API/api/simulation/device-communication-loss?deviceId=sensor01" >/dev/null; watch_for 15; alerts
jget "$API/api/devices/sensor01" "f\"  sensor01: status={d['status']} comm='{d['communicationStatus']}' last seen {d['secondsSinceLastSeen']} s ago\""
post "$API/api/simulation/reset" >/dev/null
echo "  reset sent; temperatures recover gradually. Run ./scripts/reset-demo.sh to wait for a clean state."
