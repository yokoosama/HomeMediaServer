#!/usr/bin/env bash
# Start the two update services from the generated model in an isolated project.
set -euo pipefail

root=$(cd "$(dirname "$0")/.." && pwd)
install=$(mktemp -d)
install=$(cd "$install" && pwd -P)
project="hms-updater-smoke-$$"
compose=(docker compose --project-directory "$install" --file "$install/compose.json" -p "$project")
cleanup() {
  if [ "$?" -ne 0 ]; then
    "${compose[@]}" ps --all >&2 || true
    "${compose[@]}" logs >&2 || true
  fi
  "${compose[@]}" down --volumes >/dev/null 2>&1 || true
  rm -rf "$install"
}
trap cleanup EXIT

mkdir -p "$install/.media-server-update/public" "$install/src/Monitoring" \
  "$install/media/"{movies,tvshows,anime}
cp "$root/docker-compose.yml" "$install/docker-compose.yml"
cp "$root/src/Monitoring/compose.yml" "$install/src/Monitoring/compose.yml"
UPDATER_PASSWORD='' DASHBOARD_TRUST_LAN=false docker compose --project-directory "$install" --file "$install/docker-compose.yml" \
  --env-file /dev/null config --format json |
  jq --arg worker "$1" --arg server "$2" '
    {services: {
      updater: (.services.updater | del(.build, .networks) | .image = $server | .ports = [{target: 8090, host_ip: "127.0.0.1"}]),
      "release-worker": (.services["release-worker"] | del(.build) | .image = $worker)
    }} |
    # Give the fixture its own volumes even when the real stack names them explicitly.
    .volumes = (reduce (.services[].volumes[]? | select(.type == "volume").source) as $name
      ({}; .[$name] = {}))
  ' > "$install/compose.json"

"${compose[@]}" up -d
address=$("${compose[@]}" port updater 8090)
for attempt in {1..20}; do
  password=$("${compose[@]}" exec -T updater cat /queue/updater-password 2>/dev/null || true)
  if [[ -n "$password" ]]; then
    request=$(jq -nc --arg password "$password" '{password:$password, action:"list-backups"}')
    if curl --silent --fail --max-time 2 -H 'Content-Type: application/json' \
      --data "$request" "http://$address/api/update" | jq -e '. == {backups: []}' >/dev/null; then
      break
    fi
  fi
  if [[ "$attempt" == 20 ]]; then exit 1; fi
  sleep 1
done
bad_status=$(curl --silent --max-time 2 -o /dev/null -w '%{http_code}' \
  -H 'Content-Type: application/json' --data '{"password":"incorrect","action":"update"}' "http://$address/api/update")
test "$bad_status" = 403
protected_status=$(curl --silent --max-time 2 -o /dev/null -w '%{http_code}' \
  -H 'Content-Type: application/json' --data '{"action":"backup"}' "http://$address/api/update")
test "$protected_status" = 403
for origin in '' 'http://example.invalid'; do
  rejected_status=$(curl --silent --max-time 2 -o /dev/null -w '%{http_code}' \
    -H "Origin: $origin" -H 'Content-Type: application/json' \
    --data '{"action":"update"}' "http://$address/api/update")
  test "$rejected_status" = 403
done
accepted_status=$(curl --silent --max-time 2 -o /dev/null -w '%{http_code}' \
  -H "Origin: http://$address" -H 'Sec-Fetch-Site: same-origin' -H 'Content-Type: application/json' \
  --data '{"action":"update"}' "http://$address/api/update")
test "$accepted_status" = 202

jq '.services.updater.environment.DASHBOARD_TRUST_LAN = "true"' "$install/compose.json" > "$install/trusted.json"
mv "$install/trusted.json" "$install/compose.json"
"${compose[@]}" up -d --no-deps updater
address=$("${compose[@]}" port updater 8090)
for attempt in {1..20}; do
  if curl --silent --fail --max-time 2 "http://$address/api/update" | jq -e '.trustLan == true' >/dev/null; then
    break
  fi
  if [[ "$attempt" == 20 ]]; then exit 1; fi
  sleep 1
done
origin="http://$address"
curl --silent --fail --max-time 2 -H "Origin: $origin" -H 'Content-Type: application/json' \
  --data '{"action":"list-backups"}' "$origin/api/update" | jq -e '. == {backups: []}' >/dev/null
rejected_status=$(curl --silent --max-time 2 -o /dev/null -w '%{http_code}' \
  -H 'Origin: http://example.invalid' -H 'Content-Type: application/json' \
  --data '{"action":"list-backups"}' "$origin/api/update")
test "$rejected_status" = 403
logs_status=$(curl --silent --max-time 2 -o /dev/null -w '%{http_code}' \
  -H "Origin: $origin" -H 'Content-Type: application/json' --data '{"minutes":0}' "$origin/api/logs")
test "$logs_status" = 400
test ! -f "$install/.env"
