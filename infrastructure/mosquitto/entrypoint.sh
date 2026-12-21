#!/bin/sh
# Build the Mosquitto password file from the generated secrets, then start the broker.
set -eu
RUNTIME=/mosquitto/runtime
mkdir -p "$RUNTIME"
rm -f "$RUNTIME/passwd"
touch "$RUNTIME/passwd"
for user in gateway backend simulator monitor; do
  mosquitto_passwd -b "$RUNTIME/passwd" "$user" "$(cat /run/local-secrets/mqtt_${user}_password)"
done
cp /mosquitto/config/acl "$RUNTIME/acl"
chown -R mosquitto:mosquitto "$RUNTIME" /mosquitto/data
chmod 0700 "$RUNTIME"
chmod 0600 "$RUNTIME/passwd" "$RUNTIME/acl"
exec /docker-entrypoint.sh mosquitto -c /mosquitto/config/mosquitto.conf
