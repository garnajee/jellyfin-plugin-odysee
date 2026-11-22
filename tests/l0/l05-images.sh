#!/usr/bin/env bash
# L0.5: list "Récents" (new items -> creation refresh queued), wait, then show which providers ran (Debug logs of
# MediaBrowser.Providers), whether ImageTags are set, and fetch one image through /Items/{id}/Images/Primary.
set -euo pipefail
H="$(dirname "${BASH_SOURCE[0]}")/jf.sh"
A="$(bash "$H" aid)"
SINCE="$(bash "$H" now)"
CH="$(bash "$H" u GET "/Channels?userId=$A" | jq -r '.Items[]|select(.Name=="Odysee")|.Id')"
RC="$(bash "$H" u GET "/Channels/$CH/Items?userId=$A" | jq -r '.Items[]|select(.Name=="Récents")|.Id')"
bash "$H" u GET "/Channels/$CH/Items?userId=$A&folderId=$RC" >/tmp/l0-recent.json
echo "recent items: $(jq '.TotalRecordCount' /tmp/l0-recent.json)"
sleep 25
bash "$H" u GET "/Channels/$CH/Items?userId=$A&folderId=$RC" | jq -c '[.Items[]|(.ImageTags.Primary!=null)]|group_by(.)|map({hasPrimary:.[0],n:length})'
FIRST="$(jq -r '.Items[0].Id' /tmp/l0-recent.json)"
curl -s -o /tmp/l0-img.bin -w 'image GET -> %{http_code} %{content_type} %{size_download} bytes\n' "http://127.0.0.1:8096/Items/$FIRST/Images/Primary"
echo "--- providers that ran since $SINCE (Debug MediaBrowser.Providers):"
bash "$H" log "MediaBrowser.Providers|ProviderManager|MetadataService" "$SINCE" | sed -E 's/^\[[^]]*\] \[[A-Z]+\] \[[0-9]+\] //' \
  | sed -E 's/[0-9a-f]{32}|[0-9a-f-]{36}/<id>/g; s/for "[^"]*"/for <item>/g; s/"[^"]*" \(/<name> (/g' | sort | uniq -c | sort -rn | head -40
echo "--- outbound hosts other than Odysee (TMDb/OMDb/etc.) since $SINCE:"
bash "$H" log "themoviedb|omdbapi|musicbrainz|theaudiodb|tmdb|Tmdb|Omdb" "$SINCE" | cut -c1-200 | head -10
