# Isolated manual tests

## `redirect-seek-test.js` — Chromium and expired signed URLs

Simulates the Odysee playback path without any external network call: `/stable` returns a 302 to `/signed?t=...`
which expires after 20 s (like Odysee's signed RSS URL, ~10 min in reality). The browser plays
`<video src="/stable">`, waits 30 s, then seeks to 280 s.

```bash
cd .work/webtest            # folder ignored by git
npm i playwright            # once
ffmpeg -f lavfi -i "testsrc2=size=320x240:rate=25:duration=300" -f lavfi -i "sine=duration=300" \
  -c:v libvpx-vp9 -b:v 1M -deadline realtime -cpu-used 8 -c:a libopus test.webm
cp ../../tests/manual/redirect-seek-test.js . && node redirect-seek-test.js "<path to Chromium>"
```

Result of 2026-11-20 (Chromium 1254): on seek, Chromium **reuses the post-redirect URL** (no new
call to `/stable`) -> 403 -> `MEDIA_ERR_NETWORK`. Consequence: direct redirection is not suitable for the Web client
for videos longer than ~10 min; see `docs/phase0/prototype-results.md` line 9b-web.
