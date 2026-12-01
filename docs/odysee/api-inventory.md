# Odysee API inventory (phase 0)

> Written on 2026-11-19 by the `odysee-expert` / `auth-expert` agent.
> **None of these APIs is publicly documented as a stable third-party API.** Unless stated otherwise, they were *observed in an official client* (Odysee's open source code). The frontend's `llms.txt` file says so itself: "*Treat this surface as an internal API contract used by official clients; validate behavior against current clients before shipping.*" (`odysee-frontend/llms.txt`, section 8).

## 0. Sources and revisions

| Repository | Revision studied | Commit date |
|---|---|---|
| `OdyseeTeam/odysee-frontend` | `b092a747eee79dacd23001716da0aaebdf96b0a6` | 2026-10-14 |
| `OdyseeTeam/odysee-api` (SDK proxy) | `913fc2f2111e3bee70c146fb914dd21680011fff` | 2026-10-16 |
| `OdyseeTeam/player-server` (stream origin CDN) | `b14b5fc2e204f56cc1c2f2a90944289a959c8674` | 2026-04-21 |
| `OdyseeTeam/odysee-tizen` (official TV app) | `b6c63b59ee6e2b6a9d1dfe68b1018225c7e5fbb3` | 2026-03-10 |
| `OdyseeTeam/odysee-roku`, branch `latest-version` | `3afa8e5bf4546aca8d7f2f1fa3b6bfc5b732a453` | 2026-01-14 |
| `OdyseeTeam/oidc-examples` | `74f6d84e36dd33bcce44c389e49af2497dea180a` | 2021-10-13 |
| `OdyseeTeam/lbry-sdk` (active fork) | `7080e2df69eb0312bb3e24e0c26939aaaeca0aef` | 2026-07-27 |
| `lbryio/lbry-sdk` (upstream, frozen) | `e7666f489418e96b6d2104974e93915b539235c5` | 2024-08-02 |
| `OdyseeTeam/transcoder` | `b07fca87b389bf9f03ab6f1c118ead0d819eb1bb` | 2026-01-23 |
| `OdyseeTeam/odysee-docs` (user help, no API) | `0358edc394c5daa98eb55eedde61a9d291aa481d` | 2026-11-05 |

Status legend:
- **D** = documented (public doc or SDK docstring)
- **O** = observed in an official client (file + commit)
- **T** = tested for real on 2026-11-19, anonymously, ≥ 1.5 s between requests, User-Agent `jellyfin-plugin-odysee-feasibility/0.1 (+https://github.com/garnajee/jellyfin-plugin-odysee)`, from a French residential IP (CDN77 POP `parisFR`)
- **NV** = NOT VERIFIED

Path abbreviations: `FE` = odysee-frontend, `OAPI` = odysee-api, `PS` = player-server, `TZ` = odysee-tizen.

## 1. Inventory table

| # | Endpoint | Role | Auth | Status | Usable by the plugin? | Risk |
|---|---|---|---|---|---|---|
| 1 | `GET https://lighthouse.odysee.tv/search` | Full-text search | none | O + T | Yes | Medium (undocumented) |
| 2 | `GET https://recsys.odysee.tv/search` | Alternative search / "related_to" | none | O | Optional | Medium |
| 3 | `POST https://api.na-backend.odysee.com/api/v1/proxy?m=claim_search` | Catalog: trending, recent, by channel, by tags | anonymous OK | D (SDK) + O + T | Yes | Low-medium |
| 4 | `POST …/api/v1/proxy?m=resolve` | Metadata of a lbry:// URL | anonymous OK | D + O + T | Yes | Low-medium |
| 5 | `POST …/api/v1/proxy?m=get` | Returns `streaming_url` | anonymous OK | O + T | **Yes, only if the content is free (guard mandatory)** | **High: can PURCHASE** |
| 6 | `https://player.odycdn.com/v6/streams/{claim_id}/{sd6}.mp4` | Stream (original or HLS redirect) | anti-abuse "flag" | O + T | **Not directly (401)** | High |
| 7 | `https://player.odycdn.com/api/v3/streams/free/{name}/{claim_id}/{sd6}.{ext}` | Legacy direct stream | anti-abuse "flag" | O + T | **No (401 in prod)** | High |
| 8 | `GET https://odysee.com/$/rss/media/{name}/{claim_id}/{file}` | Public RSS attachment → signed redirect to the MP4 | none | O + T | **Yes, only for a claim whose free status has been verified** (only MP4 path tested that works without spoofing). ⚠ Odysee's server itself calls `get`: on a claim with `fee > 0`, this would trigger the `purchase_create` branch | Medium-high |
| 9 | `GET https://odysee.com/$/rss/@canal:x` | Public RSS feed of a channel | none | O + T | Yes (alternative) | Low-medium |
| 10 | `https://sso.odysee.com/auth/realms/Users/…` (Keycloak OIDC) | OAuth2 login / device flow | OIDC client | O + T (discovery only) | **Yes, if Odysee registers a client** | Medium (depends on Odysee) |
| 11 | `api.odysee.com/user/new`, `user/exists`, `user/signin`, `user_email/resend_token`, `user/me`, `user/signout` | "Legacy" `auth_token` + magic link | `auth_token` | O | Possible (fallback) | Medium-high |
| 12 | `api.odysee.com/subscription/list` | Subscriptions | `auth_token` / Bearer | O (TZ) | Yes | Medium |
| 13 | `preference_get` (SDK proxy, key `shared`) | Subscriptions, Watch Later, Favorites, unpublished playlists | token | O | Yes, read-only | Medium-high |
| 14 | `api.odysee.com/sync/get` | Wallet sync blob | token | O | Not recommended | High |
| 15 | `api.odysee.com/user/view_history`, `file/last_positions` | History and playback positions | token | O | Yes, read-only | Medium |
| 16 | `api.odysee.com/reaction/list` | Reactions (like/dislike) | token | O + T (405 error on GET) | Yes, read-only | Medium |
| 17 | `POST https://comments.odysee.tv/api/v2?m=comment.List` | Comments | none | O + T | Yes, read-only | Low-medium |
| 18 | `collection_resolve` / `claim_search claim_type=collection` | Published playlists | anonymous | D + O | Yes | Low-medium |
| 19 | `api.odysee.com/customer/list`, `purchase_list` (SDK) | Purchases (read) | token | O | Yes, read-only | Medium |
| 20 | `api.odysee.com/membership_v2/check`, `membership_perk/check` | Memberships | token | O | Yes, read-only | Medium |
| 21 | `GET https://api.odysee.com/geo/blocked_list` | Geoblocking list | none | O + T | Yes | Low |
| 22 | `GET https://api.odysee.com/file/list_blocked`, `file/list_filtered` | Blocked / filtered content | none | O + T (list_blocked) | Yes | Low |
| 23 | `GET https://api.odysee.com/legal/requirements` | Caller's country / GDPR | none | O + T | Informational | Low |
| 24 | `thumbnails.odycdn.com/optimize/s:W:H/quality:Q/plain/{url}` | Thumbnail resizing | none | O | Yes | Low |

Forbidden for the plugin (purchase, payment, write): `purchase_create`, `support_create`, `wallet_send`, `customer/tip`, `comment.Create`, `reaction/react`, `subscription/new|delete`, `preference_set`, `sync/set`, `sync_apply`, `file/view` (writes a view), `membership_v2/subscribe`, `channel_sign`... They were **not** called.

---

## 2. Search

### 2.1 Lighthouse — `GET https://lighthouse.odysee.tv/search`
- **Provenance**: `FE/.env.defaults` (`SEARCH_SERVER_API=https://lighthouse.odysee.tv/search`, alternative `SEARCH_SERVER_API_ALT=https://recsys.odysee.tv/search`); request construction in `FE/ui/util/query-params.ts` (`getSearchQueryString`), constants in `FE/ui/constants/search.ts`; call in `FE/ui/redux/actions/search.ts` (l. ~113-130); same host in `TZ/js/config/constants.js` and in Roku's `appConstants.json`. FE commit `b092a74`.
- **Status**: O + **T** (2026-11-19).
- **Parameters** (FE source): `s` (text, in quotes if `exact`), `size` (20 by default in the frontend, Tizen 24, Roku 48), `from` (offset, used for pagination), `claimType` (`file`, `channel`, `file,channel`), `mediaType` (`video,audio,text,image,application`, ignored for channels), `sort_by` (`release_time`, `^release_time`), `time_filter` (`lasthour|today|thisweek|thismonth|thisyear`), `min_duration`, `max_duration` (in seconds), `nsfw` (`false` to exclude), `free_only` (`true`), `language`, `related_to` (claim id), `channel_ids`, `exclude_shorts`, `exclude_shorts_duration_lte`, `exclude_shorts_aspect_ratio_lte`, `content_aspect_ratio`, `max_aspect_ratio`, `deboost_same_creator`, `user_id` and `uid` (user context, not to be sent).
- **Tested response** (`?s=linux&size=3&from=0&claimType=file&mediaType=video&free_only=true&nsfw=false`): HTTP 200, `Content-Type: application/json; charset=utf-8; application/x-www-form-urlencoded`, `access-control-allow-origin: *`, `x-powered-by: lighthouse1`, behind Cloudflare. Body = **JSON array** of objects `{ "channel_claim_id": "<40 hex>|null", "claimId": "<40 hex>", "name": "<claim name>" }`. No total or cursor: pagination is done with `from`/`size` until an empty or incomplete page is received.
- **Channels, response tested on 2026-11-24** (`?s=linux&size=3&from=0&claimType=channel&nsfw=false`): HTTP 200, same `Content-Type`, same shape; `channel_claim_id` is `null` and `name` starts with `@` (e.g. `@Linux`). Hydration tested through `claim_search` `claim_ids=[<channel id>]` (`page_size 1`, no type filter): `value_type "channel"`, `value` = `{cover, description, public_key, public_key_id, tags, thumbnail{url}, title}`. Used by the `ody:` search (v0.2.0 step B).
- **Returned fields**: identifiers only. You must then **hydrate** through `claim_search` (`claim_ids=[…]`) or `resolve` (`lbry://name#claimId`). This is what the frontend, Tizen and Roku do.
- **Errors**: not observed. On failure, the frontend falls back to a silent failure (`SEARCH_FAIL`).
- **Risks**: undocumented; the host has already changed in the past (`lighthouse.lbry.com` → `lighthouse.odysee.tv`); no visible rate limit in the headers (no `X-RateLimit-*`), but Cloudflare is in front.

### 2.2 `claim_search` via the SDK proxy
- **Host**: `POST https://api.na-backend.odysee.com/api/v1/proxy?m=claim_search` (the `?m=` is only a label; the JSON-RPC body is what matters). Source: `FE/.env.defaults` (`LBRY_WEB_API`), `FE/ui/lbry.ts` (`apiCall`, l. ~292-330: `POST`, header `Content-Type: application/json-rpc`, body `{"jsonrpc":"2.0","method":…,"params":…,"id":…}`). Server side: `OAPI/api/routes.go` (`/api/v1/proxy`); `claim_search` is in `relaxedMethods` (`OAPI/app/query/const.go` l. 91 and following), hence **usable anonymously**.
- **Status**: D (docstring `jsonrpc_claim_search`, `lbry/extras/daemon/daemon.py` of the OdyseeTeam fork `7080e2d`, l. ~2486-2600) + O + **T**.
- **Useful parameters** (SDK docstring): `text`, `claim_ids`, `channel`, `channel_ids`, `not_channel_ids`, `claim_type` (`stream|channel|repost|collection`), `stream_types` (`video`...), `media_types`, `has_source` (excludes livestreams without a file), `any_tags`, `all_tags`, `not_tags`, `any_languages`, `fee_amount` (e.g. `"<=0"`), `release_time` (constraints `"<ts"`, `">ts"`), `duration`, `limit_claims_per_channel`, `order_by` (`release_time`, `^release_time`, `trending_group`, `trending_mixed`, `trending_score`, `effective_amount`, `creation_timestamp`, `^name`), `page`, `page_size`, `no_totals`, `remove_duplicates`, `include_purchase_receipt`, `include_is_my_output` (the last two only make sense with a token).
  - **Trending**: the frontend uses `order_by: ["trending_group","trending_mixed"]` (`FE/ui/constants/claim_search.ts` l. 30), as does Roku. The SDK docstring marks these two fields as "DEPRECATED - instead please use trending_score". Tested: both work.
  - **Recent**: `order_by: ["release_time"]` + `release_time: "<now"` (excludes scheduled videos, like Roku).
  - **By channel**: `channel: "@Odysee"` or `channel_ids: [...]`.
  - **By tags**: `any_tags`, `not_tags`.
- **Tested response**: HTTP 200, `{"jsonrpc":"2.0","result":{"items":[Claim…],"page":1,"page_size":N,"blocked":{…},"total_items":…,"total_pages":…},"id":1}`. Without `no_totals`, you get `total_items` and `total_pages`, **capped at 10,000 items** (seen: `total_items: 10000`, `total_pages: 5000` with `page_size: 2`). The `blocked` key indicates the items filtered by Odysee.
- **Errors**: JSON-RPC `{"error":{"code":-32603,"message":"…"}}` with HTTP 200. Transient errors observed: `rpc call resolve() on http://lbrynet-b-33…: EOF`. You must therefore retry with an increasing delay.
- **Risks**: low on the contract side, since this is the LBRY SDK API, documented and stable for years. The risk lies in the **hosting**: the proxy belongs to Odysee and has no SLA. The cap of 2,047 `not_channel_ids` is truncated on the client side (`FE/ui/lbry.ts` `claimSearchParamHook`).

---

## 3. Resolution — `resolve`
- **Host**: SDK proxy, `resolve` method, present in `relaxedMethods`. **Status**: D (docstring `jsonrpc_resolve`, `daemon.py` l. ~1002) + O + **T**.
- **Parameters**: `urls` (string or list), options `include_purchase_receipt`, `include_is_my_output` (with token only).
- **URL forms tested** (claim `ee58d95e7e42ec9479e13b28d57556f9ffb373dc`, "Channel Roundup: May 2026", channel `@Odysee`) — **all resolved**:
  - `lbry://@Odysee#8/channel-roundup-may-2026#e` (canonical)
  - `lbry://channel-roundup-may-2026#ee58d95e…` (permanent)
  - `lbry://@Odysee:8/channel-roundup-may-2026:e` (odysee.com's `:` syntax)
  - `channel-roundup-may-2026#ee58d95e…` (no scheme)
  - Nonexistent URL → `{"error":{"name":"NOT_FOUND","text":"Could not find claim at \"lbry://…\"."}}` in the dictionary entry (HTTP 200).
- **Converting odysee.com URLs**: `https://odysee.com/@canal:x/video:y` corresponds to `lbry://@canal:x/video:y`. Just replace the prefix, since the SDK accepts `:` and `#`. The RSS feed links have the form `https://odysee.com/<name>:<claim_id>`, which gives `lbry://<name>:<claim_id>`. Only the `@canal:x/video:y` form was tested on this example.
- **Metadata fields** (real response):
  - Root: `claim_id`, `name`, `normalized_name`, `canonical_url`, `permanent_url`, `short_url`, `value_type` (`stream`, `channel`, `repost`, `collection`), `timestamp`, `height`, `confirmations`, `is_channel_signature_valid`, `meta` (`creation_timestamp`, `effective_amount`, `support_amount`, `reposted`...), `signing_channel` (full claim object of the channel: `claim_id`, `name`, `canonical_url`, `value.title`, `value.thumbnail.url`, `value.cover`, `value.description`...), `txid`, `nout`.
  - `value`: `title`, `description` (Markdown), `thumbnail.url`, `release_time` (**string** containing a Unix timestamp; may be missing, in which case fall back to `timestamp`), `video.duration` (seconds, integer), `video.width`, `video.height`, `tags[]`, `languages[]`, `license`, `stream_type` (`video`), `source.media_type` (e.g. `video/mp4`), `source.sd_hash` (96 hex; the **first 6** characters are used in the stream URL), `source.size` (string, in bytes), `source.name`, `source.hash`, and `fee` (absent if free, otherwise `{amount:"1", currency:"LBC"|"USD", address}`).
  - Control tags (`c:`) to interpret (`FE/ui/constants/tags.ts`): `c:members-only`, `c:purchase`, `c:purchase:<price>`, `c:rental`, `c:rental:<…>`, `c:unlisted`, `c:scheduled:show`, `c:scheduled:hide`, `c:scheduled-livestream`, `c:disable-comments`, `c:disable-download`...
- **Risks**: low on the contract side. Note: fiat payment (`c:purchase:*` tags) leaves `fee` **absent**, so you must not rely on `fee` alone.

---

## 4. Video streams

### 4.1 Proxy `get` method → `streaming_url`
- **Provenance**: `FE/web/src/fetchStreamUrl.js` (`Lbry.get({uri}) → streaming_url`), `FE/ui/redux/actions/file.ts` (`doFileGetForUri`, l. ~155-260); server: `OAPI/app/query/processors.go` `preflightHookGet` (l. 113-312). `get` does **not** reach the SDK: odysee-api intercepts it and builds the URL.
- **Status**: O + **T** (anonymous, on a free claim only).
- **Parameters**: `uri` (mandatory, lbry:// URL), `environment` (Stripe, optional), `base_streaming_url` (livestreams), `signature` and `signature_ts` (`c:unlisted` content).
- **Tested response**: `{"result":{"streaming_url":"https://player.odycdn.com/v6/streams/ee58d95e7e42ec9479e13b28d57556f9ffb373dc/786fca.mp4"}}`. The path is built by `StreamsV6.StartPath = /v6/streams/%s/%s.mp4` (`OAPI/oapi.yml`); the `.mp4` extension is **hard-coded**, whatever the `media_type`.
- **Server logic** (`OAPI processors.go`):
  - free claim → public v6 URL (or Arweave URL if `Arfleet` is enabled);
  - tags `c:members-only` / `c:purchase` / `c:rental` / `c:unlisted` / scheduled → `checkStreamAccess` (l. 356-476): if access is granted, returns a **signed CDN77 URL** `https://secure.odycdn.com/<hash>/v6/streams/<id>/<sd>.mp4?hash77=<hash>` valid for **24 h** (l. 157-165);
  - **`fee.amount > 0` without a receipt → automatic `purchase_create`** (l. 215-260). **An authenticated `get` call on LBC-paid content debits the user's wallet.** The frontend spells it out in black and white: "*The proxy's get RPC can purchase content. Every caller must pass this guard.*" (`FE/ui/util/purchase-protection.ts` l. 1).
- **Errors tested** (JSON-RPC, HTTP 200, code `-32603`):
  - `c:members-only` claim anonymously → `"authentication required"` (tested on `8be23103c189…`);
  - `c:purchase` claim (fiat) anonymously → `"authentication required"` (tested on `5927039051d7…`);
  - missing `uri` → `"missing uri parameter for 'get' method"`;
  - other possible messages according to the code (NV): `"no access to members-only content"`, `"no access to paid content"`, `"rental expired"`, `"claim release time is in the future, not ready to be viewed yet"`, `"missing required signature param"`.
- **Imperative rule for the plugin**: call `get` **only** after a fresh `resolve` showing `fee` absent or zero **and** no protected tag, or an existing purchase receipt / a membership access. The `createPurchaseProtectedGet` guard must be reproduced. **Never call `get` on a paid claim**, even anonymously. This test was deliberately not done.

### 4.2 `player.odycdn.com` stream server (player-server behind CDN77)
- **Routes** (`PS/player/http_routes.go`): `/v6/streams/:claim_id/:sd_hash` (HEAD/GET), `/v6/streams/:claim_id/:sd_hash/:fragment` (HLS segments), `/api/v3/streams/free/:name/:claim_id/:sd_hash`, `/api/v3/streams/paid/…/:token`, `/api/v4/streams/free/…`, `/v5/streams/start|original|hls/…`, `/content/claims/…`, `/speech/…`.
- **MP4 or HLS**: on `/v6/` with **HEAD without `download`**, if a transcoded version exists, response **308** to `/v6/streams/<claim>/<sd>/…/master.m3u8` (`PS http_handlers.go` `fitForTranscoder` + `getPlaylistURL`); on GET, the original file is served. The frontend does a HEAD and follows the redirect to detect HLS (`FE/ui/util/playback-url.ts` `resolveNonLivestreamSource`). Default HLS ladder (`transcoder/ladder/defaults.yml`): 1080p (3.5 Mb/s), 720p (2.5 Mb/s), 360p (0.5 Mb/s), 144p (0.1 Mb/s, 15 fps), 10 s segments, H.264 main profile. **No real manifest was retrieved (NV in practice).**
- **"Flagged" anti-abuse mechanism** (`PS/player/http_handlers.go` l. 65-91 and 138-181): a request is **flagged** unless `Origin` is part of an allow-list (`https://odysee.com`, `*.odysee.tv` subdomains...), the `Referer` contains `odysee.com` or `odysee.tv`, the User-Agent starts with `LBRY/` or `Roku/`, `X-Requested-With: com.odysee.app`, or the `magic=<Unix timestamp>` parameter is less than 5 min old. Flagged request → **401 `this content cannot be accessed at the moment`**. In the repository, `/api/v3/` is exempted ("for now"); **in production this is no longer the case** (see test below).
- **Rate limiting** (`PS/firewall/firewall.go`): 120 s window; beyond `MaxStringsPerIp = 4` distinct claims per IP, the IP is marked abusive; beyond 10 → **429 `Try again later`**. In `download=true` mode, the limit drops to **more than 2 distinct claims → 429**. In addition there are a bandwidth cap per ASN (`Retry-After`) and IP and ASN bans.
- **Access control** (`PS/player/player.go` `VerifyAccess` l. 218-261): protected tags without an edge token header → **401** (`ErrEdgeCredentialsMissing`); `fee > 0` without a token → **402** (`ErrPaidStream`); expired token → **410**; blocked claim → **403 `this content cannot be accessed`**.
- **Headers**: `Access-Control-Allow-Origin: *`, `Access-Control-Expose-Headers: X-Powered-By, X-77-Cache`, `X-Powered-By: <node>`; HEAD → `Cache-Control: no-store`.

### 4.3 Real stream tests (free claim `ee58d95e…`, sd `786fca`, 361,921,226 bytes)

| Request | Result |
|---|---|
| `HEAD /v6/streams/ee58…/786fca.mp4` (identifiable UA, no Origin or Referer) | **401**, `content-length: 45` (= "this content cannot be accessed at the moment"), `server: CDN77-Turbo`, `x-powered-by: eu-p7` |
| `GET` + `Range: bytes=0-1`, same URL | **401** (45 bytes of error) |
| `HEAD /api/v3/streams/free/channel-roundup-may-2026/ee58…/786fca.mp4` | **401** (the repository's v3 exemption is **not** active in production) |
| `GET` + `Range: bytes=0-1`, v3 | **401** |
| `HEAD https://odysee.com/$/rss/media/channel-roundup-may-2026/ee58…/786fca.mp4` (without following the redirect) | **302**, `Location: https://player.odycdn.com/v6/streams/ee58…/786fca.mp4?download=true&magic=<ts>&rss_claim=<id>&rss_sd=786fca&rss_exp=<ts+600>&rss_sig=<HMAC>`, `cache-control: no-store`, Cloudflare |
| `HEAD` on the signed URL | **200**, `content-type: video/mp4`, `content-length: 361921226`, `accept-ranges: bytes`, `access-control-allow-origin: *`, no HLS redirect (because `download=true`) |
| `GET` + `Range: bytes=0-1` on the signed URL | **206**, `content-range: bytes 0-1/361921226`, `content-length: 2`, `cache-control: private, no-store` |
| Same signed URL, 2-byte `Range`, 206 s then 434 s after issuance (`magic` expired at 300 s; `x-77-cache: MISS`) | **206** |
| Same signed URL, 2-byte `Range`, **634 s** after issuance (after `rss_exp` = +600 s) | **403 `downloads are currently disabled`** (`x-77-cache: MISS`) |
| RSS media on a `c:members-only` or `c:purchase` claim | **404** (empty body) |

- **⚠ Anti-purchase guard also applies to this route**: `rssMediaMiddleware` → `getStreamUrl` → `fetchStreamUrl` → `Lbry.get({uri})` (`FE/web/src/routes.js` l. 31-34 and 168-186, `FE/web/src/fetchStreamUrl.js`). Requesting `/$/rss/media/…` for a claim with `fee > 0` therefore makes Odysee's server execute `get`, which may reach `purchase_create`. The plugin must call this URL **only after** the same free-status check as for `get`. This was deliberately not tested on a paid claim.
- **Signature**: `rss_sig = base64url(HMAC-SHA256(secret, "rss-v1\n<claim_id>\n<sd6>\n<rss_exp>"))` (`FE/web/src/routes.js` l. 127-132). **It does not bind the URL to the IP** according to the code. A fresh 302 redirect to the Jellyfin client can therefore be considered rather than a byte relay. CDN-side validation remains NV. The TTL is configurable by Odysee (`RSS_MEDIA_AUTH_TTL_SECONDS`, `config.cjs` l. 52-53).
- **Discrepancy with the repository**: according to `PS/player/http_handlers.go`, a `download=true` request whose `magic` has expired should be flagged and receive 403. Yet the request made 434 s after issuance (`x-77-cache: MISS`, hence it reached the origin) got **206**. The production player-server therefore differs from the public repository, and probably checks `rss_sig`/`rss_exp`.
- **Final host**: `player.odycdn.com` (CDN77, POP `parisFR`), with no further redirect.
- **Required headers**: no Referer or Origin for the RSS signed URL. The URL is **signed and expires**: `rss_exp` = now + 600 s (10 min), `magic` valid for 5 min (`FE/web/src/routes.js` l. 36-80, `buildRssMediaRedirectUrl` / `addRssMediaAuthParams`). The `rss_sig` verification is not in the public player-server repository, but the test shows that **`rss_exp` is enforced in production**: the URL works for about 10 min, then returns 403. Any Range request issued after expiry (seeking in the video, resuming) fails: a fresh URL must be obtained.
- **CORS**: `*` on player.odycdn.com.

### 4.4 Other paths (not retained)
- `https://odysee.com/$/stream/:name/:claimId` (`FE/web/src/routes.js` l. ~280): redirects to `streaming_url` **without** `magic`, hence 401 server to server (deduced, NV in practice).
- Spoofing `Origin: https://odysee.com`, an odysee.com `Referer`, a `LBRY/` or `Roku/` UA, or forging `magic=` yourself: **circumvention of a security measure**, forbidden by the Terms of Service §5 i) and by our rules. **Not tested.** Note: the official Roku app itself sends `origin: https://odysee.com` (`appConstants.json`, `ACCESS_HEADERS`), but it is a first-party client.

---

## 5. Authentication

### 5.1 Keycloak OIDC — `https://sso.odysee.com/auth/realms/Users`
- **Status**: O (Roku, oidc-examples, `FE/web/src/routes.js` l. 287-289: `/$/activate` → `https://sso.odysee.com/auth/realms/Users/device`) + **T** (discovery document only).
- **Discovery tested** (`/.well-known/openid-configuration`, HTTP 200):
  - `authorization_endpoint` …`/protocol/openid-connect/auth`
  - `token_endpoint` …`/protocol/openid-connect/token`
  - **`device_authorization_endpoint`** …`/protocol/openid-connect/auth/device`
  - `userinfo_endpoint`, `end_session_endpoint` (…`/logout`), revocation …`/revoke` (the latter seen in Roku)
  - `grant_types_supported`: `authorization_code`, `implicit`, `refresh_token`, `password`, `client_credentials`, **`urn:ietf:params:oauth:grant-type:device_code`**, CIBA
  - PKCE: `plain`, `S256`
  - scopes: `openid profile email offline_access wallet-access internal-apis …`
- **Device flow on the Roku side** (`odysee-roku@3afa8e5 MVP-Roku/components/tasks/authTask.brs` l. 99-233): `POST /auth/device` with `client_id=odysee-roku` (**public** client, no secret) → `device_code`, `verification_uri` (`activate.odysee.com` / `odysee.com/$/activate`), `interval`, `expires_in`; polling `/token` with `grant_type=urn:ietf:params:oauth:grant-type:device_code`; renewal with `grant_type=refresh_token`; storage of `expires_in` and `refresh_expires_in`; revocation through `/revoke`.
- **Token usage**: `Authorization: Bearer <access_token>` on the SDK proxy (`OAPI/app/wallet/oauth.go` `GetTokenFromRequest`) and on api.odysee.com (`OAPI/pkg/iapi/iapi.go` l. 25 and 54). **odysee-api rejects any token whose `aud` does not contain `odysee-apis`** (`oauth.go` `checkAuthorization`: "*this token is not meant for Odysee APIs*").
- **For a third-party client**: the `oidc-examples` README says "*You will need a client created. Please reach out to the odysee team to get your own client created for your use.*" A **`client_id` registered by Odysee** is therefore required (with device flow enabled and the `odysee-apis` audience). Reusing `odysee-roku` or `odysee-roku-unofficial` (seen in the Postman collection) would amount to impersonating another client: **forbidden**. **No POST call to the device endpoint was made.**
- **Token lifetime**: provided by `expires_in` and `refresh_expires_in` (values NV, specific to the realm).

### 5.2 "Legacy" `auth_token` + magic link
- **Status**: O (`FE/extras/lbryinc/lbryio.ts` l. 89-240; `FE/ui/redux/actions/user.ts` l. 410-612 and 761-890; `FE/ui/page/signInVerify/view.tsx`; `TZ/js/services/odyseeApi.js` l. 72-115, 312-356, 814-895, 1006-1044; `TZ/js/app.js` l. 3612-3792). **Not tested** (`user/new` creates a user, and the rest requires a real account).
- **Flow**:
  1. `POST api.odysee.com/user/new` (`auth_token=''`, `language`, `app_id`) → `{auth_token, id, …}`: **anonymous** token.
  2. `POST user/exists` (`auth_token`, `email`) → `{has_password, …}`; 404 if the account is unknown, 412 → go through the e-mail flow.
  3. Without a password: `POST user_email/resend_token` (`email`, `only_if_expired=true`) **or** `user/signin` with `email` only. Odysee then sends an e-mail containing a link `odysee.com/$/verify?auth_token=<requester token>&email=…&verification_token=…`. The user opens it on **any device**; the page calls `user_email/confirm`, which **authenticates the requester's token** ("You can now close this tab"). A reCAPTCHA may be required (`needs_recaptcha=true`).
  4. The requester polls `user/me` (Tizen: every 5 s) until `has_verified_email: true`.
  5. With a password: `user/signin` (`email`, `password`). Errors: 409 (e-mail verification pending), 417 (2FA → e-mail), 400/401/403 (wrong credentials).
  6. Logout: `user/signout`.
- **Transport**: `auth_token` as a query or form parameter (`application/x-www-form-urlencoded`) on api.odysee.com; **`X-Lbry-Auth-Token`** header on the SDK proxy (`FE/ui/constants/token.ts`, `OAPI/app/wallet/wallet.go` l. 42).
- **Lifetime and renewal**: no client-side expiry; the frontend validates the token via `user/me` and creates a new one if it is invalid (`lbryio.ts` `authenticate`). Actual lifetime NV.
- **A password is not mandatory**: the magic link is enough, but the account must already exist.

---

## 6. User data (read-only)

| Data | Endpoint (source) | Parameters | Remarks |
|---|---|---|---|
| Subscriptions | `api.odysee.com/subscription/list` (TZ l. 2683 and 2784; `llms.txt` §8) | `auth_token` or Bearer | The web frontend does not use this endpoint: it reads `subscriptions` / `following` in the shared preference. Response shape NV. |
| Shared preference | proxy `preference_get` `{key:"shared"}` (`FE/ui/redux/actions/sync.ts` l. 862-895) | SDK token | Contains `subscriptions`, `following`, `tags`, `blocked`, `builtinCollections` (**`watchlater`**, **`favorites`**), `unpublishedCollections` (private playlists), `editedCollections`, `savedIds` (`FE/ui/redux/setup/sharedState.ts`). ⚠ The frontend may call `preference_set` right after reading (adding default values); **the plugin must never write**. |
| Wallet sync | `api.odysee.com/sync/get` (`FE/extras/lbryinc/redux/actions/sync.ts`) | `hash` | Full wallet blob, to be avoided (sensitive data). |
| History | `api.odysee.com/user/view_history` (`FE/ui/redux/actions/content.ts` l. 703) | `page`, `page_size` (500) | Response `{items, page, has_more}`. |
| Playback positions | `api.odysee.com/file/last_positions` (l. 758) | `claim_ids` (comma-separated list, in batches) | Object `{claim_id: position}`. The **write** endpoint for positions was not identified (maybe `watchman.na-backend.odysee.com`, seen in the Roku constants: NV). |
| Reactions | `api.odysee.com/reaction/list` (`FE/ui/redux/actions/reactions.ts`) | `claim_ids` (POST) | Tested with GET: **405**. Writing (`reaction/react`) forbidden. |
| Comments | `POST comments.odysee.tv/api/v2?m=comment.List` (`FE/ui/comments.ts`) | `claim_id`, `page`, `page_size`, `top_level`, `sort_by`, `parent_id` | **T**: 200 anonymous; `result` = `{items, page, page_size, total_items, total_filtered_items, total_pages, has_hidden_comments, has_protected_comments}`; each item contains `comment_id`, `comment`, `channel_id`, `channel_name`, `channel_url`, `timestamp`, `replies`, `is_pinned`, `is_creator`, `support_amount`, `signature`, `signing_ts`... **`comment.Create` requires `signature` + `signing_ts` produced by `channel_sign`** (`FE/ui/types/comment.d.ts`): out of scope. |
| Published playlists | `claim_search claim_type=collection` / `collection_resolve` | `claim_id` | The items are in `value.claims[]` (NV in practice). |

## 7. Access rights

- **LBC paid content** (`fee.currency="LBC"`, `amount>0`): visible in `resolve`. For a logged-in user, the existence of a purchase is read through `resolve include_purchase_receipt=true` (field `purchase_receipt`) or `purchase_list` (SDK, wallet method). **The plugin must display "paid" and never read the stream without a receipt.** Never call `get` or `purchase_create`.
- **Fiat content** (`c:purchase`, `c:purchase:<price>`, `c:rental`): `fee` absent; access is checked through `api.odysee.com/customer/list` (`claim_id_filter`, `environment`) (`FE/ui/lbry.ts` l. ~87-95, `hasValidFiatPurchase`). Once access is obtained, `get` returns a signed `secure.odycdn.com` URL valid for 24 h.
- **⚠ Playing protected content from a server, even with the rights: NOT VERIFIED, and probably blocked.** In `PS@b14b5fc`, the "flagged" check is independent of the `hash77` signature: `VerifyAccess` passes, then `if flagged && !isSpeech → 401`. The RSS route returns 404 for these claims. Rights can be checked from the source code, but server-to-server playback of protected content probably requires an official Odysee path. Since production already differs from the repository (§4.3), this point remains NV and is not declared "impossible".
- **Members-only** (`c:members-only`): `get` checks server-side via `membership_perk/check` (`OAPI processors.go` l. 448-474); the frontend uses `membership_v2/check` (`channel_id`, `claim_ids`). Anonymously: `"authentication required"` (**T**).
- **Unlisted** (`c:unlisted`): `signature` and `signature_ts` are required (shared link).
- **Scheduled** (`c:scheduled:*` with a future `release_time`): `get` returns an error.
- **Geoblocking**: `GET api.odysee.com/geo/blocked_list` (**T**) → `{data:{videos:{<claim_id|channel_id>:{countries:[{id,trigger,reason,message}] | specials:[…]}}, livestreams:{…}}}` (4,893 video entries on 2026-11-19); it applies per claim or per channel (`FE/ui/util/geoRestriction.ts`). The caller's country is given by `legal/requirements` (**T**: `{country:"FR", continent:"EU", gdpr_required:true, …}`). ⚠ For a server, it is the **server's** country that counts.
- **Blocked / filtered**: `file/list_blocked` (**T**, `outpoints` list), `file/list_filtered` (O); `claim_search` also returns a `blocked` key. The player-server answers **403** for blocked claims.
- **Mature content**: no dedicated flag, only tags (`mature`, `nsfw`...), filtered on the client side (`not_tags`, `nsfw=false`).
- **Stream response without rights**: 401 (members / fiat / unlisted), 402 (LBC paid), 403 (blocked), 410 (expired token), 429 (abuse). The RSS media route returns 404.

## 8. Observed rate limits
- No `X-RateLimit-*` header on lighthouse, the proxy, api.odysee.com or comments (Cloudflare is in front of all these services).
- player-server: limit per IP and per number of distinct claims (4 beyond which the IP is flagged, 10 beyond which you get 429, 2 in download mode), over a 120 s window, plus a bandwidth cap per ASN (code of `PS@b14b5fc`, production values NV).
- About twenty requests at 1.5 s intervals triggered no 429.
