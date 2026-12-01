# Batch L0 — results of the risk-reduction prototypes (phase 3)

- Trial dates: 2026-11-20 (L0.1, L0.2, L0.4, L0.5, L0.7, L0.8, start of L0.3) and 2026-11-22 (rest of L0.3,
  L0.6, L0.9, L0.10, Web errors, Firefox). The container stayed up between the two sessions.
- Agent: video playback expert (`playback-expert`), isolated worktree. The experiment code is **throwaway**: it compiles
  with `-p:TreatWarningsAsErrors=false` (the analyzers report warnings on `src/**/L0/`), and the
  165 existing unit tests pass. **Do not merge this code into `main`**: it only exists to answer the
  L0 questions.
- Environment: `lscr.io/linuxserver/jellyfin:12.4ubu2604-ls60` (Jellyfin 12.4.0), colima arm64, container
  `odysee-jellyfin-test`. Database reset on 2026-11-20 (`FORCE=1 scripts/test-env.sh reset`, then `bootstrap`).
  The prototype items carried already-saved static sources (`channelmediasourceinfos.json`), which are only
  rewritten if `isNew` or `forceUpdate`: without this reset, L0.1 would have been skewed.
- Content: free content only. All playbacks used **a single 100-minute claim**
  (`8cf53aab39c01b0becebef827da3f4039c7daf53`, item `f616ce4b60d887639b5da5cc1338cef7`), hence a single distinct RSS
  resolution, not counting new resolutions of the same claim. No paid claim was touched: the error
  codes were forced through an experiment setting.
- Secrets: no token, password or `rss_sig` appears here. `ApiKey=***` everywhere.

## Experiment code (worktree)

| File | Role |
|---|---|
| `src/Jellyfin.Plugin.Odysee/Catalog/OdyseeChannel.cs` | `IRequiresMediaInfoCallback` + `IDisableMediaSourceDisplay`. Empty `MediaSources`, null `ImageUrl`. Callback **with no network call at all**: one `Http`/`mp4` source, with `Path` = computed loopback relay, `RequiredHttpHeaders["User-Agent"]` = marker, `IsRemote=false` and assumed h264/aac codecs. `retention:<n>` folder |
| `src/Jellyfin.Plugin.Odysee/L0/L0Runtime.cs` | Random 32-byte marker drawn at each startup, 60 s permit, cache of listed claims, forced error codes, relay address (ADR-003 §4) |
| `src/Jellyfin.Plugin.Odysee/L0/L0Filters.cs` | `L0PlaybackInfoFilter`: ADR-003 §1 flags (`Flags` mode), `PathApiKey` fallback, forced errors. `L0StreamGuardFilter`: `static` required, user required, `IAuthorizationService` + default policy, `IsVisibleStandalone`, permit |
| `src/Jellyfin.Plugin.Odysee/L0/L0RelayController.cs` | `GET/HEAD /Odysee/Relay/{claimId}` (loopback or server-to-itself connection, marker, no forwarding headers, permit), then 302. Admin endpoints `/Odysee/L0/State`, `/Odysee/L0/Retention/Refresh` and `/Odysee/L0/Delete/{itemId}` (same call as the `deadIds` purge) |
| `src/Jellyfin.Plugin.Odysee/L0/L0ImageProvider.cs` | `IDynamicImageProvider`. Downloads **only** through the `thumbnails.odycdn.com` resizer (no publisher URL is called directly by the server) |
| `src/Jellyfin.Plugin.Odysee/L0/L0HostedService.cs` | `AddHostedService` (L0.7), Data Protection probe (L0.8), subscription to `UserDataSaved` and `ItemRemoved` |
| `src/Jellyfin.Plugin.Odysee/L0/L0Retention.cs` | Registry (claims, generation) and background re-creation under the parentless folder |
| `src/Jellyfin.Plugin.Odysee/Odysee/OdyseeRequestThrottle.cs` | Logs **every** HTTP request to Odysee (`L0-ODYSEE-HTTP`, host, path and RPC method, without query or `Location`) |
| `src/Jellyfin.Plugin.Odysee/Search/OdyseeSearchProvider.cs` | Timestamped `L0-SEARCH` log (start, token cancellation, materialization, return) |
| `tests/l0/*.sh`, `*.js`, `*.py` | Replayable scripts: `deploy.sh`, `jf.sh` (API without printing secrets), `setconf.sh`, `l01-*.sh`, `l03-authz.sh`, `l05-images.sh`, `l06-retention.sh`, `l09-*.sh`, `l10-bind.sh`, `web.sh`/`web-l02.js` (Playwright, real Jellyfin UI), `web-errors.sh`, `codec.sh`, `itemid.py` (Id formula), `dbinspect.py` |
| `tests/l0/logging.json` | Debug overrides (`MediaBrowser.Providers`, `Emby.Server.Implementations.Library`, `Jellyfin.LiveTv.Channels`) copied into `docker/test/config/` |

## Summary

| # | Question | Verdict | Consequence |
|---|---|---|---|
| L0.1 | Dynamic source | **CONFIRMED** | ADR-003 §2 retained. Three clarifications to add (see L0.1) |
| L0.2 | Steering to the relay through the flags | **CONFIRMED on the Web** (Chromium and Firefox), late seek → 206. Android and Android TV: **NOT TESTED** (human) | ADR-003 §1 retained for the Web. The `PathApiKey` fallback is ready in the prototype |
| L0.3 | `IAuthorizationService` from a filter | **CONFIRMED** | No reimplementation. Fix the "non-empty user" test (API key = empty Guid) |
| L0.4 | User-Agent marker through `RequiredHttpHeaders` | **CONFIRMED** | The marker follows the 302 all the way to the Odysee CDN (to be documented) |
| L0.5 | `IDynamicImageProvider` + `IDisableMediaSourceDisplay` | **CONFIRMED** | ADR-005 §1 (main path) retained. The Odysee resizer responds |
| L0.6 | Retention under a parentless folder | **REFUTED on the criterion "present in Continue Watching"**. Confirmed for: same Id, resume position attached, second re-creation in under 3 h, survival of cleanup, channel refresh and restart | **Human decision required** (ADR-002 §3 and §7). See the options |
| L0.7 | `AddHostedService` | **CONFIRMED** | `IScheduledTask` unnecessary for this need |
| L0.8 | Data Protection in the image | **CONFIRMED** | Master key in clear text on disk (0600): to be documented in ADR-004 |
| L0.9 | First search call almost empty | **EXPLAINED**: two measured causes | The bounded wait of ADR-002 §8 is not enough on its own |
| L0.10 | Loopback address with a specific interface | **CONFIRMED** (ADR-003 §4 algorithm) | The prototype's hard-coded `127.0.0.1` fails in this case |

## L0.1 — Dynamic source (`IRequiresMediaInfoCallback`, empty `MediaSources`)

**Hypothesis.** There is a single source, with no duplicate Id; no ffprobe; the Play button is displayed; listing
with `Fields=MediaSources` triggers no Odysee call.

**Experiment.**

- `bash tests/l0/l01-listing.sh`: browsing the channel and "Tendances" as alice, with `Fields=MediaSources,Path`.
- `bash tests/l0/l05-images.sh`: creation of 20 new items in "Récents", then reading the providers'
  log.
- `bash tests/l0/l01-playbackinfo.sh f616ce4b60d887639b5da5cc1338cef7`: `PlaybackInfo` as POST with an
  h264 profile, as POST with a profile without h264, then as GET.

**Raw result.**

- Listing: 20 items, `LocationType=Remote`, `Path=null`. `MediaSources` contains a single source
  `{"Type":"Placeholder","Protocol":"File","Path":null,"DP":true,"DS":true,"TC":true}` (values normalized by the
  server). The log contains **no** `L0-CALLBACK` line during the listings (2 folders, 40 items), and
  the only Odysee requests are `claim_search` (`L0-ODYSEE-HTTP ... rpc="claim_search"`).
- `PlaybackInfo` POST, h264 profile:
  `{"ErrorCode":null,"N":1,"Ids":["f616ce4b60d887639b5da5cc1338cef7"],"Protocol":"Http","Path":null,"IsRemote":false,"DP":false,"DS":true,"TC":false,"TUrl":null,"Hdrs":{},"Codecs":["h264","aac"]}`.
- Profile without h264: `ErrorCode=NoCompatibleStream`, one source, `TranscodingUrl=null`. The server had built a
  `TranscodingUrl` before the filter (`before=... TC=True turl=SET`); the filter cleared it.
- The callback was called only **once** (`L0-CALLBACK #1`, on `POST /Items/.../PlaybackInfo`). The following `PlaybackInfo`
  calls and the stream request reused `ChannelManager`'s 5-minute cache.
- The stream request that follows received an **intact** source: marker present (`uaIsMarker=True`). Rewriting
  the response (`Path=null`, headers emptied) does not pollute the cache, because `MediaInfoHelper` clones the sources before
  returning them (`MediaInfoHelper.cs` L114, v12.4 `83d0d0e`, serialization then deserialization).
- Providers run for 20 new items (Debug `MediaBrowser.Providers`): `TrickplayProvider`,
  `ProbeProvider` and `L0ImageProvider`, 20 times each. No `FFmpeg.*.log` file, no `ffprobe` process.
- Play button: visible on the Web detail page (Chromium and Firefox, `play button visible: true`). Playback
  starts (see L0.2).

**Verdict: CONFIRMED.**

**Impact on the ADRs.**

- ADR-003 §2 is retained.
- Set `IsRemote=false` **in the dynamic source itself**, and not only in the response. Judging from the code,
  `MediaInfoHelper.cs` L307 (v12.4) cancels direct play of an `IsRemote` source for a user with
  `ForceRemoteSourceTranscoding` (inferred, not tested). The loopback address is not an Internet source.
- Document that `Fields=MediaSources` returns a `Placeholder` source (`Protocol=File`, `Path=null`). A client that
  read the sources outside `PlaybackInfo` can do nothing with it; to be checked on Android and Android TV.
- The callback is also called by the **stream route** when the 5-minute cache has expired. Example:
  `L0-CALLBACK #2 ... request="GET" "/Videos/.../stream.mp4" client="Jellyfin Web"`, 12 min after the first call.
  In the log, `L0-GUARD` precedes this callback. The reservation rule ("`StreamGuardFilter` creates the reservation")
  therefore works in the intended order.

## L0.2 — Steering to the relay (`SupportsDirectPlay=false`, `SupportsDirectStream=true`, `IsRemote=false`, `Path=null`)

**Hypothesis.** jellyfin-web requests `/Videos/{id}/stream.mp4?Static=true`; a seek after more than 11 min gets 206.

**Experiment.** Playwright drives Jellyfin's real UI: alice logs in through the form, detail page
(8 s wait), click on Play. The script records the requests and responses
(`bash tests/l0/web.sh <engine> f616ce4b60d887639b5da5cc1338cef7 [wait] [target]`).

- Chromium (Chrome for Testing 1254): plain playback, then playback, a **690 s** pause and a seek to 3,000 s.
- Firefox (Playwright `firefox-1490`): plain playback.

**Raw result (Chromium, late seek).**

```
16.0s [play]  REQ POST /Items/f616…/PlaybackInfo body: AutoOpenLiveStream=true StartTimeTicks=0 profileHasMp4H264=true
16.3s [play]  REQ GET  /Videos/f616…/stream.mp4?Static=true&mediaSourceId=f616…&deviceId=…&ApiKey=*** Range=bytes=0-
      [play]  RES 206  Content-Range=bytes 0-2259356876/2259356877
35.9s [play]  video state: readyState=4 paused=false t=19.13 dur=6026.2 err=null
      [paused] (690 s)
726.1s [seek] REQ GET  /Videos/f616…/stream.mp4?Static=true&…&ApiKey=*** Range=bytes=1145012224-
727.7s [seek] RES 206  Content-Range=bytes 1145012224-2259356876/2259356877
747.8s [seek] video state: readyState=4 paused=false t=3019.9 err=null
```

Server side, at the time of the seek (2026-11-20 09:02:26), the first sign dated from 08:48:28:

- `L0-GUARD ... client="Jellyfin Web" range="bytes=1145012224-"`, then `AuthorizeAsync succeeded=True`;
- `L0-CALLBACK #2`, then `L0-RELAY ... uaIsMarker=True permit=True`;
- `HEAD odysee.com/$/rss/media/... -> 302` (new resolution);
- `L0-GUARD done status=206`.

**Other findings.**

- Firefox: same sequence. Resume at the Jellyfin position (`StartTimeTicks=30198111270`), then request
  `Range=bytes=1151107072-` → 206, `t=3019.8`.
- **Detail page without playback: no `PlaybackInfo`** on the Web (0 requests in the "detail" phase, 3 attempts).
  This answers Q11 for the Web.
- No HLS, `master.m3u8`, subtitle or trickplay request was issued by the Web for this item.
- The session is declared as `DirectStream` (web: `playMethod = SupportsDirectPlay ? 'DirectPlay' : 'DirectStream'`).
  The dashboard therefore shows "DirectStream". It is nevertheless a byte relay, with no remux.
- **Correction of an accepted fact**: Chrome for Testing 1254 **decodes H.264**.
  - `bash tests/l0/codec.sh` returns `canPlayType('video/mp4; codecs="avc1.42E01E, mp4a.40.2"') = "probably"` and
    `MediaSource.isTypeSupported(avc1) = true`.
  - The video really did advance (`t` of 19 s, then 3,019 s).
  - The `canPlayType` spoofing planned for these trials was therefore unnecessary. It is kept under the engine name
    `chromium-spoof`.
- Anonymous stream request (without `ApiKey`) → **401**. `stream.mp4` without `static` → **403**. `master.m3u8` → **403**.

**Explicit errors on the Web.** `bash tests/l0/web-errors.sh …` forces each code for the claim through
`L0ForceErrors`. Texts displayed by jellyfin-web 12.4 (French UI):

| Code | Displayed text |
|---|---|
| `NotAllowed` | « Erreur de lecture — La lecture de ce média n'est pas autorisée. » (Playback error — Playback of this media is not allowed.) |
| `RateLimitExceeded` | « Erreur de lecture — Ce média ne peut pas être lu à cause de la limite de débit. » (Playback error — This media cannot be played because of the rate limit.) |
| `NoCompatibleStream` | « Erreur de lecture — Ce client n'est pas compatible avec le média et le serveur n'envoie pas de format compatible. » (Playback error — This client is not compatible with the media and the server does not send a compatible format.) |

In all three cases, a **second** generic dialog follows: « Il y a eu une erreur lors de l'exécution de la requête.
Veuillez réessayer plus tard. » (There was an error while processing the request. Please try again later.) No stream request is issued.

**Verdict: CONFIRMED for the Web** (Chromium and Firefox), including the seek after the signed URL expired.
Android and Android TV: **NOT TESTED**, see the checklist for the human.

**Impact on the ADRs.**

- ADR-003 §1 is retained.
- The filter must decide eligibility from the `SupportsDirectPlay` value **computed by the server**, before
  rewriting it. Otherwise, all responses become `NoCompatibleStream`.
- Document "DirectStream" in the dashboard.
- Correct the fact about Chromium and H.264.
- ADR-003 §7: the texts above are now verified for the Web, and the second generic dialog must be
  documented.

## L0.3 — `IAuthorizationService` + default policy called from a filter

**Experiment.** `bash tests/l0/l03-authz.sh` with a second standard user, `bob`. His password is drawn at
random and kept in `/tmp/l0-bob.env` (0600). For each case, the script sends a `static` Range request with
bob's `ApiKey`, then calls a native `[Authorize]` endpoint for comparison. The policy is obtained through
`IAuthorizationPolicyProvider.GetDefaultPolicyAsync()`, then evaluated by `IAuthorizationService.AuthorizeAsync(User, policy)`.

| Case | Odysee stream (filter) | Native `[Authorize]` endpoint | Log |
|---|---|---|---|
| Normal (Docker gateway 172.25.0.1 = local network) | 206 | 200 | `succeeded=True` |
| Admin API key (no user) | **401** | — | `userId="00000000000000000000000000000000" isApiKey="True"` then `DENY 401 no-user` |
| Parental schedule out of range (10 am-11 am window at 8 am) | **403** | 403 | `succeeded=False`, `DENY 403 default-policy` |
| Schedule cleared | 206 | 200 | — |
| `EnableRemoteAccess=false`, IP in the local network | 206 | 200 | `inLocalNetwork=True` |
| `EnableRemoteAccess=false`, `LocalNetworkSubnets=["10.99.0.0/24"]` (the gateway becomes remote) | **403** | 403 | `inLocalNetwork=False succeeded=False` |
| Remote access re-enabled, still outside the local network | 206 | 200 | — |
| Unauthorized channel (`EnableAllChannels=false`) | **403** | 200 | `DENY 403 not-visible` (`IsVisibleStandalone`) |
| Anonymous request (L0.2) | **401** | — | `authenticated=False` |

- `HttpContext.User` is indeed populated on the anonymous `GetVideoStream` action when the `ApiKey` is in the URL
  (`authenticated=True userId=...`).
- The `LocalNetworkSubnets` change applies **without a restart**. It was reset to `[]` after the trial.

**Verdict: CONFIRMED.**

**Impact on the ADRs.**

- ADR-003 §3a:
  - replace "non-empty `Jellyfin-UserId` claim" with "**non-empty Guid**": an API key carries the value
    `000…0`;
  - a `context.Fail()` failure populates **no** `FailedRequirements`. To log the precise reason
    (remote access or schedule), the filter must recompute it itself;
  - the "reimplementation" fallback is unnecessary.

## L0.4 — User-Agent marker passed through the native relay

**Raw result.**

```
L0-RELAY "GET" claim=8cf5… remote="127.0.0.1" local="127.0.0.1" loopback=True self=True host="127.0.0.1:8096"
         uaIsMarker=True uaLen=64 forwarded=[""] permit=True range="bytes=0-1023"
```

The marker is received on every request (more than 10 occurrences, including those issued by Jellyfin Web through the relay). The
relay followed the 302, and the CDN answered 206 although the User-Agent was the random marker.

**Verdict: CONFIRMED.**

**Impact on the ADRs.**

- The relay's HTTP client keeps the User-Agent header when following the redirect. This is inferred from .NET's
  behavior: only the authorization is removed. The CDN's 206 is observed, but the header was not captured on the CDN side.
  **Odysee therefore sees the marker.** This is harmless, since it changes at every startup and is only used for the local
  loop, but ADR-003 §3b must mention it.
- The CDN accepts an arbitrary User-Agent, which is **observed**.

## L0.5 — `IDynamicImageProvider` + `IDisableMediaSourceDisplay`

**Raw result (`bash tests/l0/l05-images.sh`).**

- 20 new items: `L0ImageProvider` is called for each one during the creation refresh. After 25 s,
  20 items out of 20 have `ImageTags.Primary`.
- `GET /Items/{id}/Images/Primary` → 200 `image/jpeg`. Jellyfin's permanent copy is saved under
  `/config/data/metadata/channels/<channel>/<item>/poster.jpg`.
- Providers run: `TrickplayProvider`, `ProbeProvider` and `L0ImageProvider`. **No third-party provider**
  (TMDb, OMDb, MusicBrainz, AudioDB: no log line), although these plugins are active.
- DTO: `EnableMediaSourceDisplay=false`.
- Resizer: `https://thumbnails.odycdn.com/optimize/s:390:220/quality:85/plain/<url>` → 200 `image/webp`
  (6 to 54 KiB) for thumbnails hosted on `thumbs.odycdn.com` and `thumbnails.lbry.com`. This partly answers
  Q6. The possible redirect host and the behavior on a hostile URL were not tested.

**Verdict: CONFIRMED.** The main path of ADR-005 §1 is retained; the fallback loopback image endpoint is
unnecessary.

## L0.6 — Retention: deletion, then re-creation under a parentless folder with a generation suffix

**Experiment (`bash tests/l0/l06-retention.sh`).**

1. Alice has a resume position on `f616…` at 3,019.8 s, from the Web playback of L0.2. The registry was fed by
   `UserDataSaved` (`reason=PlaybackProgress ... keep=True`, `registry += 8cf5…`). The item is a child of
   "Tendances" and appears in `/UserItems/Resume` (index 0).
2. The claim is excluded from "Tendances" (`L0ExcludeClaimIds`), then `DataVersion` is incremented and "Tendances" is
   relisted by alice. This is therefore the **real purge path** `deadIds`.
3. Second deletion at 21:06, **4 min after the first**, through `/Odysee/L0/Delete`: same call as the purge
   (`DeleteItem(item, {DeleteFileLocation=false}, parent, false)`).
4. Followed by the library scan (including the `CleanDatabaseScheduledTask` post-task), "Actualiser les
   chaînes" (Refresh channels) and a full restart (`down`/`up`).

**Raw result.**

| Check | Result |
|---|---|
| Real purge | `Removing item ... Id: f616ce4b-…`, then `L0-RETENTION ItemRemoved ... oldParent=00000000-…` (the `ParentId` is already cleared in the event) |
| Re-creation (5 s debounce) | `refresh(ItemRemoved) gen=1 children=1 ids=[f616ce4b…]` |
| Same Id | **yes** (`f616ce4b60d887639b5da5cc1338cef7`), `ParentId=66830cf9…` (`retention` folder) |
| Resume position attached (Q10) | **yes**: `PlaybackPositionTicks=30198111270` after the refresh. Firefox resumes at 3,019.8 s |
| Present in `/UserItems/Resume` | **NO**: `[]`, whereas the index was 0 before the purge. Also absent from `/Items?Recursive=true&Filters=IsResumable` and from `/Items?Recursive=true&IncludeItemTypes=Video` (40 videos returned, without this one). Visible only by its Id (`/Items?ids=`, `/Users/{id}/Items/{id}`) |
| Second re-creation in under 3 h | **yes**: `folder "retention:2" -> 1 items`, `gen=2`. The generation suffix does get around the 3 h cache. The control without a suffix was not replayed (cache behavior inferred from the code, ADR-002) |
| `CleanDatabaseScheduledTask` | folder and child intact |
| "Actualiser les chaînes" (Refresh channels) | intact |
| Restart | intact; registry reloaded (`Generation=1`, 2 claims) |

**Cause of the absence from "Continue Watching"** (read from the database, copy of `jellyfin.db` analyzed by
`tests/l0/dbinspect.py`):

- re-created item: `TopParentId = NULL`, `AncestorIds = [retention folder]`;
- "Tendances" folder: `TopParentId = channel`, `AncestorIds = [channel]`.

`GetTopParent()` looks for the first `IsTopParent` parent, that is `Channel`, `BasePluginFolder`… (`BaseItem.cs`
L770-794, L2948-2956). A parent chain without a channel therefore yields `NULL`. Now, any recursive user query without
`ParentId` or `ItemIds`, such as "Continue Watching" or the home rows, receives
`TopParentIds = user's views` (`LibraryManager.AddUserToQuery` L2097-2120). The item is excluded.

The same trial was done on an item in a **search folder** (`cf1b…`, `TopParentId = NULL` in the database), with
a resume position set by `POST /UserItems/{id}/UserData`: it is absent from `/UserItems/Resume`.

Control through the **same** write path, on an item in "Tendances" (`c40af2b1…`): it **appears** in
`/UserItems/Resume`. The gap therefore does come from the parent, and not from the write path. **Any video watched from
global search therefore does not appear in "Continue Watching"**, prototype included.

The two fake resume positions were reset to 0 after the trial.

**Verdict: REFUTED** on the criterion "presence in `/UserItems/Resume`". The rest of the mechanism is confirmed.

**Impact on the ADRs: human decision required** (ADR-002 §3, §3 bis and §7). Options identified. Only option A
relies on behavior already observed; options C and D have **not** been tested.

- **A.** **Visible** "In progress" folder at the channel root, a child of the channel and returned by the root listing.
  - Its children would have `TopParentId = channel`, like those of "Tendances", and would appear in "Continue Watching".
  - The folder is shared: Bob sees what Alice started. This is the leak already identified by ADR-002.
- **B.** Accept the limitation: resuming works when the video is reopened (position kept), but items
  retained or found by search do not appear in "Continue Watching". This must be documented.
- **C.** Per-user Jellyfin playlist, "Odysee — En cours" (`IPlaylistManager`, visible only to its
  owner). Playlist items are read by Id, which would get around the `TopParentIds` filter
  (inferred, **NOT VERIFIED**). A new prototype would be needed, to be linked with L10 / L5-0.
- **D.** Materialize search and retention **under** a child folder of the channel. The items would regain
  `TopParentId = channel`. But this folder must be returned by the root (otherwise `deadIds` deletes it along with its
  children), which amounts to option A.

## L0.7 — `AddHostedService` from the registrator

`L0-HOSTED StartAsync called` is recorded at each startup (4 startups), right after `Main: Kestrel is listening`.
`StopAsync` is called at shutdown (`L0-HOSTED StopAsync called`). The event subscriptions set up in
`StartAsync` work (L0.6). **Verdict: CONFIRMED.**

## L0.8 — Data Protection in the LinuxServer 12.4 image

```
L0-DP DataProtectionProvider.Create OK: roundtrip=True crossUserPurpose="refused (good)"
      keyDir="/config/data/data/odysee-l0/keys" dirMode="755"
      files=["key-2e1ef502-….xml mode=600 encrypted=False"] runtime="10.0.0.0"
```

**Verdict: CONFIRMED.**

**Impact on ADR-004.**

- Encryption by per-user *purpose* works: another *purpose* is refused.
- The **master key file is in clear text** (`encrypted=False`, no XML encryptor configured). The framework
  created it as 0600, but the folder is 0755 (umask). Anyone who can read `DataPath/odysee/keys` can therefore decrypt everything.
  The protection only holds against the copy of a secrets file **without** the keyring. To be written down as is, and
  to be complemented by a `chmod 0700` of the folder.
- **`IApplicationPaths.DataPath` is `/config/data/data` in this image**, and not `/config/data`, which is
  `ProgramDataPath`. `docker/test/README.md` and the ADRs that cite `DataPath/odysee/...` must say so.
  No path must ever be assumed.

## L0.9 — Cause of the almost-empty first search call

**Experiment.** `bash tests/l0/l09-search.sh <term> [delay]` and `bash tests/l0/l09-visibility.sh <term>`, with a
new term each time.

**Raw result, first cause: client abort.** With `curl --max-time 0.5` (term "herboristerie"):

```
20:58:14.292 L0-SEARCH #7 start ... alreadyCancelled=False
20:58:14.292 L0-SEARCH #7 inflight "CREATED" / materialize start
20:58:14.706 L0-ODYSEE-HTTP GET lighthouse.odysee.tv/search -> 200
20:58:14.785 L0-SEARCH #7 wait aborted by OperationCanceledException after 492 ms
20:58:14.785 Search provider "Odysee" failed for term "herboristerie"        (Warning from SearchManager -> empty list)
20:58:15.118 L0-ODYSEE-HTTP claim_search -> 200
20:58:15.727 L0-SEARCH materialize end ... total 1434 ms                       (materialization continues)
20:58:15.833 L0-SEARCH #8 inflight "CREATED" ...                               (the prototype's finally removed the entry)
20:58:15.836 L0-SEARCH #8 return 20 ids after 3 ms                             (folder 3 h cache)
```

**Second cause, without abort.** New items stay invisible until their creation refresh is
done.

- Terms "apiculture", "fromagerie" and "boulangerie": the provider returns **20 Ids** on the first call
  (`return 20 ids after 1365–2097 ms`, `Provider "Odysee" returned 20 candidates`). Yet `/Items` shows only
  **1 to 3** items.
- Afterwards: 5, then 7, 9, 18 and finally 20 items, within 6 to 20 s, at the pace of the creation refresh
  (images set at the same pace).
- The 20 items are nevertheless in the database from the first call: 20 children by `ParentId`, with the admin
  key. They are also visible to alice with `ParentId=<folder>` and through
  `/Users/{alice}/Items/{id}`.
- Only the user request `/Items?ids=…`, from the user's root (the search one), hides them
  before the refresh. The exact column or predicate was not identified: **NOT VERIFIED** (the database copy
  did not contain the intermediate state).

**Verdict: phenomenon EXPLAINED** by two measured causes:

1. cancellation of the HTTP request interrupts the provider's wait (OCE swallowed by `SearchManager`, hence an empty
   list);
2. even without cancellation, created items are only visible in the search query after their
   creation refresh, hence 1 to 3 items out of 20 on the first call.

**Impact on ADR-002 §8.**

- The bounded 6 s wait must also cover the **refresh** of the returned items. For example: refresh
  the created items yourself (images included) before handing control back, or at least queue them at high
  priority. Otherwise, the first call will remain almost empty even within the 6 s. The exact mechanism is to be validated in batch L5.
- Prototype flaw not to be reproduced: the `finally` removes the "in-flight" entry while materialization
  continues.
- The `Search provider "Odysee" failed` Warning is normal on a client abort and must not be counted as
  an error.

## L0.10 — Loopback address when specific interfaces are configured

**Experiment.** `bash tests/l0/l10-bind.sh '["172.25.0.2"]'`: `LocalNetworkAddresses` reduced to the container's
eth0 address, then restart. Then `l01-playbackinfo.sh`, then restoration to `["::"]` and restart.

**Raw result.**

- `Kestrel is listening on "172.25.0.2"`.
- From the container: `127.0.0.1:8096` → connection refused (code 000), whereas `172.25.0.2:8096` → 200. A hard-coded
  `127.0.0.1` address, as in the phase 0 prototype, **fails** in this case.
- `L0-RELAYADDR binds=["172.25.0.2"] rule="first-bind" -> "http://172.25.0.2:8096"`.
- `L0-RELAY remote="172.25.0.2" local="172.25.0.2" loopback=False self=True host="172.25.0.2:8096" uaIsMarker=True permit=True`,
  then RSS 302 and **206**.
- Default configuration (`::`): `rule="any-interface" -> "http://127.0.0.1:8096"`.

**Verdict: CONFIRMED.** The ADR-003 §4 algorithm, with the "server-to-itself connection" check, works.
The "HTTPS only" case was **not** tested.

**Impact on ADR-003 §3b.** With `network_mode: host`, a reverse proxy on the same host also connects from the
host IP to the host IP, hence `self=True`. The "local connection" check does not distinguish it: protection
then rests on the marker, the permit and the absence of forwarding headers. This is to be written down, and checked on the
NAS (V10).

## Required ADR corrections

1. **ADR-002 §3 and §3 bis (retention)**: the "Continue Watching" entry point does not work for an item under a
   parentless folder (`TopParentId = NULL`, `TopParentIds` filter of `AddUserToQuery`). **Human decision** between
   options A, B, C and D (L0.6). The other claims are confirmed: same Id, UserData attachment (Q10),
   generation suffix, survival of cleanup and restart.
2. **ADR-002 §7 (search)**: items watched from search do not appear in "Continue Watching" (same
   cause). To be documented, or handled along with the decision of point 1.
3. **ADR-002 §8**: the bounded wait must cover the creation refresh of the returned items (L0.9,
   second cause). Do not remove the "in-flight" entry in the `finally`.
4. **ADR-003 §1**:
   - eligibility based on the server's `SupportsDirectPlay` value, before rewriting;
   - "DirectStream" displayed in the dashboard;
   - Web behavior verified (Chromium, Firefox);
   - correct the "Chromium without H.264" fact: Chrome for Testing 1254 decodes H.264.
5. **ADR-003 §2**:
   - `IsRemote=false` in the dynamic source;
   - `Placeholder` source (`Protocol=File`) visible through `Fields=MediaSources`;
   - callback also called by the stream route after the 5-minute cache expires (the filter runs first: correct
     order);
   - moving from the static model to the dynamic model requires already-saved static sources to be
     cleared. This is **inferred** from `ChannelManager.cs` L1171-1182 (rewrite only if `isNew` or `forceUpdate`);
     the mixed state was not tested, the database having been reset before L0.1.
6. **ADR-003 §3a**:
   - "non-empty user Guid" (an API key carries `Jellyfin-UserId = 000…0`);
   - `FailedRequirements` empty on failure: reason to be recomputed for the log;
   - "reimplementation" fallback abandoned.
7. **ADR-003 §3b**:
   - the User-Agent marker follows the 302 all the way to the Odysee CDN;
   - the "server-to-itself connection" check does not distinguish a same-host proxy in host network mode.
8. **ADR-003 §4**: verified with a specific interface; HTTPS only not tested.
9. **ADR-003 §7**: Web texts verified (in French), followed by a second generic dialog. Android and Android TV
   remain NOT VERIFIED.
10. **ADR-004**:
    - Data Protection available;
    - master key unencrypted on disk (0600, folder 0755): document the real scope of the encryption and
      require `chmod 0700`;
    - `DataPath` = `/config/data/data` in the LinuxServer image.
11. **ADR-005 §1**: main path confirmed, no third-party provider, no ffprobe; the Odysee resizer
    responds with `image/webp`. The loopback fallback becomes unnecessary.
12. **ADR-001**: `AddHostedService` confirmed.
13. **`docker/test/README.md`**: after a reset, a second `down`/`up` is needed for the plugin's nested mount
    to appear (observed on 2026-11-20). Actual `DataPath`: `/config/data/data`.

## Checklist for the human (Android, Android TV)

### Preparation (orchestrator)

The scripts are in the worktree
`<branch exp/phase3-l0-risk-prototypes>`, referred to as
`$WT` below; this worktree may disappear after merging. As of 2026-11-22, the container already runs the L0 DLL
(mounted from `artifacts/plugin/` of the main repository).

1. If another version has been loaded in the meantime: `bash $WT/tests/l0/deploy.sh`.
2. Make the server reachable. The container only listens on `127.0.0.1:8096`.
   - Without modifying the compose file: device over USB, then `adb reverse tcp:8096 tcp:8096`, and server
     `http://127.0.0.1:8096` in the app. Over network ADB (`adb connect`), `adb reverse` is **NOT VERIFIED**.
   - Otherwise, publish the port on the local network, which modifies `docker/test/compose.yml` and requires the
     orchestrator's agreement.
3. Follow the log during the trials:
   `docker exec odysee-jellyfin-test sh -c 'tail -f $(ls -t /config/log/log_*.log | head -1)' | grep -E "L0-(PLAYBACKINFO|CALLBACK|GUARD|RELAY)|blocked-route"`.
4. Test videos:
   - for H3 to H6, a **long video (over 30 min) from "Tendances" or "Récents"**, for example
     `c40af2b1919f2a80ecea40c9c61c5064` (25 min) or a longer one, if it is still listed;
   - `f616ce4b60d887639b5da5cc1338cef7` (100 min) is now under the `retention` folder. It will **never** appear
     in "Continue Watching" (L0.6): use it only for H10.
   - **At most 2 different videos per 2-minute window.**

### For each player

Players to test:

- Android: built-in player (ExoPlayer) **and** Web player ("Video player" setting of the app; exact name of the
  menu NOT VERIFIED);
- Android TV: new player **and** old player, if the option exists in 0.20.x (NOT VERIFIED).

| # | Action | To note |
|---|---|---|
| H1 | Log in as alice, open Odysee, then "Tendances" | Do the thumbnails display? Is the Play button present? |
| H2 | Open a video's **detail page**, wait 10 s **without** playing | Does an `L0-CALLBACK` or `L0-PLAYBACKINFO` line appear? (Q11, reservation rule) |
| H3 | Start playback | `L0-PLAYBACKINFO client="<client name>"` line (values before and after); then `L0-GUARD "GET" ... range=...` (native relay `stream?static=true`) **or** its absence; any `blocked-route` line (HLS or remux attempt); in Dashboard → Activity, the displayed method (DirectPlay, DirectStream or Transcode) |
| H4 | Does the video start? Is there sound? | Exact error message, if any (photo) |
| H5 | Pause for **more than 11 min**, then seek past 30 min | `L0-GUARD ... range="bytes=<large>-"` then `status=206`; does playback resume? |
| H6 | Stop at about 30%, go back to the home page | Is the video (from "Tendances" or "Récents") in "Continue Watching"? Does the resume start from the right position? |
| H7 | Errors: `bash $WT/tests/l0/setconf.sh '.L0ForceErrors="<claim>=NotAllowed"'`, then Play; repeat with `RateLimitExceeded` and `NoCompatibleStream`, then reset to `""` | Exact text displayed (photo); does the app remain usable? |
| H8 | Only if H3 or H4 fails: `bash $WT/tests/l0/setconf.sh '.L0PlaybackMode="PathApiKey"'`, then redo H3 to H5, and reset to `"Flags"` | Does the ADR-003 §1 fallback (`Path` = native relay with `ApiKey`) work on this player? |
| H9 | Play a global search result | Can it be played? Present in "Continue Watching" after stopping? (absence expected, see L0.6) |
| H10 | Play `f616…` (retained item, found by the search "Mike Wood") | Does playback resume at about 50 min, the position recorded by Jellyfin? Does the item remain absent from "Continue Watching" (expected)? |

### To report

For each player: app version, then the result of H1 to H10 with the matching log lines,
masking any `ApiKey`.

## Points not covered

- Android, Android TV and ExoPlayer: human (list above).
- WebKit (Safari): not run.
- HTTPS only (ADR-003 §4): not tested.
- Exact SQL predicate that hides unrefreshed items (L0.9): NOT VERIFIED.
- Options C and D of L0.6: not prototyped.
- "Without generation suffix" control (3 h cache): inferred from the code, not replayed.
