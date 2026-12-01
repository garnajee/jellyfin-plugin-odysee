# ADR-005 — Cache, thumbnails and SSRF protection (fix E1)

Amended on 2026-11-20 (security review)

Amended on 2026-11-22 (L0 results)

- Status: **proposed** (phase 2, 2026-11-20), amended by the phase 2 security review (RS-M3, RS-M8, RS-F1, RS-F2,
  RS-F3; `RS-` prefix to tell it apart from the phase 0 audit), then by the L0.5 result of batch L0
  (`docs/phase3/l0-results.md`)
- Author: Jellyfin architect
- References: phase 0 audit **E1** (blocking outside the test environment), F11; MASTERPROMPT §9, §11;
  `api-inventory.md` §1 no. 24.

Conventions: `File.cs Lx` = jellyfin v12.4 (`83d0d0e`).

## Context

### How Jellyfin handles a remote thumbnail (read in the code)

1. **At listing time.** `ChannelItemInfo.ImageUrl` becomes the path of the primary image (`ChannelManager.cs`
   L1133-1137, `SetImagePath`).
   - The item is then created or updated. The update goes through `RunMetadataSavers`, then
     `UpdateImagesAsync` (`LibraryManager.cs` L2795-2803, L2556-2600).
   - Any non-local image is considered "to be refreshed" (`ImageNeedsRefresh`, L2532-2553) and is **copied**
     by `ConvertImageToLocal` (L2584, L3751-3800).
2. **At display time.** `ImageController` also calls `ConvertImageToLocal` for any non-local image
   (`ImageController.cs` L1894-1897).
3. **`ConvertImageToLocal`** splits the path on `|` (`LibraryManager.cs` L3753) and downloads each URL with
   `ProviderManager.SaveImage` (`ProviderManager.cs` L190-215).
   - The client used is `NamedClient.Default`, with no address validation whatsoever, and `AllowAutoRedirect` at its
     default, therefore true (`Jellyfin.Server/Startup.cs` L88-108).
   - **Hence E1**: an Odysee publisher can set a thumbnail URL that points, directly or through a redirect, to
     the local network (DSM interface, router…). The NAS then performs this GET at listing time, even before anything is displayed.
4. **Permanent copy.** The image is saved in the item's internal metadata folder (`ImageSaver.cs`
   L562, `GetInternalMetadataPath`). This folder is deleted **only with the item** (`LibraryManager.cs` L557-579).
   - Resized thumbnails go to `ImageCachePath` (`CachePath/images`, `IApplicationPaths.cs` L38).
   - `DeleteCacheFileTask` deletes files in `CachePath` older than 30 days (`DeleteCacheFileTask.cs`
     L83-87).
5. **Image providers.**
   - `IImageProvider`, including `IDynamicImageProvider` (`MediaBrowser.Controller/Providers/IDynamicImageProvider.cs`
     L11-28), is discovered by `GetExports` (`ApplicationHost.cs` L738).
   - The refresh queued when a channel item is created (`ChannelManager.cs` L1188-1191) calls the
     providers, but **for a channel item**, a provider is active only if
     `!item.EnableMediaSourceDisplay` (`BaseItemManager.cs` L58-62, and L37 for metadata).
   - `EnableMediaSourceDisplay` is false only if the channel implements `IDisableMediaSourceDisplay`
     (`ChannelManager.cs` L100, `BaseItem.cs` L491-497).
   - The dynamic provider must therefore be accompanied by `IDisableMediaSourceDisplay` on the channel.
   - **VERIFIED (L0.5, 2026-11-22)** on a prototype: with `IDisableMediaSourceDisplay`, the dynamic provider is
     called for each of the 20 new items during the creation refresh; after 25 s, 20 items out of 20
     have `ImageTags.Primary`; `EnableMediaSourceDisplay=false` in the DTOs.
6. **Paths**: `IApplicationPaths.CachePath` (L74) and `DataPath` (L32) are resolved at runtime. They must
   never be assumed (§9.2: the LinuxServer image places paths according to its configuration). VERIFIED example
   (L0.8, 2026-11-22): `DataPath` is `/config/data/data` in the LinuxServer image, not `/config/data`
   (ADR-004, Context).

### Consequence for the "15 min thumbnails" requirement

Jellyfin **keeps its own copy** of any displayed image, as long as the item exists. This behavior cannot be
disabled by a plugin (`ImageController.cs` L1894-1897 copies any non-local image). The 15 min duration can
therefore only apply to the **plugin's cache**. Jellyfin's copy is **bounded by the lifetime of the items**
(purges of ADR-002). The requirement is **partial** and must be documented as such.

## Decision

### 1. No external thumbnail URL is handed to Jellyfin anymore

- `ChannelItemInfo.ImageUrl` **always stays empty**. Jellyfin therefore never downloads a URL supplied by an
  Odysee publisher itself. **E1 is fixed at the source.**
- The rule applies to **all** produced fields, not only `ImageUrl`: `People[].ImageUrl` would also go through
  `ConvertImageToLocal` (ADR-002 §6 bis, RS-F1).
- **Main route**: `OdyseeImageProvider : IDynamicImageProvider`. **Confirmed: VERIFIED (L0.5, 2026-11-22)** on a
  prototype (provider called, image displayed, no third-party provider, no ffprobe).
  - `Supports(item)`: item of the Odysee channel (`ChannelId`) whose `ProviderIds["Odysee"]` is a valid `claim_id` and
    whose `ExternalId` equals the HMAC of that claim under the identity key (ADR-002 §1 b, RS-M3).
  - `GetSupportedImages`: `Primary`.
  - `GetImage`: fetches the claim's thumbnail URL (claims memory cache, otherwise `claim_search claim_ids`,
    with no stream call), then downloads it **through the safe fetcher (§2)**, and returns
    `DynamicImageResponse { HasImage, Stream, Format }`.
  - The channel implements `IDisableMediaSourceDisplay`, to enable the providers (fact 5). Side effect:
    `EnableMediaSourceDisplay=false` in the DTOs, so the Web client hides the source's technical information
    block. This is acceptable.
  - Possible side effect: remote *metadata* providers (L37) also become active for these
    `Video` items. **No effect observed: VERIFIED (L0.5, 2026-11-22)**. Providers run for 20 new
    items: `TrickplayProvider`, `ProbeProvider` and the plugin's provider only; no log line from
    TMDb, OMDb, MusicBrainz or AudioDB, although these plugins are active; no `FFmpeg.*.log` file or `ffprobe`
    process (ADR-003 §2).
  - Jellyfin keeps its permanent copy under `…/metadata/channels/<channel>/<item>/poster.jpg` and serves it as
    `image/jpeg` (`GET /Items/{id}/Images/Primary` → 200, L0.5).
- **Fallback route (abandoned, L0.5)**: it was only planned in case the refresh did not call the
  provider, which L0.5 disproved. The loopback image endpoint is **not implemented**. Description kept for
  the record: `ImageUrl` pointed to a plugin endpoint, `http://<loopback address>/Odysee/Image/{claimId}` (address
  computed as in ADR-003 §4).
  - Jellyfin makes its GET there, and the endpoint applies the safe fetcher.
  - Endpoint protections:
    - local connection and absence of forwarding headers (same rules as ADR-003 §3b, without a marker, because
      `SaveImage` does not send chosen headers);
    - claim present in the database as an Odysee item;
    - limit of 60 requests per minute;
    - 404 response with no detail on refusal.
  - Low residual risk: a local caller can have the thumbnail of a claim fetched, with the same safe
    fetcher.
- **Size**: the thumbnail is requested **resized** from Odysee's resizer,
  `https://thumbnails.odycdn.com/optimize/s:<W>:<H>/quality:85/plain/<url>` (`api-inventory.md` no. 24: observed in the
  frontend). **VERIFIED live (L0.5, 2026-11-22)**: `s:390:220/quality:85` → 200 `image/webp`, 6 to 54 KiB, for
  thumbnails hosted on `thumbs.odycdn.com` and `thumbnails.lbry.com`; the prototype's provider only went
  through it (no publisher URL called by the server). Partial answer to Q6: the possible redirect host and
  the behavior on a hostile URL (private address, nonexistent host) are **not tested**; the safe fetcher
  (§2) therefore also applies to the resizer's responses.
  - Effects: fewer bytes in Jellyfin's permanent copies; the NAS only talks to a known Odysee host; it is
    Odysee that fetches the arbitrary URL.
  - **No direct fallback by default (RS-F2)**: if the resizer fails, no image (the item stays without a
    thumbnail, retried at the next refresh). Downloading the publisher's URL directly would reveal the household's
    public IP address and viewing activity to an arbitrary host chosen by the publisher. Administrator option
    "Autoriser le téléchargement direct des miniatures" (Allow direct thumbnail download) (disabled by default, with this
    warning); if enabled, the download **always** goes through the safe fetcher.

### 2. Anti-SSRF image fetcher (`SafeImageFetcher`)

| Rule | Detail |
|---|---|
| Scheme | `https` only |
| Port | 443 (default port) only |
| URL shape | Absolute, length ≤ 2,048; no credentials (`user:pass@`); no `\|` character or control character; **literal IP refused** in the host |
| DNS resolution then connection | The plugin's `SocketsHttpHandler.ConnectCallback`: `Dns.GetHostAddressesAsync`, filtering of **each** address, then socket connection **to the validated address** (no second resolution, hence no DNS rebinding between check and connection) |
| Refused addresses, IPv4 | `0.0.0.0/8`, `10/8`, `100.64/10`, `127/8`, `169.254/16`, `172.16/12`, `192.0.0/24`, `192.0.2/24`, `192.88.99/24`, `192.168/16`, `198.18/15`, `198.51.100/24`, `203.0.113/24`, `224/4`, `240/4`, `255.255.255.255`, and (RS-F3) `192.31.196.0/24` (AS112), `192.52.193.0/24` (AMT), `192.175.48.0/24` (AS112, direct delegation) |
| IPv6 addresses: **allowlist (RS-F3)** | Only the global unicast space `2000::/3` is accepted (everything else is refused: `::`, `::1`, `::/96`, `fc00::/7`, `fe80::/10`, `fec0::/10`, `ff00::/8`, `64:ff9b::/96`, `64:ff9b:1::/48`…). Within `2000::/3`, the following are refused: `2001::/32` (Teredo), `2001:2::/48` (benchmarking), `2001:10::/28` and `2001:20::/28` (ORCHID), `2001:db8::/32` and `3fff::/20` (documentation), `2002::/16` (6to4). `5f00::/16` (SRv6), outside `2000::/3`, is refused de facto and appears in the test table |
| Household public IP | A name resolved to the **household's public IP** passes the "public address" check and can reach, through NAT hairpinning, the services exposed by the router (DSM interface, port forwards). Documented; optional administrator setting "additional addresses to refuse" (public IP or ISP ranges) |
| Mapped IPv4 | `::ffff:a.b.c.d` is reduced to IPv4, then checked against the IPv4 list |
| Proxy | `UseProxy = false`: an environment proxy would resolve the name itself and bypass the check |
| Redirects | `AllowAutoRedirect = false`. At most 2 redirects followed **manually**, each revalidated by all the rules above |
| Response | Status 200; `Content-Type` among `image/jpeg`, `image/png`, `image/webp`, `image/gif`; **binary signature verified** (`FF D8 FF`, `89 50 4E 47`, `RIFF....WEBP`, `GIF8`); SVG refused |
| **Dimensions (RS-M8)** | Read from the header, without decoding the image: PNG `IHDR`, JPEG first `SOFn` marker, WebP `VP8 `/`VP8L`/`VP8X`, GIF logical screen descriptor and the descriptor of each frame. Refused if width or height > **4096**, if width × height > **16 Mpx** (16 × 1024 × 1024 = 16,777,216 pixels, i.e. exactly 4096 × 4096), or if the dimensions are unreadable. **GIF bounded**: each frame of the GIF respects the same limits, and at most 100 frames (walking the blocks in the 5 MiB buffer). Reason: an "image bomb" (30000 × 30000 PNG compressed to a few KB) would be decoded by Jellyfin's image encoder, which does not enforce this bound |
| Size and duration | `Content-Length` ≤ 5 MiB **and** stream reading interrupted beyond 5 MiB; total timeout of 10 s; automatic decompression disabled |
| Miscellaneous | No cookies (`UseCookies = false`), no authentication, plugin User-Agent; concurrency of 4 downloads |
| Log | Refusals at Debug level, with the host and the reason, without the full URL; counter `image_fetch_refused_total` |

The prototype only checked `https` (`ClaimMapper.IsHttpsUrl`). It is replaced.

### 3. Plugin disk cache

| Aspect | Decision |
|---|---|
| Location | `Path.Combine(IApplicationPaths.CachePath, "odysee")`, resolved at runtime. Subfolders: `images/`, `codecs/` (ADR-003 §5) |
| Content | Thumbnails (bytes and metadata: type, date, size) and codec probe results. **Never video, never stream bytes, never a signed URL, never authentication data** |
| Limit | Administrator setting from 50 to 500 MB, **strict cap of 500 MB** (refused beyond, both controller side and configuration loading side). Proposed default: **200 MB** |
| Accounting | In-memory index `key → (size, last access, expiration)`, rebuilt at startup by walking the folder. Total protected by a single lock |
| Eviction | Before any write: removal of expired entries, then **LRU** until `total + new ≤ limit`. A file larger than one tenth of the limit is not cached (served without being kept) |
| Expiration | Thumbnails: **15 min** by default (administrator setting from 1 to 60 min, MASTERPROMPT §10). Codecs: no expiration, LRU only |
| Atomic write | Write to `<final>.<guid>.tmp` in the same folder, flush to disk, then `File.Move(tmp, final, overwrite: true)` (atomic rename on the same file system) |
| Incomplete files | All `*.tmp` are deleted at startup; those older than 10 min, at each sweep |
| Concurrency | Per-key lock (a single fetch for several simultaneous requests); readers with `FileShare.Read \| FileShare.Delete`; a file that has disappeared, deleted by eviction or by Jellyfin's `DeleteCacheFileTask`, is treated as a cache miss |
| Sweep | Every 5 min (background service or `IScheduledTask`, ADR-001 §3): expiration, `*.tmp`, recomputation of the actual size if the gap exceeds 1% |
| Manual cleanup | Administrator action "Vider le cache" (Clear the cache) (ADR-006): empties `CachePath/odysee` and the plugin's memory caches. Does not touch Jellyfin's image copies (documented) |

### 4. Plugin memory cache (F11)

- `MemoryCache` instance **specific to the plugin**, with `SizeLimit`. The host's shared cache is no longer used.
- Each entry declares an approximate size in bytes; cap of 16 MiB.

| Data | Duration |
|---|---|
| Hydrated claims (public metadata) | 5 min; 60 s for the read-time guard, ADR-003 §9 |
| Lighthouse and `claim_search` responses by term | 5 min |
| Signed URLs | `min(5 min, rss_exp − 90 s)`, **memory only** |
| Relay tickets (ADR-003 §3a) | 10 s, bounded store (4 per claim, 64 in total) |
| Fingerprint → search term | 1 h, ADR-002 §7 |

- Authentication data (phase 5) **never** goes through these caches: it stays in the secret store
  (ADR-004), read on demand.

### 5. Jellyfin image copies: bounded, documented

- They live as long as the item exists, then are deleted with it. Odysee items are bounded by ADR-002:
  - 2 folders × 20 items;
  - at most 2,000 retained items;
  - at most 50 search folders × 20 items.
- With thumbnails resized to 390 × 220 (6 to 54 KiB as WebP at the resizer's output, L0.5; size of
  Jellyfin's JPEG copy not measured, estimate of about 30 KiB **NOT VERIFIED**), the worst case is about
  90 MB **outside** the plugin's budget. This figure is exposed in the statistics (number of Odysee items
  in the database) and in the documentation.

## Alternatives ruled out

| Alternative | Reason for rejection |
|---|---|
| Keep the Odysee `ImageUrl` (prototype) | E1: unvalidated GET from the NAS to a URL chosen by a publisher, with redirects followed |
| Validate the URL at mapping time then hand it to Jellyfin | DNS resolution and redirects happen later, in Jellyfin's client (DNS rebinding, redirect to the local network) |
| `ImageUrl` = local path of the plugin's cache | Jellyfin then reads our file; when it expires (15 min), the image breaks ("not found", `LibraryManager.cs` L2603-2611) |
| No thumbnails | Strongly degrades native integration (§5.1 asks for the thumbnail) |
| Strict allowlist of image hosts | Publishers use varied hosts; Odysee's resizer plays this role, and the IP check covers the fallback |
| Delete Jellyfin's copies after 15 min | It would require touching the items' images through unplanned routes; the image would disappear from the clients |

## Consequences

- **E1 fixed** without depending on Jellyfin's network behavior. The fix is verifiable by unit tests
  (IP policy) and in a container (trap server on the Docker network).
- Thumbnails may appear with a slight delay on first listing (queued refresh).
- "15 min thumbnails" requirement: **partial** (true for the plugin's cache; Jellyfin's copy bounded by the life
  of the items). "500 MB max" requirement: **deliverable** for the plugin's cache.
- Odysee's resizer becomes one more dependency, undocumented, behind `IOdyseeThumbnailUrlBuilder`
  (replaceable).

## Verification

| # | Check | Type | Owner |
|---|---|---|---|
| V1 | IP policy: case table (each refused range, `::ffff:10.0.0.1`, `64:ff9b::a00:1`, public IP accepted) | Unit | security expert |
| V2 | Fetcher: redirect to `http://`, to `https://10.0.0.1`, to a name resolved to `127.0.0.1` → refused; 6 MiB response → cut off; `text/html` → refused; forged PNG signature → refused | Unit (injectable `ConnectCallback` and DNS) | security expert |
| V2 bis | RS-M8: 30000 × 30000 PNG of a few KB, 5000 × 3000 JPEG, 8192 × 8192 `VP8X` WebP, GIF of 101 frames or with an oversized inner frame, truncated header → refused; 4096 × 4096 and 3840 × 2160 → accepted; 4097 × 1 → refused | Unit | security expert |
| V2 ter | RS-F3: IPv6 table (each refused range of `2000::/3`, `5f00::1`, `3fff::1`, `2001:2::1`, global address accepted) and new IPv4 ranges | Unit | security expert |
| V2 quater | RS-F2: resizer failing → no image and **no** request to the origin host (option disabled) | Unit | backend |
| V3 | **E1 end to end**: fictitious claim whose thumbnail points to a trap server on the Docker network → **no** request received by the trap | Container | security expert, orchestrator |
| V4 | `ImageUrl` always empty in the produced `ChannelItemInfo` | Unit | backend |
| V5 | Dynamic provider called for a channel item with `IDisableMediaSourceDisplay`; image displayed; no third-party metadata provider invoked. VERIFIED (L0.5, 2026-11-22) on a prototype: 20/20 images, no third-party provider, no ffprobe; to be replayed on the batch L6 code | Container (L0) | orchestrator |
| V6 | Disk cache: atomic write (abrupt stop in the middle of a write → no corrupted final file), `*.tmp` cleaned up, cap never exceeded under 8 parallel writes, correct LRU, expiration at 15 min (`FakeTimeProvider`) | Unit + integration (temporary file system) | cache expert |
| V7 | Configuration at 600 MB → refused or brought down to 500 | Unit | backend |
| V8 | No cache file contains `rss_sig`, `hash77` or a token (grep) | Container | security expert |
| V9 | Odysee resizer: real response, type, size; redirect host; hostile URL. **Partial (L0.5, 2026-11-22)**: 200 `image/webp`, 6 to 54 KiB; redirect and hostile URL not tested | One-off live test | Odysee expert |
