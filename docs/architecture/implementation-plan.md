# Implementation plan — phases 3 to 8

Amended on 2026-11-20 (security review)

Amended on 2026-11-22 (L0 results)

Amended on 2026-11-23 (L7 results)

- Amendments: acceptance tests of batches L0, L2, L4 to L9 and L12, new checks L0.4 bis and L0.11 to
  L0.13, questions Q12 to Q16 (`RS-` findings of the phase 2 security review, README §4 bis).
- Amendments of 2026-11-22: batch L0 finished for L0.1 to L0.10 (`docs/phase3/l0-results.md`), acceptance tests of
  L4, L5, L7 and L9 adjusted, questions Q2, Q6, Q10, Q11 and Q13 updated (README §4 ter).
- Amendments of 2026-11-23: status of batch L7 (`docs/playback/README.md`), postponements to L8 and L9, state of L0.13
  (README §4 quater).
- Status: **proposed** (phase 2, 2026-11-20). The orchestrator assigns the batches and validates each report.
- Common rules:
  - no Docker build outside `scripts/docker-build-lock.sh`, nor without a request from the orchestrator;
  - no commit or push by the agents;
  - a test that was not run is never declared passed.
- Agents (`.claude/agents/`): `jellyfin-architect`, `jellyfin-api-expert`, `odysee-expert`, `backend-developer`,
  `playback-expert`, `library-expert`, `auth-expert`, `cache-expert`, `security-expert`, `test-expert`,
  `docker-expert`, `performance-expert`, `documentation-expert`, `independent-auditor`.

## Dependency view

```mermaid
flowchart TD
  L0[L0 Risk-reduction prototypes] --> L7
  L0 --> L4
  L0 --> L6
  L1[L1 Foundation and CI] --> L2[L2 Domain and guard]
  L1 --> L3[L3 Odysee clients + fixtures]
  L2 --> L3
  L3 --> L4[L4 Catalog + retention]
  L4 --> L5[L5 Search]
  L1 --> L6[L6 Disk cache + anti-SSRF images]
  L3 --> L6
  L4 --> L7[L7 Playback]
  L2 --> L7
  L6 --> L7
  L1 --> L8[L8 Administration + statistics]
  L7 --> L8
  L1 --> L9[L9 Authentication with fake OIDC]
  L9 --> L10[L10 Per-user lists]
  L4 --> L10
  L10 --> L11[L11 Interactions: documentation and read-only]
  L7 --> L12[L12 NAS performance]
  L5 --> L12
  L8 --> L13[L13 End-of-batches audit]
  L12 --> L13
```

L0 and L1 can start in parallel. **L0 conditions** the "dynamic source", "steering toward the
relay" and "image provider" choices. Each decision has a fallback already written in its ADR. As of 2026-11-22, these three
choices are confirmed (on the Web for the steering); only the Android and Android TV tests can still trigger
a fallback (ADR-003 §1, §2).

## Batches

### L0 — Risk-reduction prototypes (start of phase 3)

- **Agents**: `backend-developer` (throwaway code on a prototype branch), `playback-expert` (scenarios),
  orchestrator (container), human (real clients).
- **Files**: prototype branch only; results in `docs/phase3/l0-results.md`.
- **Status: finished for L0.1 to L0.10 (2026-11-20 and 2026-11-22)**, see
  [`docs/phase3/l0-results.md`](../phase3/l0-results.md) and the results table below the list. The prototype
  code is throwaway (branch `exp/phase3-l0-risk-prototypes`) and must not be merged; the checks
  are to be replayed on the code of the batches concerned.

| # | Question | Acceptance criterion | Fallback on failure |
|---|---|---|---|
| L0.1 | Dynamic source (`IRequiresMediaInfoCallback`, empty `MediaSources`) | `PlaybackInfo`: a single source, no duplicate Id; no ffprobe; « Lecture » (Play) button displayed on the Web; `Fields=MediaSources` without an Odysee call | Static source without a token (ADR-003 §2) |
| L0.2 | Steering toward the relay through the response flags (`SupportsDirectPlay=false`, `SupportsDirectStream=true`, `IsRemote=false`, `Path=null`) | Web (headless Chromium, local): request to `/Videos/{id}/stream.mp4?Static=true`; seek after 11 min: 206. Human: Android, Android TV (2 players). Also note whether a client calls `PlaybackInfo` from a detail page without playing: **if so, the reservation and the probe move to the first stream request** (ADR-003 §2, §8, RS-H1) | `Path` = native relay with the requester's `ApiKey`, set on the response copy only (ADR-003 §1, RS-M2) |
| L0.3 | `IAuthorizationService` + default policy called from a filter | User without remote access outside the local network → refusal; outside the parental schedule → refusal | Reimplementation of the 3 checks (ADR-003 §3a) |
| L0.4 | User-Agent marker forwarded by the native relay via `RequiredHttpHeaders` | The loopback endpoint receives the marker; the ticket deposited by `StreamGuardFilter` is consumed by the loopback GET of the same request (RS-M1) | Ticket + loopback guard only |
| L0.4 bis | RS-F4: is the marker sent back to the CDN when the relay follows the 302? | Test server playing the CDN behind the 302: received User-Agent recorded | — (the marker is designed so that this leak has no effect; document the result) |
| L0.5 | `IDynamicImageProvider` + `IDisableMediaSourceDisplay` | Thumbnail displayed, no third-party metadata provider queried | Loopback image endpoint (ADR-005 §1) |
| L0.6 | Retention: deletion then re-creation under a parentless folder, with a generation suffix (ADR-002 §3 bis) | Same Id, resume attached, presence in `/UserItems/Resume`; **second re-creation less than 3 h after the first**; survives `CleanDatabaseScheduledTask` | Reassess: a visible, shared « Conservés » (Kept) folder (leak) becomes a human arbitration |
| L0.7 | `AddHostedService` from the registrator | The service starts | `IScheduledTask` |
| L0.8 | Data Protection present in the LinuxServer 12.4 image; keyring protection by a key-encryption key outside `DataPath` (RS-M7) | `DataProtectionProvider.Create` works; keyring protection API available on Linux | **Authentication disabled**; unencrypted 0600 JSON only after explicit acceptance by the administrator (RS-M7) |
| L0.9 | Cause of the almost-empty first search call | Timestamped Debug log that explains the phenomenon | — (the bounded wait applies in all cases) |
| L0.10 | Loopback address when specific interfaces are configured | The relay reaches the plugin's endpoint | Document the required configuration |
| L0.11 | RS-M5: `IHttpContextAccessor` resolved in the search provider discovered by `GetExports`, `HttpContext.User` available during `SearchAsync` | The principal is read; a `userId` of another user is detected | Search always treated as anonymous (no per-user folder) |
| L0.12 | RS-F8: names placed in `Studios`: Studio entities created, do they survive the purge of the items? are they logged? | Finding recorded | Stop filling `Studios` (channel only in the `Overview`) |
| L0.13 | RS-F5: default nginx on the same host, with and without `KnownProxies` | External request to `/Odysee/Relay/{claim}` refused in all cases (ADR-003 V5 bis) | — (blocking for L7; default nginx verified in batch L7, `KnownProxies` not run) |

**Batch L0 results** (details and logs in `docs/phase3/l0-results.md`):

| # | Result | Follow-up |
|---|---|---|
| L0.1 | **Confirmed** | ADR-003 §2 retained; static fallback not needed on the Web |
| L0.2 | **Confirmed on the Web** (Chromium, Firefox; late seek → 206; detail page without `PlaybackInfo`) | Android, Android TV: **waiting for the human** (list H1 to H10). `PathApiKey` fallback ready, not activated |
| L0.3 | **Confirmed** | "Reimplementation" fallback abandoned; non-empty user Guid required |
| L0.4 | **Confirmed** for the marker; the single-use ticket was **not** tested (the prototype used the 60 s permit) | Ticket to be validated in batch L7 |
| L0.4 bis | **Partial**: CDN in 206 with the marker as User-Agent; header not captured on the CDN side | Documented (ADR-003 §3b) |
| L0.5 | **Confirmed** | Loopback image endpoint abandoned |
| L0.6 | **Confirmed except "present in `/UserItems/Resume`"** | Human decision of 2026-11-22: limitation accepted and documented (ADR-002 §3) |
| L0.7 | **Confirmed** | `IScheduledTask` unnecessary for this need |
| L0.8 | **Confirmed** for Data Protection; key-encryption key not tested | Actual scope of the encryption documented, `keys/` in 0700 (ADR-004 §3); key-encryption key to be tested in batch L9 |
| L0.9 | **Explained** (two measured causes) | ADR-002 §8 corrected; mechanism to be validated in batch L5 |
| L0.10 | **Confirmed**; HTTPS only not tested | HTTPS only to be verified in batch L7 |
| L0.11 | **Not run** | To be verified at the start of batch L5 (fallback: search always anonymous) |
| L0.12 | **Not run** | To be verified in batch L4 (fallback: stop filling `Studios`) |
| L0.13 | **Not run** in L0 | **Partially cleared in batch L7 (2026-11-23)**: default nginx on the same host refused by the marker (and by the forwarding header if the client sends `X-Forwarded-For`). With `KnownProxies` set: **NOT VERIFIED**, remains open |

### L1 — Foundation, structure, CI (phase 3)

- **Agents**:
  - `jellyfin-architect`: solution, `Directory.Build.props`, `Directory.Packages.props`, `build.yaml`;
  - `backend-developer`: layer skeleton, DI, configuration, logging, statistics;
  - `test-expert`: CI and test projects.
- **Files**:
  - `Jellyfin.Plugin.Odysee.sln`, `Directory.Build.props`, `Directory.Packages.props`, `packages.lock.json`,
    `build.yaml`;
  - `.github/workflows/ci.yml`, `scripts/package.sh`;
  - `src/.../Plugin.cs`, `PluginServiceRegistrator.cs`, `Configuration/*`, `Security/LogRedactor.cs`,
    `Diagnostics/*`, `Odysee/Abstractions/*`;
  - `tests/Jellyfin.Plugin.Odysee.IntegrationTests/`.
- **Acceptance tests**:
  - green CI; artifact absent if a test is broken;
  - architecture test of the dependencies between layers;
  - `LogRedactor` test;
  - `PluginConfiguration` contains no secret property (reflection test);
  - loading in a container (`Active`).

### L2 — Domain and financial guard (phase 3)

- **Agents**: `backend-developer`; review by `security-expert`.
- **Files**: `Domain/ClaimAccessGuard.cs`, `VerifiedFreeClaim.cs`, `TagNormalizer.cs`, `ContentPolicy.cs`,
  `ItemIdentity.cs`; tests taken from the prototype and extended.
- **Acceptance tests** (ADR-003 V9, ADR-002 V1 and V8):
  - F1 (negative amount, unreadable date, U+200B), F3 (`.`, `..`);
  - normalized mature tags;
  - Id formula frozen **with a fixed test key**: `ExternalId = hex(HMAC-SHA256(key, "odysee:item:" + claim))[0..32]`,
    distinct domains `odysee:item:`/`odysee:folder:` (ADR-002 §1, RS-M3). The current code of
    `Domain/ItemIdentity.cs` and `ClaimMapper` (prototype: `ExternalId = claim_id`) must be aligned;
  - manual mutation test: the disabled price makes the tests fail.

### L3 — Replaceable Odysee clients and real fixtures (phase 4)

- **Agents**: `odysee-expert` (capture and anonymization of fixtures, full list of mature tags, thumbnail
  resizer test); `backend-developer` (implementation).
- **Files**: `Odysee/Http/SdkProxyClient.cs`, `LighthouseClient.cs`, `RssStreamLocator.cs`, `OdyseeHttpErrors.cs`;
  `tests/fixtures/odysee/*.json`.
- **Acceptance tests**:
  - replay of the fixtures;
  - a spy HTTP handler proves **zero** RSS or `get` calls for paid, members-only, rental, unlisted and
    scheduled claims;
  - no redirect followed;
  - single retry, circuit breaker (ADR-001 V3).

### L4 — Catalog and retention (phase 4)

- **Agents**: `library-expert` (detailed design), `backend-developer`.
- **Files**: `Catalog/OdyseeChannel.cs`, `FolderCatalog.cs`, `ClaimMapper.cs` (`OfficialRating`, no `ImageUrl`,
  `[Payant]` titles, no `People`, plain-text `Overview`), `RetentionRegistry.cs`, `RetentionService.cs`,
  `Security/PluginKeyStore.cs` (identity key).
- **Acceptance tests** (ADR-002 V1 bis, V1 ter, V2, V3, V7, V8, V9, V11, V12):
  - identity key: creation 0600, absence or inconsistency → channel disabled without regeneration (RS-M3); a prototype
    database (`ExternalId` of 40 hexadecimal characters) does not trigger the alert and its items are purged at the next
    listing;
  - claim retrieved by `ProviderIds` + HMAC check; forged `ExternalId` → no source;
  - reflection test "no publisher URL"; no `ISupportsMediaProbe`; `ContentType = Clip` (RS-F1);
  - plain-text `Overview` (RS-F7);
  - « Trending » and « Recent » (Trending and Recent) without a stream call;
  - a watched item, removed from its folder, is re-created under `retention` with the same Id and its resume; the reopened
    playback restarts from the right position; the item is **absent** from `/UserItems/Resume` (accepted limitation,
    ADR-002 §3 point 6: the test flags any change of this behavior); second re-creation less than 3 h after
    the first (generation suffix);
  - L0.12 (Studio entities) verified in a container, or `Studios` left empty;
  - paths read from `IApplicationPaths` (`DataPath` = `/config/data/data` in the test image, never assumed);
  - no parent switch;
  - paid claim displayed `[Payant]` with `NotAllowed`.

### L5 — Search (phase 4)

- **Agents**: `library-expert`, `backend-developer`; review by `security-expert`.
- **Files**: `Search/OdyseeSearchProvider.cs`, `SearchMaterializer.cs`, `SearchFolderStore.cs`.
- **Acceptance tests** (ADR-002 V4 to V6, V13 to V15):
  - term absent from the database and the channel cache;
  - `SearchAsync` never throws, cancellation included, and returns a partial list; no host Warning with the
    term (RS-M4);
  - identity read from the principal only; administrator with `userId=<Bob>`, API key → anonymous (RS-M5);
  - new-term quota per user (RS-H1);
  - 10/50 quota and purge at 1 h;
  - L0.11 verified in a container before the rest of the batch (otherwise search always treated as anonymous);
  - wait bounded to 6 s **covering the creation refresh**: on the first call, the returned items are
    visible in the search response (and not 1 to 3 out of 20, L0.9);
  - client that gives up at 0.5 s: no host `Search provider "Odysee" failed` Warning, materialization
    continued, "in flight" entry kept until it ends, next call served without a new series of Odysee calls
    (ADR-002 V6, V17);
  - partially watched search item: resume kept when reopening it, absent from « Continue Watching » (Resume) (accepted limitation,
    documented);
  - search by `odysee.com` URL, `lbry://` and `claim_id`;
  - a user without access to the channel gets no result.

### L6 — Disk cache, memory cache, anti-SSRF thumbnails (phases 4 and 8)

- **Agents**: `cache-expert` (disk and memory cache), `security-expert` (fetcher, IP policy),
  `backend-developer` (image provider).
- **Files**: `Caching/DiskCache.cs`, `BoundedMemoryCache.cs`, `Security/IpAddressPolicy.cs`,
  `Images/SafeImageFetcher.cs`, `OdyseeImageProvider.cs`.
- **Acceptance tests** (ADR-005 V1 to V9, V2 bis to V2 quater):
  - IP policy table, IPv6 allowlist `2000::/3` and new IPv4 ranges (RS-F3);
  - image dimensions bounded in the header, GIF bounded (RS-M8);
  - no direct fallback to the publisher's host by default (RS-F2);
  - redirects and DNS rebinding refused;
  - **SSRF trap in a container with no request received at all**;
  - 500 MB never exceeded under concurrency;
  - atomic write;
  - expiry at 15 min.

**E1 must be closed before any installation outside the test environment.**

### L7 — Playback (phase 6)

- **Status (2026-11-23)**: code delivered, container tests of 2026-11-23 recorded in `docs/playback/README.md`
  and integrated into ADR-003 ("L7 amendment", "VERIFIED (L7, 2026-11-23)" markers). **Batch not closed**: human
  tests on Android and Android TV (H1 to H10) still to do. Still **NOT VERIFIED**: Android and Android TV, HTTPS only,
  nginx with `KnownProxies`, budget freeze after a real Odysee 429 (unit tests only), NAS (V10, L12),
  Firefox not replayed. Not implemented and postponed: `PlaybackStart` safety net (ADR-003 §6), "refuse if the codec
  could not be verified" option (L8), `OdyseeIdentityResolver` (L9).

- **Agents**: `playback-expert` (MP4 probe, scenarios), `backend-developer`, `security-expert` (filter, loopback
  endpoint, budget).
- **Files**: `Playback/DynamicSourceFactory.cs`, `Mp4CodecProbe.cs`, `CodecStore.cs`, `SignedUrlResolver.cs`,
  `RelayController.cs`, `PlaybackGate.cs`, `RelayTicketStore.cs`, `RelayMarker.cs`, `StreamGuardFilter.cs`,
  `PlaybackInfoFilter.cs`, `Security/LoopbackGuard.cs`, `Security/RateLimiter.cs`, `Security/RedirectTargetValidator.cs`. Removal of `PlayTokenService`, `PlayPathBuilder` and of the `/Odysee/Play` and
  `/Odysee/Stream` routes.
- **Acceptance tests** (ADR-003 V1 to V11, V5 bis to V5 sexies, V8 bis, V8 ter):
  - anonymous or API-key relay → **response identical to that of an unknown Id** (random Id, L7 amendment), including on the refused actions (RS-M3);
  - loopback endpoint: refusal without a marker, with another claim's marker or one that is too old, **without a
    ticket** or with an expired or consumed ticket, with forwarding headers or a foreign `Host` (RS-M1, RS-F4);
  - an action absent from the refusal list gets no ticket (RS-M1);
  - `PlaybackInfo` GET and POST, errors included: no Odysee source with `Path`, `RequiredHttpHeaders` or
    `TranscodingUrl`; cached source unchanged; `ApiKey` never visible to another user (RS-M2);
  - invalid `Location` → no 302; probe without a 206 → no caching (RS-M9);
  - two-user test (`FakeTimeProvider`): bucket ≤ max(1, global − 1), reservation returned after 30 s,
    3 viewers of the same claim without a 429, 2 relays per user and global cap (RS-H1);
  - default nginx on the same host: refusal (L0.13, RS-F5), including container in host network mode;
  - eligibility: decision based on the `SupportsDirectPlay` computed by the server before rewriting (compatible profile →
    `SupportsDirectStream=true`; incompatible → `NoCompatibleStream`, ADR-003 V12);
  - dynamic source with `IsRemote=false`; `Fields=MediaSources` = `Placeholder` without a callback call;
  - callback triggered by the stream route after the 5 min cache expires: `StreamGuardFilter` reservation
    before the callback (ADR-003 V13);
  - API key (empty user Guid) and anonymous request → response identical to that of an unknown Id (the prototype
    answered 401);
    reason for a policy refusal (remote access, schedule) recomputed and logged;
  - single-use ticket consumed by the loopback GET of the same request (not covered by L0);
  - loopback address with a specific interface (verified in L0.10) and HTTPS only (not tested);
  - test environment reset before the first test of the dynamic model (stored static sources,
    `docker/test/README.md`); Web tests without `canPlayType` spoofing (Chromium decodes H.264);
  - documentation: "DirectStream" on the dashboard, marker visible to the CDN, Web error texts and second
    generic dialog;
  - human tests on Android and Android TV (list H1 to H10 of `l0-results.md`) before closing the batch;
  - transcoding, subtitles, attachments and trickplay routes → 403, without ffmpeg;
  - probe: at most 3 requests and 4 MiB, correct codecs on the fixtures;
  - 3rd distinct claim in under 120 s → `RateLimitExceeded`;
  - seek after 11 min: 206;
  - resume unchanged.

### L8 — Administration and statistics (phases 3 and 8)

- **Agents**: `backend-developer`; `documentation-expert` (page texts); review by `security-expert`.
- **Files**: `Admin/AdminController.cs`, `Configuration/configPage.html` (`EmbeddedResource`),
  `Diagnostics/PluginMetrics.cs`, `RecentErrors.cs`.
- **Acceptance tests** (ADR-006 V1 to V8): 401/403/200 depending on the role; page without embedded data; configuration
  bounds; sanitized errors; master switch; refusals broken down by user fingerprint without Id or name
  (RS-H1); alert and explicit reset of the identity key (RS-M3).
- **Postponements from batch L7**: "refuse playback if the codec could not be verified" option (ADR-003 §5), rate
  budget administration setting (ADR-003 §8).

### L9 — Authentication, tested against a fake OIDC provider (phase 5)

- **Postponement from batch L7**: extract `OdyseeIdentityResolver` (ADR-004 §5); playback currently reads the
  `Jellyfin-UserId` claim directly from the principal.

- **Agents**: `auth-expert`, `security-expert`.
- **Files**: `Odysee/Abstractions/IOdyseeAuthApi.cs`, `Auth/DeviceFlowService.cs`, `UserSecretStore.cs`,
  `OdyseeIdentityResolver.cs`, "Accounts" section of the administration page.
- **Acceptance tests** (ADR-004 V1 to V5, V3 ter, V5 bis, V5 ter, V8): complete Device Flow against a fake server;
  user-bound encryption; 0700/0600 rights from creation, temporary files included, `keys/` in 0700 in a
  container (the framework alone creates it as 0755, L0.8); optional key-encryption key tested (not covered
  by L0.8); Data Protection absent →
  authentication disabled unless explicitly accepted (RS-M7); no token exposed; identity impossible to force,
  even by an administrator or an API key (RS-M5); logout during a Device Flow or an in-flight renewal →
  no file rewritten, explicit purge (RS-M6); linked Odysee name displayed (RS-F10).
- **From L1/L9 (before the `client_id`)**: the secret store interface carries the generation and the tombstone
  (RS-M6).
- **Real commissioning**: **blocked** by the `client_id` (A8). Real test with the dedicated test account as soon as it
  is provided.

### L10 — Per-user lists (phases 5 and 7)

- **Agents**: `library-expert`, `auth-expert`; human for the clients.
- **L5-0, prototype**: per-user playlist (visibility, display on Web, Android and Android TV), shared
  « Se connecter » (Sign in) item + `SendMessageCommand` (ADR-004 §2b).
- **Then**: read-only Odysee subscriptions and favorites (ADR-004 §6). Per-user folders with a generation suffix (ADR-002 §3 bis).
- **Acceptance tests**: ADR-002 V10, ADR-004 V7; Alice's list is invisible to Bob.

### L11 — Interactions (phase 7)

- **Agents**: `documentation-expert`, `library-expert`.
- **Deliverable**: documentation of the ADR-007 matrix, human inventory of the native gestures (ADR-007 V1). No
  Odysee write without arbitration A6. The read-only comment summary is optional, after V1.

### L12 — Performance and NAS environment (phase 8)

- **Agents**: `performance-expert`, `docker-expert`.
- **Measurements**:
  - memory at rest and under load (5 users, 3 simultaneous searches, 2 playbacks);
  - outgoing relay throughput;
  - effect of the global browsing lock during a simulated Odysee outage (circuit breaker);
  - size of Jellyfin's image copies;
  - **search quotas** (RS-F9): folders actually created per search session on the Web and Android TV,
    database cost, relevance of 10 per user and 50 in total;
  - relay concurrency: counting of active relays through `Response.OnCompleted`, default global cap (RS-H1).
- **Acceptance**: no notable degradation of Jellyfin; caches within their bounds; results recorded.

### L13 — End-of-batches audit (before phase 9)

- **Agent**: `independent-auditor`.
- Full review of the code and the ADRs. Re-test of the reservations E1, M1 to M6 and F1 to F11 (phase 0) and of the findings RS-H1,
  RS-M1 to RS-M9, RS-F1 to RS-F10 (phase 2 review).

## Open questions

| # | Question | Who can answer | Blocks |
|---|---|---|---|
| Q1 | OIDC `client_id` (Device Flow, audience `odysee-apis`) and confirmation that the RSS route is acceptable for a third-party server | **Human → Odysee** (message to be sent, A8) | L9, commissioning; durability of playback |
| Q2 | Behavior of each client with the `PlaybackInfo` flags; display of `NotAllowed`/`RateLimitExceeded`; ExoPlayer and the 302 | **Web answered** (L0.2: native relay, late seek 206, error texts recorded); **human** for Android and Android TV | L7 |
| Q3 | Headers added by the DSM reverse proxy; container network mode on the DS923+ | **Human** on the NAS | Validation of the loopback endpoint in production |
| Q4 | Real Odysee rate-limit values (distinct claims, window) | `odysee-expert` (careful measurement, without exceeding) or Odysee | Default budget setting |
| Q5 | Full list of mature tags; completeness of the filter | `odysee-expert` | L2, L3 |
| Q6 | `thumbnails.odycdn.com` resizer: real behavior | **Partially answered** (L0.5: 200 `image/webp`, 6 to 54 KiB); redirect host and hostile URL: `odysee-expert` | L6 |
| Q7 | Does Odysee's web upload chain produce faststart MP4s? | `odysee-expert` | Probe optimization only |
| Q8 | Submission requirements for the official Jellyfin catalog | `documentation-expert` (phase 10) | Phase 10 |
| Q9 | Arbitrations A1 to A7 (README §5) | **Human** | Default values, CI |
| Q11 | Which clients call `PlaybackInfo` without playing (detail page)? Conditions the reservation rule (ADR-003 §2) and the ADR-004 §2b login route | **Web answered** (L0.2): the detail page does not call `PlaybackInfo` (0 requests in 3 tests). Android and Android TV: **waiting for the human** (test H2) | L7, L10 |
| Q10 | Behavior of `MetadataService` (UserData attachment) for a re-created channel item | **Answered** (L0.6): UserData attached after the refresh, same Id, resume effective | — |
| Q12 | RS-F7: does jellyfin-web 12.4 interpret the `Overview` (Markdown, HTML, DOMPurify) like 10.11? | Orchestrator (reading the jellyfin-web 12.4 code, headless browser) | Comfort only (plain text applies in all cases) |
| Q13 | RS-F4: does `SocketsHttpHandler` copy `User-Agent` to the target of a redirect? | **Partially answered** (L0.4): CDN in 206 with the marker, copying deduced from .NET behavior; capture on the CDN side not done | Documentation (done, ADR-003 §3b) |
| Q14 | RS-F9: real values of the search quotas | `performance-expert` (L12) | Default setting |
| Q15 | RS-M7: Synology ACL on the mounted `DataPath` folder | **Human** on the NAS | Installation documentation |
| Q16 | RS-M3: backup procedure for `DataPath/odysee` (identity key) to be integrated into the installation guide | `documentation-expert` | Phase 9 |
