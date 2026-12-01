# Phase 0: feasibility study on the Odysee side

> 2026-11-19. Agents: `odysee-expert` and `auth-expert`. Endpoint and source details: [`docs/odysee/api-inventory.md`](../odysee/api-inventory.md).
> All real tests are **anonymous**, spaced at least 1.5 s apart, and made with an identifiable User-Agent. For streams, only `HEAD` or `Range: bytes=0-1` requests. No credentials, no purchase or write calls.

## 1. Verdict

| Need | Feasible? | Means | Confidence |
|---|---|---|---|
| Search | **Yes** | lighthouse (returns identifiers) then hydration through `claim_search` | High (tested) |
| Catalogs: trending, recent, by channel, by tags | **Yes** | anonymous `claim_search` | High (tested) |
| Metadata (title, description, thumbnail, duration, date, tags, language, channel) | **Yes** | `resolve` / `claim_search` | High (tested) |
| Direct MP4 playback with Range, no transcoding | **Yes, under conditions** | public RSS redirect `odysee.com/$/rss/media/…` → signed URL (10 min) → original MP4, 206 OK | Medium (tested, undocumented mechanism) |
| Playback via the "raw" `streaming_url` (`/v6`, `/api/v3`) from a server | **No** without spoofing Origin, Referer or UA | 401 anti-abuse | High (tested) |
| Multi-quality HLS | **Not verified** | 308 to `master.m3u8` reserved for unmarked requests | Low |
| Individual account login, passwordless | **Yes, two paths** | (A) Keycloak OIDC device flow, provided Odysee supplies a `client_id`; (B) magic link on the legacy `auth_token` | Medium (A tested up to discovery only; B observed in an official client, not tested) |
| Subscriptions, history, Watch Later, favorites, playlists | **Yes, read-only** | `subscription/list`, `preference_get shared`, `user/view_history`, `file/last_positions` | Medium (observed, not tested for lack of an account) |
| Comments (read) | **Yes** | anonymous `comment.List` | High (tested) |
| Paid or members-only content | Checking rights: yes (source). **Playing from the server, even with the rights: NOT VERIFIED, probably blocked** ("flagged" filter independent of `hash77`, RSS route → 404); otherwise, "not available" | `resolve` + `customer/list` / `membership_v2/check`; signed `get` | Low |

## 2. Usable endpoints
1. **Search**: `GET https://lighthouse.odysee.tv/search?s=…&size=…&from=…&claimType=file&mediaType=video&free_only=true&nsfw=false`. The response is an array of `{claimId, name, channel_claim_id}`, paginated by `from`.
2. **Catalog and metadata**: `POST https://api.na-backend.odysee.com/api/v1/proxy` (JSON-RPC 2.0) with the `claim_search` and `resolve` methods, anonymous. Trending: `order_by:["trending_group","trending_mixed"]` (which the SDK marks as deprecated in favor of `trending_score`, which also works). Recent: `order_by:["release_time"]` + `release_time:"<now"`. Duration: `value.video.duration`; thumbnail: `value.thumbnail.url`, to be passed through `thumbnails.odycdn.com/optimize/s:W:H/…`.
3. **Playback URL**: `get` (proxy) **only on content verified as free**. For a server, the URL that is actually playable is the RSS redirect one: `https://odysee.com/$/rss/media/{name}/{claim_id}/{sd6}.{ext}` → 302 to `player.odycdn.com/v6/streams/…?download=true&magic=…&rss_exp=…&rss_sig=…`.
4. **Comments**: `POST https://comments.odysee.tv/api/v2?m=comment.List`.
5. **Filtering**: `api.odysee.com/geo/blocked_list`, `file/list_blocked`, `file/list_filtered`.
6. **Account data** (token required, read-only): `subscription/list`, `preference_get {key:"shared"}`, `user/view_history`, `file/last_positions`, `reaction/list`, `customer/list`, `membership_v2/check`.

## 3. Video streams: real test results
Free claim tested: `ee58d95e7e42ec9479e13b28d57556f9ffb373dc` (@Odysee, "Channel Roundup: May 2026", 362 MB MP4).

- Anonymous `get` → `streaming_url = https://player.odycdn.com/v6/streams/<id>/786fca.mp4`.
- `HEAD` and `GET Range 0-1` on this URL, and on `/api/v3/streams/free/…`: **401** "this content cannot be accessed at the moment". This is the player-server's anti-abuse filter, which only accepts an odysee.com `Origin` or `Referer`, a `LBRY/` or `Roku/` UA, `X-Requested-With: com.odysee.app`, or `magic=<ts>` less than 5 min old (`player-server@b14b5fc player/http_handlers.go` l. 65-181). The `/api/v3/` exemption present in the repository **is not active in production**.
- **RSS path** (the mechanism Odysee itself publishes in its public channel RSS feeds, intended for third-party podcast apps): `HEAD https://odysee.com/$/rss/media/…/786fca.mp4` → **302** to a signed `player.odycdn.com` URL (`rss_exp` = +600 s). On that URL: `HEAD` → **200**, `Content-Type: video/mp4`, `Content-Length: 361921226`, `Accept-Ranges: bytes`, `Access-Control-Allow-Origin: *`; `GET Range: bytes=0-1` → **206**, `Content-Range: bytes 0-1/361921226`. No Referer or Origin is needed. Final host: `player.odycdn.com` (CDN77). A Range request sent 434 s after issuance (after `magic` expired, `x-77-cache: MISS`) still answers **206**. At 634 s, after `rss_exp`, the response becomes **403 `downloads are currently disabled`**. The real lifetime of the URL is therefore **about 10 min**, and `rss_exp` is enforced in production (which differs from the public repository).
- `c:members-only` / `c:purchase` content: anonymous `get` → `"authentication required"`; RSS route → 404.

**Consequences for the architecture** (to be validated by `playback-expert` and `jellyfin-architect`):
- The URL expires (about 10 min, measured). A long playback with seeks risks failing if the Jellyfin client keeps the URL. We need either an **HTTP proxy in the plugin** that re-obtains a signed URL on every Range request after expiry (relaying the bytes without transcoding), or a fresh 302 redirect per request to a plugin endpoint. The byte relay consumes NAS bandwidth.
- According to the code, the RSS signature (`HMAC(secret, "rss-v1\n<claim>\n<sd>\n<exp>")`, `web/src/routes.js` l. 127-132) **does not contain the IP**. The plugin could therefore send the Jellyfin client a fresh 302 redirect rather than relay the bytes; each client would then bear the per-IP limit on its own address. CDN-side validation NV.
- Security: the RSS media route calls `get` on the Odysee side. It must be called **only after** verifying that the claim is free (see §5).
- `download=true` enables a stricter limit: **more than 2 distinct claims per IP in 120 s → 429** (`firewall.go`). All users of the same Jellyfin server share the same IP. A stream must **never** be probed while browsing the catalog, only when playback starts.
- The format is the **original** file (`source.media_type`, in practice `video/mp4` H.264/AAC for most of the content seen). No quality choice. Non-MP4 sources (mkv, webm...) must go through direct play or be flagged as incompatible, **without transcoding**.

## 4. Recommended authentication
1. **Recommended: OAuth 2.0 Device Authorization Grant (RFC 8628)** on `https://sso.odysee.com/auth/realms/Users` (Keycloak). Discovery (tested) announces `device_authorization_endpoint`, the `device_code` grant, `refresh_token`, PKCE S256 and `offline_access`. This is the method of the official Roku app (public client `odysee-roku`, no secret), and odysee.com publishes the `/$/activate` page that redirects to the code entry page. Advantages: **no password goes through Jellyfin**, time-limited tokens with renewal and revocation, login possible from a phone. This suits TV and Android clients: the plugin displays a code, the user goes to `odysee.com/$/activate`.
   **Blocking**: odysee-api requires `aud` containing `odysee-apis`, and Odysee asks third parties to request the creation of a client (`oidc-examples` README). **A dedicated `client_id` (e.g. `jellyfin-plugin-odysee`) with the device flow enabled must be obtained from Odysee.** Reusing `odysee-roku` is excluded.
2. **Fallback: magic link on the legacy `auth_token`** (`user/new` → `user/exists` → `user_email/resend_token` → the user clicks the link received by e-mail on any device → polling `user/me` until `has_verified_email`). **No password required**, but the account must already exist and a reCAPTCHA may be requested on the verification page. Used by the official Tizen app (`odysee-tizen@b6c63b5`). Drawbacks: undocumented internal API, token with no known expiry, and `user/new` creates one anonymous Odysee user per login. **Not tested.**
3. **Username and password** (`user/signin` or the `password` grant): technically supported, but **not to be implemented** without human validation. It is not necessary, since the two previous paths do without it.
- Storage: one token per Jellyfin `UserId`, never logged (the `auth_token` goes as a query parameter on api.odysee.com: **mask URLs in the logs**).

## 5. What is impossible or to be avoided
- Reading `streaming_url` directly from the Jellyfin server or client (401). Workarounds (spoofing `Origin`/`Referer` odysee.com, a `LBRY/` or `Roku/` UA, or forging `magic=`) violate the Terms of Service §5 i) ("*Circumvent or attempt to circumvent any filtering, security measures…*") and our rules.
- Calling `get` on content with `fee > 0`: **odysee-api triggers `purchase_create` and debits the wallet** (`odysee-api@913fc2f app/query/processors.go` l. 187-260). A strict guard equivalent to `ui/util/purchase-protection.ts` is required. **The same guard applies to the RSS media route**, which calls `get` on the Odysee server side (`web/src/routes.js` l. 168-186 → `fetchStreamUrl.js`).
- Reading protected content (members, fiat, unlisted) from the server even with the rights: NOT VERIFIED, and probably refused by the "flagged" filter.
- Buying, subscribing to a membership, commenting, reacting, subscribing, writing preferences or positions: out of scope (and writing comments requires `channel_sign`).
- Playing paid, members-only, unlisted or scheduled content without rights: refused by the server (401/402/403). It must be marked unavailable in Jellyfin.
- Supporting HLS or quality variants: not verified, and probably inaccessible without an "unmarked" request.
- Guaranteeing a stable service: none of these APIs has a public contract.

## 6. Terms of use
`odysee-frontend@b092a74 web/page/tos/view.tsx`, "Last Updated: February 2025":
- §5 a) forbids using the Services in a way that could "*overburden or impair the functioning of the Services*": a cache and a low request rate are needed.
- §5 c) "*Cheat or utilize unauthorized exploits*"; §5 i) forbids circumventing security or filtering measures.
- §5 f) forbids collecting information about users without their consent.
- §4 b-c: purchases bind the user to the creator. The plugin must never buy.
- §6: prohibition of reusing the brands or "framing" without agreement. Do not present the plugin as official (§7 a).
- **No clause explicitly forbids third-party clients, automated access or scraping**, and `robots.txt` is `Allow: /`. The repository even publishes an `llms.txt` that documents client integration. There is however **no API license**: access is tolerated, not guaranteed.
- Observed rate limits: no quota header. On the stream side, the player-server limit applies per IP and per claim (§3). Our test of 20 requests at 1.5 s intervals triggered no 429.

## 7. Overall risks
| Risk | Severity | Mitigation |
|---|---|---|
| Undocumented internal APIs (proxy, api.odysee.com, lighthouse, RSS routes) that may change without notice | High | Isolated client layer, contract tests, configurable hosts, graceful degradation |
| The RSS media path (the only server playback tested) is not a public contract; Odysee may restrict it (`RSS_MEDIA_AUTH_SECRET` secret, configurable TTL) | High | Ask Odysee for an official path; plan for a way to disable it |
| Signed URL expiry (about 10 min, 403 afterwards) during playback | High | Proxy or redirect refreshed by the plugin |
| 429 throttling per shared IP (more than 2 distinct claims in 120 s with `download=true`) | Medium-high | No stream probing outside playback; limited number of simultaneous playbacks; clear message |
| Unintended purchase via `get` | **Critical** | Mandatory guard and dedicated unit tests |
| Device flow depending on a `client_id` that Odysee must provide | Medium | Fall back to the magic link (human validation); approach Odysee |
| Geoblocking evaluated on the server's country, not the user's | Low | Apply `geo/blocked_list` with the server's country |
| Backend instability (transient `EOF` errors seen on the proxy) | Medium | Retries with increasing delay, cache |
| Deprecation of `trending_group/mixed` | Low | Use `trending_score` as a fallback |
| Media probing or Jellyfin library scan requesting the streams of many claims → 429 | High | To be handled by `playback-expert` / `jellyfin-architect`: no stream request before an explicit playback |

**Expiry re-test** (done): 206 at T+434 s, 403 at T+634 s. The RSS signed URL does expire after about 10 min (§3).

## 8. Remaining tasks
- Obtain the agreement of the orchestrator or the human to: (a) contact Odysee to request an OIDC `client_id` (device flow) and confirmation that the RSS media path is acceptable for a third-party client; (b) download a `master.m3u8` (a few KB) to check HLS; (c) test the magic link with a dedicated test account.
- Test with a real token (test account) the response shapes of `subscription/list`, `preference_get shared`, `user/view_history`, `file/last_positions`, `customer/list` and `membership_v2/check`.
- Identify the endpoint for writing playback positions (`watchman`?), if resume sync to Odysee is ever wanted.
- Measure the proportion of non-MP4 sources.
