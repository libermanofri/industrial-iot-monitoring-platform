#!/usr/bin/env bash
# Guided live demo in the Haifa facility (~4 min). Press Enter between steps, or run DEMO_AUTO=1 ./scripts/demo.sh
# Keep the dashboard open next to it: every step shows that the other two sites stay unaffected.
source "$(dirname "$0")/lib.sh"
SITE=site02
S="/api/sites/$SITE"
login admin

step() { echo; echo "${B}${Y}### $*${N}"; [[ "${DEMO_AUTO:-0}" == "1" ]] || read -rp "    press Enter to run..." _; }
fleet() { jget /api/fleet/overview "'   '.join(f\"{s['siteId']}={s['health']} ({s['powerSource']}, battery {s['upsBatteryPercentage']}%, {s['openAlerts']} alerts)\" for s in d['sites'])"; }
watch_for() { local s=$1; for ((i = 0; i < s; i += 5)); do fleet; sleep 5; done; }
alerts() { jget "$S/alerts/active" "'\n'.join(f\"  {a['severity']:<11} {a['alertType']:<24} {a['deviceId']:<12} {a['status']:<12} {a['description']}\" for a in d) or '  (no open alerts)'"; }
trigger() { post "$S/simulation/$1" | evaluate "f\"  command {d['commandId'][:8]} sent to {d['siteId']}\""; }

info "Dashboard: $BASE   Grafana: $GRAFANA   Logins: ./scripts/show-credentials.sh"
fleet

step "1/5 Generator start failure in Haifa: mains drops, the generator fails, the UPS keeps discharging"
trigger generator-start-failure; watch_for 25; alerts

step "2/5 Reset Haifa only: alerts resolve after the recovery delay"
trigger reset; watch_for 20; alerts

step "3/5 Broken sensor: an impossible reading is flagged, the last good value is kept"
trigger "sensor-out-of-range?deviceId=sensor01"; sleep 6; alerts
jget "$S/devices/sensor01" "f\"  last good value {d['metrics']['temperature']} °C, rejected {d['quality']['temperature']['rejectedValue']} ({d['quality']['temperature']['reason']})\""

step "4/5 Duplicate telemetry: every sample is sent twice but stored once"
trigger "duplicate-telemetry?deviceId=ups01"; sleep 10
jget "$S/telemetry-health" "f\"  duplicates ignored for ups01: {next(x for x in d['devices'] if x['deviceId']=='ups01')['counters']['duplicates']}\""
jget "$S/devices/ups01/telemetry?minutes=1" "f\"  stored samples: {d['count']}, distinct sequences: {len({(p['sessionId'], p['sequence']) for p in d['points']})}\""

step "5/5 Audit trail of this demo, then reset"
jget "/api/audit?siteId=$SITE&pageSize=8" "'\n'.join(f\"  {a['timestamp'][11:19]} {a['userName']:<8} {a['action']:<18} {a['outcome']:<10} {a['resource']}\" for a in d['items'])"
trigger reset
echo "  Run ./scripts/reset-demo.sh to wait for a clean state in all sites."
