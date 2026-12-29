#!/usr/bin/env bash
# Exercise the packaged entry point, using Compose to render the real model and
# intercepting commands that would start or change containers.
set -euo pipefail

root=$(cd "$(dirname "$0")/.." && pwd)
launcher=$1
work=$(mktemp -d)
trap 'rm -rf "$work"' EXIT
export REAL_DOCKER
REAL_DOCKER=$(command -v docker)
export DOCKER_CALLS="$work/calls"
mkdir -p "$work/project/dashboard" "$work/bin"
cp "$root/docker-compose.yml" "$root/.env.example" "$work/project/"
cp "$root/dashboard/"{index.html.template,default.conf} "$work/project/dashboard/"
printf '{"tag":"v1.2.3","commit":"example","repository":"example/media"}\n' > "$work/project/release-version.json"

cat > "$work/bin/docker" <<'STUB'
#!/usr/bin/env bash
set -euo pipefail
printf '%s\n' "$*" >> "$DOCKER_CALLS"
case "$*" in
  'info --format {{.OSType}}') echo linux ;;
  'compose version') echo 'Docker Compose test' ;;
  'compose config --format json'|'compose --profile setup config --format json')
    exec "$REAL_DOCKER" "$@" ;;
  'compose logs --no-color qbittorrent') echo 'temporary password is provided for this session: fixture-password' ;;
  'compose run --rm --no-deps -T setup')
    test "${QBITTORRENT_INITIAL_PASSWORD:-}" = fixture-password ;;
  *' /setup.py setup-jellyfin-enhanced') exit 10 ;;
  'compose restart jellyfin'|*' /setup.py configure-jellyfin-enhanced') ;;
  'compose up -d --no-deps byparr') exit 1 ;;
  'compose up -d --wait --wait-timeout 180 '*)
    test "${FAIL_CORE:-0}" = 0 ;;
  'compose ps --all'|'compose ps --status running -q dashboard'|'compose up '*|'compose exec -T jellyfin '*) ;;
  'compose port dashboard 80') echo '127.0.0.1:19080' ;;
  'compose ps --status running -q jellyfin') echo jellyfin-container ;;
  *' /setup.py export-jellyfin') echo '{"branding":{},"user":{},"libraries":[],"server":{},"css":"body {}"}' ;;
  *' /setup.py backup-jellyfin') echo /config/data/data/backups/jellyfin-backup-20260101000000.zip ;;
  'compose cp jellyfin:/config/data/data/backups/'*) printf backup > "$4" ;;
  'compose cp '*|*' /setup.py restore-jellyfin jellyfin-backup-20260101000000.zip') ;;
  'logs --since '*)
    printf 'Restored Jellyfin system from archive\nMain: Startup complete\n' ;;
  *) echo "Unexpected Docker arguments: $*" >&2; exit 99 ;;
esac
STUB
chmod +x "$work/bin/docker"
export PATH="$work/bin:$PATH"

cd "$work/project"
# Keep the LAN settings deterministic and exercise a path containing a space.
export JELLYFIN_BIND_IP=127.0.0.1
export MEDIA_ROOT='./my library'
export JELLYFIN_PORT=18096
"$launcher" start
for dir in movies anime tvshows torrents; do
  test -d "my library/$dir"
done
test "$(grep '^PUID=' .env)" = "PUID=$(id -u)"
test "$(grep '^PGID=' .env)" = "PGID=$(id -g)"
grep -Eq '^QBITTORRENT_PASSWORD=[[:xdigit:]]{36}$' .env
grep -Eq '^JELLYFIN_ADMIN_PASSWORD=[[:xdigit:]]{36}$' .env
grep -Fq '"tag":"v1.2.3"' .media-server-update/public/version.json
grep -Fq 'compose restart jellyfin' "$DOCKER_CALLS"
grep -Fq 'compose run --rm --no-deps -T setup python -u /setup.py configure-jellyfin-enhanced' "$DOCKER_CALLS"
if grep -Eq '^compose up .* (setup|updater)( |$)' "$DOCKER_CALLS"; then
  echo 'Launcher started a profiled service as part of the core stack' >&2
  exit 1
fi

cp .env "$work/original.env"
DASHBOARD_PORT=0 "$launcher" start --unattended > "$work/unattended"
grep -Fq 'Dashboard: http://127.0.0.1:19080/' "$work/unattended"
cmp .env "$work/original.env"
"$launcher" export-jellyfin
test "$(cat config/jellyfin/custom.css)" = 'body {}'
"$launcher" backup-jellyfin
test "$(cat .jellyfin-backups/jellyfin-backup-20260101000000.zip)" = backup
"$launcher" restore-jellyfin jellyfin-backup-20260101000000.zip
if "$launcher" restore-jellyfin ../jellyfin-backup-20260101000000.zip; then
  echo 'Launcher accepted an invalid restore filename' >&2
  exit 1
fi
if FAIL_CORE=1 "$launcher" start; then
  echo 'Launcher reported success after a core Compose failure' >&2
  exit 1
fi
grep -Fxq 'compose ps --all' "$DOCKER_CALLS"
