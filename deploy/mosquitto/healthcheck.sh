#!/bin/sh
# Healthy means: a client can complete a verified TLS handshake, authenticate and read a topic.
exec mosquitto_sub -h localhost -p 8883 --cafile /run/credentials/ca.crt \
  -u healthcheck -P "$(cat /run/credentials/healthcheck_password)" \
  -t '$SYS/broker/uptime' -C 1 -W 3 >/dev/null
