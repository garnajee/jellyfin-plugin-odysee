#!/usr/bin/env bash
# L0.1 part 1: browse the channel (as alice) and list items WITH Fields=MediaSources. Expect: no L0-CALLBACK,
# no L0-ODYSEE-HTTP towards odysee.com/$/rss or player.odycdn.com, LocationType=Remote, placeholder/empty sources.
set -euo pipefail
H="$(dirname "${BASH_SOURCE[0]}")/jf.sh"
A="$(bash "$H" aid)"
CH="$(bash "$H" u GET "/Channels?userId=$A" | jq -r '.Items[]|select(.Name=="Odysee")|.Id')"
echo "channel=$CH"
bash "$H" u GET "/Channels/$CH/Items?userId=$A" | jq -c '.Items[]|{Name,Id}'
TR="$(bash "$H" u GET "/Channels/$CH/Items?userId=$A" | jq -r '.Items[]|select(.Name=="Tendances")|.Id')"
bash "$H" u GET "/Channels/$CH/Items?userId=$A&folderId=$TR&Fields=MediaSources,Path,MediaStreams" >/tmp/l0-trending.json
jq -c '.TotalRecordCount' /tmp/l0-trending.json
jq -c '.Items[:3][]|{Name,Id,LocationType,Path,RunTimeTicks,ImageTags,MS:(.MediaSources|map({Id,Type,Protocol,Path,DP:.SupportsDirectPlay,DS:.SupportsDirectStream,TC:.SupportsTranscoding}))}' /tmp/l0-trending.json
echo "--- /Items?Ids=first&Fields=MediaSources"
FIRST="$(jq -r '.Items[0].Id' /tmp/l0-trending.json)"
bash "$H" u GET "/Items?userId=$A&ids=$FIRST&Fields=MediaSources,Path" | jq -c '.Items[]|{Id,LocationType,MS:(.MediaSources|map({Id,Type,Protocol,Path}))}'
bash "$H" u GET "/Users/$A/Items/$FIRST" | jq -c '{Id,Name,LocationType,EnableMediaSourceDisplay,CanDownload,MediaSourcesCount:(.MediaSources|length),MediaType,Type,PlayAccess}'
