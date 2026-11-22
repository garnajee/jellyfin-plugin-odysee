#!/usr/bin/env bash
# L0.9: why is the first search call (almost) empty? Usage: l09-search.sh TERM [MAXTIME]
#  - one /Items?searchTerm= call as alice (like jellyfin-web's "Videos" row), optionally aborted by the client
#    after MAXTIME seconds (curl --max-time), then a second identical call; prints counts and the L0-SEARCH log.
set -euo pipefail
H="$(dirname "${BASH_SOURCE[0]}")/jf.sh"
TERM_="$1"; MAXT="${2:-}"
A="$(bash "$H" aid)"; TOK="$(bash "$H" atok)"
SINCE="$(bash "$H" now)"
Q="/Items?userId=$A&searchTerm=$(jq -rn --arg t "$TERM_" '$t|@uri')&IncludeItemTypes=Video&Recursive=true&Limit=24&Fields=PrimaryImageAspectRatio&EnableTotalRecordCount=false"
AUTH="Authorization: MediaBrowser Client=\"l0-test\", Device=\"l0\", DeviceId=\"alice-dev\", Version=\"1\", Token=\"$TOK\""
call() { rm -f /tmp/l0-search-body.json; curl -sS ${1:+--max-time $1} -H "$AUTH" -o /tmp/l0-search-body.json -w '%{http_code} %{time_total}s' "http://127.0.0.1:8096$Q" || echo " curl aborted (client gave up)"; }
body() { jq -c '[(.Items|length), (.Items|map(select(.ChannelId!=null))|length)]' /tmp/l0-search-body.json 2>/dev/null || echo -; }
r1="$(call "$MAXT")"; echo "call 1: $r1 [items, channelItems]=$(body)"
sleep 1
r2="$(call)"; echo "call 2: $r2 [items, channelItems]=$(body)"
echo "--- log since $SINCE"
bash "$H" log "L0-SEARCH|Provider .* returned|Search provider|L0-ODYSEE-HTTP|L0-CHANNEL folder" "$SINCE" | sed -E 's/^\[([^]]*)\] \[[A-Z]+\] \[[0-9]+\] [A-Za-z0-9.]+: /\1 /' | cut -c1-230
