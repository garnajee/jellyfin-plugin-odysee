#!/usr/bin/env bash
# L0.3: IAuthorizationService + DefaultPolicy called from the stream filter.
#   l03-authz.sh setup               create user bob (random password in /tmp/l0-bob.env, 0600) and log in
#   l03-authz.sh probe ITEM LABEL    one static Range request with bob's ApiKey + one with the admin API key
#   l03-authz.sh schedule-off        bob: parental access schedule that EXCLUDES the current hour
#   l03-authz.sh schedule-clear      bob: no schedule
#   l03-authz.sh remote-off          bob: EnableRemoteAccess=false
#   l03-authz.sh remote-on           bob: EnableRemoteAccess=true
#   l03-authz.sh lan SUBNETS         network LocalNetworkSubnets (JSON array, e.g. '["10.99.0.0/24"]' or '[]')
set -euo pipefail
H="$(dirname "${BASH_SOURCE[0]}")/jf.sh"
JF=http://127.0.0.1:8096
BOB_ENV=/tmp/l0-bob.env
bobtok() { sed -n 's/^BOB_TOKEN=//p' "$BOB_ENV"; }
bobid() { sed -n 's/^BOB_ID=//p' "$BOB_ENV"; }
policy() { bash "$H" a GET "/Users/$(bobid)" | jq -c '.Policy'; }
setpolicy() { local p; p="$(policy | jq -c "$1")"; bash "$H" a POST "/Users/$(bobid)/Policy" "$p"; bash "$H" a GET "/Users/$(bobid)" | jq -c '.Policy|{EnableRemoteAccess,AccessSchedules}'; }
case "$1" in
  setup)
    pw="$(openssl rand -hex 16)"
    bash "$H" a POST /Users/New "$(jq -nc --arg p "$pw" '{Name:"bob",Password:$p}')" | jq -c '{Id,Name}'
    r="$(curl -sS -X POST -H 'Authorization: MediaBrowser Client="l0-test", Device="l0", DeviceId="bob-dev", Version="1"' -H 'Content-Type: application/json' \
       -d "$(jq -nc --arg p "$pw" '{Username:"bob",Pw:$p}')" "$JF/Users/AuthenticateByName")"
    ( umask 077; printf 'BOB_TOKEN=%s\nBOB_ID=%s\n' "$(jq -r .AccessToken <<<"$r")" "$(jq -r .User.Id <<<"$r")" >"$BOB_ENV" )
    echo "bob id=$(bobid) (token cached, not shown)" ;;
  probe)
    ITEM="$2"; LABEL="$3"
    code="$(curl -s -o /dev/null -H 'Range: bytes=0-1023' -w '%{http_code}' "$JF/Videos/$ITEM/stream.mp4?Static=true&mediaSourceId=$ITEM&ApiKey=$(bobtok)")"
    echo "[$LABEL] bob static Range -> $code"
    code="$(curl -s -o /dev/null -w '%{http_code}' -H "Authorization: MediaBrowser Client=\"l0-test\", Device=\"l0\", DeviceId=\"bob-dev\", Version=\"1\", Token=\"$(bobtok)\"" "$JF/Users/$(bobid)/Items?limit=1")"
    echo "[$LABEL] bob /Users/{id}/Items ([Authorize] endpoint) -> $code"
    if [[ "${4:-}" == "admin" ]]; then
      ak="$(sed -n 's/^JELLYFIN_API_TOKEN=//p' /Users/jean/Documents/projets/mon-github/jellyfin-plugin-odysee/docker/test/.env.token)"
      code="$(curl -s -o /dev/null -H 'Range: bytes=0-1023' -w '%{http_code}' "$JF/Videos/$ITEM/stream.mp4?Static=true&mediaSourceId=$ITEM&ApiKey=$ak")"
      echo "[$LABEL] admin API key (no user) static Range -> $code"
    fi ;;
  schedule-off)
    h="$(docker exec odysee-jellyfin-test date +%H | sed 's/^0//')"
    s=$(( (h + 2) % 24 )); e=$(( (h + 3) % 24 )); [[ $e -gt $s ]] || { s=1; e=2; }
    echo "container hour=$h -> allowed window ${s}h-${e}h only"
    setpolicy ".AccessSchedules=[{\"DayOfWeek\":\"Everyday\",\"StartHour\":$s,\"EndHour\":$e,\"UserId\":\"$(bobid)\"}]" ;;
  schedule-clear) setpolicy '.AccessSchedules=[]' ;;
  remote-off) setpolicy '.EnableRemoteAccess=false' ;;
  remote-on) setpolicy '.EnableRemoteAccess=true' ;;
  policy) setpolicy "$2"; bash "$H" a GET "/Users/$(bobid)" | jq -c '.Policy|{EnableAllChannels,EnabledChannels,MaxParentalRating}' ;;
  lan)
    cur="$(bash "$H" a GET /System/Configuration/network)"
    bash "$H" a POST /System/Configuration/network "$(jq -c ".LocalNetworkSubnets=$2" <<<"$cur")"
    bash "$H" a GET /System/Configuration/network | jq -c '{LocalNetworkSubnets,LocalNetworkAddresses,KnownProxies}' ;;
esac
