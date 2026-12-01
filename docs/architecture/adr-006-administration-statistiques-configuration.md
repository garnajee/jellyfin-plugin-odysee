# ADR-006 — Administration, statistics, configuration, user preferences

Amended on 2026-11-20 (security review)

Amended on 2026-11-23 (L7 results)

- Status: **proposed** (phase 2, 2026-11-20), amended by the phase 2 security review (RS-H1, RS-M3, RS-M7, RS-F2,
  RS-F3, RS-F10; `RS-` prefix)
- Author: Jellyfin architect
- References: MASTERPROMPT §9.4, §10 ; `jellyfin12-study.md` §7 ; audit F6.

Conventions: `File.cs Lx` = jellyfin v12.4 (`83d0d0e`).

## Context

- **Plugin pages**: `IHasWebPages` / `PluginPageInfo` (`MediaBrowser.Model/Plugins/PluginPageInfo.cs` L21-26:
  `EmbeddedResourcePath`, `EnableInMainMenu`…).
  - The **list** `GET /web/ConfigurationPages` requires `RequiresElevation` (`DashboardController.cs` L49-50).
  - The **resource** `GET /web/ConfigurationPage?name=` has **no** `[Authorize]` (L73-78): it is served without
    authentication and must therefore contain no data.
  - jellyfin-web 12.4 mounts these pages under `ConnectionRequired level='admin'`. No mechanism exists for
    non-administrators, neither on the Web nor on Android TV (`jellyfin12-study.md` §7).
- **Policy** `RequiresElevation`: `MediaBrowser.Common/Api/Policies.cs` L16. Usable through `[Authorize(Policy=…)]`
  on a plugin controller (controllers added by `AddApplicationPart`, `ApplicationHost.cs` L1010-1021).
- **Plugin configuration** (`BasePlugin<T>`): XML under `PluginConfigurationsPath`, returned to any administrator
  by `GET /Plugins/{id}/Configuration` (`jellyfin12-study.md` §8).
- The prototype has no configuration page. Its configuration contained the HMAC secret (F6) and codecs
  assumed to be mandatory.

## Decision

### 1. Administration page (a single `PluginPageInfo`, embedded resource)

- **Static** HTML + JS page, with no embedded data. All data is loaded by the JS through `ApiClient`
  (the session's administrator token), from the administration API (§2).
- Sections:

| Section | Content |
|---|---|
| General | Plugin activation; classification applied to videos (A4); display of paid and members-only content as unavailable (A5); **alert** if the identity key is missing or inconsistent (channel disabled, ADR-002 §1 a), with the two ways out: restore the file, or "Accept a new key" (confirmation that announces the loss of Odysee resume positions) |
| Cache | Maximum size (50 to 500 MB); thumbnail cache duration (1 to 60 min, 15 by default); current usage; "Clear the plugin cache" button |
| Statistics | §3, refreshed on demand |
| Latest API errors | The last 50 (§3) |
| Odysee accounts | Phase 5: list of Jellyfin users with their state (anonymous, connected, expired) and the **linked Odysee name** (RS-F10), "Connect" buttons (displays the Device Flow code and the anti-phishing warning) and "Disconnect" (ADR-004 §2a). Never a token or e-mail displayed. "Authentication disabled" state if Data Protection is unavailable, with the explicit checkbox accepting unencrypted storage (RS-M7, ADR-004 §3) |
| Advanced | Global rate budget (distinct claims per window, window duration), because Odysee's real values are not verified (ADR-003 §8); global ceiling of simultaneous relays (default 4; 2 per user, fixed) (RS-H1); "Allow direct thumbnail download" (disabled, RS-F2, ADR-005 §1); additional addresses to be refused by the image fetcher, for example the household's public IP (RS-F3); "refuse playback if the codec could not be verified" (ADR-003 §5); retention duration of watched items (30 days) |
| Help | Reminder of the recommended user policy, without transcoding or remux (ADR-003 §6), and of the relay's bandwidth consumption |

- **"Activation"**: a switch internal to the plugin, faster than Jellyfin disabling the plugin (which
  requires a restart). When it is off:
  - `IChannel.IsEnabledFor` returns false (the channel is hidden, `ChannelManager` approx. L221-238);
  - the search provider no longer answers (`CanSearch` false);
  - the relay endpoint refuses every request;
  - background tasks stop.

### 2. Administration API

Controller `[Authorize(Policy = Policies.RequiresElevation)]`, route `Odysee/Admin`:

| Method | Route | Effect |
|---|---|---|
| GET | `Odysee/Admin/Stats` | Statistics (§3) |
| GET | `Odysee/Admin/Errors` | Latest errors (§3) |
| POST | `Odysee/Admin/Cache/Clear` | Clears the plugin's disk cache and memory caches |
| POST | `Odysee/Admin/Search/Purge` | Deletes all search folders (ADR-002 §7) |
| POST | `Odysee/Admin/IdentityKey/Reset` | Accepts a new identity key after an alert (explicit confirmation in the body; refused if the current key is healthy); re-enables the channel (ADR-002 §1 a) |
| GET | `Odysee/Admin/Users` | Phase 5: connection states and linked Odysee name, without tokens |
| POST | `Odysee/Admin/Users/{userId}/Connect` and `/Disconnect` | Phase 5: Device Flow and disconnection (ADR-004) |

- Settings go through the native `/Plugins/{id}/Configuration` API. `Plugin.UpdateConfiguration` **validates and
  bounds** each value (cache ≤ 500 MB, duration from 1 to 60 min, budget ≥ 1). An invalid value is brought back within its
  bounds with a Warning.
- `PluginConfiguration` **contains no secret**: no HMAC key, no search key, no token
  (ADR-004 §3). A `ConfigVersion` field allows migrating the configuration (the prototype had `PlayTokenSecret`, which
  is ignored then erased at the first save).

### 3. Statistics and errors (§9.4)

- Collected by `PluginMetrics` (atomic counters) and `RecentErrors` (ring of 50 entries), **in memory
  only**. They are reset at restart, which is shown on the page.

| Metric | Detail |
|---|---|
| Disk cache | Bytes used, limit, number of entries (thumbnails, codecs), cache hits and misses, evictions, `.tmp` files cleaned up |
| Memory cache | Entries, estimated size |
| Odysee items in the database | By category: fixed folders, retention, search. Serves as an indicator for Jellyfin's image copies (ADR-005 §5) |
| Odysee calls per capability (catalog, search, stream/RSS, thumbnails, later authentication) | Count, failures, **response time p50/p95** over a sliding 1 h, circuit breaker state |
| RSS resolutions | Total, cached or new, guard refusals (proof that listing does not touch the RSS route, `prototype-results.md` line 2) |
| Rate | Refusals by global budget, by user bucket, by (user, claim), by relay concurrency; reservations returned; 429s received from Odysee. **Refusals broken down by user fingerprint** (HMAC under a key drawn at each startup, in memory only, 8 characters, ADR-003 §8 amended on 2026-11-23, RS-H1; statistics not persisted): the administrator spots an account that exhausts the budget without the statistics containing any Id or name |
| Playback | Active relays (per user and in total), loopback endpoint refusals (with reason: marker, missing or expired ticket, refused redirect target), expired tickets, probed or assumed codecs, probes without 206, Odysee sessions in `Transcode` detected (ADR-003 §6, expected: 0) |
| Security | Transcoding routes refused, thumbnails refused by the SSRF policy or by dimensions (RS-M8), identity key state |
| Search | Materializations, partial answers (bounded wait exceeded), folders purged, refusals of the new-terms quota per user fingerprint (RS-H1), number of folders per user (RS-F9 measure) |

- **Format of an error**: UTC timestamp, capability, type (`Timeout`, `Http 503`, `JsonRpc -32603`…), symbolic
  operation (`claim_search`, `lighthouse.search`, `rss.head`, `image.fetch`), message cleaned by `LogRedactor`.
  **Never**: parameters, search term, signed URL, token, user Id or name.

### 4. User preferences (§10): possible and impossible

| Requested preference | Status | How / why |
|---|---|---|
| Odysee login | **Partial** | Started from the administration page (ADR-004 §2a), or by the shared "Se connecter" item if the L5-0 prototype validates it on the clients (§2b). Blocked in V1 by the `client_id` |
| Logout | **Partial** | Same mechanism |
| Anonymous mode | **Deliverable** | Default mode: every user who is not connected is anonymous |
| Quality preference | **Impossible / not applicable** | A single quality (original MP4). HLS not directly playable in 12.x (ADR-003) |
| Parental control and channel access | **Deliverable (native)** | Administrator's Jellyfin settings: maximum rating, allowed channels (`EnableAllChannels`/`EnabledChannels`) |
| Settings page for a non-administrator | **Impossible** | No mechanism in jellyfin-web 12.4 nor Android TV (`jellyfin12-study.md` §7) |

## Rejected alternatives

| Alternative | Reason for rejection |
|---|---|
| Statistics persisted to disk | Unnecessary for the intended use; one more write on the NAS |
| Errors in Jellyfin's activity log | More widely visible, and risk of letting private data in |
| Data embedded in the page HTML | The resource is served without authentication (`DashboardController.cs` L73-78) |
| Many technical settings (timeouts, page sizes, memory cache durations) | §10: "Do not offer useless parameters". These are tested constants |

## Consequences

- The administrator has all of §9.4 and all of §10 on the administrator side.
- User preferences remain limited by the absence of a non-administrator interface: documented limitation.
- Statistics disappear at restart: this is accepted and displayed.

## Verification

| # | Check | Type | Owner |
|---|---|---|---|
| V1 | `GET /Odysee/Admin/Stats`: 401 without a token, 403 with a standard user, 200 with an administrator | Integration + container | security expert |
| V2 | The resource `web/ConfigurationPage?name=Odysee` contains no data | Container | security expert |
| V3 | Configuration bounds (600 MB brought back to 500, duration 0 brought back to 1) | Unit | backend |
| V4 | No private data in `RecentErrors` (error fixtures containing signed URLs and tokens) | Unit | security expert |
| V5 | Switch off: channel hidden, search silent, relay refused | Container | test expert |
| V6 | Page displayed and functional in jellyfin-web 12.4 (headless browser) | Container | orchestrator |
| V7 | Refusal statistics by fingerprint: no data contains a user Id or name; the fingerprint is stable for the same user | Unit | security expert |
| V8 | Identity key missing: alert displayed, channel disabled; `IdentityKey/Reset` refused without confirmation and when the key is healthy | Integration + container | security expert |
