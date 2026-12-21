#!/usr/bin/env bash
# Reset the simulation to normal operation and wait until every alert has resolved.
# History (telemetry, alerts, incidents, events) is preserved.
# To wipe ALL data instead: docker compose down -v && docker compose up -d
source "$(dirname "$0")/lib.sh"
info "Sending reset command"
post "$API/api/simulation/reset"; echo
wait_until "all alerts resolved" 150 py_true "len(d) == 0" "$API/api/alerts/active" || true
jget "$API/api/overview" "f\"devices online: {d['devices']['online']}/{d['devices']['total']} | power: {d['power']['source']} | battery: {d['power']['upsBatteryPercentage']} % | room: {d['environment']['roomTemperature']} °C | open alerts: {d['alerts']['open']}\""
