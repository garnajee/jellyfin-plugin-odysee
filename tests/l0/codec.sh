#!/usr/bin/env bash
# Runs chromium-codec.js with the shared Playwright install.
set -euo pipefail
MAIN="${MAIN:-/Users/jean/Documents/projets/mon-github/jellyfin-plugin-odysee}"
export NODE_PATH="$MAIN/.work/webtest/node_modules"
export CHROME_PATH="$HOME/Library/Caches/ms-playwright/chromium-1254/chrome-mac-arm64/Google Chrome for Testing.app/Contents/MacOS/Google Chrome for Testing"
exec node "$(dirname "${BASH_SOURCE[0]}")/chromium-codec.js"
