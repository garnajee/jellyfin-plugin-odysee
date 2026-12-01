# Jellyfin Odysee plugin architecture (V1)

> **Naming note.** Folder and playlist names are written with the plugin's English defaults (Trending, Recent, Subscriptions, Channels, Found channels, Search, Kept, Odysee history). Before v0.3 the plugin used French names (Tendances, Récents, Abonnements, Chaînes, Recherche, Conservées, Historique Odysee); the early validation reports in `docs/phase3/` quote those names as they were observed. "Continue Watching" is Jellyfin's own home-screen row ("Reprendre" in the French web UI).

- Status: **proposed**, phase 2, 2026-11-20. To be validated by the orchestrator, the security expert and the
  independent auditor.
- Amended on 2026-11-20 (security review): findings of the phase 2 security review integrated into ADR-001 to
  ADR-006 and ADR-008 (§4 bis below). They carry the `RS-` prefix so as not to be confused with the reservations of
  the phase 0 audit (E1, M1 to M6, F1 to F11).
- Amended on 2026-11-22 (L0 results): results of batch L0 (`docs/phase3/l0-results.md`) and the human decision of
  2026-11-22 on "Resume" (`docs/decisions.md`) integrated into ADR-001 to ADR-005 and ADR-008 (§4 ter
  below).
- Amended on 2026-11-23 (L7 results): container tests of batch L7 (`docs/playback/README.md`) integrated into
  ADR-003, with touch-ups to ADR-004 §5, ADR-006 §3 and the plan (§4 quater below).
- Target: **Jellyfin 12.4** (`jellyfin/jellyfin@83d0d0e`), `net10.0`, `targetAbi 12.4.0.0`, server plugin only.
- Inputs:
  - [`MASTERPROMPT.md`](../../MASTERPROMPT.md);
  - [`docs/phase0/`](../phase0/) (feasibility, prototype, audit);
  - [`docs/odysee/api-inventory.md`](../odysee/api-inventory.md);
  - the orchestrator's Chromium test of 2026-11-20 (redirect and seek);
  - [`docs/phase3/l0-results.md`](../phase3/l0-results.md) (risk-reduction prototypes of batch L0).
- ADR format: Context / Decision / Rejected alternatives / Consequences / Verification.
- Every claim about Jellyfin cites a file and a line (v12.4), otherwise it carries the mention "NOT VERIFIED".

## 1. Overview

The plugin exposes Odysee in Jellyfin through two native extension points:

- a **channel** (`IChannel`) for browsing: « Trending » and « Recent » (Trending and Recent);
- an **internal search provider** (`IInternalSearchProvider`) that materializes Odysee results in the
  global search of all clients.

Playback **always goes through Jellyfin's native byte relay** (`/Videos/{id}/stream?static=true`), which follows
a redirect issued by a locked-down loopback endpoint of the plugin, to Odysee's fresh signed URL:

- **no transcoding or remux**: the routes are blocked by a filter;
- **no full download**;
- **no plugin token in URLs**.

Jellyfin remains the sole authority for playback resume. The plugin only prevents items that have
progress from disappearing (retention registry).

### Structuring principles

1. **Financial guard enforced by the type**: without `VerifiedFreeClaim`, there is neither a stream URL nor an RSS call; never
   a `get` (ADR-001, ADR-003).
2. **Nothing user-specific is materialized in a shared space**: Jellyfin's database is common, and
   an item has only one parent (ADR-002).
3. **No external URL is handed to Jellyfin's HTTP client**: thumbnails go through an anti-SSRF
   fetcher (ADR-005).
4. **Identity and rights come from the Jellyfin session**, rechecked on every stream request; never from a URL
   parameter (ADR-003, ADR-004).
5. **Replaceability**: one interface per Odysee capability (ADR-001).

## 2. Component diagram

```mermaid
flowchart LR
  subgraph Clients["Jellyfin clients (unmodified)"]
    W[Web / Android WebView]
    ATV[Android TV]
  end

  subgraph Host["Jellyfin 12.4 server (host)"]
    CM[ChannelManager<br/>3 h cache, deadIds purge]
    SM[SearchManager]
    MIH[PlaybackInfo<br/>MediaInfoHelper]
    REL["static=true relay<br/>VideosController + NamedClient.Default"]
    PM[ProviderManager<br/>image refresh]
    UDM[(UserData: resume)]
    LM[(Database: items)]
  end

  subgraph Plugin["Odysee plugin (single DLL)"]
    direction TB
    subgraph Entry["Entry points"]
      CH["OdyseeChannel<br/>IChannel + IRequiresMediaInfoCallback<br/>+ IDisableMediaSourceDisplay"]
      SP[OdyseeSearchProvider<br/>IInternalSearchProvider]
      IP[OdyseeImageProvider<br/>IDynamicImageProvider]
      F1["StreamGuardFilter<br/>anonymous 404 + transcoding refusal + ticket"]
      F2["PlaybackInfoFilter<br/>cleanup of every source (copy) + error codes"]
      RC["/Odysee/Relay/{claimId}<br/>loopback + per-claim marker + ticket<br/>+ Location validation"]
      AC["/Odysee/Admin/*<br/>RequiresElevation"]
    end
    subgraph Services
      RET[Retention<br/>registry + parentless folder]
      SF[Search folders<br/>fingerprint, quota, purge]
      DSF[Dynamic source factory<br/>+ MP4 probe]
      GATE[Gatekeeper: fair budget, concurrency, tickets]
      SUR[Signed URL resolver<br/>cache ≤ 5 min]
      SIF[Anti-SSRF image fetcher]
      AUTH["Auth (phase 5)<br/>Device Flow, secret store"]
    end
    subgraph Domain["Domain (pure)"]
      G[ClaimAccessGuard → VerifiedFreeClaim]
      POL[Content policy: mature, restricted]
    end
    subgraph Infra["Infrastructure"]
      API["IOdyseeCatalogApi / IOdyseeTextSearchApi<br/>IOdyseeStreamLocator / IOdyseeAuthApi"]
      DC[(Disk cache<br/>CachePath/odysee ≤ 500 MB)]
      MC[(Bounded memory cache)]
      SEC[(DataPath/odysee 0700<br/>registry, identity key, keys, secrets 0600)]
      MET[Statistics + latest errors]
    end
  end

  subgraph Odysee["Odysee (non-contractual APIs)"]
    PX[SDK proxy: claim_search, resolve]
    LH[lighthouse]
    RSS["odysee.com/$/rss/media → signed 302"]
    CDN[player.odycdn.com]
    TH[thumbnails.odycdn.com]
    SSO["sso.odysee.com (client_id pending)"]
  end

  W & ATV -->|browsing| CM --> CH
  W & ATV -->|search| SM --> SP --> SF --> CM
  W & ATV -->|PlaybackInfo| MIH --> F2
  MIH -->|dynamic sources| CH --> DSF
  W & ATV -->|"stream?static=true + Jellyfin token"| F1 --> REL
  REL -->|"GET loopback + UA marker"| RC --> GATE --> SUR --> G
  SUR --> API --> RSS
  REL -->|follows the 302| CDN
  PM --> IP --> SIF --> TH
  UDM -. UserDataSaved .-> RET
  LM -. ItemRemoved .-> RET --> CM
  CH & SP --> API --> PX & LH
  DSF -->|"1 to 3 Range requests ≤ 4 MiB"| CDN
  AC --> MET & DC
  AUTH -.-> SSO
  AUTH --> SEC
```

## 3. ADR index

| ADR | Subject | Key points |
|---|---|---|
| [ADR-001](adr-001-structure-generale.md) | General structure | Layers, one interface per Odysee capability, `IPluginServiceRegistrator`, HTTP clients without redirects, circuit breaker, secret-free logging (extended list of forbidden expressions, RS-F8), **search that never throws** (RS-M4), `src/` tree |
| [ADR-002](adr-002-modele-elements-identite.md) | Item model and identity | **Non-computable Ids** (`ExternalId` = HMAC of the claim under the identity key, never silently regenerated, RS-M3), anonymous refusals indistinguishable from an unknown Id, no publisher URL in the produced fields and `Overview` as plain text (RS-F1, RS-F7), shared tree, **retention** (registry + parentless folder, generation suffix against the 3 h cache), **per-user content** (not in the channel tree; per-user playlists to be prototyped), **search** (fingerprint, quota, new-term quota, principal identity, purge, bounded wait), mature + `OfficialRating`, paid content shown as unavailable |
| [ADR-003](adr-003-lecture.md) | Playback | **Relay by default** (302 question closed by the Chromium test), client steering, dynamic source, access control on the native relay (anonymous route in the host, anonymous 404), loopback endpoint locked by a **per-claim marker and single-use ticket** (M1, M2, M3, F10, RS-M1, RS-F4, RS-F5), cleanup of every `PlaybackInfo` source on a copy (RS-M2), `Location` validation (RS-M9), **MP4 probe** requiring a 206, anti-transcoding by action descriptor (F8), error codes, **fair rate budget** (RS-H1), hardened guard (F1, F3) |
| [ADR-004](adr-004-authentification-secrets.md) | Authentication and secrets | Device Flow (blocked by the `client_id`), conditional magic link, login from the administration page or through a secret-free shared item, per-user secrets encrypted under `DataPath` (0700/0600 from creation, unencrypted fallback refused by default, documented backup, RS-M7), generation and tombstone (RS-M6), identity read from the principal only (RS-M5), linked Odysee name displayed (RS-F10), read-only Odysee data |
| [ADR-005](adr-005-cache-miniatures-ssrf.md) | Cache, thumbnails, SSRF | **E1 fix** (no external URL for Jellyfin, anti-SSRF fetcher, IPv6 allowlist, RS-F3), bounded image dimensions (RS-M8), no direct thumbnail fallback by default (RS-F2), LRU disk cache ≤ 500 MB, 15 min thumbnails, bounded memory cache, bounded permanent Jellyfin copies |
| [ADR-006](adr-006-administration-statistiques-configuration.md) | Administration, statistics, configuration | Administration page and API, statistics of §9.4, possible and impossible user preferences |
| [ADR-007](adr-007-interactions-odysee.md) | Odysee interactions | Interaction × client matrix: no active interaction in V1, writes subject to arbitration |
| [ADR-008](adr-008-qualite-tests-ci-packaging.md) | Quality, tests, CI, packaging | Unit tests, fixtures and MVC, scripted container, CI with `concurrency`, CodeQL unavailable without a paid service, SemVer 0.x + `X.Y.Z.0`, ZIP and manifest |
| [Implementation plan](implementation-plan.md) | Phases 3 to 8 | Batches, agents, files, acceptance tests, dependencies, open questions |

## 4. Requirements matrix: MASTERPROMPT → ADR → status

Legend:

- **Deliverable**: the design allows it with a server plugin alone; tests remain to be run.
- **Partial**: only part of it is possible; the limit is documented.
- **Impossible**: impossible with a server plugin alone, or without a forbidden workaround.
- **Blocked (third party)**: depends on Odysee or on a human decision.
- "L0": depends on the plan's risk-reduction prototypes.

| Requirement | Ref. | ADR | Status | Remark |
|---|---|---|---|---|
| Jellyfin 12 exclusively, .NET 10 | §1.1, §2 | 001, 008 | **Deliverable** | `targetAbi 12.4.0.0`, 12.4.0 packages pinned |
| Odysee as a native library | §1.2, §5.1 | 002 | **Partial** | Jellyfin channel (« Channels » view), not a media library. `.strm` library rejected in phase 0 |
| Metadata (title, description, channel, Id, thumbnail, date, duration, tags, URL) | §5.1 | 002, 005 | **Deliverable** | Thumbnails through a dynamic provider and the Odysee resizer (verified, L0.5) |
| Quality and access information | §5.1 | 002, 003 | **Partial** | Resolution + codec probed at first playback; access indicated by the title `[Payant]`/`[Membres]` |
| Stable identifiers, no duplicates | §5.1, §8 | 002 | **Deliverable** | Proven (prototype 9d); formula frozen by a test. Since RS-M3, stability depends on keeping `keys/identity.key` (outside native backup: to be backed up separately; loss detected, channel disabled) |
| Popular, recent | §5.2 | 002 | **Deliverable** | Proven (prototype 2) |
| Channels, published playlists | §5.2 | 002, 007 | **Deliverable (postponed)** | Public content, shared fixed folders, after V1 |
| Subscriptions, history, Odysee favorites | §5.2, §5.4 | 002, 004 | **Blocked (third party)** + **Partial** | `client_id` required; per-user presentation (playlists) to be validated (L5-0) |
| Members / paid content | §1.8, §5.2, §7.4 | 002, 003 | **Partial** | Shown as unavailable, `NotAllowed`, never a `get`. **Playback impossible**, even with rights (no server route verified) |
| Do not present inaccessible content as playable | §5.2 | 002 | **Partial** | Explicit title and description; the clients' « Lecture » (Play) button cannot be hidden |
| Global search (titles, tags, channels, Id, URL) | §1.3, §5.3 | 002 | **Deliverable** within limits | « Vidéos » (Videos) row; hidden if another plugin installs an `IExternalSearchProvider` that answers; first search bounded to 6 s; new-term quota per user (RS-H1); folder quotas to be measured (RS-F9) |
| Direct playback without full download | §1.4, §7.1 | 003 | **Deliverable** | Byte relay; probe ≤ 4 MiB per file |
| **No transcoding, ever** | §1.5, §7.1 | 003 | **Deliverable** | Route filter (proven, prototype 4) + documented user policy + monitoring |
| Explicit error if not playable | §7.1 | 003 | **Partial** | Codes `NoCompatibleStream`/`NotAllowed`/`RateLimitExceeded`; generic client texts verified on the Web, followed by a second generic dialog (L0.2); display on Android/ATV **NOT VERIFIED** (human) |
| Avoid transit through the server if secure direct playback is possible | §7.3 | 003 | **Impossible** (Web) | Direct redirect broken after 10 min on Chromium (test of 2026-11-20). Systematic relay: NAS bandwidth |
| Range, signed URLs, renewal | §7.3 | 003 | **Deliverable** | Re-resolution on every request (prototype 9) |
| Original quality | §7.2 | 003 | **Deliverable** | Original MP4 only |
| Quality choice, per-user preference | §7.2, §10 | 003, 006 | **Impossible** | HLS not directly playable in 12.x (`StreamBuilder.cs` L29, L722-729) |
| Individual authentication | §1.6, §6 | 004 | **Blocked (third party)** | Device Flow ready on the design side; `client_id` to be requested from Odysee (message not sent) |
| Anonymous mode | §1.7, §6 | 004 | **Deliverable** | Default mode |
| Isolation of accounts and secrets | §6, §11 | 002, 004 | **Deliverable** (design) | Per-user secrets 0600 from creation + user-bound encryption; identity read from the principal only, API key and a third party's `userId` treated as anonymous (RS-M5); tombstone and explicit purge at logout (RS-M6) |
| Restrictions respected, payments protected | §1.8, §7.4 | 003 | **Deliverable** | Type guard + HTTP spy tests + mutation |
| Resume and history managed by Jellyfin | §1.9, §8 | 002, 003 | **Deliverable** | Proven (9b-9d); retention against purge verified: same Id, position and resume kept (L0.6) |
| "Resume" row for retained items and search results | §1.9, §8 | 002 §3, §7 | **Partial** (accepted limitation) | These items, under a parentless folder (`TopParentId` null), do not appear in « Continue Watching » (Resume) (L0.6). Limit **accepted and documented** by the human on 2026-11-22 rather than a shared « En cours » (In progress) folder (leak between users). Resume works by reopening the video |
| Minimal cache; 15 min thumbnails | §1.10, §9.1 | 005 | **Partial** | 15 min for the plugin's cache; Jellyfin keeps its copy as long as the item exists; no direct fallback to the publisher's host by default (RS-F2) |
| Disk cache ≤ 500 MB, LRU, atomic, cleanup | §9.2, §9.3 | 005 | **Deliverable** | Strict cap |
| Statistics and API errors for the administrator | §9.4 | 006 | **Deliverable** | In memory |
| Administrator settings | §10 | 006 | **Deliverable** | |
| User settings | §10 | 004, 006 | **Partial / Impossible** | No non-administrator interface; login by the administrator or through the « Se connecter » (Sign in) item (L5-0) |
| Interactions (likes, comments, subscriptions, playlists) | §5.5 | 007 | **Impossible / Partial** | No extensible native action; writes subject to arbitration A6 |
| Security: SSRF, redirects, forged requests, rate, secrets, logs | §11 | 001, 002, 003, 004, 005, 006 | **Deliverable** (design) | E1, M1 to M6, F1 to F11 (phase 0) and RS-H1, RS-M1 to RS-M9, RS-F1 to RS-F10 (phase 2 review) addressed; residual risks documented (trust in the CDN, host Debug logs, image oracle if an Id leaks); audit to be redone |
| DS923+ NAS: memory, CPU, network | §12 | 001, 003, 005 | **Partial** | Bounded caches, circuit breaker; relay **bandwidth**; Jellyfin's global browsing lock |
| Priority clients (Android, Android TV, Web) | §2 | 003 | **Partial** | Steering toward the relay verified on the Web, Chromium and Firefox, late seek included (L0.2); Android and Android TV **NOT VERIFIED** (human); dashboard showing "DirectStream" (byte relay, no remux) |
| Test Docker, sequential builds | §13 | 008 | **Deliverable** | Existing lock |
| GitHub CI | §13 | 008 | **Deliverable**; CodeQL **Deliverable on a public repository** | Free for public repositories; add it as a follow-up |
| Ready-to-install ZIP | §16 | 008 | **Deliverable** | |
| Plugin repository, official catalog | §16 | 008 | Plugin repository **Deliverable**; official catalog NOT VERIFIED | Published through GitHub releases and `manifest.json`; official catalog rules to be studied |

### Phase 0 audit reservations → ADR

| Reservation | ADR | Handling |
|---|---|---|
| **E1** thumbnail SSRF | 005 §1-2 | Empty `ImageUrl`, dynamic provider, anti-SSRF fetcher |
| M1 permanent relay token | 003 §2-3 | No more stored `Path`, 60 s permit, marker drawn at each startup |
| M2 `/Odysee/Play` | 003 §3 | Removed |
| M3 bearer client token | 003 §3a | Removed; native relay authenticated and rechecked on every request |
| M4 mature + `OfficialRating` | 002 §5 | Exclusion + fixed note (A4) |
| M5 unbounded search | 002 §7 | Fingerprint, quota, purge, isolation |
| M6 / §5.2 paid content | 002 §6 | Shown as unavailable + `NotAllowed` |
| F1 guard (amount, date, Unicode tags) | 003 §9 | Hardened |
| F2 cached URL | 003 §3b | Served only under permit; guard re-evaluated on a claim younger than 60 s |
| F3 name `.`/`..` | 003 §9 | Refused |
| F4, F5 masking | 001 §6 | `LogRedactor` + log test |
| F6 secret in the configuration | 004 §3, 006 §2 | No more secrets in the configuration |
| F7 token issued on error | 003 §3 | Not applicable (no more token) |
| F8 subtitles, attachments | 003 §6 | Refused by action descriptor |
| F9 `Lavf` refusal | 003 §6 | Removed (marker + permit) |
| F10 hard-coded `127.0.0.1` | 003 §4 | Address computed from the listening interfaces |
| F11 unbounded memory cache, 401 at Information | 001 §6, 005 §4 | Own bounded cache; 401 at Debug |

Note: the handling of M1 ("60 s permit") and F2 ("served only under permit") is replaced by the
single-use ticket (RS-M1).

### 4 bis. Phase 2 security review findings → ADR

| Finding | ADR | Handling |
|---|---|---|
| **RS-H1** one user exhausts the household budget | 003 §2, §8 ; 002 §7 ; 006 §3 | Per-user bucket ≤ max(1, global − 1); reservation returned after 30 s without a stream (unless RSS already called); move to the first stream request **conditional on Android and Android TV** (the Web does not call `PlaybackInfo` on the detail page, L0.2); 2 relays per user + global cap; limit per (user, claim); new-term quota; refusal by fingerprint; 2-user test |
| **RS-M1** ambient permit, ffmpeg receives the marker | 003 §3a-3b | Server-side single-use ticket (10 s) deposited by `StreamGuardFilter`, consumed by the loopback endpoint; refused by default |
| **RS-M2** leak of `Path`/marker, `ApiKey` in the shared cache | 003 §1 | Clearing of `Path`, `RequiredHttpHeaders`, `TranscodingUrl` on every Odysee source of every response (GET, POST, errors), on a copy; `ApiKey` only on the copy |
| **RS-M3** computable Id, anonymous oracle | 002 §1, §1 a-c ; 003 §3a ; 005 §1 ; 006 | `ExternalId` = HMAC of the claim (32-byte key, never silently regenerated); claim retrieved by `ProviderIds` + HMAC check; anonymous refusals = 404 of an unknown Id |
| **RS-M4** `SearchManager` logs the term | 001 §5-6 ; 002 §7-8 | `SearchAsync` never throws, partial list; ADR-001 claim corrected |
| **RS-M5** `userId` designatable by an administrator, API key | 004 §5 ; 002 §7 ; 003 §3a, §8 | `OdyseeIdentityResolver`: `Jellyfin-UserId` claim of the principal only; otherwise anonymous; same rule for budget and search |
| **RS-M6** write after deletion, incomplete purge | 004 §4 ; 002 §4 | Generation and tombstone in the store interface; Device Flow cancellation; explicit purge list |
| **RS-M7** rights, window, silent fallback, backup | 004 §3 ; 002 §1 a | 0700 before Data Protection, `UnixCreateMode` 0600 (temporary files included), unencrypted fallback refused by default, optional key-encryption key outside `DataPath`, documented backup and restore |
| **RS-M8** image bomb | 005 §2 | Dimensions read from the header: ≤ 4096 × 4096 and ≤ 16 Mpx, GIF bounded |
| **RS-M9** the relay follows any redirect | 003 §3c, §5 | `Location` validation (https, 443, known hosts, no credentials or literal IP, public resolution); probe requiring a 206 before caching; residual trust in the CDN documented |
| **RS-F1** publisher URL in `People`, host probe | 002 §6 bis ; 005 §1 | No publisher URL in any field (reflection test); never `ISupportsMediaProbe`; `ContentType = Clip` |
| **RS-F2** privacy of the direct thumbnail fallback | 005 §1 ; 006 §1 | Disabled by default, administrator option |
| **RS-F3** IP ranges | 005 §2 | IPv6 allowlist `2000::/3` minus the special ranges; IPv4 ranges added; household public IP documented |
| **RS-F4** marker sent back to the CDN, `Path` at Debug | 003 §3b ; 001 §6 | Marker `Jellyfin-Plugin-Odysee/x (+url) relay/<HMAC(startup key, claim, hour)>`, current and previous hour; marker forwarded to the CDN after the 302 (L0.4: 206 observed, forwarding deduced from .NET), documented |
| **RS-F5** local reverse proxy | 003 §3b | Only the marker and ticket protect, including in host network mode where the "server connecting to itself" check does not distinguish a proxy on the same host (L0.10); default nginx and absence of `KnownProxies` to be verified (V5 bis, L0.13 not run) |
| **RS-F6** detection of an Odysee item | 003 §1, §3a, §6 | Bound `Guid` action argument + `item.ChannelId` |
| **RS-F7** `Overview` interpreted by the client | 002 §6 bis | Plain text, `![` and `<` neutralized; jellyfin-web 12.4 **NOT VERIFIED** |
| **RS-F8** logs | 001 §6 | Extended list of forbidden expressions; host Debug logs ("Slow HTTP" with `ApiKey`, `StreamBuilder`) and Studio entities documented |
| **RS-F9** search quotas | 002 §7 ; plan L12 | Provisional values, to be measured |
| **RS-F10** device-code phishing | 004 §2a ; 006 §1 | Linked Odysee name displayed; documented warning |

Points closed by the review (reminder): E1 for `ImageUrl`; `/Odysee/Play` route removed; anonymous relay closed by
`StreamGuardFilter`; trickplay not reachable; `LiveStreams/Open` not implemented by the dynamic sources;
anonymous attachments and subtitles, but without a network call thanks to the reservation rule; `/Sessions` without
leak; no DLNA in 12.4 (review findings, not re-verified in this document).

### 4 ter. Batch L0 results → ADR (`docs/phase3/l0-results.md`)

| Result | ADR | Handling |
|---|---|---|
| L0.1 dynamic source **confirmed** | 003 §2 | `IsRemote=false` in the source; `Fields=MediaSources` = `Placeholder`; callback also called by the stream route (reservation in the intended order); static → dynamic migration = clear the stored sources (deduced) |
| L0.2 steering toward the relay **confirmed on the Web** | 003 §1, §7 ; 004 §2b | Eligibility based on the server's `SupportsDirectPlay` before rewriting; "DirectStream" on the dashboard; Web error texts verified; detail page without `PlaybackInfo` (Q11, Web); Chrome for Testing 1254 decodes H.264. Android and Android TV: human |
| L0.3 `IAuthorizationService` **confirmed** | 003 §3a | Non-empty user Guid required; refusal reason recomputed for the log; "reimplementation" fallback abandoned |
| L0.4 marker **confirmed** | 003 §3b | Marker forwarded to the CDN, documented; ticket still to be validated (L7) |
| L0.5 image provider **confirmed** | 005 §1 | Main route retained, WebP resizer, loopback fallback abandoned |
| L0.6 retention **confirmed except "Resume"** | 002 §3, §3 bis, §7 | Limitation accepted (human decision of 2026-11-22) |
| L0.7 `AddHostedService` **confirmed** | 001 §3 | `IScheduledTask` fallback unnecessary |
| L0.8 Data Protection **confirmed** | 004 §3 | Master key in clear: actual scope documented, `keys/` in 0700 enforced; `DataPath=/config/data/data` |
| L0.9 first search call **explained** | 002 §8 | Bounded wait covering the creation refresh; "in flight" entry kept until materialization ends |
| L0.10 loopback address **confirmed** | 003 §3b, §4 | Precise interface verified; HTTPS only not tested; same-host proxy in host network not distinguished |

Not covered by L0: L0.11 (verified afterwards in batch L5, 2026-11-23), L0.12, L0.13 (partially cleared in batch L7), Android and Android TV (human), WebKit, HTTPS only.

The "VERIFIED (L0.x, 2026-11-22)" markers in the ADRs carry the date of the L0 report; the dates of the tests
(2026-11-20 or 2026-11-22) appear in `docs/phase3/l0-results.md`.

### 4 quater. Batch L7 results → ADR (`docs/playback/README.md`, 2026-11-23)

| Result | ADR | Handling |
|---|---|---|
| "Unknown Id" response by running the host action with a random Id, parity on 16 routes | 003 §3a | Replaces `ResourceNotFoundException`; residual timing oracle (`X-Response-Time-ms`, ~5 ms) accepted |
| `moov` over 4 MiB | 003 §5 | First 4 MiB analyzed; audio track not reached → `AudioAssumed` (AAC), risk documented |
| Engaged claim (stream request less than 30 min ago) | 003 §8 | Outside the user's bucket, never refused (except freeze after a 429), counted in the household window |
| Statistics fingerprint | 003 §8, 006 §3 | Key drawn at each startup, not the identity key (statistics not persisted) |
| Not implemented | 003 §5, §6 ; 004 §5 | `PlaybackStart` safety net postponed; "unverified codec" option → L8; `OdyseeIdentityResolver` → L9 |
| Host bug | 003 (L7 amendment) | `POST PlaybackInfo` by API key with a profile → 500, generic body, no leak |

VERIFIED (L7, 2026-11-23): V1 (Chromium), V3, V4, V5 (container and unit), V5 bis (default nginx), V5
quinquies (unit, M1), V6, V8 bis, V8 ter (administrator), V13. Still NOT VERIFIED: Android and Android TV (V2),
HTTPS only (V14), nginx with `KnownProxies`, freeze after a real Odysee 429, NAS (V10).

## 5. Decisions requiring human arbitration

| # | Question | Architect's proposal |
|---|---|---|
| A1 | Accept that **all** Odysee playback goes through the NAS (outgoing bandwidth equal to the video bitrate) | Yes: it is the only route that works on the Web beyond 10 min (proof) |
| A2 | If Odysee does not issue a `client_id`: allow the "magic link" fallback (legacy token, typed e-mail address, possible reCAPTCHA)? | To be decided after Odysee's answer; prototype with the test account only |
| A3 | "Direct redirect" administrator option (saves bandwidth, breaks late seeks on the Web, reintroduces a client token) | No in V1 |
| A4 | Default classification of Odysee videos (`OfficialRating`) | `PG-13`, adjustable |
| A5 | Paid and members-only content: shown as unavailable (default) or excluded | Shown as unavailable |
| A6 | Allow Odysee **writes** one day (like, subscription, favorite, playlist) tied to native gestures (Jellyfin favorite) | No in V1; to be rediscussed after authentication |
| A7 | CodeQL on a private repository (GitHub Code Security, paid); enabling Dependabot alerts | CodeQL no; Dependabot yes if free |
| A8 | **Send the message to Odysee** (`client_id` + confirmation of the RSS route) | To do: blocks authentication and secures the playback route |

## 6. Out of scope for V1 (documented)

Quality variants and HLS, playback of protected content, active interactions, comments, user page,
livestreams, audio only, non-video content.
