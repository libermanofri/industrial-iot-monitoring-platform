#!/bin/sh
# Subscribe with the read-only diagnostic account over verified TLS.
# Usage: docker compose run --rm mqtt-monitor [TOPIC] [extra mosquitto_sub options]
topic="${1:-industrial/#}"
[ $# -gt 0 ] && shift
exec mosquitto_sub -h mosquitto -p 8883 --cafile /run/credentials/ca.crt \
  -u monitor -P "$(cat /run/credentials/mqtt_password)" -v -t "$topic" "$@"
