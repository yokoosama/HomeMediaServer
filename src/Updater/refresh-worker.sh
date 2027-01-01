#!/bin/sh
set -eu

cd /installation
project=${MEDIA_COMPOSE_PROJECT:?}
queue=.media-server-update
mkdir -p "$queue"

version_key() {
    sha256sum release-version.json | cut -d ' ' -f 1
}

settled() {
    test -f release-version.json &&
        test -f "$queue/public/version.json" &&
        test ! -e "$queue/request" &&
        test ! -d .media-server-release/transaction &&
        test "$(sed -n 's/.*"tag":[[:space:]]*"\([^"]*\)".*/\1/p' release-version.json)" = \
            "$(sed -n 's/.*"tag":[[:space:]]*"\([^"]*\)".*/\1/p' "$queue/public/version.json")"
}

compose() {
    if test -f .env; then
        set -- --env-file .env "$@"
    fi
    if test -f .env.example; then
        set -- --env-file .env.example "$@"
    fi
    docker compose --project-name "$project" "$@"
}

refresh() (
    revision=$1
    worker=$(compose ps -q release-worker) || exit 1
    test -n "$worker" || exit 1
    running=$(docker inspect --format '{{.Image}}' "$worker") || exit 1
    image=$(compose config --images release-worker) || exit 1
    test -n "$image" || exit 1
    if test "$image" = "$project-release-worker"; then
        compose build release-worker || exit 1
    elif ! docker image inspect "$image" >/dev/null 2>&1; then
        compose pull release-worker || exit 1
    fi
    desired=$(docker image inspect --format '{{.Id}}' "$image") || exit 1
    if test "$running" != "$desired"; then
        exec 9>.media-server-start.lock
        flock -n 9 || exit 1
        settled && test "$(version_key)" = "$revision" || exit 1
        host_root=$(docker inspect --format '{{range .Mounts}}{{if eq .Destination "/installation"}}{{json .Source}}{{end}}{{end}}' "$worker") || exit 1
        host_socket=$(docker inspect --format '{{range .Mounts}}{{if eq .Destination "/var/run/docker.sock"}}{{json .Source}}{{end}}{{end}}' "$worker") || exit 1
        test -n "$host_root" && test -n "$host_socket" || exit 1

        # The Docker daemon resolves these two paths on the host. Compose would
        # otherwise reuse paths inside this container for the replacement worker.
        override=$(mktemp)
        trap 'rm -f "$override"' EXIT
        printf '{"services":{"release-worker":{"volumes":[{"type":"bind","source":%s,"target":"/installation","bind":{"create_host_path":false}},{"type":"bind","source":%s,"target":"/var/run/docker.sock","bind":{"create_host_path":false}}]}}}\n' \
            "$host_root" "$host_socket" | sed 's/\$/$$/g' > "$override"
        compose -f docker-compose.yml -f "$override" up -d --no-deps --no-build release-worker || exit 1
    fi
)

retire_monitoring() (
    revision=$1
    exec 9>.media-server-start.lock
    flock -n 9 || exit 1
    settled && test "$(version_key)" = "$revision" || exit 1
    configured=$(compose --profile '*' config --services) || exit 1
    for service in grafana loki alloy; do
        if printf '%s\n' "$configured" | grep -Fxq "$service"; then
            continue
        fi
        containers=$(docker ps -aq --filter "label=com.docker.compose.project=$project" \
            --filter "label=com.docker.compose.service=$service") || exit 1
        for container in $containers; do
            docker rm -f "$container" || exit 1
        done
    done
)

while :; do
    if settled; then
        revision=$(version_key)
        if test "$revision" != "$(cat "$queue/worker-image-release" 2>/dev/null || true)"; then
            if ! retire_monitoring "$revision" || ! refresh "$revision"; then
                printf '%s\n' '{"operation":"worker.refresh","status":"retrying","loglevel":"warning","message":"Could not finish post-release maintenance; retrying in 30 seconds."}' >&2
                sleep 30
                continue
            fi
            if ! compose exec -T release-worker dotnet /app/HomeMediaServer.Updater.dll --configure-if-needed; then
                printf '%s\n' '{"operation":"setup.auto","status":"failed","loglevel":"error","message":"Automatic setup did not complete. Check the setup and worker-refresh logs."}' >&2
            fi
            printf '%s\n' "$revision" > "$queue/.worker-image-release.tmp"
            mv "$queue/.worker-image-release.tmp" "$queue/worker-image-release"
        fi
    fi
    sleep 5
done
