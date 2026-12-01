# Playback of Odysee videos (batch L7)

Administration and testing documentation for playback. The design is in
[`docs/architecture/adr-003-lecture.md`](../architecture/adr-003-lecture.md). This document describes the code delivered in
batch L7 (branch `feat/phase6-playback`) and the results of the container tests of 2026-11-23.

## How it works

- **All playback goes through the Jellyfin server** (decision A1). The client calls the native byte relay
  `/Videos/{id}/stream.mp4?static=true` with its own token. The relay calls the plugin's loopback endpoint
  `GET /Odysee/Relay/{claimId}`, which answers with a 302 to the signed Odysee URL (about 10 min of validity).
  The relay follows this redirect. There is **no transcoding and no remux**: ffmpeg is never launched.
- **Bandwidth**: each playback consumes, on the server, an outgoing stream equal to the video's bitrate.
- **Dynamic source**: no source is stored in the database. `Fields=MediaSources` returns a `Placeholder` source
  (`Protocol=File`, `Path=null`). The real source exists only in the `PlaybackInfo` response, and the plugin
  cleans it: `Path`, `RequiredHttpHeaders` and `TranscodingUrl` are always empty.
- **Codecs**: on first view, the plugin reads the MP4 header (`moov`). It makes at most 3 Range requests and
  reads at most 4 MiB, without ffprobe. The result is kept in the disk cache (`codecs/`). If the read fails,
  the plugin assumes h264/aac and will retry the read on the next view.
  - On a video several hours long, the `moov` exceeds 4 MiB (measured: 186 min video). The plugin then reads
    the first 4 MiB, which is usually enough for the video track. If the audio track lies beyond that, it is
    marked "assumed AAC".
- **Resume**: the position is recorded by Jellyfin, as for a local file. The "Resume" list
  works for the items of "Trending" and "Recent". It does not work for kept items
  nor for those found by search (accepted limit, L0.6).

## What the administrator sees

- **Dashboard: "DirectStream".** Jellyfin Web declares every Odysee playback as `DirectStream`, although it is
  a byte relay, with no remux or transcoding.
- **User-Agent visible to Odysee.** The relay forwards to the `player.odycdn.com` CDN the User-Agent of the loopback
  endpoint:
  `Jellyfin-Plugin-Odysee/<version> (+https://github.com/garnajee/jellyfin-plugin-odysee) relay/<marker>`.
  This marker is specific to the claim, changes every hour, is derived from a key drawn at each startup, and is
  useless without a ticket.
- **Logs.** At Debug level, `StreamBuilder` (host) writes the loopback address and the claim. The plugin never
  writes the signed URL, the marker or any token.
- **Recommended user policy**: disable video transcoding and remux. This setting also applies to local
  libraries.

## Error messages (Jellyfin Web 12.4, French interface)

| Situation | Code | Displayed text |
|---|---|---|
| Paid, members-only or rental content | `NotAllowed` | « La lecture de ce média n'est pas autorisée. » (Playback of this media is not allowed.) |
| Household Odysee budget exhausted (2 new videos per 2 min) or Odysee 429 | `RateLimitExceeded` | « Ce média ne peut pas être lu à cause de la limite de débit. » (This media cannot be played because of the rate limit.) |
| Client incompatible with the real codecs | `NoCompatibleStream` | « Ce client n'est pas compatible avec le média et le serveur n'envoie pas de format compatible. » (This client is not compatible with the media and the server does not send a compatible format.) |

In all three cases, Jellyfin Web then displays a second, generic dialog: « Il y a eu une erreur lors de
l'exécution de la requête. Veuillez réessayer plus tard. » (There was an error while running the request. Please try
again later.) This behavior comes from the client (observed in L0.2) and the plugin cannot pass a free-form message.

## Rate budget (ADR-003 §8)

The following rules apply by default. They are hard-coded; an administration setting is planned in
batch L8.

- **Household**: 2 distinct claims resolved through the RSS route over a sliding 120 s.
- **Per user**: max(1, global − 1) new claim, i.e. 1 with the default value.
- **Reservation without a stream**: returned after 30 s, unless the RSS resolution has already been done.
- **Claim read in the last 30 minutes**: it does not consume the user's bucket. Its re-resolution
  (seek or resume after the signed URL expires) is counted against the household budget, because Odysee counts it.
- **Odysee 429**: budget frozen until the end of `Retry-After`, 120 s by default.
- **Simultaneous relays**: 2 per user, 4 in total.
- **Stream requests**: 120 per minute and per (user, claim) pair.
- **Odysee `PlaybackInfo`**: 30 per minute and per user.

## Access control

- **Anonymous request, by API key, or from a user who cannot see the item**: the host action runs
  with a random Id. The response is therefore exactly that of an unknown Id. Verified in a container on 16 routes:
  identical status, `Content-Type` and body, apart from the `traceId` for ProblemDetails responses. Only the
  `X-Response-Time-ms` header differs.
- **Authenticated user**:
  - host authorization policy (remote access, parental schedule);
  - HLS, remux, audio, subtitles, attachments, trickplay, `/Items/{id}/File` and `/Download` → 403;
  - unavailable item → 403;
  - budget exceeded → 429.
- **Loopback endpoint**:
  - cumulative conditions: local connection, no forwarding header, `Host` equal to the listening address,
    valid marker (current or previous hour) and single-use ticket deposited by the authorized stream request;
  - any failure returns 404 without detail.
  - An nginx placed on the same host in its default configuration passes the first three checks: only the
    marker and the ticket stop it (verified, see below).

## Container tests of 2026-11-23 (Jellyfin 12.4, image `12.4ubu2604-ls60`)

### Web playback (Chromium, Chrome for Testing 1254, no `canPlayType` spoofing)

| Test | Result |
|---|---|
| Start of a 64 min video | `POST PlaybackInfo`: one source, `DP=false`, `DS=true`, `Path=null`, empty headers. Then `stream.mp4?Static=true`, `Range: bytes=0-` → 206. Effective playback (`t=17.5 s`, `readyState=4`). Probe: h264 High 1280x720 + aac (2 requests, 1.6 MB). Signed URL reused by the relay, without a second resolution |
| 690 s pause, then seek to 3,000 s | Range `bytes=326893568-` → **206**, playback at `t=3019.9 s`. Server side, in order: `StreamGuardFilter` (ticket deposited), callback (5 min cache expired, codecs known, no network call), RSS resolution through the loopback endpoint, then 302 |
| Resume | Position recorded by Jellyfin: 3,019 s. The item appears in `/UserItems/Resume`. The Resume button sends `StartTimeTicks=30198322720`, then Range → 206, playback at `t=3036 s` |

### Migration and source model

| Test | Result |
|---|---|
| Migration on the old database (80 items of the static model) | `80 Path effacés, 80 sources enregistrées supprimées` (80 Paths cleared, 80 stored sources deleted). In the database, `Path` is NULL for the 81 videos. `PlaybackInfo` returns a single source, with no duplicate Id |
| Database reset, listing of 40 items with `Fields=MediaSources,Path` | 40 `Placeholder` sources, no callback call, no RSS resolution |

### Access control and anti-transcoding

| Test | Result |
|---|---|
| Anonymous and API-key relay | Response identical to that of an unknown Id (see "Access control") |
| Loopback endpoint (from the container) | Refused in every case: without marker, with a forged marker, with `X-Forwarded-For`, with a foreign `Host`, with an invalid claim, from the host (Docker gateway) |
| Loopback endpoint with a valid marker but no ticket | Marker captured on the local loop (`tcpdump` in an Alpine container sharing the network, never displayed), then replayed: 404, log `refus ("ticket")` (refused ("ticket")). The ticket had been consumed by the original stream request (206) |
| Parental schedule out of range (bob) | Stream → 403, logged reason `parental-schedule`, no Odysee call. Schedule removed afterwards |
| alice's 3rd simultaneous relay (two slow downloads in progress) | 429. After the two clients gave up: 206 (the lease is indeed returned at the end of the response) |
| Old `/Odysee/Play` and `/Odysee/Stream` routes | 404 |
| Default nginx on the same host (Alpine, network namespace shared with Jellyfin, bare `proxy_pass`) | Refused by the marker. With an `X-Forwarded-For` sent by the client: refused by the forwarding header |
| Transcoding, subtitles, attachments, trickplay, file routes (alice) | 403. No ffmpeg or ffprobe process, no `FFmpeg.*` log |

### Errors and budget

| Test | Result |
|---|---|
| Unavailable item (simulated: tag `odysee:indisponible` set through the administration API, then removed) | `NotAllowed`, no source, no network call. Stream → 403 |
| Budget, three users in under 120 s | alice, claim B: accepted. alice, second claim: `RateLimitExceeded` (bucket). bob, claim C: accepted. admin, claim D: `RateLimitExceeded` (global budget). No RSS resolution for the refusals |
| `PlaybackInfo` of an administrator with `userId=bob` (RS-M5) | No reservation, no network call |

### Not covered

- **nginx with `KnownProxies` set**: not run.
- **HTTPS only**: not run.
- **Firefox**: not rerun in batch L7.
- **Host network mode (`network_mode: host`) with the NAS proxy**: to be verified on the NAS (V10).
- **Budget freeze after a real Odysee 429**: not provoked on purpose, so as not to block the household budget.
  It is covered by the unit tests.

## Human tests on Android and Android TV (to do before closing the batch)

The list H1 to H10 in [`docs/phase3/l0-results.md`](../phase3/l0-results.md) applies, with the following
adaptations to the batch L7 code.

- **Log to follow**:
  `docker exec odysee-jellyfin-test sh -c 'tail -f $(ls -t /config/log/log_*.log | head -1)' | grep -E "Odysee\.(Playback|Security)|Rappel dynamique|Point loopback|Flux Odysee|PlaybackInfo Odysee"`
  (the log lines are in French: `Rappel dynamique` = dynamic callback, `Flux Odysee` = Odysee stream)
- **H2 (Q11)**: check whether a `Rappel dynamique` line or a reservation appears when opening the detail page
  without starting playback. If so, the reservation must be moved to the first stream request (ADR-003 §2,
  conditional).
- **H3 and H5**: note the `Flux Odysee autorisé` (Odysee stream authorized), `Point loopback Odysee : 302` and any
  `Route refusée` (route refused) lines (attempt at HLS or remux).
- **H7**: the prototype's error forcing no longer exists. Proceed as follows:
  - `NotAllowed`: set the tag `odysee:indisponible` on an item through the administration API
    (`POST /Items/{id}`), then remove it;
  - `RateLimitExceeded`: start 2 new videos in under 2 minutes with the same account;
  - `NoCompatibleStream`: can only be obtained with an incompatible client profile.
- **H8** (only if H3 or H4 fails): set `PlaybackPathMode` to `PathApiKey` in the plugin configuration, redo H3 to
  H5, then put `Flags` back.
- **Odysee rate**: at most 2 different videos per 2-minute window for the whole household.

## Additional findings of batch L7 (2026-11-23, Jellyfin 12.4 container)

- **Residual timing oracle**: for a refused route, the response is identical to that of an unknown Id (status,
  `Content-Type`, body), only the `X-Response-Time-ms` header differs: ~8.8 ms for an Odysee item against ~3.8 ms
  for an unknown Id. Accepted risk (the item Id cannot be computed without the identity key, ADR-002 §1).
- **Host bug**: `POST /Items/{id}/PlaybackInfo` called with an API key (empty user Guid) and a client profile
  returns 500 (`GetUserById(Guid.Empty)` on the Jellyfin side). Generic body, no data leaks; masks test
  V8 ter by API key.

## Limits and residual risks

Fixed after the L7 security review (see `docs/PLAN.md`): a probe without a 206 removes the readable source and the 302
for 10 min (F1); global cap of 6 RSS resolutions per 120 s even for an active claim, 3 claims engaged per
user, 60 s negative cache (F2); financial guard re-evaluated even when the signed URL comes from the cache (F3);
visibility checked before the `PlaybackInfo` budget reservation, global counter for calls without a user
(F4). The values are grouped in `RateLimiterOptions` (adjustable in batch L8).

Still open, to be settled in batch L8:

- **F5, relay exhaustion**: an authenticated account (or several) can occupy the 4 global relays
  (2 per user) and deprive others of playback. No priority or per-household quota beyond these caps.
- **F6, tickets bound to the claim only**: a single-use ticket is bound to the claim, not to the user or to the
  stream request that deposited it; a loopback request carrying the claim's marker can consume it.
- **F7, `PathApiKey` mode**: the user's token appears in the media path (`ApiKey=` in the source URL);
  it may appear in the reverse proxy or host logs. Mode not recommended by default.
- **F8, timing oracle**: see "Additional findings" above (~8.8 ms against ~3.8 ms).
