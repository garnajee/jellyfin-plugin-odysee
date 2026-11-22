#!/usr/bin/env bash
# L0.9 part 2: the provider returns 20 ids on the first call, yet /Items shows fewer. Which items are missing and
# what distinguishes them? Usage: l09-visibility.sh TERM. Folder id = GetNewItemId("odysee-search:"+term, Folder).
set -euo pipefail
D="$(dirname "${BASH_SOURCE[0]}")"; H="$D/jf.sh"
TERM_="$1"; A="$(bash "$H" aid)"
enc="$(jq -rn --arg t "$TERM_" '$t|@uri')"
FOLDER="$(python3 -I "$D/itemid.py" MediaBrowser.Controller.Entities.Folder "odysee-search:$TERM_")"
c1="$(bash "$H" u GET "/Items?userId=$A&searchTerm=$enc&IncludeItemTypes=Video&Recursive=true&Limit=24" | jq '.Items|length')"
echo "search call 1 -> $c1 items; folder=$FOLDER"
for i in 0 1 2 3 4 5 6 7; do
  kids="$(bash "$H" a GET "/Items?ParentId=$FOLDER&Fields=DateLastRefreshed,DateCreated,ProviderIds" )"
  n="$(jq '.Items|length' <<<"$kids")"
  ids="$(jq -r '[.Items[].Id]|join(",")' <<<"$kids")"
  byid="$(bash "$H" u GET "/Items?userId=$A&ids=$ids" | jq '.Items|length')"
  adminids="$(bash "$H" a GET "/Items?ids=$ids" | jq '.Items|length')"
  aliceparent="$(bash "$H" u GET "/Items?userId=$A&ParentId=$FOLDER" | jq '.Items|length')"
  firsthidden="$(comm -23 <(jq -r '.Items[].Id' <<<"$kids" | sort) <(bash "$H" u GET "/Items?userId=$A&ids=$ids" | jq -r '.Items[].Id' | sort) | head -1)"
  [[ -n "$firsthidden" && $i -eq 0 ]] && bash "$H" a GET "/Items?ids=$firsthidden&Fields=DateLastRefreshed,OfficialRating,Tags,ParentId,ChannelId,DateCreated,Path,LocationType" | jq -c '.Items[0]|{Id,Name:(.Name[:30]),DateLastRefreshed:.DateLastRefreshed,OfficialRating,ChannelId,ParentId,LocationType,IsFolder,Type,MediaType}' && bash "$H" u GET "/Users/$A/Items/$firsthidden" | jq -c '{Id,Name:(.Name[:30])}' 2>&1 | head -c 200; echo
  echo "   admin(API key) ids=$adminids alice ParentId=$aliceparent"
  byidvideo="$(bash "$H" u GET "/Items?userId=$A&ids=$ids&IncludeItemTypes=Video&Recursive=true" | jq '.Items|length')"
  srch="$(bash "$H" u GET "/Items?userId=$A&searchTerm=$enc&IncludeItemTypes=Video&Recursive=true&Limit=24" | jq '.Items|length')"
  imgs="$(bash "$H" u GET "/Items?userId=$A&ids=$ids&Fields=DateLastRefreshed" | jq -c '[.Items[]|(.ImageTags.Primary!=null)]|group_by(.)|map({img:.[0],n:length})')"
  echo "t+$((i*3))s children(admin,ParentId)=$n alice ids=$byid ids+Video+Recursive=$byidvideo search=$srch images=$imgs"
  sleep 3
done
