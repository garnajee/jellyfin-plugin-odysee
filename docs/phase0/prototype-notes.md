# Phase 0 prototype: technical notes

- Date: 2026-11-19. Branch `proto/phase0-poc`.
- Target: Jellyfin **v12.4** (`jellyfin/jellyfin@83d0d0e`), NuGet packages `Jellyfin.Controller` and `Jellyfin.Model` **12.4.0**, `net10.0`.
- Status: **feasibility prototype**. The code compiles and passes its unit tests. Container tests were then run by the orchestrator: see [`prototype-results.md`](prototype-results.md). Audit: [`audit-phase0.md`](audit-phase0.md).

Code references: unless stated otherwise, `Xxx/...` paths refer to `jellyfin/jellyfin` at tag v12.4.

## 1. Tree structure

| Element | Role |
|---|---|
| `Jellyfin.Plugin.Odysee.sln`, `global.json` (SDK 10.0.100, `rollForward: latestFeature`), `Directory.Build.props` | `net10.0`, `Nullable`, `TreatWarningsAsErrors`, `AnalysisMode=AllEnabledByDefault`, StyleCop 1.2.0-beta.556, version 0.0.1.0 |
| `.editorconfig`, `stylecop.json` | Analysis rules, relaxed for a prototype (member ordering, file headers) |
| `build.yaml` | `guid 06d7b1df-69e7-40e5-af4c-ee7cc61b99a2`, `targetAbi 12.4.0.0`, `framework net10.0` |
| `src/Jellyfin.Plugin.Odysee/` | Plugin. `Jellyfin.Controller`/`Jellyfin.Model` with `ExcludeAssets=runtime`, `Private=false`; `FrameworkReference Microsoft.AspNetCore.App`, which also provides `Microsoft.Extensions.Http` and `Caching.Memory` at runtime |
| `tests/Jellyfin.Plugin.Odysee.Tests/` | xUnit, no network access (fake HTTP handler) |
| `scripts/build-plugin.sh` | `dotnet publish -c Release`, then copies into `artifacts/plugin/` **the plugin DLL and `meta.json` only**. The folder is emptied without being deleted, because it is a mount point |

## 1 bis. Deliberate deviations from the request

| Request | Implementation | Reason |
|---|---|---|
| "`resolve` of the claim" before the RSS URL | `claim_search` with `claim_ids=[id]`, response less than 60 s old (`OdyseeClient.GetClaimByIdAsync`). `IOdyseeClient.ResolveAsync` exists but is not used for playback | The redirect endpoint only knows the `claim_id`, whereas `resolve` requires a `lbry://name#id` URL. `claim_search claim_ids` is the hydration method of the frontend, Tizen and Roku (api-inventory §2.1). It returns the same claim objects (SDK docstring, §2.2) and omits blocked claims, which yields a 404. The guard applies to the claim obtained this way |
| `GET /Odysee/Play/{claimId}` with `[Authorize]` | Guarded, plus an anonymous `/Odysee/Stream/{claimId}` route with an HMAC token | See §3.1: `[Authorize]` blocks the web `<video>` tag and the `static=true` relay |
| `IStartupFilter` filter or equivalent | Global MVC filters (`Configure<MvcOptions>`) | See §3.4 |
| Plugin version 0.0.1.0 | `build.yaml` and assembly at `0.0.1.0`, but `meta.json` at **`0.0.1`** | Deliberate, because of the read-only mount (see §6.1). **Do not "align" these two values** |
| `h264`/`aac` codec only if a source is reliable | Empty codecs by default, configurable | No reliable source (§3.7). The first playback test will return `NoCompatibleStream` as long as the codecs are not set: this is the expected behavior, not a bug |

## 2. Components

| Component | File | What it does |
|---|---|---|
| `Plugin` | `Plugin.cs` | `BasePlugin<PluginConfiguration>`, fixed Id. Generates the HMAC secret on first startup (32 random bytes, never logged). Increments `MediaSourceRevision` when the declared codecs change |
| `PluginConfiguration` | `Configuration/` | `AssumedVideoCodec`, `AssumedAudioCodec` (empty by default, see §4.1), `PlayTokenSecret`, `PlayTokenLifetimeHours` (8 h), `MediaSourceRevision` |
| `PluginServiceRegistrator` | `PluginServiceRegistrator.cs` | Two named `HttpClient`s, `Odysee` and `OdyseeNoRedirect` (`AllowAutoRedirect=false`): User-Agent `Jellyfin-Plugin-Odysee/0.0.1 (+https://github.com/garnajee/jellyfin-plugin-odysee)`, 15 s timeout, `OdyseeThrottleHandler` handler (global semaphore, 2 simultaneous requests). Also registers `IChannel` and the global MVC filters |
| `IOdyseeClient` / `OdyseeClient` | `Odysee/` | Replaceable abstraction, 5 min memory cache. `claim_search` for trending (`order_by [trending_group, trending_mixed]`) and recent (`order_by [release_time]`, `release_time "<now"`). Odysee-side filters: `claim_type [stream]`, `stream_types [video]`, `media_types [video/mp4]`, `has_source true`, `fee_amount "<=0"`, `not_tags [c:members-only, c:purchase, c:rental, c:unlisted, mature, nsfw, porn, xxx]`. 3x oversampling, pass through the guard, then truncation to 20. `resolve` methods, lighthouse search then enrichment through `claim_search claim_ids` (lighthouse order kept), and `GetClaimByIdAsync` with a maximum age |
| `ClaimAccessGuard` | `Odysee/ClaimAccessGuard.cs` | **Financial guard**, which refuses by default when in doubt. Refused if: `fee` present with an amount > 0 or unreadable; tag `c:members*`, `c:purchase`, `c:purchase:*`, `c:rental`, `c:rental:*` or `c:unlisted` (fiat payment leaves `fee` absent, hence the tags); `release_time` in the future; not `value_type=stream`, not `stream_type=video`, not `media_type=video/mp4`, or invalid `sd_hash`; `claim_id` that is not 40 lowercase hexadecimal characters |
| `OdyseeUrls` | `Odysee/OdyseeUrls.cs` | RSS URL `https://odysee.com/$/rss/media/{name}/{claimId}/{sd6}.mp4`. Redirect allow-list: https, default port, no credentials in the URL, host `player.odycdn.com` or `secure.odycdn.com`. Reads `rss_exp`. `Mask()` replaces the query with `?***` in the logs |
| `OdyseeStreamResolver` | `Odysee/OdyseeStreamResolver.cs` | Claim less than 60 s old, **guard**, and only then RSS URL, `HEAD` without following the redirect, `Location` validation, and cache up to `min(5 min, rss_exp − 90 s)` |
| `OdyseeChannel` (`IChannel`) | `Catalog/OdyseeChannel.cs` | Root with two folders, "Tendances" (`trending`) and "Récents" (`recent`), of 20 free items each. Hidden `search:<term>` folders reserved for search. On Odysee failure, the exception is deliberately propagated, because an empty result would purge the existing items (`deadIds`, `ChannelManager.cs` L755-776) |
| `ClaimMapper` | `Catalog/ClaimMapper.cs` | `ChannelItemInfo`. **Id = claim_id** (becomes `ExternalId`), type `Media`/`Video`/`Clip`, title, description followed by the odysee.com URL, remote thumbnail (https only), dates, duration, tags excluding `c:*`, channel in `Studios`, `ProviderIds["Odysee"]`, `HomePageUrl`. **Single static source** (no dynamic source, no `ISupportsMediaProbe`): `Path` = plugin redirect endpoint, `Protocol=Http`, `IsRemote=true`, `Container=mp4`, `SupportsDirectPlay=true`, `SupportsTranscoding/DirectStream/Probing=false`. **A video stream is always declared** (dimensions if known); the audio stream is declared only if its codec is configured |
| `PlayTokenService`, `PlayPathBuilder` | `Playback/` | HMAC-SHA256 tokens: client token `(claim, user, expiry)` and relay token `(claim)`. Constant-time comparison |
| `OdyseePlayController` | `Api/OdyseePlayController.cs` | `GET/HEAD /Odysee/Play/{claimId}` with **`[Authorize]`**, and `GET/HEAD /Odysee/Stream/{claimId}` anonymous **with a token**. Responses: 302 to the signed URL with `Cache-Control: no-store`; 403 with a clear message if the content is paid, members-only, rental, unlisted, scheduled or not MP4; 404 if not found; 502 on Odysee failure or redirect outside the allow-list; 401 for a missing, invalid or expired token. `Lavf*` User-Agent (ffmpeg/ffprobe): 403 |
| `OdyseeTranscodeGuardFilter` | `Filters/` | Global MVC action filter. 403 for Odysee channel items on `Videos|Audio/{id}/master.m3u8`, `main.m3u8`, `live.m3u8`, `hls1/…`, `hls/…`, `Audio/{id}/universal`, and `…/stream[.ext]` **without** `static=true` |
| `OdyseePlaybackInfoFilter` | `Filters/` | Global MVC result filter on `Items/{id}/PlaybackInfo` (GET and POST) for Odysee items: `TranscodingUrl=null`, `TranscodingContainer=null`, `SupportsTranscoding=false`, `SupportsDirectStream=false`. `ErrorCode=NoCompatibleStream` if no source is direct play. `Path` is replaced by the client token URL |
| `OdyseeSearchProvider` | `Search/` | `IInternalSearchProvider`, discovered by `GetExports<ISearchProvider>()` (`ApplicationHost.cs` L748). See §3.3 |
| `StreamRouteMatcher`, `OdyseeItemLookup` | `Filters/` | Pure route matching, tested. Identifies items by `item.ChannelId == GetNewItemId("Channel Odysee", typeof(Channel))` (`ChannelManager.cs` L604-609) |

## 3. Answers to the prototype questions

### 3.1 Redirect endpoint, `Path` and authentication (risk no. 1)

**`[Authorize]` alone is not enough.** Two findings, deduced from the code and not tested:

1. **Web direct play**: jellyfin-web v12.4 `playbackmanager.js` L2876-2878 does `mediaUrl = mediaSource.Path` without adding a token. The `<video>` tag sends no `Authorization` header, so `[Authorize]` answers 401.
   - The web client only adds `ApiKey` to `/Videos/{id}/stream…` URLs (L2884-2901).
2. **`static=true` relay** (new Android TV player, hosts without `RemoteVideo`): `FileStreamResponseHelpers.GetStaticRemoteStreamResult` (L29-55) calls `state.MediaPath` with the `NamedClient.Default` client. It only forwards **User-Agent and Range**, hence no authentication.
   - This client follows redirects: default `SocketsHttpHandler` (`Startup.cs` L88-93), where `AllowAutoRedirect` is true by default in .NET.

**Implemented solution: two routes.**

| Route | Used by | Check |
|---|---|---|
| `/Odysee/Play/{claimId}` | Clients that send the Jellyfin header (manual tests, future clients) | `[Authorize]`: Jellyfin's default policy (active user, remote access, parental schedules) |
| `/Odysee/Stream/{claimId}?u=&e=&s=` | web `<video>`, old Android TV player (direct URL) | HMAC client token bound to (claim, user, 8 h expiry), plus an existing, non-disabled user. **This token is never stored**: it is inserted into `Path` only in the PlaybackInfo **response**, by the result filter |
| `/Odysee/Stream/{claimId}?r=` | The server's own `static=true` relay | HMAC relay token (claim alone) **and** direct loopback connection: loopback `RemoteIpAddress`, without `X-Forwarded-For`, `X-Original-For`, `X-Real-IP`, `Forwarded` or `X-Forwarded-Host` |

- **`Path` stored in the database** (`channelmediasourceinfos.json`, shared, visible to any user via `Fields=MediaSources`, `DtoService.cs` L410): `http://127.0.0.1:{HttpPort}{BaseUrl}/Odysee/Stream/{claimId}?r=<relay token>`.
  - It is **stable**, contains **neither a signed URL nor an expiring token**, and is useless outside the loopback.
- **Trade-offs**:
  - (a) The relay token is permanent per claim, but it opens nothing more than a redirect to free content, and only from 127.0.0.1.
  - (b) If a reverse proxy runs in **the same network namespace** as Jellyfin (host network) **without** forwarding headers, external traffic appears to come from the loopback. An attacker who had read a stored `Path` (hence a Jellyfin user) could then make the server query Odysee.
  - (c) The client token is valid for 8 h: a longer pause makes resume fail until the next PlaybackInfo.
  - (d) The public address is rebuilt from the PlaybackInfo request (`Scheme://Host + PathBase`). Behind an https proxy without `KnownProxies`, the scheme may be `http`, which causes a mixed-content block on the browser side.
- **Why not `ApiKey=<Jellyfin token>` in `Path`**: the request does accept `ApiKey` outside legacy mode (`AuthorizationContext.cs` L103-106), but inserting the user's full session token into a URL would be riskier than a token limited to one claim and one duration.

### 3.2 Source model

- The chosen model is a **single static source**: no `IRequiresMediaInfoCallback`, no `ISupportsMediaProbe`, hence no duplicate Id (`jellyfin12-study.md` §5.4 bis).
- Sources are only rewritten in the database if `isNew` or `forceUpdate` (`ChannelManager.cs` L1175-1185). A codec change in the configuration:
  - increments `MediaSourceRevision`;
  - changes `DataVersion`, hence the 3 h cache path;
  - adds the revision in seconds to `DateModified`, which forces `forceUpdate` (L1075-1080, `info.DateModified > item.DateModified`).

  This mechanism is NOT VERIFIED in a container.

### 3.3 Search: can items be created at search time? (risk no. 2)

The implemented approach was chosen after reading `SearchManager.cs`, `ItemsController.cs` L353-375, `ChannelManager.cs` L709-780 and L933-1197, and `LibraryManager.cs` L2090-2121. It works as follows:

1. `CanSearch` is strict: user present, term of at least 3 characters, no `IncludeItemTypes` or else `Video` present, `Video` not excluded, `MediaTypes` empty or containing `Video`, `ParentId` empty or equal to the channel.
2. Access control in the provider, because `SearchManager` does not filter internal providers: `Channel.IsVisible(user)`.
3. A single materialization at a time per term (shared `Lazy<Task>`, plus a global lock), with a 5 min Id cache: the web client launches about 7 parallel requests, Android TV about 15.
4. Creation, if needed, of a **parentless** `Folder`, with `ChannelId` = channel, `ExternalId = "search:<term>"`, a neutral name ("Odysee search") and the Id `GetNewItemId("odysee-search:<term>", typeof(Folder))`, via `ILibraryManager.CreateItem(folder, null)`.
5. Call to `IChannelManager.GetChannelItemsInternal(new InternalItemsQuery(user){ ChannelIds=[channel], ParentId=folder })`. This is the only public entry point that creates channel items. It calls `OdyseeChannel.GetChannelItems(FolderId="search:<term>")`, then `GetChannelItemEntityAsync`, which does `CreateItem` and `SaveMediaSources`.
6. Returns the Ids with a moderate score (≤ 40), so as not to override SQL matches (100/80/75/50).

**What is NOT guaranteed (to be tested):**

- **Visibility**:
  - The items have a parentless parent; their `TopParentId` is therefore probably that folder, not the channel.
  - Search by `ItemIds` skips the `TopParentIds` filter (`AddUserToQuery`, L2097-2104).
  - `IsVisibleStandalone` goes through `Channel.IsChannelVisible` (`BaseItem.cs` L2075-2083), without a parent chain.
  - This reasoning is deduced from the code and NOT VERIFIED.
- **Cleanup**: a maintenance task could delete parentless folders or items. NOT VERIFIED.
- **Parent switch**: a claim already present in "Tendances" that shows up in a search changes its `ParentId` (`forceUpdate`, L1090-1096). It may then disappear from "Tendances" until the next refresh of that folder.
- **3 h cache**: `GetChannelItems` does not call the channel again for 3 h for a given folder and reads the database instead. A repeated search therefore returns the same results for 3 h.
- **Order**: `GetItemsResult` sorts according to the database, not according to lighthouse relevance. The score gives the lighthouse order, but merging with SQL may alter it.
- **Privacy**: the searched term is stored in the database (`ExternalId` of the folder) and the folder Id is derived from the term. This folder is never listed, but a user who knows the term could compute its Id.
- **Latency**: the first search for a term costs lighthouse + `claim_search` + 20 `CreateItem`, under the 15 s per-request timeout.
- **Third-party `IExternalSearchProvider`**: if it returns results, it masks ours (`SearchManager.cs` L110-113).

**Fallback if scenario 8 shows invisible results** (for example because of the parentless folder or the `TopParentId`): switch to `ParentId = channel` for the search folder. The costs are known:
- the folder becomes visible at the channel root for all users, and the term appears if it serves as the name;
- it is purged, along with its items, by the `deadIds` at the next refresh of the root (every 3 h or at first browse).

Last fallback: channel only. Search then only finds items that have already been browsed, via `SqlSearchProvider` (report §2).

### 3.4 Transcoding safeguard (risk no. 3)

- **(a) Route refusal: implemented** by a global MVC filter (`Configure<MvcOptions>` in `IPluginServiceRegistrator`), rather than by an `IStartupFilter`. Reasons:
  - an `IStartupFilter` is inserted before `app.UseBaseUrlRedirection()` and `app.Map(BaseUrl)` (`Startup.cs` L173-177), hence before routing and authentication;
  - the MVC filter sees the path without `BaseUrl` and applies to all streaming routes, which are all MVC controllers.

  The `stream?static=true` relay remains allowed (orchestrator decision). Actual operation in the Jellyfin host is **NOT VERIFIED**: whether `MvcOptions` configured from the plugin are taken into account, and the order relative to `AddJellyfinApi`.
- **(b) `PlaybackInfo` rewriting: implemented** without rewriting raw JSON. `ActionResult<PlaybackInfoResponse>` is converted to `ObjectResult` before the result filters, so the filter modifies the object. Limits:
  - only the `PlaybackInfo` call is covered;
  - clients that read the sources elsewhere (`/Items/{id}?Fields=MediaSources`) see the stored loopback `Path` and cannot play;
  - the client's display of `NoCompatibleStream` is **NOT VERIFIED**.
- `Items/{id}/Download` is blocked natively by Jellyfin for an Http source (`Video.CanDownload` → `IsFileProtocol`, audit finding). Not covered: subtitle extraction (`Videos/{id}/{mediaSourceId}/Subtitles/...`, ffmpeg on the remote source). No subtitle stream is declared, but these routes are not blocked.

### 3.5 Server-side analyses and the "listing without RSS" invariant

The invariant is: listing, search and analyses never touch RSS or stream URLs; only an actual playback does. It holds if the following points are confirmed (deduced from the code, NOT VERIFIED):

- `ProbeProvider` only probes if `IsFileProtocol` or `EnableRemoteContentProbe` (`MediaBrowser.Providers/MediaInfo/ProbeProvider.cs` L322). `EnableRemoteContentProbe` is only set at playback, in the absence of a video stream (`MediaSourceManager.cs` L182-197); one is always declared.
- `VideoImageProvider` (L126), `EmbeddedImageProvider` (L237) and `TrickplayProvider` (L56) require `IsFileProtocol`.
- The `TrickplayImagesTask`, `ChapterImagesTask` and `MediaSegmentExtractionTask` tasks filter on `SourceTypes=[Library]`.
- Additional defense: both routes refuse a `Lavf*` User-Agent. The actual User-Agent of ffprobe in Jellyfin is NOT VERIFIED.

### 3.6 Item identity and per-user content (risk no. 4)

- Jellyfin Id = `GetNewItemId(claimId + "Odysee" + "16", typeof(Video))`. It is stable as long as the channel name (`OdyseeConstants.ChannelName`, **never change it**) and the `Clip`/`Video` type stay the same.
- There is **no** per-user folder in this prototype: the Tendances and Récents folders are shared, without `IHasCacheKey`. Risk no. 4 is therefore only partly testable: persistence and shared visibility of items, `deadIds` purge.

### 3.7 Codec

Odysee does not publish the codec in its metadata. The lbry-sdk code (`OdyseeTeam/lbry-sdk`, `lbry/file_analysis.py`, last commit on the file `e063dcb`, L144-196) qualifies as "streamable" the **h264, vp8, vp9, av1 or theora** videos and the **aac, mp3, flac, vorbis or opus** audio tracks.

- There is therefore **no reliable source** guaranteeing H.264/AAC: the default value is **unknown** (`AssumedVideoCodec`/`AssumedAudioCodec` empty).
- Consequence deduced from the code: `ContainerHelper.ContainsContainer(profileList, "")` returns `false` for a positive list (`MediaBrowser.Model/Extensions/ContainerHelper.cs` L63-68). With an unknown codec, **direct play is refused** by profiles that list their codecs. The PlaybackInfo filter then returns `NoCompatibleStream`.
- Option proposed for the tests (and V1 lead): configure `h264`/`aac` accepting the risk, then observe failures. Later: analyze the `moov` atom through a limited Range request, at playback only (cost: one more stream request, subject to the rate limit).

## 4. Verified by compilation and tests

- `dotnet build` of the solution: 0 warnings, 0 errors, with `TreatWarningsAsErrors` and `AnalysisMode=AllEnabledByDefault`. All the Jellyfin interfaces used exist with these signatures in the 12.4.0 packages: `IChannel`, `ChannelItemInfo`, `MediaSourceInfo`, `IInternalSearchProvider`, `SearchProviderQuery`, `SearchResult`, `IChannelManager.GetChannelItemsInternal`, `ILibraryManager.CreateItem` and `GetNewItemId`, `IServerApplicationHost.GetLocalApiUrl`, `IPluginServiceRegistrator`, `PlaybackInfoResponse`.
- `dotnet test`: 165 tests, all passed, without network. They cover:
  - the financial guard (price, fiat tags, members, unlisted, scheduled, media type, identifiers);
  - the claim to `ChannelItemInfo` mapping (stable Id, static source, declared streams);
  - the RSS URL, the redirect allow-list and masking;
  - the resolver (HEAD without redirect, 5 min cache / `rss_exp`, **RSS never called for a paid or members-only claim**, 404/502 errors);
  - the client (JSON-RPC body, lighthouse search then enrichment, tolerant numbers, cache, limit of 2 simultaneous requests);
  - HMAC tokens, loopback detection (including `::ffff:127.0.0.1`), PlaybackInfo rewriting, search eligibility and route matching.
- Manual mutation test: with the guard's price check disabled, 9 tests fail. The tests therefore do detect the regression. The file was restored.
- `scripts/build-plugin.sh`: `artifacts/plugin/` contains `Jellyfin.Plugin.Odysee.dll` and `meta.json`, and no other DLL is published.

## 5. NOT VERIFIED: scenarios to run in a container

Prerequisite for the playback scenarios: set `AssumedVideoCodec=h264` and `AssumedAudioCodec=aac` **before** the first browse of the channel. The plugin has **no configuration page**. Two methods:

- `GET /Plugins/06d7b1df-69e7-40e5-af4c-ee7cc61b99a2/Configuration` with an administrator token, modify the two fields, then `POST` the full document to the same path. `UpdateConfiguration` then increments `MediaSourceRevision`. **Always send `PlayTokenSecret` empty or unchanged**: an empty value keeps the current secret.
- Or, with Jellyfin stopped, edit `/config/data/plugins/configurations/Jellyfin.Plugin.Odysee.xml` then restart. This path bypasses `UpdateConfiguration`: **increment `MediaSourceRevision` by hand**, otherwise the already stored sources are not rewritten.

Keep one pass with empty codecs for scenario 7.

1. **Loading**: log `Loaded plugin: Odysee 0.0.1`, plugin `Active`, no `SaveManifest` error on the read-only mount (see §6.1). The "Odysee" channel appears in the views.
2. **Browsing**: Tendances and Récents show 20 items each, with title, thumbnail, duration and description. No request to `odysee.com/$/rss` or `player.odycdn.com` during listing; check through Debug-level logs or a network capture. Stable Ids from one refresh to the next.
3. **Web, direct play** (central question of risk no. 1):
   - `PlaybackInfo` returns `Path = http(s)://<host>/Odysee/Stream/<claim>?u=&e=&s=`, null `TranscodingUrl`, `SupportsDirectPlay` true;
   - the `<video>` tag receives a 302 to `player.odycdn.com`, then 206;
   - **fast-forward after more than 11 min of playback or pause** (beyond `rss_exp`, about 10 min): **note in DevTools > Network the URL actually targeted by the fast-forward Range request**. Two possible outcomes:
     - **it comes back to `/Odysee/Stream/...`**: the stable endpoint works on the web, and a fresh URL is obtained (cache ≤ 5 min, `rss_exp − 90 s`);
     - **it goes directly to the CDN URL memorized after the redirect and gets 403** (probable behavior of Chromium's media loader, NOT VERIFIED): web direct play **cannot** go beyond `rss_exp` by design. Only the `static=true` relay and the players that reopen the original URL (ExoPlayer, to be checked) benefit from the stable endpoint;
   - also note Firefox's behavior if possible.
4. **`static=true` relay** (`/Videos/{id}/stream.mp4?static=true&ApiKey=…`, like the new Android TV player):
   - the relay calls `http://127.0.0.1:8096/Odysee/Stream/<claim>?r=` and is accepted (loopback, `::ffff:127.0.0.1` included);
   - it follows the 302 over https and forwards `Range` after the redirect;
   - fast-forward beyond 15 min works;
   - check that `RemoteIpAddress` is indeed 127.0.0.1 in the container (Jellyfin listens on 0.0.0.0).
5. **Android TV** (old and new player): playback and fast-forward beyond 15 min.
6. **Route security**:
   - `/Odysee/Stream/<claim>?r=<token>` from the host, outside the container: 401;
   - modified or expired client token: 401;
   - `/Odysee/Play/<claim>` without header: 401, and with header: 302;
   - `Lavf/…` User-Agent: 403.
7. **Transcoding safeguard**: for an Odysee item, `GET /Videos/{id}/master.m3u8`, `/main.m3u8`, `/live.m3u8`, `/hls1/main/0.ts` and `/stream` (without `static`) return **403**, and ffmpeg is never launched (`FFmpeg` logs, `transcodes` folder). The same routes remain usable for a local item. With empty codecs, or a client profile that refuses MP4, PlaybackInfo returns `ErrorCode=NoCompatibleStream`: check what the web and Android TV display. Also check that the registration of `MvcOptions` from the plugin is indeed taken into account.
8. **Search**:
   - `/Items?searchTerm=linux&mediaTypes=Video&recursive=true` and `/Search/Hints?searchTerm=linux` return Odysee items in the Videos row of the web client and Android TV;
   - the items are playable;
   - a single materialization for parallel requests;
   - the "Odysee search" folder does not appear in the channel;
   - the folder and the items survive scheduled tasks (cleanup, channel refresh);
   - observe the parent switch with Tendances;
   - a user without access to the channel gets no Odysee result.
9. **Codec change** after a first listing: the stored sources are rewritten (`channelmediasourceinfos.json`) at the next browse.
10. **Protected claims**: `/Odysee/Play/<claim c:members-only>` and `/Odysee/Play/<claim c:purchase>` return 403, **without any request to `odysee.com/$/rss`** (network capture). Never test a `fee > 0` claim outside this check.
11. **Rate limit**: play 3 different videos in under 2 min and observe any 429s from `player.odycdn.com` (`download=true`, limit of 2 claims, api-inventory §4.2).

## 6. Known risks and blockers

1. **`:ro` mount and `SaveManifest`.**
   - `PluginManager.CreatePluginInstance` (L633-653) rewrites `meta.json` if `manifest.Version == instance.Version.ToString()`. The condition, without `!`, seems inverted.
   - It also rewrites it if the Id differs. Without `meta.json`, the Id is MD5(name), so it always differs.
   - `SaveManifest` only catches `ArgumentException` (L372-385). An `IOException` on a read-only mount propagates, sets the plugin to `Malfunctioned`, and `ChangePluginState` retries a write.
   - **Workaround applied**: `meta.json` carries `version "0.0.1"`, different from `"0.0.1.0"` (assembly version), with the same Id and `status "Active"`. No write is then attempted. To be verified in scenario 1; otherwise, mount the folder read-write.
2. **Web direct play and `rss_exp`**: the browser may reuse the CDN URL obtained after the redirect for the following Range requests, hence a 403 after about 10 min. The stable endpoint would then only protect the `static=true` relay. Decisive outcome of scenario 3.
3. **HMAC secret readable by administrators**: `PlayTokenSecret` is in the plugin configuration, exposed by `GET /Plugins/{id}/Configuration` to any administrator or administrator API key. Low risk (an administrator already controls the server), but contrary to "never expose a token". Phase 1: move it under `DataPath/odysee/`, file with 600 permissions.
4. All the runtime behaviors of §5.
5. The codec is unknown (§3.7).
6. The Odysee APIs are undocumented (lighthouse, RSS); the RSS path depends on Odysee.
7. Jellyfin's synchronous navigation: Odysee latency (up to 15 s per request, 2 in parallel) blocks the display.
