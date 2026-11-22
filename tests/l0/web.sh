#!/usr/bin/env bash
# Wrapper for web-l02.js: passes alice's password through the environment (never printed).
set -euo pipefail
MAIN="${MAIN:-/Users/jean/Documents/projets/mon-github/jellyfin-plugin-odysee}"
export ALICE_PW="$(sed -n 's/^ALICE_PASSWORD=//p' "$MAIN/docker/test/.env")"
export NODE_PATH="$MAIN/.work/webtest/node_modules"
export CHROME_PATH="$HOME/Library/Caches/ms-playwright/chromium-1254/chrome-mac-arm64/Google Chrome for Testing.app/Contents/MacOS/Google Chrome for Testing"
export FIREFOX_PATH="${FIREFOX_PATH:-$HOME/Library/Caches/ms-playwright/firefox-1490/firefox/Nightly.app/Contents/MacOS/firefox}"
exec node "$(dirname "${BASH_SOURCE[0]}")/web-l02.js" "$@"
