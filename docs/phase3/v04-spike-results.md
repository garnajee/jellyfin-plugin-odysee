# v0.4 spike: can channels found by a search appear in the Jellyfin search?

Date: 2026-11-26 (18:20-18:22, Europe/Paris). Branch `feat/v0.4-folders`, base `e6f9504` (v0.3.0).
Environment: `docker/test` (Jellyfin 12.4.0, image `12.4ubu2604-ls60`, arm64), users alice and bob.

## Question

Jellyfin Web 12.4 never shows `Folder` items in its search (v0.2 spike S5, `docs/phase3/v02-spike-results.md`):
the Web search asks for `IncludeItemTypes=Movie,Series,Episode,…` and `/Search/Hints` excludes `Folder`
(`SearchManager.cs` L392, v12.4). The plugin's channel folders are `ChannelFolderType.Container`, so they become
`Folder` entities. For `ody-chan:`, we wanted to know whether the found channels could be created as `Series`
(`ChannelFolderType.Series`, `ChannelManager.GetChannelItemEntityAsync` L988-996, v12.4) and returned by the search.

Checks:

- (a) a `Series` channel item is returned by `/Search/Hints` and `/Items?searchTerm=` for alice;
- (b) opening it lists the channel's videos;
- (c) the heart works and feeds "Subscriptions";
- (d) no external metadata provider is called (TMDb and OMDb are installed and enabled on the test server), and
  nothing leaks between alice and bob;
- (e) the creator's name is not sent to a third party.

## Method

- Throwaway build (never committed). `CreatorFolders.ListFound` returned `ChannelFolderType.Series` instead of
  `Container`, with the same external Id. The DLL was copied over v0.3.0, then the container was restarted.
- Before anything was created, `api.themoviedb.org`, `image.tmdb.org`, `www.omdbapi.com`, `omdbapi.com`,
  `musicbrainz.org` and `api.thetvdb.com` were pointed to `0.0.0.0` in the container's `/etc/hosts`. Any lookup
  attempt fails locally and is visible in the log, but no name leaves the machine.
- `System.Net.Http.HttpClient` logging was raised to `Information` (outgoing request lines); `MediaBrowser.Providers`
  was already at `Debug`.
- alice ran one `ody: linux` search (2 lighthouse calls and their hydration), then listed Search > Found channels:
  10 channels, all created as `Series` (for example `Linux Community`, Id `98ae6eb2…`).

## Results

| Check | Result | Evidence |
|---|---|---|
| (a) search | **Yes** | `/Search/Hints?searchTerm=Linux Community` (alice) and `/Items?Recursive=true&searchTerm=Linux Community&IncludeItemTypes=Movie,Series,Episode` both returned `{"Name":"Linux Community","Type":"Series"}`. This was the host's SQL name search, so no Odysee call |
| (b) open | **No** with the Web series page | `/Shows/98ae6eb2…/Seasons` → `TotalRecordCount 0`; `/Shows/98ae6eb2…/Episodes` → 200, 0 items. The Web detail page of a `Series` asks for seasons and episodes, and the channel's videos are plain `Video` children, so the page is empty. (Listing through `/Channels/{id}/Items?folderId=` still works, but no client opens a series that way) |
| (c) heart | Not tested | Pointless once (d) failed. From the code: the heart would land on an entity whose Jellyfin Id differs from the `Container` of "Channels" (see below) |
| (d) providers | **No: TMDb and OMDb were called** | Within 20 s of the listing, the log shows 30 × `SeriesMetadataService: Error in "TheMovieDb" for "<channel name>"` (`TmdbSeriesProvider.GetMetadata` → `TmdbClientManager.SearchSeriesAsync`), 30 × `Error in "The Open Movie Database"` (`OmdbItemProvider.GetSearchResultsInternal`), and `Sending HTTP request "GET" "https://www.omdbapi.com/?*"` lines. All failed with `Connection refused` because of the `/etc/hosts` block. bob: `/Items/98ae6eb2…` → **404**, `/Search/Hints?searchTerm=Linux Community` → 0 results (no cross-user leak) |
| (e) third party | **No** | Same lines: the lookups were keyed on the channel name (`Error in … for "Linux Community"`). Without the local block, the creator names would have been sent to TMDb and OMDb |

Cleanup: the patch was reverted with `git checkout`, the v0.3.0 DLL was restored from `.work/Odysee_0.3.0.0.bak`, and
the container was restarted (this also reset `/etc/hosts`). The next listing of "Found channels" (empty after the
restart) deleted the 10 `Series` entities: `/Items/98ae6eb2…` → 404.

## Why, in the source (Jellyfin tag v12.4, local checkout `83d0d0e`)

- `MediaBrowser.Controller/BaseItemManager/BaseItemManager.cs` L34-38: for any channel item,
  `IsMetadataFetcherEnabled` returns `!baseItem.EnableMediaSourceDisplay`.
- `src/Jellyfin.LiveTv/Channels/ChannelManager.cs` L100-106: `EnableMediaSourceDisplay` is false when the channel
  implements `IDisableMediaSourceDisplay`. The plugin needs this interface for its dynamic image provider (ADR-005 §1).
  So **every remote metadata provider is enabled** for the plugin's channel items.
- `Video` and `Folder` have no remote metadata provider, so v0.1-v0.3 never triggered one. `Series` has TMDb and OMDb
  (and TVDb when installed).
- `ChannelManager.GetChannelItemEntityAsync` L1187-1190 queues a metadata refresh for every new or changed item, and
  `ChannelItemInfo` cannot lock an item (`IsLocked`).
- `Emby.Server.Implementations/Library/LibraryManager.cs` L792-818: `GetNewItemId(key, type)` hashes
  `type.FullName + key`. The same external Id emitted as `Series` gets a different Jellyfin Id than as `Container`.
  Moving "Channels"/"Subscriptions" to `Series` would therefore change every existing Id and lose existing hearts.

## Decision: fallback

- `Series` is **not** used anywhere. Channel folders stay `Container` (Ids unchanged).
- `ody-chan: <text>` searches channels only (lighthouse `claimType=channel`, `nsfw=false`, hydration,
  `ClaimAccessGuard.IsListableChannel`). The global search returns **nothing** for it. The channels found appear under
  Odysee > Search > Found channels (existing folder), where a heart adds them to "Subscriptions" (existing path,
  `CreatorFavoritesWatcher` → `CreatorFolders.OnFavoriteSaved`).
- `ody: <text>` is unchanged: it returns videos to the global search, and its channels also go to "Found channels".
- The limitation is documented in the README ("Folders" section).

To revisit only if a future Jellyfin version lets a channel item opt out of remote metadata without giving up
`IDisableMediaSourceDisplay`, or if Jellyfin Web starts showing `Folder` results.
