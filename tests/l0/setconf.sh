#!/usr/bin/env bash
# L0: patch the plugin configuration with a jq expression. Example:
#   bash tests/l0/setconf.sh '.AssumedVideoCodec="h264" | .AssumedAudioCodec="aac"'
# PlayTokenSecret is sent back as "" (the plugin keeps its current value) and never printed.
set -euo pipefail
H="$(dirname "${BASH_SOURCE[0]}")/jf.sh"
P=/Plugins/06d7b1df-69e7-40e5-af4c-ee7cc61b99a2/Configuration
cur="$(bash "$H" a GET "$P")"
new="$(jq -c "${1:-.} | .PlayTokenSecret=\"\"" <<<"$cur")"
bash "$H" a POST "$P" "$new"
bash "$H" a GET "$P" | jq -c 'del(.PlayTokenSecret)'
