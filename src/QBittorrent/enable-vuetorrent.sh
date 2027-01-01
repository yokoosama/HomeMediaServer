#!/bin/bash
set -euo pipefail

config=/config/qBittorrent/qBittorrent.conf
# Keep the active assets in the volume so the previous release can still serve them on rollback.
ui="/config/hms-vuetorrent-${DOCKER_MODS##*:}"
if [[ ! -s "$ui/public/index.html" ]]; then
    test -s /vuetorrent/public/index.html
    assets=$(mktemp -d "$ui.XXXXXX")
    trap 'rm -rf -- "$assets"' EXIT
    cp -R /vuetorrent/. "$assets/"
    chmod 755 "$assets"
    mv -T "$assets" "$ui"
    trap - EXIT
fi

updated=$(mktemp "$config.XXXXXX")
trap 'rm -f -- "$updated"' EXIT
awk -v ui="$ui" '
    function print_settings() {
        print "AlternativeUIEnabled=true"
        print "RootFolder=" ui
    }
    /^\[/ {
        preferences = ($0 == "[Preferences]")
        webui = ($0 == "[WebUI]")
        if (webui) {
            print
            print_settings()
            found = 1
            next
        }
    }
    preferences && /^WebUI\\(AlternativeUIEnabled|RootFolder)=/ { next }
    webui && /^(AlternativeUIEnabled|RootFolder)=/ { next }
    { print }
    END {
        if (!found) {
            print ""
            print "[WebUI]"
            print_settings()
        }
    }
' "$config" > "$updated"

if ! cmp -s "$config" "$updated"; then
    chown abc:abc "$updated"
    mv -f "$updated" "$config"
fi
