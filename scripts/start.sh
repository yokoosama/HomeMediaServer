#!/usr/bin/env bash
set -euo pipefail

pause_seconds=5
if [[ $# -ne 0 ]]; then
    if [[ $# -ne 2 || $1 != --pause-seconds || ! $2 =~ ^([0-9]|[1-5][0-9]|60)$ ]]; then
        printf 'Usage: %s [--pause-seconds 0-60]\n' "${0##*/}" >&2
        exit 2
    fi
    pause_seconds=$2
fi

cd -- "$(dirname -- "${BASH_SOURCE[0]}")/.."
compose=(docker compose --parallel 1 --env-file .env.example)
if [[ -f .env ]]; then
    compose+=(--env-file .env)
fi

if ! services=$("${compose[@]}" config --services); then
    printf 'Docker Compose could not read the installation configuration.\n' >&2
    exit 1
fi

service_order=(updater dashboard release-worker qbittorrent flaresolverr prowlarr radarr sonarr bazarr jellyfin jellyseerr)
startup_order=()
for service in "${service_order[@]}"; do
    if grep -Fxq -- "$service" <<< "$services"; then
        startup_order+=("$service")
    fi
done
while IFS= read -r service; do
    case "$service" in
        ''|setup|byparr|worker-refresh) continue ;;
    esac
    if ! printf '%s\n' "${service_order[@]}" | grep -Fxq -- "$service"; then
        startup_order+=("$service")
    fi
done <<< "$services"
if grep -Fxq -- byparr <<< "$services"; then
    startup_order+=(byparr)
fi

for index in "${!startup_order[@]}"; do
    service=${startup_order[index]}
    if (( index > 0 && pause_seconds > 0 )); then
        sleep "$pause_seconds"
    fi
    printf 'Starting %s\n' "$service"
    start_args=(up -d)
    case "$service" in
        byparr) ;;
        jellyseerr) start_args+=(--wait --wait-timeout 300) ;;
        *) start_args+=(--wait --wait-timeout 180) ;;
    esac
    if ! "${compose[@]}" "${start_args[@]}" "$service"; then
        if [[ $service == jellyseerr ]]; then
            printf 'Seerr did not report readiness. Setup will continue with the other services.\n' >&2
        else
            printf 'Could not start %s. See Docker Compose output above.\n' "$service" >&2
            exit 1
        fi
    fi
done

printf 'Configuring HomeMediaServer\n'
setup_status=0
"${compose[@]}" exec -T release-worker dotnet /app/HomeMediaServer.Updater.dll --configure || setup_status=$?
refresh_status=0
"${compose[@]}" up -d worker-refresh || refresh_status=$?
if (( setup_status != 0 )); then
    printf 'Automatic setup failed. See the output above.\n' >&2
    exit "$setup_status"
fi
if (( refresh_status != 0 )); then
    printf 'Could not start worker-refresh. See Docker Compose output above.\n' >&2
    exit "$refresh_status"
fi
