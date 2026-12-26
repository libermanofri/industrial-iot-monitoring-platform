#!/usr/bin/env bash
# Print the generated demo logins of the running stack. They exist only in its credentials volume.
source "$(dirname "$0")/lib.sh"
echo "Dashboard  $BASE"
for user in admin operator viewer; do
  printf '  %-9s %s\n' "$user" "$(compose exec -T backend-api cat "/run/credentials/user_${user}_password")"
done
echo "Grafana    $GRAFANA"
printf '  %-9s %s\n' admin "$(compose exec -T grafana cat /run/credentials/admin_password)"
