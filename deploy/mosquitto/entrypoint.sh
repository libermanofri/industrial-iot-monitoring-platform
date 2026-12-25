#!/bin/sh
# Build the hashed password file from the generated accounts, then start the broker.
# Runs as root only to read the credentials; Mosquitto itself drops to its own user.
set -eu
SOURCE=/run/credentials
RUNTIME=/mosquitto/runtime
mkdir -p "$RUNTIME"
rm -f "$RUNTIME"/*
cp "$SOURCE/accounts" "$RUNTIME/passwd"
chmod 0600 "$RUNTIME/passwd"
mosquitto_passwd -U "$RUNTIME/passwd"   # hashes the plain entries in place
cp "$SOURCE/acl" "$SOURCE/server.crt" "$SOURCE/server.key" "$RUNTIME/"
chmod 0600 "$RUNTIME"/*
chown -R mosquitto:mosquitto "$RUNTIME" /mosquitto/data
chmod 0700 "$RUNTIME"
exec /docker-entrypoint.sh mosquitto -c /mosquitto/config/mosquitto.conf
