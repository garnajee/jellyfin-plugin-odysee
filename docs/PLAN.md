# Work plan — jellyfin-plugin-odysee

Document kept up to date by the orchestrator. Requirements: [`MASTERPROMPT.md`](../MASTERPROMPT.md).

## Established facts (2026-11-19)

| Subject | Value | Source |
|---|---|---|
| Latest stable Jellyfin version | v12.4 (2026-10-26) | `gh api repos/jellyfin/jellyfin/releases` |
| Maintenance branch | `release-12.z` | `gh api repos/jellyfin/jellyfin/branches` |
| LinuxServer test image | `lscr.io/linuxserver/jellyfin:12.4ubu2604-ls60` (amd64 + arm64) | Docker Hub `linuxserver/jellyfin` tags |
| Local SDK | .NET 10.0.400 (macOS arm64) | `dotnet --list-sdks` |
| Local Docker | Kiri 0.3.0 (default context `kiri`); colima stopped, kept as a fallback | `docker context ls` |
| GitHub repository | `garnajee/jellyfin-plugin-odysee`, PRIVATE | `gh repo view` |
| License | MIT (GPL-compatible) | `LICENSE` |

## Phases

| Phase | Status | Owners |
|---|---|---|
| 0/1 — Audit and feasibility | DONE — audit: approved with reservations (real client tests remaining) | architect, Jellyfin API expert, Odysee expert, auth expert |
| 2 — Architecture | DONE — ADRs amended (security review + L0 results), `docs/architecture/` | architect, security, auditor |
| 3 — Plugin foundation | DONE — L0 (risks), L1 (foundation, CI), L2 (financial guard); 476 tests | backend, docker, tests |
| 4 — Catalog and search | DONE — L3, L4, L5, L6 delivered and tested in a container (L5 security review deferred to the L13 audit) | library, backend |
| 5 — Authentication | BLOCKED — waiting for an OIDC `client_id` from Odysee (the human must contact them) | auth, security |
| 6 — Playback | L7 delivered and tested in a container (Web/Chromium); human trials on Android/Android TV remaining (`docs/playback/README.md`) | video playback |
| 7 — Interactions | POSTPONED — no Odysee writes in V1 (A6); depends on authentication | library, auth |
| 8 — Cache and optimization | DONE (L6, L8); measurement on the NAS (L12) still to do | cache, performance |
| 9 — Full tests | IN PROGRESS — L13 audit: v0.1.0 approved with reservations after fixes B1/B2 | tests, docker, auditor |
| 10 — Distribution | IN PROGRESS — private release v0.1.0; public repository / official catalog subject to human approval | documentation |

## Phase 0 — tasks

- [x] Inspection of the repository and environment
- [x] .NET `.gitignore` + project-specific entries
- [x] Specialized agents in `.claude/agents/` (14)
- [x] Docker build lock `scripts/docker-build-lock.sh`
- [x] Jellyfin 12 study → `docs/phase0/jellyfin12-study.md`
- [x] Odysee study → `docs/odysee/api-inventory.md`, `docs/phase0/odysee-study.md`
- [x] Consolidated feasibility report → `docs/phase0/feasibility-report.md`
- [x] Blocking human decisions → `docs/decisions.md`
- [x] Prototype → `docs/phase0/prototype-results.md` (real client tests remaining)

## Phase 0 audit reservations (to be addressed in phase 2)

- [x] **E1 thumbnail SSRF** — closed on the code side (image provider + anti-SSRF fetcher, L4/L6); network trap in a container (V3) still to be run
- [x] M1 remove the permanent relay token stored in `Path` (L7: dynamic source, database migration)
- [x] M2 remove or restrict `/Odysee/Play` (L7: the `/Odysee/Play` and `/Odysee/Stream` routes were removed)
- [x] M3 short client token bound to the session; never an Odysee identity through a URL parameter (L7: Jellyfin session rechecked on every request, no plugin token)
- [x] M4 mature-content filter + `OfficialRating`
- [x] M5 purge / quota of the items created by search, per-user design
- [ ] Disappearance of items that left a folder (persistent « En cours » folder)
- [x] Codec strategy (L7: bounded MP4 probe, 3 requests / 4 MiB, `codecs/` cache)
- [x] Explicit error for paid / members-only content (§5.2, §7.4) — shown as unavailable, `NotAllowed`

## Before freezing the playback architecture

- [x] Web client test: the 302 breaks late seeks → server relay (Chromium + Firefox, L0.2)
- [ ] Android and Android TV client tests by the human (checklist H1–H10 in `docs/phase3/l0-results.md`)
- [ ] Verification on the NAS: headers added by the DSM reverse proxy (loopback guard)

## L3/L6 security review reservations (2026-11-23, commit `aa006b1`)

Verdict: mergeable with reservations; no critical or high finding; financial guard without bypass.

- [x] **M1** DNS check "all addresses public" on the signed `Location` (ADR-003 §3c, test V5 quinquies) — **exit condition of L7** (`Security/RedirectTargetValidator.cs`, unit tests `RedirectTargetValidatorTests` and `SignedUrlResolverTests`)
- [x] **M2** honor `Retry-After` after a 429 (calls frozen) — **exit condition of L7** (read budget freeze added in L7: `RateLimiter.Freeze`)
- [x] F1 out-of-range `rss_exp` → untyped exception; F2 force HTTP/2 max in the image fetcher (HTTP/3 bypasses `ConnectCallback`)
- [x] F3 entry cap on the disk cache + size rounded up to the block; F5 refuse symbolic links in the cache folder
- [x] F4 animated WebP/APNG bounded; F6 Odysee response bodies bounded (8 MiB); F7 path/fragment of the `Location`, `ScopeId`
- [x] Permanent test of the real `SocketsHttpHandler` + `ConnectCallback`

## L7 security review reservations (2026-11-23)

- [x] **F1** probe without 206: no more readable source or 302 for 10 min (`SignedUrlResolver.NoteProbeFailure`, 404 from the loopback endpoint)
- [x] **F2** global cap of 6 RSS resolutions / 120 s, 3 claims engaged per user, 60 s negative cache (`RateLimiterOptions`)
- [x] **F3** financial guard re-evaluated on the re-read claim even if the signed URL comes from the cache
- [x] **F4** item visibility before the `PlaybackInfo` budget reservation; global counter without user
- [x] **F5** relay exhaustion: adjustable global cap (1 to 16) and maximum lease lifetime (15 to 720 min, default 240), `RateLimiter.ReapExpiredRelays` (batch L8)
- [ ] **F6** tickets bound to the claim only (batch L8)
- [x] **F7** risk of the `PathApiKey` mode: warning displayed in the administration page; `PublishedServerUrl` not implemented (batch L8)
- [ ] **F8** residual timing oracle (batch L8)
- [x] I1 regression test: 64-bit MP4 box close to `long.MaxValue`

## v0.2.0 — step A: private per-user channels (2026-11-24, branch `feat/v0.2-private-channels`)

- Done: 32 registered channels, adjustable capacity (`UserChannelSlots`, 2 to 32, 12 by default, hot-reloaded); opaque
  provider names, displayed name "Odysee"; persistent `UserSlotStore` (HMAC fingerprints, generations); HMAC Id per
  scope for all items and folders; guard + `IHasCacheKey`; MVC filter `PrivateChannelAccessFilter`;
  Subscriptions/Channels root (empty), Trending, Recent, Search, Kept; private playlist "Odysee history";
  release + purge when a user is deleted; v0.1.0 migration (shared channel removed, positions lost).
  Details and leftovers: ADR-002 §9.
- Not done (decision): `BlockedChannels` (it would disable other plugins' channel restrictions).
- To be verified by the user: Android / Android TV clients (displayed name, playlist, "Continue Watching").

## v0.2.0 — step B: channels, Subscriptions, `ody:` search (2026-11-24, branch `feat/v0.2-private-channels`)

- Done: channel folder (`Container`, HMAC Id per scope, `ProviderIds[OdyseeChannel]`, latest free videos
  through `claim_search channel_ids`); "Channels" registry per slot (`channels-sNN.json`, 0600, 500 at most,
  favorites never evicted, purged with the slot); "Subscriptions" = the owner's Jellyfin heart
  (`IUserDataManager`), batches of 20 channels, 50 videos, 5 min cache, cache epoch raised on every heart;
  global search limited to `ody:`-prefixed terms (adjustable, can be disabled), videos + channels (lighthouse
  `claimType=channel`), "Found channels" subfolder; channel thumbnail through `OdyseeImageProvider`; channel name in
  the video descriptions; counters `SearchPrefixMiss`, `SearchChannelsFound`. Details: ADR-002 §10.
- Verified in a container (ZIP 0.2.0.0, alice and bob, container restored afterwards): see ADR-002 §10.
- Leftovers: refresh of new videos of favorite channels bounded by the host's 3 h cache; channels
  missing from Web search (folders); Android / Android TV clients not verified.

## v0.2 security review reservations (2026-11-24, branch `feat/v0.2-private-channels`)

- [x] **E1** unreadable `slots` key: isolation fails closed (channel Ids derived from the registered names, items
  foreign for everyone, read guard refusing) — `SlotsKeyUnreadableTests`
- [x] **M1** slot reuse: assignment cancelled if `slots.json` is not written, generation drawn at
  random, still-populated slot put back into purge, registries bound to the scope, items outside the current scope
  foreign for everyone — `SlotReuseTests`
- [x] **M2** `/Sessions`: now-playing items and play queue of a foreign channel removed (leftover: "Sessions"
  WebSocket, activity log)
- [x] **M3** assignment reserved to the interactive request of an existing, active user allowed by their channel
  policy; action `POST Odysee/Admin/Slots/Release`. Not done: release after long inactivity (persistent activity
  tracking and an administration page setting to be added; the manual action covers the need)
- [x] **F1** request bodies walked 3 levels deep, every Guid inspected whatever its name
- [x] **F2** registry deletion under the write gate, slot released only if both files
  are gone
- [x] **F3** owner sweep: list read under the lock, nothing released if it is empty or if more than
  max(2, 25%) of the slots would go
- [x] **F4** `Image` exemption limited to rendering (GET/HEAD of an `{imageType}` route)
- [ ] F5 (optional) `TotalRecordCount` of requests made "on behalf of" an administrator: not done
- To be verified in a container: assignment at a user's first `/Channels`, refusal during "Actualiser les
  chaînes", `/Sessions` as seen by the administrator, `GET /Items/{id}/Images` of a foreign item, release action.

## v0.3.0 — feedback from v0.2.0 testing (2026-11-25, branch `feat/v0.3-ux`)

- Done: "Subscriptions" = one subfolder per favorite channel (key `subscription:<claim_id>`, HMAC Id per scope,
  checked by the access filter and the image provider, sorted by name, 100 at most, no Odysee call for the list);
  per-user deactivation (`DisabledUserIds`, `GET Odysee/Admin/Users`, `POST Odysee/Admin/Users/Disabled` with
  purge confirmation; `UserSlotStore.FindSlot` null for a disabled user; release + purge, history playlist
  included; reactivation = fresh channel); `Language` setting (`en` by default, `fr`) for the page, the
  folders, the playlist, the labels (`DataVersion` = `8-<language>`, playlist renamed in place, stored videos
  rewritten by `StoredItemMaintenance`); removal of the PG-13 classification (A4 repealed, one-time cleanup of the
  stored videos).
- Cache epoch: already initialized from the clock at every startup (`UserSlotStore`), no change.
- To be verified in a container: renaming of the folders and the playlist after a language change; rewrite of the stored
  videos (`[Paid]`, "Channel:" line); disappearance of the PG-13 note on channel, folders, videos;
  Subscriptions subfolders (thumbnail, heart removed); disabled user: 404 everywhere, channel and playlist
  removed, reactivation; administration page (Language and Users sections).

## v0.4.0 — optional folders, channel-only search (2026-11-26, branch `feat/v0.4-folders`)

- Done: `ShowTrending` / `ShowRecent` settings (default true, admin page "Folders" section, en/fr). A hidden folder is
  left out of the root (`OdyseeChannel.RootFolders`) and makes no Odysee call, even from a stale copy. The host then
  deletes it with its videos (`ChannelManager` `deadIds`); watched ones come back under "Kept" through the existing
  `RetentionService` path, with the history resynchronized. A plugin-managed `FolderEpoch` (never taken from a request)
  is part of `DataVersion` (`9-<language>-<language epoch>-<folder epoch>`), so the root updates at once. No Id changes.
- Done: `ChannelSearchPrefix` (default `ody-chan:`). It searches channels only: one lighthouse `claimType=channel`
  call, hydration, `ClaimAccessGuard.IsListableChannel`, never a video search. It has its own search folder
  fingerprint (shared quotas, shared 5 min channel cache with `ody:`). Both prefixes accept 2-12 of `[A-Za-z0-9:-]`
  and must not overlap (`ConfigurationValidator.EffectivePrefixes`, page check).
- Spike (`docs/phase3/v04-spike-results.md`): `Series` channel items are found by the Web search, but TMDb and OMDb
  are called with the creator name (`IsMetadataFetcherEnabled` = `!EnableMediaSourceDisplay` for channel items) and
  the series page is empty. Fallback kept: channel folders stay `Container`, `ody-chan:` returns nothing to the global
  search, and its channels appear in Search > Found channels.
- Container validation: `docs/phase3/v04-container-validation.md`.

## v0.4.2 — channel thumbnails in the search, Meilisearch compatibility (2026-11-26, branch `fix/channel-images-meilisearch`)

- Done: channel playlists (`ody-chan:`) get the channel thumbnail before the search answers (`ChannelPlaylistImages`
  through `IProviderManager.SaveImage` + `UpdateToRepositoryAsync`, `ChannelThumbnailSource`: resizer 300x300, safe
  fetcher, disk cache, URL from the channel search only). Saved in the playlist folder (`folder.*`/`poster.*`), deleted
  with it (`IsOwnPlaylistFolder` allowlist). Verified on screen (`.work/captures-v042/`).
- Done: `OdyseeSearchProvider` is an `IExternalSearchProvider` (score 150 - i x 0.01), so the Meilisearch plugin
  (1.12.1.7) no longer drops the Odysee results. Verdict and evidence: `docs/phase3/v042-meilisearch-compat.md`.

## Note on the agents

The 14 agents in `.claude/agents/` can be selected natively (`subagent_type`).
