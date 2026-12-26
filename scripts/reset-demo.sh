#!/usr/bin/env bash
# Reset the simulation of every site to normal operation and wait until all alerts have resolved.
# History (telemetry, alerts, incidents, events) is preserved.
# To wipe ALL version 2 data instead: docker compose down -v && docker compose up -d
source "$(dirname "$0")/lib.sh"
login admin
for site in $(jget /api/sites "' '.join(s['siteId'] for s in d)"); do
  info "Resetting $site"
  post "/api/sites/$site/simulation/reset" > /dev/null
done
wait_until "all alerts resolved" 150 py_true "d['totals']['openAlerts'] == 0" /api/fleet/overview
jget /api/fleet/overview "'\n'.join(f\"  {s['siteId']} {s['health']:<9} devices {s['devices']['online']}/{s['devices']['total']}  power {s['powerSource']}  battery {s['upsBatteryPercentage']} %  room {s['roomTemperature']} °C\" for s in d['sites'])"
summary
