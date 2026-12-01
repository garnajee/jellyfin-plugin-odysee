# ADR-003 — Playback: source model, relay, access control, codec, anti-transcoding, rate, financial guard

Amended on 2026-11-20 (security review)

Amended on 2026-11-22 (L0 results)

Amended on 2026-11-23 (L7 results)

- Status: **proposed** (phase 2, 2026-11-20), amended by the phase 2 security review (RS-H1, RS-M1, RS-M2, RS-M3,
  RS-M5, RS-M9, RS-F1, RS-F4, RS-F5, RS-F6). The findings of this review carry the `RS-` prefix; M1 to M3, F1 to F11
  without a prefix designate the phase 0 audit. The question "302 redirect or server relay" is **settled**
  (§1), based on the orchestrator's test of 2026-11-20. Then amended by the results of batch L0
  (`docs/phase3/l0-results.md`, L0.1 to L0.4 and L0.10, Web tests of 2026-11-20 and 2026-11-22). The L0
  verifications concern a **throwaway prototype** (branch `exp/phase3-l0-risk-prototypes`): they validate the host's
  mechanisms, and must be replayed on the batch L7 code. Finally amended by the results of batch L7
  (`docs/playback/README.md`, container tests of 2026-11-23 on Jellyfin 12.4, image `12.4ubu2604-ls60`): see
  "L7 amendment" below. The "VERIFIED (L7, 2026-11-23)" markers concern the batch L7 code, no longer
  the prototype.
- Author: Jellyfin architect
- References: phase 0 audit (M1, M2, M3, F1, F2, F3, F7, F8, F10), `prototype-results.md` (lines 3 to 9e),
  `jellyfin12-study.md` §5.

Conventions: `File.cs Lx` = jellyfin v12.4 (`83d0d0e`). `web:` = `.work/web-playbackmanager.js` (jellyfin-web
v12.4 `0a580ce`, `src/components/playback/playbackmanager.js`). `atv:` = jellyfin-androidtv v0.20.0, cited from
`jellyfin12-study.md` §5.5 (repository not recloned in this phase).

### v0.2.0 step A amendment (2026-11-24): identity of an Odysee item

- An item is an Odysee item if its `ChannelId` is one of the plugin's 32 private channels (ADR-002 §9),
  and no longer the Id of the sole "Odysee" channel (`OdyseeItemLookup.IsOdyseeChannel`, used by `PlaybackGate`,
  `StreamGuardFilter`, `PlaybackInfoFilter`, `DynamicSourceFactory`, `OdyseeImageProvider`, search). The shared channel
  of v0.1.0 is no longer part of it (migrated, ADR-002 §9).
- Authenticity: `ExternalId` = HMAC of the slot's **scope** (slot + assignment generation) and of the
  `claim_id` (`IItemIdentityVerifier.IsAuthentic(externalId, claimId, scope)`). An item from an earlier generation
  is not authentic: "unknown Id" response.
- Owner: `StreamGuardFilter` treats an item of another user's private channel as an unknown Id
  (log reason `not-owner`), in addition to the global filter `PrivateChannelAccessFilter` (ADR-002 §9, layer 4), which
  runs before it (order -1000). The `GetChannelItemMediaInfo` callback (without a user) finds the item through its
  `ExternalId`, unique per slot.
- VERIFIED in container (2026-11-24): static playback and seek (`Range` → 206) by the owner; bob against alice's Ids:
  responses identical to an unknown Id (`/Videos/{id}/stream`, `/Items/{id}/PlaybackInfo`).

### L7 amendment (2026-11-23): summary

- **§3a, step 1**: the "unknown Id" response is obtained by executing the host's action with a random Id
  (`StreamGuardFilter.ReplaceItemId`, `Playback/StreamGuardFilter.cs` L275-277), and no longer by raising
  `ResourceNotFoundException`. Parity verified on 16 routes; only `X-Response-Time-ms` differs (residual timing
  oracle, accepted risk).
- **§5**: a `moov` larger than 4 MiB is no longer a probe failure. The first 4 MiB are analyzed; if the audio
  track is not reached, the result carries `AudioAssumed` (AAC assumed).
- **§8**: definition of the "committed claim"; the statistics fingerprint uses a key drawn at each startup.
- **Not implemented, deferred**: `PlaybackStart` safety net (§6); "refuse if the codec could not be verified" option
  (§5, batch L8); `OdyseeIdentityResolver` (§3a, §8, ADR-004 §5, batch L9). For now, the identity is read
  directly from the `Jellyfin-UserId` claim of the principal, with the same rule (non-empty Guid, never the `userId` of
  the request).
- **Host bug noted** (orchestrator tests, batch L7, not recorded in `docs/playback/README.md`):
  `POST PlaybackInfo` called with an API key and a client profile → 500, attributed by the orchestrator to
  `GetUserById(Guid.Empty)` on the host side (line not verified in `MediaInfoController.cs`). The response body is
  generic: no information leak. The plugin does not fix it (host code); in any case there is neither a
  reservation nor a network call for an API key (§8, RS-M5).

## Context

### Established facts

1. **The Odysee playback URL is signed for about 10 min.** The RSS route returns a 302 to
   `player.odycdn.com/v6/streams/…?rss_exp=<+600 s>&rss_sig=…`: 206 at 434 s, 403 at 634 s
   (`api-inventory.md` §4.3). Any Range request issued after expiration fails.
2. **Orchestrator's Chromium test (2026-11-20, `.work/webtest/redirect-seek-test.js`)**: Chrome for Testing
   1254 via Playwright, isolated local server. `/stable` returns a 302 to `/signed?t=`, which expires in 20 s;
   `<video src="/stable">`, playback, 30 s wait, seek to 280 s. Log:
   - `STABLE bytes=0- -> 302`
   - `SIGNED age=0 -> 206`
   - at the seek: `SIGNED age=30.3s range=bytes=28606464- -> 403`
   - `video.error.code = 2` (`MEDIA_ERR_NETWORK`)

   **Chromium does not call the stable URL again; it reuses the URL obtained after the redirect.** A direct 302 to
   the signed URL therefore breaks any seek or resume beyond about 10 min on Jellyfin Web, and on any
   Chromium or WebView client that reads `Path` directly.
3. **The native `static=true` relay re-resolves on every request.** With a Range request at byte 1.5 GB, at t=0 then at
   t=690 s:
   - raw CDN URL: 206 then **403**;
   - `static=true` relay: 206 then **206**;
   - plugin URL followed with redirect: 206 then 206.

   (`prototype-results.md`, line 9.) The relay calls `state.MediaPath` with the `NamedClient.Default` client
   (`VideosController.cs` L455-459, `FileStreamResponseHelpers.cs` L29-57). This client follows redirects: its
   `SocketsHttpHandler` keeps `AllowAutoRedirect` at its default value, true (`Jellyfin.Server/Startup.cs`
   L88-108). It forwards to the upstream **only User-Agent and Range** (`FileStreamResponseHelpers.cs` L38-53).
4. **The new Android TV player always goes through `/Videos/{id}/stream?static=true`**
   (atv: `JellyfinMediaStreamResolver.kt` L31-48). The native relay is therefore **indispensable** whatever we decide.
5. **Jellyfin Web reads `Path` directly if `enableDirectPlay`.** `supportsDirectPlay()` (web: L610-631) requires
   `SupportsDirectPlay`, `Protocol === 'Http'` and `!RequiredHttpHeaders.length`. Otherwise, web
   (L2876-2903) switches to `Videos/{id}/stream.{container}?Static=true&ApiKey=…` as soon as
   `SupportsDirectPlay || SupportsDirectStream`.
   - Note: `RequiredHttpHeaders` is a `Dictionary<string,string>` on the server side (`MediaSourceInfo.cs` L109), hence
     a JSON object. `.length` is `undefined` on an object: the test passes whatever its content. **This field cannot
     be used as a lever** to steer the web client.
6. **The old Android TV player** reads the direct URL if `source.isRemote && source.path != null`, otherwise it uses
   `/Videos/{id}/stream?static=true` (atv: `PlaybackManager.kt` L36-50).
7. **`/Videos/{id}/stream` is anonymous in 12.4.**
   - The `GetVideoStream`/`HeadVideoStream` actions (`VideosController.cs` L314-315, L552) have no `[Authorize]`.
   - `BaseJellyfinApiController` has none either.
   - There is no `FallbackPolicy` and no global `AuthorizeFilter` (empty grep over the whole v12.4 repository).
   - The user is only *optional*: `StreamingHelpers.cs` L84-87 reads `httpContext.User.GetUserId()` if it
     exists. This `User` is populated by `UseAuthentication` (`Startup.cs` L232) when the request carries a token.

   Now, an item's Id is an MD5 computable without any server secret: type name + key (`LibraryManager.cs` L797-816),
   key = `claimId + "Odysee" + "16"` (`ChannelManager.cs` approx. L933-962). **Anyone who reaches the server and
   knows a claim of an item present in the database can have the video relayed by the NAS**, which consumes the
   household's bandwidth and Odysee rate budget. The plugin must close this hole for its own items.
   - RS-M3 amendment: the `ExternalId` becomes an HMAC of the claim under a plugin key (ADR-002 §1), so that the Id
     is no longer computable; `StreamGuardFilter` (§3a) remains the main protection, and any anonymous refusal is
     indistinguishable from an unknown Id (ADR-002 §1 c).
8. **Source models** (`jellyfin12-study.md` §5.4 bis):
   - **static**: `ChannelItemInfo.MediaSources`, saved in `channelmediasourceinfos.json`, rewritten only
     if `isNew` or `forceUpdate` (`ChannelManager.cs` L1171-1182);
   - **dynamic**: `IRequiresMediaInfoCallback.GetChannelItemMediaInfo(externalId)`, without a user, cached in
     memory **5 min per `ExternalId`** and shared (`ChannelManager.cs` L404-416);
   - **never both at once**: `NormalizeMediaSources` is called separately for each list and gives each of them a
     source carrying the item's Id, hence duplicate Ids.

   The dynamic callback is only called from `MediaSourceManager.GetPlaybackMediaSources` (L200). Its callers are
   `PlaybackInfo` (`MediaInfoHelper.cs` L148), the streaming state (`StreamingHelpers.cs` L129),
   `MediaSourceManager.cs` L378, subtitle extraction (`SubtitleEncoder.cs` L128) and attachment extraction
   (`AttachmentExtractor.cs` L71). **Item lists only use static sources**
   (`DtoService.cs` L410): the invariant "no stream call at listing" holds with the dynamic model.
   VERIFIED (L0.1, 2026-11-22): 2 folders and 40 items listed with `Fields=MediaSources,Path`, no call of the
   callback, the only Odysee requests being `claim_search`.
9. **Transcoding flags are recomputed by the server** (`MediaSourceManager.GetStaticMediaSources`
   L405-417, `MediaInfoHelper.SetDeviceSpecificData` L182-345). The plugin cannot forbid transcoding at the
   `MediaSourceInfo` level: it blocks it on the routes (MVC filter, proven in container, line 4).
10. **Unknown codec in the Odysee metadata.** lbry-sdk (`.work/lbry-file_analysis.py`, commit `e063dcb`)
    qualifies as "streamable" the h264, vp8, vp9, av1 or theora videos (L144-157) and the aac, mp3, flac,
    vorbis or opus audios (L190-200).
    - **Faststart is not guaranteed.** `verify_or_repair` returns immediately if neither `validate` nor `repair`
      is requested (L372-374). Faststart is only checked (L178-186) or fixed (`-movflags +faststart`, L423) if
      the publisher enabled these options.
    - Odysee's web upload chain was not studied: **NOT VERIFIED**.
11. **Chrome for Testing 1254 decodes H.264.** VERIFIED (L0.2, 2026-11-22):
    `canPlayType('video/mp4; codecs="avc1.42E01E, mp4a.40.2"') = "probably"`, `MediaSource.isTypeSupported(avc1)`
    true, and the video actually advanced (19 s, then 3,019 s after a seek). The fact assumed during the preparation of
    L0, according to which this test Chromium would not decode H.264 (hence a planned falsification of `canPlayType`
    for the tests), is **false**: the automated Web tests need no falsification. No ADR
    repeated this claim; it is corrected here for the scenarios of batch L7 and later.
12. **L0 findings on Web playback** (Jellyfin Web 12.4, Chromium and Firefox, VERIFIED, L0.2, 2026-11-20 and
    2026-11-22):
    - the detail page **does not call** `PlaybackInfo` (0 requests in 3 attempts): answer to Q11 for the Web;
    - the Web client issued no HLS request (`master.m3u8`), no subtitle or trickplay request for an Odysee item;
    - the session is declared `DirectStream` (web: `playMethod = SupportsDirectPlay ? 'DirectPlay' : 'DirectStream'`).

### Requirements

- §7.1: no transcoding or remux, ever, and an explicit error on failure.
- §7.3: avoid having the video transit through the server **if a secure direct playback is possible**.
- Audit M1 to M3 and F7, F8, F10.
- Financial invariant: never a `get` or RSS URL without a guard (`feasibility-report.md` §5).

## Decision

### 1. Playback route: server relay by default (302 / relay question closed)

- **The default and only route in V1 is Jellyfin's native byte relay**:
  `/Videos/{id}/stream[.mp4]?static=true`, called by the client with its own Jellyfin token.
  1. The relay calls the plugin's stable URL, `http://<loopback address>/Odysee/Relay/{claimId}`.
  2. This URL returns a 302 to the fresh signed URL.
  3. The relay's HTTP client follows the 302 and returns the bytes to the client.
- This is the "secure direct playback impossible" case of §7.3: the direct redirect fails on the Web from
  10 min on (fact 2). The cost is the NAS bandwidth (one outgoing stream per playback), to be documented for
  the administrator.
- **It is not transcoding**: there is neither ffmpeg nor remux, only a byte relay (decision of
  2026-11-19, `docs/decisions.md`).
- **Direct redirect to the signed URL: deferred, not delivered in V1.** It would save bandwidth, but:
  - it breaks late seeks on the Web (fact 2);
  - it reintroduces a client token in `Path` (M3).

  If the human finds it useful later, it can only be an explicit administrator option, with a warning
  (arbitration A3 of the README). The behavior of ExoPlayer, which might reopen the original URI, is
  **NOT VERIFIED** and must be tested by the human.

#### Steering each client toward the relay

The result filter `PlaybackInfoFilter` applies to **every** `PlaybackInfo` response (GET `Items/{itemId}/PlaybackInfo`
and POST, `MediaInfoController.cs` L72 and following), **including error responses**, and to **every** source of an
Odysee item that it contains, whatever the direct playback verdict (RS-M2).

- **Why all sources**: the initial version only cleaned the sources judged directly playable. But an incompatible
  profile or an early return (`if (info.ErrorCode is not null) return info;`, `MediaInfoController.cs`
  L184-187) returns untouched sources: the loopback address (`Path`) and the marker
  (`RequiredHttpHeaders`) would leak to the client.
- **Erased on every Odysee source of every response**: `Path`, `RequiredHttpHeaders`, `TranscodingUrl` (and
  `TranscodingContainer`, `TranscodingSubProtocol`). Only then are the steering flags of the table
  below set on the sources judged playable.
- **Never modify a shared instance**: the dynamic callback is cached for 5 min per `ExternalId` and
  shared between users (`ChannelManager.cs` L404-416), and `MediaSourceManager` modifies these instances in place
  (`MediaSourceManager.cs` L203-224). The normal response carries copies (`MediaInfoHelper.cs` L111-113), but the filter
  does not rely on it: it **replaces every Odysee source of the response with its own copy** (serialization then
  deserialization, like the host) **before** any write. Erasing `Path` on a cached instance would break the relay
  for everyone; putting an `ApiKey` on it would leak it between users. VERIFIED (L0.1, 2026-11-22): after a rewritten
  response (`Path=null`, headers emptied), the next stream request received the cached source intact (marker
  present); the host does clone the sources (`MediaInfoHelper.cs` L114).
- **Eligibility decided from the server, before rewriting (L0.2).** The filter reads the `SupportsDirectPlay` value
  **computed by the server** (source codecs compared to the client profile, `MediaInfoHelper.SetDeviceSpecificData`)
  **before** rewriting it. A source is "judged playable" if and only if this value is true; otherwise the
  response carries `NoCompatibleStream` (§7), without `TranscodingUrl`. Reading the flag after having set it to `false`
  would turn all responses into `NoCompatibleStream`. VERIFIED (L0.1, 2026-11-22) on a prototype: h264 profile
  → `SupportsDirectPlay=false`, `SupportsDirectStream=true`, `SupportsTranscoding=false`, no error; profile without
  h264 → `NoCompatibleStream`, one source, `TranscodingUrl` built by the server then erased by the filter.
- **Detection of an Odysee item (RS-F6)**: through the bound action argument `itemId` of type `Guid`
  (`ActionExecutingContext.ActionArguments`), then `ILibraryManager.GetItemById` and `item.ChannelId` equal to the Id of the
  Odysee channel. No comparison of route strings, no test on the name.

| Field (`PlaybackInfo` response only, on the copy) | Value | Intended effect |
|---|---|---|
| `SupportsDirectPlay` | `false` | Web: `supportsDirectPlay()` returns false (web: L614), so `enableDirectPlay` is false |
| `SupportsDirectStream` | `true` | Web: `Static: true` branch (web: L2884-2903), hence native relay |
| `SupportsTranscoding`, `TranscodingUrl`, `TranscodingContainer` | `false`, `null`, `null` | No transcoding URL |
| `IsRemote` | `false` | Old ATV player: switches to `stream?static=true` (fact 6). Already false in the dynamic source itself (§2) |
| `Path` | `null` | No client can read a loopback address; no secret exposed |
| `RequiredHttpHeaders` | emptied | Removes the relay marker (§3) from the response |

- The playback choice belongs to the client; the server can only steer it.
  - **Web: VERIFIED (L0.2, 2026-11-22)**, Chromium (Chrome for Testing 1254) and Firefox (Playwright
    `firefox-1490`), real Jellyfin Web 12.4 interface: `POST PlaybackInfo`, then
    `GET /Videos/{id}/stream.mp4?Static=true&mediaSourceId=…&ApiKey=…` with `Range: bytes=0-` → 206; 690 s pause
    then seek to 3,000 s → new Range request → 206, new RSS resolution on the server side, playback resumed.
    Firefox: same sequence, resume at the Jellyfin position.
  - **Android, Android TV (old and new player), ExoPlayer: NOT VERIFIED**, awaiting the human (verification list of
    `l0-results.md`).
- Validation order: Web (done), Android (jellyfin-web's WebView: inferred, NOT VERIFIED), Android TV (old and
  new player), then native Android player (ExoPlayer) if present.
- `SupportsDirectStream=true` could lead a client to request a remux (`stream` without `static`): the guard filter
  refuses it (§6). Web: no attempt observed (L0.2); on a prototype, `stream.mp4` without `static` → 403 and
  `master.m3u8` → 403. Android and Android TV: to be observed (`blocked-route` lines of the human list).
- **Dashboard: "DirectStream".** The Web client declares the session as `DirectStream` (fact 12), so that Jellyfin's
  dashboard shows "DirectStream" for every Odysee playback. It is nevertheless a byte relay,
  **without remux or transcoding**. To be documented for the administrator; the monitoring safety net of §6 only
  counts `Transcode`, never `DirectStream`.
- **Fallback if a target client refuses these flags**: `Path` = URL of the native relay with the requester's token,
  set **only on the copy of the response**, never on the cached dynamic source (RS-M2).
  - Form: `{public address}/Videos/{id}/stream.mp4?static=true&mediaSourceId=…&ApiKey=<request token>`.
  - The token is read by `IAuthorizationContext.GetAuthorizationInfo(HttpRequest)`
    (`MediaBrowser.Controller/Net/IAuthorizationContext.cs` L16-23).
  - It is only returned to the client that sent it; this is exactly what jellyfin-web already does for its static
    branch (web: L2887-2889).
  - This fallback is **not** chosen by default, because the plugin must not handle any session token if it can
    avoid it. It is unnecessary on the Web (L0.2). It was prepared in the prototype (`PathApiKey` mode) and will only be
    enabled if Android or Android TV refuses the flags (test H8 of the human list).

### 2. Source model: dynamic (`IRequiresMediaInfoCallback`), retained (VERIFIED, L0.1)

VERIFIED (L0.1, 2026-11-22) on a prototype: a single source, no duplicate Id; no ffprobe (providers
`TrickplayProvider`, `ProbeProvider` and image provider run for 20 new items, with no
`FFmpeg.*.log` file or `ffprobe` process); `LocationType=Remote`, `Path=null`; Play button displayed on the Web
(Chromium and Firefox); listing without a callback call.

- `ChannelItemInfo.MediaSources` stays **empty**, and `OdyseeChannel` implements `IRequiresMediaInfoCallback`.
  - `item.Path` is null. The fallback static source is a `Placeholder`, removed by `SortMediaSources`
    (`MediaSourceManager.cs` L617-642). The remote probe condition (L182-197) short-circuits on `Placeholder`:
    no ffprobe, no duplicate Id.
  - A channel item without `Path` keeps `LocationType.Remote` (`BaseItem.cs` L348-364): it remains displayed as
    playable by the clients.
  - **`Fields=MediaSources` returns this `Placeholder`.** VERIFIED (L0.1): a single source
    `{"Type":"Placeholder","Protocol":"File","Path":null}` (flags normalized by the server). A client that read
    the sources outside `PlaybackInfo` can do nothing with it. The Web client does not; Android and Android TV:
    **NOT VERIFIED** (human).
- `OdyseeChannel` **never** implements `ISupportsMediaProbe` (ADR-002 §6 bis, RS-F1).
- `GetChannelItemMediaInfo(externalId)` finds the claim through the item and `ProviderIds["Odysee"]`, with HMAC
  verification (ADR-002 §1 b, RS-M3), then returns **a single source**:
  - empty `Id` (normalized to the item's Id);
  - `Protocol=Http`, `Container=mp4`, `Path` = loopback relay URL computed **at runtime** (§4);
  - **`IsRemote=false` in the source itself**, and not only in the response (L0.1): the loopback address is not
    an Internet source, and `MediaInfoHelper.cs` L307 (v12.4) cancels direct playback of an `IsRemote` source
    for a user with `ForceRemoteSourceTranscoding` (inferred from the code, not tested);
  - `RequiredHttpHeaders["User-Agent"]` = claim-specific relay marker (§3b, RS-F4);
  - `MediaStreams` = **real codecs** from the probe (§5), otherwise the fallback described in §5;
  - `RunTimeTicks`, `Size`, `SupportsProbing=false`.
- **Reservation rule: the callback only calls the network under a reservation.** The dynamic callback is called without a
  user, and by more callers than playback alone:
  - `PlaybackInfo` (`MediaInfoHelper.cs` L148);
  - the streaming state (`StreamingHelpers.cs` L129);
  - `GetMediaSource` (`MediaSourceManager.cs` L370-379), itself called by session reports
    (`SessionManager.cs` L382) and by subtitles (`SubtitleController.cs` L355);
  - the subtitle and attachment extractors.

  **The callback is also called by the stream route** when the 5 min cache has expired. VERIFIED (L0.1, 2026-11-22):
  `GET /Videos/{id}/stream.mp4` from Jellyfin Web 12 min after the first call triggered a second callback, and the
  `StreamGuardFilter` line **precedes** this callback in the log. The rule "`StreamGuardFilter` creates the
  reservation" therefore applies in the intended order.

  Some clients might call `PlaybackInfo` from a detail page, without playing. **Web: no**, VERIFIED
  (L0.2, 0 requests in 3 attempts). **Android and Android TV: NOT VERIFIED** (Q11, human). The callback therefore only triggers
  the RSS resolution and the probe (§5) **if a reservation exists for this claim**. A reservation is created by the
  action filter executed before `PlaybackInfo` (user identified by the principal, `OdyseeIdentityResolver` deferred to batch L9, budget counted,
  §8) or by `StreamGuardFilter` (§3a), and lives for 30 s. It is **returned** to the budget if no stream request arrives
  within these 30 s, unless the RSS resolution has already taken place (§8, RS-H1). **Conditional (Android, Android TV,
  awaiting the human)**: if one of these clients calls `PlaybackInfo` without playing, the reservation and the probe are
  moved to the **first stream request** (`StreamGuardFilter`); `PlaybackInfo` then makes no network call at all
  and uses the known codec or the fallback. Without a reservation, the callback returns the source
  with the already known codec (`CodecStore`), otherwise with the h264/aac fallback, **without any network call**. The invariant "listing
  and analyses never touch the RSS route" is thus preserved, and the per-user budget keeps its
  meaning.
- **For a claim refused by the guard** (paid, members-only, rental, unlisted, scheduled, non-MP4):
  **empty** list. `MediaInfoHelper` then sets `NoCompatibleStream` (L103-109), which the filter replaces with
  `NotAllowed` (§7).
- Jellyfin's 5 min cache is shared between users. This is acceptable, because the source contains **no
  user-specific data and no durable secret**:
  - the marker is claim-specific, changes every hour and depends on a key drawn at each startup (§3b);
  - the marker alone does not open the loopback endpoint: a single-use ticket is required (§3b, RS-M1);
  - the signed URL is never in the source;
  - the response filter never modifies these instances (§1, RS-M2).
- **Gains** compared to the prototype's static model:
  1. the real codecs are known **before** the direct playback computation, which the result filter does not allow
     (it runs after `MediaInfoHelper`);
  2. nothing playback-specific is written to disk anymore (`channelmediasourceinfos.json`);
  3. the loopback address follows the current network configuration;
  4. the prototype's `MediaSourceRevision`/`DateModified` workaround disappears.
- **Switching from the static to the dynamic model**: the static sources already saved
  (`channelmediasourceinfos.json`) must be **erased**, because they are only rewritten if `isNew` or
  `forceUpdate` (`ChannelManager.cs` L1171-1182). Inferred from the code; the mixed state was not tested (database reset
  before L0.1). In the test environment: reset (`FORCE=1 scripts/test-env.sh reset`, see
  `docker/test/README.md`). No installation outside testing exists; if a real migration became necessary, its
  mechanism would have to be defined (**NOT VERIFIED**).
- **Fallback if Android or Android TV fails** (for example a client that requires static sources in
  `Fields=MediaSources`): the prototype's static model.
  - `Path` = relay URL **without a token**; the marker (which can no longer rotate, the source being stored) is replaced by the sole consumption of a
    ticket (§3a).
  - Assumed codec h264/aac.
  - The probe is done in an action filter **before** `PlaybackInfo`. In case of a mismatch, the result filter
    re-evaluates compatibility with `StreamBuilder` (public in `Jellyfin.Model`) and the received profile, then sets
    `NoCompatibleStream`.

### 3. Access control: authenticated native relay, single-use ticket and locked-down loopback endpoint (M1, M2, M3, F10; RS-M1, RS-M3, RS-M9, RS-F4, RS-F5, RS-F6)

**a. Action filter `StreamGuardFilter` on `Videos/{id}/stream[.ext]` (GET and HEAD) and on the actions of the deny
list (§6).** For each request, therefore for each Range request and at each seek, in order:

0. **Odysee item?** Through the bound action argument of type `Guid` (`itemId`, `routeItemId` or `videoId` in
   `ActionArguments`), then `item.ChannelId` equal to the Id of the Odysee channel (RS-F6). Otherwise, the filter does not intervene.
1. **Anonymous request** (no `Jellyfin-UserId` claim) or **API key without a user**: the criterion is a
   **non-empty user Guid**, and not a "non-empty" claim: an API key carries `Jellyfin-UserId =
   00000000000000000000000000000000` (VERIFIED, L0.3, 2026-11-22: `isApiKey="True"` with this Guid). **Amended L7**:
   the plugin replaces the item's Id with a random Id in the bound arguments of the action
   (`StreamGuardFilter.ReplaceItemId`, `Playback/StreamGuardFilter.cs` L275-277), then lets the host's action
   run. The response is therefore, by construction, the host's response for an unknown Id on each route (status,
   `Content-Type` and body specific to the route), instead of a single `text/plain` 404 obtained through
   `ResourceNotFoundException`. The same treatment applies to a user who does not see the item (step 3).
   **VERIFIED (L7, 2026-11-23)** on 16 routes: status, `Content-Type` and body identical, down to the `traceId` for
   ProblemDetails responses (`docs/playback/README.md`, "Access control"). **Accepted risk**: only the
   `X-Response-Time-ms` header differs, which leaves a residual timing oracle of about 5 ms (orchestrator's measurement
   in batch L7) between an existing Odysee item and an unknown Id; it only reveals the existence of an Id, not its
   content. This check comes **before** any other, so that no
   401 or 403 reveals the existence of the item (RS-M3, ADR-002 §1 c). This closes the hole of fact 7. History: the
   L0 prototype answered 401 in this case; this is resolved in batch L7 (V4). VERIFIED (L0.3):
   `HttpContext.User` is indeed populated on the anonymous action `GetVideoStream` when the `ApiKey` is in the URL.
2. **Identity**: determined by `OdyseeIdentityResolver` from the sole `Jellyfin-UserId` claim of the principal
   (ADR-004 §5, RS-M5); never from a `userId` parameter. **Amended L7**: `OdyseeIdentityResolver` is not
   implemented (deferred to batch L9); the identity is read directly from the principal, according to the same rule.
3. **Item visibility**: `item.IsVisibleStandalone(user)` (`BaseItem.cs` L2075-2083, which includes
   `Channel.IsChannelVisible` and parental control by `OfficialRating`, L1898 and following). Refusal: response
   identical to that of an unknown Id (random Id, step 1, amended L7). Placed **before** the re-check, so that a blocked user (remote access,
   schedule) cannot distinguish an existing item from an unknown Id through a 403. VERIFIED (L0.3): an
   unauthorized channel (`EnableAllChannels=false`) is refused by `IsVisibleStandalone` (the prototype answered 403; the rule
   remains the 404).
4. **Jellyfin re-check** through `IAuthorizationService.AuthorizeAsync(User, <DefaultPolicy>)`, reusing
   the host's default policy (`ApiServiceCollectionExtensions.cs` L63-68, `DefaultAuthorizationHandler.cs`
   L41-93):
   - existing and non-disabled user;
   - **remote access** (`EnableRemoteAccess` outside the local network);
   - **parental schedule** (`IsParentalScheduleAllowed`).

   This code is not copied: it is called as is (policy obtained through
   `IAuthorizationPolicyProvider.GetDefaultPolicyAsync()`). Refusal: 403. **VERIFIED (L0.3, 2026-11-22)** with a
   second standard user, results identical to those of a native `[Authorize]` endpoint:
   - normal user in the local network → allowed;
   - parental schedule out of range → refused (`succeeded=False`), schedule cleared → allowed;
   - `EnableRemoteAccess=false` with IP in the local network → allowed; same setting with `LocalNetworkSubnets`
     excluding the IP → refused; the change of `LocalNetworkSubnets` applies **without a restart**.

   **The "reimplementation" fallback is abandoned.** A policy failure (`context.Fail()`) populates
   **no** `FailedRequirements` (VERIFIED, L0.3): to log the precise reason (remote access or schedule),
   the filter **recomputes** it itself, for diagnostic purposes only, with `INetworkManager.IsInLocalNetwork` and
   `UserEntityExtensions.IsParentalScheduleAllowed` (`Jellyfin.Data/UserEntityExtensions.cs` L148). The decision remains
   that of `IAuthorizationService`.
5. **Allowed action**: only the four `Videos.*Stream*` actions with `static=true` pass; any action of the
   deny list (§6), or missing `static`: 403.
6. **Rate** (§8): limit per (user, claim), relay concurrency per user and global, budget.
7. **Single-use ticket (RS-M1)**: in-memory deposit of a credit `(claimId, user fingerprint,
   expiration = now + 10 s)`, just before the action executes. Bounded store: at most 4 pending tickets
   per claim and 64 in total, the oldest being removed on overflow. **VERIFIED (L7, 2026-11-23)** in a
   container: a valid marker captured on the local loopback then replayed without a ticket → 404, log
   `refus ("ticket")` (refusal ("ticket")), the ticket having been consumed by the original stream request (206). V5 ter (action absent from
   the deny list) remains covered by the integration tests only.

This filter settles M3 **without any plugin token**: the identity and rights are those of the Jellyfin session,
re-checked at each request. If remote access is removed, if the parental schedule closes or if the user is
disabled, the next request fails. The Odysee identity is **never** chosen by a URL parameter. In V1, playback
is always anonymous on the Odysee side (RSS route).

**Why a ticket rather than the 60 s permit (RS-M1).** The initial permit was an **ambient** authorization:
for 60 s, any request to the loopback endpoint carrying the marker passed. Now the marker is passed to ffmpeg by the
host (`EncodingHelper.GetUserAgentParam`, `EncodingHelper.cs` L523-525, `-user_agent`): any host action
forgotten in the deny list of §6 could have caused ffmpeg to read the source during the permit's lifetime. Security
therefore depended on the exhaustiveness of the list. With the ticket, **refusal is the default rule**: only an action
that `StreamGuardFilter` has explicitly authorized deposits a credit.

- The ticket **cannot be transmitted** to the loopback endpoint: the relay only forwards `User-Agent` and `Range`
  (`FileStreamResponseHelpers.cs` L38-53), and the source (hence `Path`) is cached for 5 min and shared
  (`ChannelManager.cs` L404-416). It is therefore a **server-side credit, per claim**.
- It is consumed almost immediately: the external action makes the loopback GET **synchronously** during its
  execution (`VideosController.cs` L455-459, then `FileStreamResponseHelpers.cs` L35-57).
- The loopback endpoint atomically consumes the oldest valid ticket of that claim. An unconsumed ticket expires
  after 10 s and is counted ("expired tickets" statistic).
- Residual race: a local process that knows the marker of the claim and of the hour could consume the ticket
  during the few milliseconds between the deposit and the consumption; the legitimate request then fails
  (upstream 404, counted). This case already presupposes local access and knowledge of the marker.
- The notion of "hot claim" (signed URL in cache, §8) now only serves the budget; it no longer opens the endpoint.

**b. Loopback endpoint `GET /Odysee/Relay/{claimId}`** (`[AllowAnonymous]`, because the native relay sends no
authentication). It only answers 302 if **all** the following conditions are met; otherwise 404 without
detail:

| Check | Why |
|---|---|
| `claimId` = 40 lowercase hexadecimal characters | Input validation |
| **Local connection**: `RemoteIpAddress` is loopback (including `::ffff:127.0.0.1`) **or** equal to `Connection.LocalIpAddress` (server connecting to itself when Kestrel does not listen on loopback, F10) | Only the server can call. VERIFIED (L0.4 and L0.10): `loopback=True` in the default configuration; `remote=local=172.25.0.2`, `self=True` with a specific interface. **Does not distinguish** a same-host reverse proxy in host network mode (see RS-F5 below) |
| **`Host`** = the address and port computed in §4 | Rejects a request relayed by a proxy under another name |
| **No forwarding header**: `X-Forwarded-*`, `X-Original-*` (set by `UseForwardedHeaders` when `KnownProxies` is populated), `X-Real-IP`, `Forwarded`, `Via`, `X-Client-IP`, `True-Client-IP`, `CF-Connecting-IP` | Safety net against a reverse proxy on the same host, **with no guarantee value** (see RS-F5 below) |
| **Relay marker (RS-F4)** (transmission VERIFIED, L0.4, 2026-11-20: marker received on every request of the native relay, `uaIsMarker=True`, more than 10 occurrences including those of Jellyfin Web; the prototype used a random per-startup marker, the HMAC form per claim and per hour is to be validated in batch L7): `User-Agent` exactly equal to `Jellyfin-Plugin-Odysee/<version> (+https://github.com/garnajee/jellyfin-plugin-odysee) relay/<m>`, with `m = base64url(HMAC-SHA256(startupKey, "odysee:relay:" + claimId + ":" + h))[0..22]`, `h` = UTC hour number. Accepted values: current hour **and** previous hour (the source may stay cached for 5 min). `startupKey`: 32 bytes drawn at each startup, in memory only. Constant-time comparison | The marker is injected by the dynamic source into `RequiredHttpHeaders["User-Agent"]`, which the relay forwards (`EncodingHelper.cs` L7518/L7528, then `FileStreamResponseHelpers.cs` L38-43). It keeps the form of the plugin's identifiable User-Agent (ADR-001 §4) |
| **Single-use ticket** consumed for this claim (§3a, RS-M1) | The endpoint only serves a stream request that `StreamGuardFilter` has just authorized |
| **Financial guard** re-evaluated on a claim younger than 60 s before any RSS resolution (§9); the cached signed URL is only served against a ticket (F2) | Financial invariant |
| **Target validation (RS-M9)** before issuing the 302: see §3c | The relay's client follows any redirect and returns the upstream status and body to the client |

- **Marker forwarded to the CDN after the 302 (RS-F4, L0.4).** The relay's client keeps the `User-Agent` header
  when it follows the redirect: only authorization is removed by .NET (inferred from .NET behavior). Observed
  (L0.4, 2026-11-22): the relay followed the 302 and the CDN answered **206** to a request whose User-Agent was the
  marker; the header was not captured on the CDN side (L0.4 bis partial). **Odysee therefore sees the marker**
  (`player.odycdn.com`), and the CDN accepts an arbitrary User-Agent (observed). The marker is designed so that this
  leak is harmless: claim-specific, valid for at most 2 h, derived from a key that changes at each
  startup, useful only on the loopback and useless without a ticket. It remains an honest identifiable User-Agent
  (no impersonation). To be documented for the administrator.
- **Host logs (RS-F4)**: `StreamBuilder` logs `Path` at Debug level (`StreamBuilder.cs` L736-741,
  L1443-1451), hence the loopback address and the claim. Neither the marker nor a secret appears there. Documented.
- **What really protects the endpoint (RS-F5)**: **only the marker and the ticket**. The IP, `Host` and
  forwarding header checks are only a net:
  - an nginx configured **by default** in front of Jellyfin on the same host connects from the loopback, rewrites
    `Host` to the upstream address (`$proxy_host`, for example `127.0.0.1:8096`) and adds no forwarding header as long
    as the administrator does not configure them (default behavior of `proxy_set_header` according to the nginx
    documentation): it passes the first three checks. **VERIFIED (L7, 2026-11-23)**: default nginx (`proxy_pass`
    alone) in Jellyfin's network namespace, refused by the marker; with an `X-Forwarded-For` sent by the client,
    refused by the forwarding header. The configuration with `KnownProxies` populated remains **NOT VERIFIED**;
  - **without `KnownProxies`**, Jellyfin processes no forwarding header (`ApiServiceCollectionExtensions.cs`
    L171-175, `ForwardedHeaders.None`): `RemoteIpAddress` is the proxy's address, often the loopback. The
    `X-Forwarded-*` headers remain present and are refused by the endpoint; if they are absent, only the
    marker + ticket pair stops the request;
  - with `KnownProxies` populated, `UseForwardedHeaders` replaces the IP with that of the real client and removes
    `X-Forwarded-For` by copying it into `X-Original-For`: the external request is no longer local;
  - **container in host network mode** (`network_mode: host`, probable case on the NAS): a same-host reverse proxy
    connects from the host's IP to the host's IP, so `RemoteIpAddress == LocalIpAddress` and the
    "server connecting to itself" check **lets it through** (inferred from L0.10, where `self=True` for a connection
    `172.25.0.2 → 172.25.0.2`). In this case, **only the marker and the ticket protect** the endpoint, the absence
    of forwarding headers remaining a net.

  These four cases are explicit verifications (V5 bis, L0.13 not executed, and V10 on the NAS).

**c. Redirect validation and residual trust in the CDN (RS-M9).** The relay's `NamedClient.Default` client
follows redirects (`Jellyfin.Server/Startup.cs` L88-108, `AllowAutoRedirect` at default) and returns to the
client the **upstream status and body** (`FileStreamResponseHelpers.cs` L57-96). Before issuing the 302, the endpoint
therefore validates the `Location` obtained through the RSS route:

- absolute URL, `https` scheme, port 443 (implicit or explicit);
- host in the closed list of known RSS hosts (`OdyseeUrls.AllowedRedirectHosts` of the prototype:
  `player.odycdn.com`, observed, `api-inventory.md` §4.3; `secure.odycdn.com`, cited in §4.1);
- no credentials (`user:pass@`), no **literal IP**, no control character;
- DNS resolution of the host: **all** addresses must be public according to the IP policy of ADR-005 §2.
  Limit: the host's client redoes its own resolution (no pinning possible), so that a DNS rebinding
  between the two remains theoretically possible on an Odysee host; accepted, because the host is under Odysee's control.

Any failure: 404 without detail on the loopback side, rate-limited Warning, statistic. **Documented residual trust**: once
the 302 is issued, the relay follows without checking a possible **second** redirect from the CDN and returns its content.
The plugin cannot prevent it without writing its own relay (ruled out); the probe (§5) requires a direct 206, which
detects a CDN that redirects, and the claim is then not cached.

Consequences:

- **M1 settled**: no permanent token is stored in `Path` anymore, nor even any `Path` in the database (§2). **RS-M1
  settled**: no more ambient authorization, one ticket per authorized request.
- **M2 settled**: the `/Odysee/Play` route is **removed**, like the `/Odysee/Stream` route with a client token.
- **F7 moot**: no token is issued.
- The HMAC secret disappears from the configuration (F6).

### 4. Loopback endpoint address (F10)

It is computed at runtime, at each source construction:

1. Listening interfaces: `INetworkManager.GetAllBindInterfaces(false)` (`MediaBrowser.Common/Net/INetworkManager.cs`
   L38). This is exactly what Kestrel listens on (`Jellyfin.Server/Extensions/WebHostBuilderExtensions.cs` L43, L80-85).
2. If the list is empty or contains "all interfaces", we take `127.0.0.1`, or `[::1]` if IPv4 is
   disabled.
3. If it contains a loopback address, we take that one.
4. Otherwise, we take the first listening address. The "server connecting to itself" check of §3b covers this case.
5. We complete with the HTTP port (`IServerApplicationHost.HttpPort`) and the `BaseUrl` of the network configuration.

- The prototype hard-coded `127.0.0.1` (`OdyseeChannel.MapClaims`). This is no longer the case.
- **VERIFIED (L0.10, 2026-11-22)** with a specific interface (`LocalNetworkAddresses=["172.25.0.2"]`, then
  restart): Kestrel only listens on `172.25.0.2`; from the container, `127.0.0.1:8096` is refused (a hard-coded
  address **fails**); the algorithm chooses the first interface (`http://172.25.0.2:8096`); the loopback endpoint
  receives the request with `self=True`, then RSS 302 and **206**. Default configuration (`::`): `127.0.0.1`.
- Case not covered: HTTP disabled, HTTPS only. Kestrel always listens on the HTTP port according to L85 (inferred from the code);
  **not tested in L0 or in L7, NOT VERIFIED**, deferred to batch L12 (performance and NAS) or to an
  administrator request.

### 5. Codec strategy: MP4 probe limited to the first viewing, cached

**Decision: read the MP4 header (`moov` atom) with 1 to 3 bounded Range requests, on the already resolved signed URL,
at the first `PlaybackInfo` of a claim. The result is cached.** The parser is written in C# in the plugin:
neither ffprobe nor ffmpeg.

| Step | Detail |
|---|---|
| Trigger | In `GetChannelItemMediaInfo`, if `CodecStore` has no entry for `(claimId, sdHash)` **and** if a user-bound reservation exists for this claim (§2, reservation rule) |
| Budget | The RSS resolution is counted in the global budget (§8), then reused immediately by the relay: **no additional distinct claim** (Odysee's limit applies to distinct claims per IP and per 120 s window, `api-inventory.md` §4.2) |
| Required status (RS-M9) | Each probe read requires a direct **206** response from the host validated in §3c (`odysee-media` client without redirect). A 3xx, a 200 or any other status makes the probe fail **and** prevents the caching of the signed URL: the claim is not relayed until a subsequent resolution has given a 206 |
| Read 1 | `Range: bytes=0-65535`. Analysis of the top-level boxes (`ftyp`, `moov`, `mdat`, `free`…) |
| Read 2, if `mdat` precedes `moov` (non-faststart file) | Size of `mdat` (32 or 64 bits) gives the offset of the next box; `Range` of 64 KiB at this offset |
| Read 3, if `moov` overflows | Rest of `moov`, **capped at 4 MiB in total** (`Mp4CodecProbe.MaxBytes`, `Playback/Mp4CodecProbe.cs` L87); incremental analysis up to the `stsd` of each track. **Amended L7**: if the `moov` exceeds 4 MiB (measured on a 186 min video, `docs/playback/README.md`), the first 4 MiB are analyzed; the video track is generally in it. If the audio track is not reached, the result carries `AudioAssumed = true` and the audio is assumed to be AAC (`Mp4CodecProbe.cs` L22, L34) |
| Extraction | `hdlr` (`vide`/`soun`), sample entry `stsd`: `avc1`/`avc3` → h264 (profile and level in `avcC`), `hvc1`/`hev1` → hevc (depth), `vp09` → vp9, `av01` → av1, `mp4a` + `esds` (OTI 0x40/0x66-0x68 → aac, 0x69/0x6B → mp3), `Opus`, `fLaC`, `ac-3`, `ec-3`; width, height, channel count |
| Result | Real `MediaStreams`. The server then decides on direct playback with the client's profile: in case of incompatibility, no direct playback, hence `NoCompatibleStream` (§7), with a **precise cause** logged and visible to the administrator |
| Cache | `CodecStore` under `CachePath/odysee/codecs/` (JSON under 1 KiB per `sdHash`, counted in the 500 MB, ADR-005), without functional expiration (an `sdHash` is immutable), but purged by the LRU policy |
| Probe failure (budget exhausted, video track absent from the first 4 MiB, unknown box, network) | **Assumed h264/aac** fallback, marked "unverified" in the statistics; new probe at the next viewing. Administrator option "refuse playback if the codec could not be verified" (disabled by default): **not implemented in batch L7, deferred to batch L8** |

- **Why not "assume H.264/AAC" alone**: an HEVC, VP9 or AV1 file would make the player fail with a generic
  error, or would be relayed for nothing (§7.1 requires an explicit error). lbry-sdk accepts VP9 and AV1 in MP4
  (fact 10).
- **Why not ffprobe**: it would launch ffmpeg on the remote source, which is exactly what the filter must
  prevent. It can also read several MB in an unbounded way.
- **Why this is compliant**: at most 4 MiB + 128 KiB are read once per file, far from a
  "full download", and nothing is stored apart from the codec metadata.
- **`AudioAssumed` risk (amended L7)**: if the real audio track is not AAC (Opus, AC-3, E-AC-3, FLAC
  in an MP4 whose `moov` exceeds 4 MiB), the server may wrongly decide on direct playback and the client fail
  with a generic error instead of `NoCompatibleStream`. Accepted: case limited to very long videos, no transcoding triggered, and the administrator sees the result
  as unverified. The batch L8 option will make it possible to refuse these playbacks.

### 6. Anti-transcoding: filter by action descriptor (F8)

`StreamGuardFilter` identifies the item through the bound action argument of type `Guid` (`itemId`, `routeItemId` or
`videoId`) and `item.ChannelId` (RS-F6), then, if it is an Odysee item, applies a **deny list by
controller and action** (`ControllerActionDescriptor`). This list is more robust than the prototype's path
matching. Since RS-M1, it is no longer the only barrier: an action absent from the list gets no ticket
(§3a), hence cannot reach the loopback endpoint. The refusal **does not depend on authentication**; for an anonymous
request, it takes the form of the response for an unknown Id (§3a, step 1, amended L7):

| Controller.action (v12.4) | Decision |
|---|---|
| `Videos.GetVideoStream`/`HeadVideoStream`/`GetVideoStreamByContainer`/`HeadVideoStreamByContainer` (L314, L552) | Allowed **only** with `static=true` and after the checks of §3a; otherwise 403 |
| `DynamicHls.*` (L164 `live.m3u8`, L404 `master.m3u8`, L745 `main.m3u8`, L1086 `hls1/...`, `Audio` equivalents), `HlsSegment.*` | 403 |
| `Audio.*` (L88, L252), `UniversalAudio.*` (L92) | 403 |
| `Subtitle.GetSubtitle`, `GetSubtitleWithTicks`, `GetSubtitlePlaylist` (L208, L294, L337), `SearchRemoteSubtitles`, `DownloadRemoteSubtitles`, `UploadSubtitle`, `DeleteSubtitle` (L91-L419) | 403 (ffmpeg extraction on a remote source) |
| `VideoAttachments.GetAttachment` (`Videos/{videoId}/{mediaSourceId}/Attachments/{index}`, L50) | 403 |
| `Trickplay.*` (L50, L79) | 403 |
| `Library.GetFile` (L109), `Library.GetDownload` (L669, already natively blocked by `Video.CanDownload` → `IsFileProtocol`) | 403 |
| **Generic rule**: any other action carrying an attribute whose type name is `ProducesVideoFileAttribute`, `ProducesAudioFileAttribute` or `ProducesFileAttribute` (read by reflection, because `Jellyfin.Api` is not on NuGet) | 403 |

- The refusal of `Lavf*` User-Agents (audit F9) is removed: it hampered legitimate mpv/ffmpeg clients. The loopback endpoint
  requires the marker and a single-use ticket anyway (§3a).
- **Observed safety net** (**not implemented in batch L7, deferred**; the deny list, the ticket and the
  V6 tests without ffmpeg cover the risk in the meantime): a subscription to `ISessionManager.PlaybackStart` (`ISessionManager.cs` L27) logs
  at Warning level and counts any Odysee session whose `PlayMethod` is `Transcode`, which should never happen
  (`DirectStream`, displayed for every Odysee playback by the Web client, §1, is not counted). It kills no process: the TranscodeKiller model lets ffmpeg start, which violates "never"
  (`jellyfin12-study.md` §5.6 c).
- **Administrator documentation**: recommended user policy, without transcoding or remux
  (`UserPolicy.cs` L144). Specify that it also applies to local libraries.

### 7. Explicit errors (§7.1, §7.4)

| Situation | `PlaybackInfo` response | Message displayed by jellyfin-web 12.4 (French interface) |
|---|---|---|
| Client profile incompatible with the probed codecs | `ErrorCode = NoCompatibleStream`, no `TranscodingUrl` | « Erreur de lecture — Ce client n'est pas compatible avec le média et le serveur n'envoie pas de format compatible. » (Playback error — This client is not compatible with the media and the server is not sending a compatible format.) VERIFIED (L0.2, 2026-11-22) |
| Paid, members-only, rental, unlisted or scheduled claim (guard) | `ErrorCode = NotAllowed` (`PlaybackErrorCode.cs` L11) | « Erreur de lecture — La lecture de ce média n'est pas autorisée. » (Playback error — Playback of this media is not allowed.) VERIFIED (L0.2, 2026-11-22). Generic text: the precise reason appears in the item's title and description (ADR-002 §6) |
| Rate budget exhausted | `ErrorCode = RateLimitExceeded` (L21) | « Erreur de lecture — Ce média ne peut pas être lu à cause de la limite de débit. » (Playback error — This media cannot be played because of the rate limit.) VERIFIED (L0.2, 2026-11-22) |
| Odysee unavailable or in error | `NoCompatibleStream` + Warning log + statistics | Same text as the first row (inferred: same error code, case not played in L0) |

- **Second generic dialog**: in the three cases, jellyfin-web then displays a second dialog, « Il y a eu une
  erreur lors de l'exécution de la requête. Veuillez réessayer plus tard. » (There was an error processing the request. Please try again later.), and issues no stream request.
  VERIFIED (L0.2, 2026-11-22). Client behavior, outside the plugin's control: to be documented.
- Test conditions: the codes were **forced** by an experiment setting of the prototype on a free claim;
  no paid claim was touched.
- Display of these codes by Android and Android TV: **NOT VERIFIED** (human, test H7 of the `l0-results.md` list).
- The client cannot receive a free-form message from the plugin: the limitation is documented.

### 8. Rate limiting and fair sharing (RS-H1)

**Review finding (RS-H1)**: with the initial rules, a single account could exhaust the household's budget. The
per-user limit (1 new claim per 30 s, i.e. 4 per 120 s) exceeded the global budget (2 per 120 s); the
reservation was counted as soon as `PlaybackInfo`, even without playback, and the RSS probe started from that `PlaybackInfo`;
the limit of 120 requests per minute was **per claim**, hence shared between viewers. Scenario: one account starts
a new claim every 60 s, and all the others receive `RateLimitExceeded`; three viewers of the same
claim block one another (429).

| Level | Default rule | Effect if exceeded |
|---|---|---|
| **Global, household** (same public IP as all the devices) | At most **2 distinct claims newly resolved through the RSS route over a sliding 120 s**, according to `api-inventory.md` §4.2 (`download=true` → 429 beyond 2). **Amended L7**: the re-resolution of a **committed** claim (definition below) is recorded in the household window, because Odysee counts it, but is never refused. Technical administrator setting, because the production values are not verified | `RateLimitExceeded` at `PlaybackInfo`; 429 at the stream filter |
| **Per-user bucket** | At most **max(1, global − 1)** new claims per user over the same sliding window (1 with the default setting). A user can therefore never occupy the entire budget alone as soon as the global is 2 or more | `RateLimitExceeded` |
| `PlaybackInfo` per user | 30 Odysee `PlaybackInfo` per minute | `RateLimitExceeded` |
| **Relay concurrency** | **2 active relays per user** and an **adjustable global cap** (default: 4). A relay is counted from the start of the stream action until the end of the response (`HttpContext.Response.OnCompleted`). **VERIFIED (L7, 2026-11-23)**: 3rd simultaneous relay of a user → 429, then 206 after the two clients gave up (lease returned at the end of the response) | 429 at the stream filter |
| **Per (user, claim)** | 120 stream requests per minute (seeks produce bursts of Range requests), counted by `StreamGuardFilter`. Replaces the per-claim limit, shared between viewers. The loopback endpoint no longer has its own limit: it is bounded by the tickets (§3a) | 429 |
| 429 received from Odysee | Respect `Retry-After` (or 120 s), global budget frozen, Warning, statistics | `RateLimitExceeded` |

- **Reservation at `PlaybackInfo`**: an action filter executed before `PlaybackInfo` reserves a slot, in the user's
  bucket and in the global budget, if the claim is not already active (reserved, resolved within the window or
  committed; `TryReserve` → `Admission.AlreadyActive`, `Security/RateLimiter.cs` L122-138). The user thus receives
  a clear error before launching the player.
- **Committed claim (amended L7)**: claim whose last stream request is less than 30 min old
  (`RateLimiter.EngagedFor`, `Security/RateLimiter.cs` L22). A committed claim does not consume the user's
  bucket and is never refused by the budget (`CanResolve`, L184-198); only the freeze following a 429
  from Odysee blocks its re-resolution. Its re-resolution (seek or resume after the signed URL expires) is recorded
  in the household's sliding window (`RecordResolution`, L201-224), because Odysee counts it: it can therefore cause a
  **new** claim of another user to be refused in the same window. Accepted: this is the real cost at Odysee.
  - **Return**: if no stream request from this user for this claim arrives within 30 s, the
    reservation is returned to the bucket and to the budget, **unless the RSS resolution has already been done** (the cost is then
    committed at Odysee).
  - **Conditional (Android, Android TV, awaiting the human)**: the Web client does not call `PlaybackInfo` without playing
    (VERIFIED, L0.2); if Android or Android TV does, the reservation and the probe move to the first stream request
    (§2).
- **Identity for the budget (RS-M5)**: the user is the one of the `Jellyfin-UserId` claim of the principal
  (`OdyseeIdentityResolver`, ADR-004 §5; not implemented in batch L7, deferred to batch L9, identity read directly from
  the principal), never the `userId` of the request, which an administrator can use to designate
  another user (`MediaInfoController.cs` L77, L151-167; `RequestHelpers.cs` L67-85). API key without a user
  or `userId` different from the principal: treated as anonymous, hence **no reservation** nor network call.
- **Refusal statistics per user fingerprint** (HMAC of the user Id, 8 characters): the administrator
  sees that the same account causes the refusals, with no Id or name in the statistics (ADR-006 §3). **Amended L7**: the
  HMAC key is drawn at each startup, in memory only (`Playback/PlaybackGate.cs` L50), and is not the identity key.
  Accepted: the statistics are not persisted, so a fingerprint does not have to remain stable from one startup to
  the next; the identity key thus has no additional use.
- The household's other devices (browser on odysee.com) consume the same budget unbeknownst to the plugin: a real 429
  remains possible. It is handled as above.
- The signed URL is cached for `min(5 min, rss_exp − 90 s)`, as in the prototype, and **shared between
  users** for the same claim (it is not tied to a user, `api-inventory.md` §4.3), only after
  validation of the `Location` (§3c) and, when a probe takes place, only if it obtained a 206 (§5, RS-M9).

### 9. Hardened financial guard (F1, F3)

`ClaimAccessGuard` (refuse by default when in doubt) adds to the prototype's rules:

- **F1 amount**: a present `fee` requires a readable amount **exactly equal to 0** (`decimal`). A negative,
  unreadable amount or an object without an amount is refused (the prototype accepted `amount <= 0`).
- **F1 date**: a present but unreadable `release_time` is refused (`Scheduled`/`Invalid`); future date refused.
- **F1 tags**: **NFKC** Unicode normalization, removal of format characters (category `Cf`, including zero-width
  spaces), removal of leading and trailing spaces, invariant lowercase, then comparison:
  - tags and prefixes `c:members*`, `c:purchase*`, `c:rental*`, `c:unlisted*`;
  - `c:scheduled*` with a future date;
  - mature tags (ADR-002 §5).
- **F3 name**: claim name refused if it is `.` or `..`, if it is empty, if it contains `/`, `\`, `%`, `?`, `#` or a
  control character. It is encoded as a path segment in the RSS URL.
- `sd_hash`: exactly 96 hexadecimal characters. `claim_id`: 40 lowercase hexadecimal characters.
- The guard is the **only** factory of `VerifiedFreeClaim` (ADR-001 §2). It is called:
  1. at mapping (defense in depth);
  2. in `GetChannelItemMediaInfo`;
  3. at the loopback endpoint, before any RSS resolution, on a claim younger than 60 s.

## Alternatives ruled out

| Alternative | Reason for rejection |
|---|---|
| Direct 302 to the signed URL (client `Path` = plugin endpoint) | Seek or resume beyond 10 min broken on Chromium (test of 2026-11-20); requires a client token in `Path` (M3) |
| Byte relay written by the plugin (`/Odysee/Stream` that copies the bytes) | The native relay already does the same thing with Jellyfin authentication. A plugin relay would have to handle Range, backpressure and cancellations itself, and the Web client would send it no authentication (web: L2876-2878) |
| Non-empty `RequiredHttpHeaders` to force the Web relay | Ineffective: `.length` of a JSON object is `undefined` (fact 5) |
| Permanent HMAC relay token in `Path` (prototype) | M1: permanent, visible to any user through `Fields=MediaSources` |
| 8 h client token `u/e/s` (prototype) | M3: bearer, without re-checking remote access or the parental schedule |
| Static source + dynamic source | Duplicate source Id (fact 8) |
| `IMediaSourceProvider` (dynamic sources for any item) | Combined with static sources: same duplicates problem; no advantage over the channel callback |
| Assume H.264/AAC without a probe | Generic errors on HEVC, VP9 or AV1 (contrary to §7.1) |
| ffprobe probe | Launches ffmpeg on the remote source; unbounded read |
| Kill transcoding after it starts (TranscodeKiller) | ffmpeg starts anyway: violates "never" |
| Odysee HLS (quality variants) | HLS not eligible for direct playback in 12.x (`StreamBuilder.cs` L29, L722-729): would require a remux |

## Consequences

- **NAS bandwidth**: every Odysee playback goes through the server (rate equal to that of the video, often
  2 to 8 Mb/s). It must appear in the installation documentation and in the statistics (number of active
  relays).
- **Quality**: only the original MP4 is offered, with no quality choice (§7.2: "not deliverable", `feasibility-report.md`
  §5). The §7.2 "best quality if the original is not accessible" is moot: if the MP4 is not
  accessible, it is an error.
- **Resume**: unchanged, handled by Jellyfin (prototype, lines 9b-9d). The relay re-resolves on every request, so
  resume works after the signed URL expires.
- The plugin no longer has any persistent secret for playback (marker key and statistics fingerprint key in
  memory only, amended L7). The persistent identity key
  (ADR-002 §1 a) serves to mask the Ids, not to authorize a playback.
- Access control is stricter than for Jellyfin's local items (anonymous relay permitted by the host):
  Odysee items require a session.
- **Main risk**: the flags of the `PlaybackInfo` response depend on client behavior. VERIFIED on
  the Web (L0.2); Android and Android TV **NOT VERIFIED**. The "`Path` with `ApiKey`" fallback is ready.
- The dashboard displays "DirectStream" for Odysee playbacks although there is no remux (§1): to be
  documented.

## Verification

| # | Check | Type | Owner |
|---|---|---|---|
| V1 | Web (Chromium and Firefox): with the flags of §1, the video request goes to `/Videos/{id}/stream.mp4?Static=true…`; seek beyond 11 min: 206; error texts of §7. VERIFIED (L0.2, 2026-11-22) on a prototype: Chrome for Testing 1254 and Firefox, seek to 3,000 s after a 690 s pause → 206, texts of §7 recorded. **VERIFIED (L7, 2026-11-23)** on the batch L7 code, Chromium only (Chrome for Testing 1254, without falsifying `canPlayType`): start 206, 690 s pause then seek to 3,000 s (beyond 11 min) → 206, resume at the saved position (`StartTimeTicks`, Range → 206). Firefox not replayed in batch L7 | Headless browser (local) then human | orchestrator, human |
| V2 | Android TV, old and new player, and Android: playback, seek beyond 11 min, display of `NotAllowed`/`NoCompatibleStream`/`RateLimitExceeded`, `PlaybackInfo` on the detail page (Q11), method displayed in the dashboard. **NOT VERIFIED** (list H1 to H10 of `l0-results.md`) | Human on real devices | human |
| V3 | Dynamic model: no duplicate source, no ffprobe, `LocationType=Remote`, Play button displayed, `Fields=MediaSources` = `Placeholder` without a callback call, `IsRemote=false` in the source. VERIFIED (L0.1, 2026-11-22) on a prototype. **VERIFIED (L7, 2026-11-23)**: migration of 80 items (`Path` erased, saved sources deleted), a single source without duplicates; 40 `Placeholder` with `Fields=MediaSources,Path`, without callback call or RSS resolution | Container | orchestrator |
| V4 | Anonymous `/Videos/{id}/stream?static=true` or through an API key (empty user Guid) for an Odysee item: **response identical** (status, `Content-Type`, body) to that of an unknown Id, including without `static=true` and on the refused actions (RS-M3); user without remote access outside the local network: 403; outside the parental schedule: 403; item not visible: 404. 403 refusal for remote access and schedule: VERIFIED (L0.3, 2026-11-22) on a prototype. **VERIFIED (L7, 2026-11-23)**: anonymous relay and through an API key → response identical to that of an unknown Id on 16 routes (down to the `traceId`; only `X-Response-Time-ms` differs, accepted residual timing oracle, §3a); outside the parental schedule → 403, reason `parental-schedule`, no Odysee call. Remote access outside the local network: not replayed in L7 (VERIFIED L0.3 only) | Container + unit | security expert |
| V5 | Loopback endpoint: refusal without a marker, with the marker of another claim or of an hour earlier than the previous one, **without a ticket**, with an expired (> 10 s) or already consumed ticket, with `X-Forwarded-For`/`X-Original-For`/`Via`, with a foreign `Host`, from a non-local IP. **VERIFIED (L7, 2026-11-23)** in a container: refusal without a marker, with a forged marker, with `X-Forwarded-For`, with a foreign `Host`, with an invalid claim, from the Docker gateway, and valid marker replayed **without a ticket** (404, `refus ("ticket")`); the other cases through the unit tests (`RelayMarkerAndTicketTests`: current and previous hour accepted, older refused; ticket consumed once; ticket expired after 10 s) | Unit (`FakeTimeProvider`) + container | security expert |
| V5 bis | RS-F5: default nginx on the same host (without `KnownProxies`, without added headers) → an external request to `/Odysee/Relay/{claim}` is refused by the marker + ticket pair alone; same test with `KnownProxies` populated and with `X-Forwarded-*` headers. **VERIFIED (L7, 2026-11-23)** for default nginx on the same host (refusal by the marker; with `X-Forwarded-For`: refusal by the forwarding header). With `KnownProxies`: **NOT VERIFIED** | Container | security expert |
| V5 ter | RS-M1: a host action absent from the deny list (simulated by a test controller that launches a read of the source with the marker) does not get a 302: no ticket | Integration | security expert |
| V5 quater | RS-M2: `PlaybackInfo` GET and POST, with compatible profile, incompatible profile, `ErrorCode` set (early return L184-187) and `ApiKey` fallback: no Odysee source of the response contains `Path`, `RequiredHttpHeaders` or `TranscodingUrl`; the 5 min cache source is **unchanged** after the response (instance compared before/after) and a second response for another user does not contain the first user's `ApiKey` | Integration + container | security expert |
| V5 quinquies | RS-M9: `Location` in `http`, port 8443, unknown host, `user:pass@`, literal IP, name resolved to a private address → no 302; probe receiving a 302 or a 200 → failure, URL not cached. **VERIFIED (L7, 2026-11-23)**, including the DNS check "all addresses public" (reservation M1, exit condition of L7): unit tests `RedirectTargetValidatorTests` and `SignedUrlResolverTests`, according to `docs/PLAN.md` (commit `38a6770`) | Unit | security expert |
| V5 sexies | RS-F4: does the User-Agent received by the CDN (test server playing the CDN behind a 302) contain the marker? Result recorded. **Partial (L0.4, 2026-11-22)**: real CDN returning 206 with the marker as User-Agent, transmission inferred from .NET behavior; capture on the CDN side not done | Container (L0.4 bis) | orchestrator |
| V6 | Routes of §6: 403 for an Odysee item, unchanged for a local item, no ffmpeg process. **VERIFIED (L7, 2026-11-23)** for the Odysee item: transcoding, subtitles, attachments, trickplay, file → 403, no ffmpeg or ffprobe; old routes `/Odysee/Play` and `/Odysee/Stream` → 404. Local item: not recorded in `docs/playback/README.md` | Container (script) | test expert |
| V7 | MP4 probe: fixtures (faststart, non-faststart, `moov` > 64 KiB, HEVC, VP9, AV1, Opus); 4 MiB cap respected; number of requests ≤ 3 | Unit (truncated header files) | video playback expert |
| V8 | Budget: 3rd distinct claim in under 120 s → `RateLimitExceeded` without an RSS call; Odysee 429 → freeze. **VERIFIED (L7, 2026-11-23)** in a container for the budget (see V8 bis). Freeze after a real Odysee 429: **NOT VERIFIED** in a container (not provoked, so as not to block the household's budget), covered by the unit tests | Unit (`FakeTimeProvider`) | backend |
| V8 bis | RS-H1, **two users** (`FakeTimeProvider`): A starts a new claim every 60 s for 10 min; B obtains a new claim in each 120 s window; A is refused beyond their bucket. Reservation without a stream request returned after 30 s (unless RSS resolution done). 3 viewers of the same claim with bursts of seeks: no 429. 3rd simultaneous relay of a user → 429; global cap respected. Refusals counted per user fingerprint. **VERIFIED (L7, 2026-11-23)** in a container, three users in under 120 s: alice B accepted, alice 2nd claim refused (bucket), bob C accepted, admin D refused (global budget), no RSS resolution for the refusals; 3rd simultaneous relay of alice → 429, then 206 after the two clients gave up | Unit + container | backend |
| V8 ter | RS-M5: `PlaybackInfo` from an administrator with `userId=<Bob>` and through an API key → Bob's budget intact, no reservation. **VERIFIED (L7, 2026-11-23)** in a container for the administrator with `userId=bob`: no reservation, no network call. Through an API key: **NOT VERIFIED in a container**, masked by the host bug (`POST PlaybackInfo` with profile → 500, see "L7 amendment"); absence of reservation by design only (§8), no dedicated test found | Integration + container | security expert |
| V9 | Guard: negative amount, unreadable `release_time`, tag with U+200B, name `..` → refused; mutation test (disable the price check → red tests) | Unit | security expert |
| V10 | DS923+ NAS behind the DSM reverse proxy: headers actually added, container network mode (`network_mode: host` or bridge), refusal of the loopback endpoint from outside by the marker + ticket pair alone | Human on the NAS | human |
| V11 | Programmatic call of `IAuthorizationService` with the default policy. VERIFIED (L0.3, 2026-11-22): results identical to a native `[Authorize]` endpoint, `FailedRequirements` empty on failure | Container (L0) | orchestrator |
| V12 | Eligibility (L0.2): the filter reads the server-computed `SupportsDirectPlay` before rewriting; compatible profile → `SupportsDirectStream=true`, no error; incompatible profile → `NoCompatibleStream`, no `TranscodingUrl`. VERIFIED (L0.1, 2026-11-22) on a prototype; to be replayed on the batch L7 code | Integration + container | video playback expert |
| V13 | Callback triggered by the stream route after the 5 min cache expires: the `StreamGuardFilter` reservation precedes the callback, the RSS resolution takes place under a reservation. Order VERIFIED (L0.1, 2026-11-22) on a prototype. **VERIFIED (L7, 2026-11-23)**: seek after a 690 s pause → `StreamGuardFilter` (ticket deposited), callback (cache expired, codecs known, no network call), RSS resolution through the loopback endpoint, 302, 206 | Container | video playback expert |
| V14 | Loopback address (§4): specific interface → first interface, relay 206 (VERIFIED, L0.10, 2026-11-22, on a prototype); HTTPS only (**NOT VERIFIED**, neither in L0 nor in L7) | Container | Docker expert |
