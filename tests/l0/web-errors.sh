#!/usr/bin/env bash
# L0.2/ADR-003 §7: how does jellyfin-web render NotAllowed / RateLimitExceeded / NoCompatibleStream?
# Forces the code for one claim via L0ForceErrors (no paid content needed), presses Play in the real UI.
# Usage: web-errors.sh ITEM CLAIM
set -euo pipefail
D="$(dirname "${BASH_SOURCE[0]}")"
ITEM="$1"; CLAIM="$2"
for code in NotAllowed RateLimitExceeded NoCompatibleStream; do
  bash "$D/setconf.sh" ".L0ForceErrors=\"$CLAIM=$code\"" >/dev/null
  echo "== $code"
  bash "$D/web.sh" chromium "$ITEM" 2>&1 | grep -E "PlaybackInfo \{|dialog/toast|REQ GET .*Videos|video state" | sed -E 's/deviceId=[^&]+/deviceId=…/' | cut -c1-300
  cp /tmp/l0-chromium-play.png "/tmp/l0-err-$code.png"
done
bash "$D/setconf.sh" '.L0ForceErrors=""' >/dev/null
echo "L0ForceErrors cleared"
