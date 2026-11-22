#!/usr/bin/env bash
# L0.10: bind Kestrel to ONE interface (the container eth0 address), restart, and check that the relay reaches the
# plugin's loopback point. Usage: l10-bind.sh '["172.25.0.2"]'   (restore: l10-bind.sh '["::"]')
set -euo pipefail
D="$(dirname "${BASH_SOURCE[0]}")"; H="$D/jf.sh"
MAIN=/Users/jean/Documents/projets/mon-github/jellyfin-plugin-odysee
cur="$(bash "$H" a GET /System/Configuration/network)"
bash "$H" a POST /System/Configuration/network "$(jq -c ".LocalNetworkAddresses=$1" <<<"$cur")"
bash "$H" a GET /System/Configuration/network | jq -c '{LocalNetworkAddresses}'
"$MAIN/scripts/test-env.sh" down >/dev/null 2>&1
"$MAIN/scripts/test-env.sh" up | tail -1
bash "$H" log "Kestrel is listening" "$(bash "$H" now | cut -c1-16)" | tail -2 | cut -c1-200
