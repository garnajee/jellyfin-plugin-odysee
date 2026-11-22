#!/usr/bin/env bash
# L0.9: search a NEW term, immediately snapshot jellyfin.db (+wal) and diff hidden vs visible children.
set -euo pipefail
D="$(dirname "${BASH_SOURCE[0]}")"; H="$D/jf.sh"
MAIN=/Users/jean/Documents/projets/mon-github/jellyfin-plugin-odysee
TERM_="$1"; A="$(bash "$H" aid)"; enc="$(jq -rn --arg t "$TERM_" '$t|@uri')"
FOLDER="$(python3 -I "$D/itemid.py" MediaBrowser.Controller.Entities.Folder "odysee-search:$TERM_")"
n="$(bash "$H" u GET "/Items?userId=$A&searchTerm=$enc&IncludeItemTypes=Video&Recursive=true&Limit=24" | jq '.Items|length')"
kids="$(bash "$H" a GET "/Items?ParentId=$FOLDER" | jq -r '[.Items[].Id]|join(",")')"
vis="$(bash "$H" u GET "/Items?userId=$A&ids=$kids" | jq -r '[.Items[].Id]|join(",")')"
mkdir -p /tmp/l0-db && rm -f /tmp/l0-db/*
cp "$MAIN/docker/test/config/data/data/jellyfin.db" /tmp/l0-db/ ; cp "$MAIN/docker/test/config/data/data/jellyfin.db-wal" /tmp/l0-db/ 2>/dev/null || true
echo "search call1=$n"
python3 -I "$D/l09-dbdiff.py" /tmp/l0-db/jellyfin.db "$FOLDER" "$vis"
