#!/usr/bin/env bash
# Start the two update services from the default generated model in an isolated project.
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
    "${compose[@]}" exec -T release-worker ls -la /installation/.media-server-update >&2 || true
    "${compose[@]}" exec -T updater ls -la /queue >&2 || true
  fi
  "${compose[@]}" down >/dev/null 2>&1 || true
  rm -rf "$install"
}
trap cleanup EXIT

mkdir -p "$install/updater" "$install/.media-server-update/public"
cp "$root/updater/request_server.py" "$install/updater/"
UPDATER_PASSWORD='' docker compose --project-directory "$install" --file "$root/docker-compose.yml"   --env-file /dev/null config --format json |
  jq --arg image "$1" '
    {services: {
      updater: .services.updater,
      "release-worker": (.services["release-worker"] | del(.build) | .image = $image)
    }}
  ' > "$install/compose.json"

"${compose[@]}" up -d
"${compose[@]}" exec -T updater python - <<'PY'
import json
from pathlib import Path
import time
from urllib.error import HTTPError
from urllib.request import Request, urlopen

for attempt in range(20):
    try:
        password = Path("/queue/updater-password").read_text().strip()
        request = Request(
            "http://127.0.0.1:8090/api/update",
            data=json.dumps({"password": password, "action": "list-backups"}).encode(),
            headers={"Content-Type": "application/json"},
        )
        with urlopen(request, timeout=1) as response:
            assert json.load(response) == {"backups": []}
        break
    except OSError as error:
        if attempt == 19:
            if isinstance(error, HTTPError):
                print(error.read().decode())
            raise
        time.sleep(1)
PY
test ! -f "$install/.env"
