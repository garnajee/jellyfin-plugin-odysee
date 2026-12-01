# Independent audit — phase 0 (2026-11-19)

Auditor: `independent-auditor` agent, on commit `909f87b` (before the resume and financial guard tests were added,
commit `300c924`). Full read of the code and documents, cross-checked against the Jellyfin v12.4 sources, a throwaway
probe on the guard (22 booby-trapped claims), 165 unit tests re-run (all passed).

**Verdict: VALIDATED WITH RESERVATIONS to move on to phase 2 (architecture).** No critical finding.

| Severity | Id | Finding | Fix / follow-up |
|---|---|---|---|
| **High** | E1 | **SSRF through the thumbnail URL** supplied by any Odysee publisher: only `https` is checked; Jellyfin splits the image path on `\|` (`LibraryManager.cs` L3753, verified by the orchestrator) and follows redirects. A publisher can make the NAS send GET requests to the local network (DSM, router...) | Plugin image endpoint `/Odysee/Image/{claimId}`: no redirect followed, DNS resolution and rejection of private/loopback/link-local IPs, no `\|`, bounded size/duration, 15 min cache. **Blocks any installation outside a test environment** |
| Medium | M1 | Permanent relay token `r` (HMAC of the claim alone) stored in `Path`, accepted from the loopback: a reverse proxy on the same host without forwarding headers makes it usable from the outside | Stop storing a permanent token (sources resolved at playback time), require a loopback `Host`, complete the rejected headers, rate limit per claim |
| Medium | M2 | `/Odysee/Play/{claimId}` accepts any claim, with no channel visibility check and no rate limit | Remove the route, or require the item to be visible to the user + per-user limit |
| Medium | M3 | Client token `u/e/s` valid as a bearer for 8 h without re-checking remote access or parental schedule; dangerous in phase 5 if `u` chooses the Odysee identity | Token bound to the session/device, short, renewed; **never an Odysee identity chosen by a URL parameter** |
| Medium | M4 | Search does not filter mature content; no `OfficialRating` | `not_tags` in hydration, `OfficialRating` |
| Medium | M5 | Search: one permanent folder + 20 items per term, no purge; term stored in the database; A's results can be found by B; thumbnails stored permanently | Purge, quota, per-user design in phase 2 |
| Medium | M6 | Documents ahead of the code (see corrections below) | Fixed in this commit |
| Low | F1 | Guard: negative amount accepted, unreadable `release_time` accepted, tag with zero-width space accepted | `amount == 0`, reject if date unreadable, tag normalization |
| Low | F2 | Signed URL in cache (≤ 5 min) served without re-evaluating the guard | Mitigated (the RSS route returns 404 for protected claims) |
| Low | F3 | Claim name `..` modifies the RSS path | Reject `.` and `..` |
| Low | F4–F5 | CDN hash not masked; tokens in Jellyfin's "Slow HTTP" Debug message and in the proxy logs | Masking, short tokens |
| Low | F6 | HMAC secret: silent fallback to an ephemeral key, no minimum length; per-user Odysee secrets must **not** go in the plugin configuration | Dedicated storage under `DataPath` |
| Low | F7–F11 | Token issued even on error; subtitle/attachment routes not blocked; rejecting the `Lavf*` UA may hinder mpv/ffmpeg clients; hard-coded `127.0.0.1` relay address; malformed claim makes the whole page fail; unbounded `IMemoryCache`; 401s logged at Information | Phase 2 |

**Points verified with no bypass**: guard called before any RSS URL (built in a single place); case-insensitive
route comparison; no bypass through `MediaSourceId`; `/Items/{id}/Download` blocked natively
(`Video.CanDownload` → `IsFileProtocol`); strict redirect allow-list; `FixedTimeEquals`; no secret tracked by git;
0 tokens in the test logs.

**Tests not covered**: `Stream`/`Play` actions end to end, MVC filters in integration, `X-Forwarded-Host/Proto`
headers, real JSON fixtures of protected claims, mature filter, thumbnail SSRF, subtitle routes, rate limiting.

## Document corrections made following the audit (M6)

- Paid / members-only content: the prototype **excludes them from the catalog** (they are not displayed); the
  §5.2/§7.4 requirement of an explicit error for inaccessible content **remains to be satisfied** (the documents
  said "displayed as unavailable").
- `/Items/{id}/Download`: blocked natively, not "not covered".
- Playback resume: tested after the audit (commit `300c924`, rows 9b–9d of `prototype-results.md`).
- "0 `rss/media` lines in the logs": already requalified as inconclusive (commit `300c924`).
