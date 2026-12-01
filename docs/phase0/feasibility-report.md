# Feasibility report — phase 0 (2026-11-19)

Consolidated orchestrator report. Detailed studies:
[`jellyfin12-study.md`](jellyfin12-study.md) · [`odysee-study.md`](odysee-study.md) · [`../odysee/api-inventory.md`](../odysee/api-inventory.md).

**Verdict: feasible UNDER CONDITIONS, for free content.** Playback is not yet proven
(see §3). Paid and members-only content is **not deliverable** as things stand (see §5).

## 1. Checks made by the orchestrator (cross-examination of the agents)

| Claim | Check | Result |
|---|---|---|
| Jellyfin 12.4 = latest stable, NuGet `Jellyfin.Controller` 12.4.0 published | `gh api …/releases`, `api.nuget.org` | Confirmed |
| `ISearchProvider` / `IInternalSearchProvider` / `IExternalSearchProvider` exist in v12.4, `ISearchableChannel` removed | grep in the v12.4 sources (`MediaBrowser.Controller/Library/`) | Confirmed |
| `SupportsTranscoding` is recomputed by the server (client profile + user permissions): the plugin cannot force it | `Jellyfin.Api/Helpers/MediaInfoHelper.cs` L285-305 (v12.4) | Confirmed |
| Odysee `streaming_url` (`player.odycdn.com/v6/streams/…`) rejects a server | anonymous `HEAD` → **401** | Confirmed |
| Public RSS attachment `odysee.com/$/rss/media/{name}/{id}/{sd6}.mp4` → 302 to a signed URL, original MP4, Range OK | `HEAD` → 302; `Range: bytes=0-1` → **206**, `video/mp4`, `Content-Range: bytes 0-1/709141114` | Confirmed |

## 2. Chosen architecture (orchestrator decision)

- **Jellyfin channel (`IChannel`) + `IInternalSearchProvider` search provider**, `net10.0`,
  Jellyfin packages pinned at 12.4.0, `targetAbi 12.4.0.0`.
  - The channel carries navigation: popular, recent, and later per-user subscriptions / playlists.
  - The search provider feeds the global search (the only input field available on all clients).
- **Fallback** if the search provider cannot create items on the fly: channel only; search
  then only finds items that have already been browsed.
- **Rejected: `.strm` library** (ffprobe on every playback, URLs frozen on disk, no per-user content).
- **Transcoding**:
  - ffmpeg remux is **forbidden** just like transcoding for Odysee items;
  - Jellyfin's byte relay (`/Videos/{id}/stream?static=true`, no ffmpeg) is **allowed**: it is not
    transcoding, but it consumes NAS bandwidth (the new Android TV player still uses it);
  - safeguard to prototype: ASP.NET filter in the plugin rejecting transcoding/HLS routes for Odysee items;
  - documented recommendation: user policy with no transcoding and no remux. **Warning: this policy
    also applies to the user's local libraries.**

## 3. Central point: 10-minute signed URLs

The playback URL obtained via RSS expires in **~10 minutes** (measured: 206 at 434 s, 403 at 634 s for a new request).
Any resume, fast-forward or reconnection beyond that delay hits a dead URL.

- Model A (URL stored in the database at listing time): **excluded**.
- Model B (URL resolved at playback time, 5 min Jellyfin cache): fixes the start, not later seeks.
- Lead: **stable redirect endpoint in the plugin** (`/Odysee/Play/{claimId}`) that returns a 302 to a
  freshly signed URL on every request. It must be **authenticated** (otherwise anyone could make the NAS query
  Odysee: abuse and rate limiting).
- To prove in the prototype: fast-forward beyond 15 min on Web and on the new Android TV player;
  does the `static=true` relay follow a redirect and re-resolve the source on every request?

## 4. Real operating constraints

- **Odysee rate limit per IP**: ~2 distinct claims in 120 s in stream mode, otherwise 429. The NAS and all the
  household clients share the same public IP. Invariant: **listing, search and analyses never touch
  RSS or stream URLs; only an actual playback does.**
- **Only progressive MP4 is viable**: since Jellyfin 12.0, an HLS/DASH source is never played directly
  (`StreamBuilder.ManifestContainers`). Quality choice: original MP4 only; no variants in V1.
- **Explicit playback error (§7.1)**: when the client cannot play the MP4 and transcoding is off,
  Jellyfin does not return a clean error. Prototype: can a filter rewrite `PlaybackInfo` with
  `ErrorCode = NoCompatibleStream`? Otherwise: **limitation**.
- **Undocumented Odysee APIs**: lighthouse, SDK proxy, RSS, SSO are observed in the official clients, with no
  contract. Every call goes through a replaceable abstraction.

## 5. Requirements not satisfied at this stage

| Requirement | Status | Reason |
|---|---|---|
| Paid content (§1.8, §7.4) | **Not deliverable** | Playback by a server unverified and probably blocked; `get` with a user token on a paid claim would trigger a **purchase**. The prototype **excludes them from the catalog**; the "unavailable" display with an explicit error (§5.2, §7.4) remains to be designed. |
| Members-only content | **Not deliverable** | Same reason; rights verification possible, playback not. Excluded from the catalog in the prototype. |
| Individual Odysee login (§6) | **Blocked by a third party** | Clean path: OAuth Device Flow (`sso.odysee.com`, passwordless) but a `client_id` issued by Odysee is needed. Fallback: magic link by e-mail (undocumented, reCAPTCHA possible). |
| User settings page (§10) | **Impossible natively** | No plugin page visible to non-administrators (Web, Android TV). Leads: login code displayed via the channel, `[Authorize]` controller. |
| Interactions (likes, comments, subscriptions) | **Not exposable** | No extensible native button in the clients. Reading comments possible later; writing: no. |
| Quality variants | **Not deliverable** | HLS excluded (see §4). |

Financial safety invariant: **never call `get` (directly or via RSS) on a claim with `fee > 0` or
members-only, nor with a user token**; verification by `resolve` before any URL construction.

## 6. Prototype — order by risk

1. Signed URL refresh on seeks > 15 min (Web, Android TV) via an authenticated redirect endpoint.
2. Does `IInternalSearchProvider` actually create items on search?
3. Registration of the filter blocking transcoding/remux + rewriting `PlaybackInfo` into an error.
4. Item identity in per-user folders; shared-database visibility of any user-specific item.

Environment: colima + `lscr.io/linuxserver/jellyfin:12.4ubu2604-ls60` (arm64 locally, amd64 in CI).
Content: free and anonymous only.

## 7. Required human decisions

1. Accept building playback on Odysee's public RSS attachment pending confirmation from Odysee.
2. Contact Odysee (OIDC `client_id` for the Device Flow, confirmation of the RSS path).
3. Provide a dedicated test Odysee account later (magic link, user data).
