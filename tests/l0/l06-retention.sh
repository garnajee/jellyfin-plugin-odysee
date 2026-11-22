#!/usr/bin/env bash
# L0.6: real purge path (ChannelManager deadIds) then recreation under the parentless "retention:<n>" folder.
#   l06-retention.sh state ITEM               item parent, user data (alice), Resume membership, registry
#   l06-retention.sh exclude CLAIM ITEM       exclude claim from Trending, bump DataVersion, list Trending as alice
#   l06-retention.sh include ITEM             clear exclusion, bump DataVersion, list Trending as alice
set -euo pipefail
D="$(dirname "${BASH_SOURCE[0]}")"; H="$D/jf.sh"
A="$(bash "$H" aid)"
RET="$(python3 -I "$D/itemid.py" MediaBrowser.Controller.Entities.Folder odysee-retention)"
state() {
  local item="$1"
  echo "retention folder id=$RET"
  bash "$H" a GET "/Items?ids=$item&Fields=ParentId,DateCreated,ProviderIds,ExternalUrls" | jq -c '.Items[]|{Id,ParentId,DateCreated,Name:(.Name[:30])}' || true
  bash "$H" a GET "/Items?ids=$item" | jq -c '"in DB: \(.Items|length)"'
  bash "$H" u GET "/UserItems/$item/UserData?userId=$A" | jq -c '{PlaybackPositionTicks,Played,IsFavorite}' 2>/dev/null || echo "userdata: (none)"
  bash "$H" u GET "/UserItems/Resume?userId=$A" | jq -c "\"in Resume: \"+([.Items[].Id]|index(\"$item\")|tostring)"
  bash "$H" a GET /Odysee/L0/State; echo
}
listtrending() {
  local ch tr
  ch="$(bash "$H" u GET "/Channels?userId=$A" | jq -r '.Items[]|select(.Name=="Odysee")|.Id')"
  tr="$(bash "$H" u GET "/Channels/$ch/Items?userId=$A" | jq -r '.Items[]|select(.Name=="Tendances")|.Id')"
  bash "$H" u GET "/Channels/$ch/Items?userId=$A&folderId=$tr" | jq -c '"trending items: \(.TotalRecordCount)"'
}
case "$1" in
  state) state "$2" ;;
  exclude)
    bash "$D/setconf.sh" ".L0ExcludeClaimIds=\"$2\" | .L0DataVersionBump += 1" >/dev/null
    listtrending; state "$3" ;;
  include)
    bash "$D/setconf.sh" '.L0ExcludeClaimIds="" | .L0DataVersionBump += 1' >/dev/null
    listtrending; state "$2" ;;
esac
