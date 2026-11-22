#!/usr/bin/env bash
# L0 experiment helper (phase 3, throwaway). Never prints secrets.
# Usage:
#   bash tests/l0/jf.sh a METHOD PATH [json]   # admin API key
#   bash tests/l0/jf.sh login                  # alice login, token cached in /tmp/l0-alice.env (0600)
#   bash tests/l0/jf.sh u METHOD PATH [json]   # as alice
#   bash tests/l0/jf.sh log REGEX              # grep current Jellyfin log in the container
#   bash tests/l0/jf.sh aid                    # print alice id
# Secrets are read from the MAIN repository's docker/test files.
set -euo pipefail
MAIN="${MAIN:-/Users/jean/Documents/projets/mon-github/jellyfin-plugin-odysee}"
JF="${JF:-http://127.0.0.1:8096}"
ALICE_ENV=/tmp/l0-alice.env
hdr() { printf 'Authorization: MediaBrowser Client="l0-test", Device="l0", DeviceId="%s", Version="1"%s' "$2" "${1:+, Token=\"$1\"}"; }
call() { # call TOKEN DEVICE METHOD PATH [json]
  local tok="$1" dev="$2" m="$3" p="$4" body="${5:-}"
  if [[ -n "$body" ]]; then curl -sS -X "$m" -H "$(hdr "$tok" "$dev")" -H 'Content-Type: application/json' -d "$body" "$JF$p"
  else curl -sS -X "$m" -H "$(hdr "$tok" "$dev")" "$JF$p"; fi
}
cmd="${1:-}"; shift || true
case "$cmd" in
  a) call "$(sed -n 's/^JELLYFIN_API_TOKEN=//p' "$MAIN/docker/test/.env.token")" l0-admin "$@" ;;
  login)
    pw="$(sed -n 's/^ALICE_PASSWORD=//p' "$MAIN/docker/test/.env")"
    r="$(curl -sS -X POST -H "$(hdr '' alice-dev)" -H 'Content-Type: application/json' \
       -d "$(jq -nc --arg p "$pw" '{Username:"alice",Pw:$p}')" "$JF/Users/AuthenticateByName")"
    ( umask 077; printf 'ALICE_TOKEN=%s\nALICE_ID=%s\n' "$(jq -r .AccessToken <<<"$r")" "$(jq -r .User.Id <<<"$r")" >"$ALICE_ENV" )
    echo "alice id=$(jq -r .User.Id <<<"$r") (token cached, not shown)" ;;
  u) call "$(sed -n 's/^ALICE_TOKEN=//p' "$ALICE_ENV")" alice-dev "$@" ;;
  aid) sed -n 's/^ALICE_ID=//p' "$ALICE_ENV" ;;
  atok) sed -n 's/^ALICE_TOKEN=//p' "$ALICE_ENV" ;; # for scripts only, never echo to terminal
  # log REGEX [SINCE]  (SINCE = "2026-11-20 08:47:00", lexical compare on the timestamp)
  log) docker exec odysee-jellyfin-test sh -c 'cat $(ls -t /config/log/log_*.log | head -1)' \
         | awk -v s="${2:-}" 'substr($0,2,19) >= s' | grep -E "$1" || true ;;
  now) docker exec odysee-jellyfin-test date '+%Y-%m-%d %H:%M:%S' ;;
  *) echo "usage: jf.sh {a|login|u|aid|log} ..." >&2; exit 2 ;;
esac
