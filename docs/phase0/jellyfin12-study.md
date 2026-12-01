# Phase 0: feasibility study on the Jellyfin 12 side

- Date: 2026-11-19
- Roles: Jellyfin architect and Jellyfin 12 server API expert
- Target: Jellyfin **v12.4**, released 2026-10-26, branch `release-12.z`, .NET 10

## Sources

All sources were read read-only from a local clone.

| Repository | Reference | Commit |
|---|---|---|
| `jellyfin/jellyfin` | tag `v12.4` | `83d0d0e7f76e23e2e085c8ff67d28b772d35967d` (2026-10-26) |
| `jellyfin/jellyfin` | tag `v10.11.11` | to compare with 10.11 |
| `jellyfin/jellyfin-web` | tag `v12.4` | `0a580ce` |
| `jellyfin/jellyfin-androidtv` | tag `v0.20.0` (latest version, 2026-11-10) | `45c5292` |
| `jellyfin/jellyfin-plugin-template` | `master` | `c93225a` |
| `jellyfin/jellyfin-plugin-opensubtitles` | `master` | `60d2c74` |
| `jellyfin/jellyfin-plugin-kodisyncqueue` | `master` | `a1cdd8d` |
| `jellyfin/jellyfin-plugin-transcodekiller` | `master` | `3a5a503` |

Other sources:

- GitHub release notes "12.0" (`gh release view v12.0 -R jellyfin/jellyfin`);
- NuGet API `api.nuget.org/v3-flatcontainer/...`.

Unless stated otherwise, `Xxx/...` paths refer to the `jellyfin/jellyfin` repository at tag `v12.4`. The prefixes `web:`, `atv:` and `template:` refer respectively to jellyfin-web v12.4, jellyfin-androidtv v0.20.0 and the template.

Writing conventions:

- "**NOT VERIFIED**": the claim was confirmed neither by the code read nor by a real test.
- "**Deduced from the code**": reading the code supports the claim, but no runtime test was done.
- **No runtime test was performed in this phase**: no build, no container.

---

## Decision summary

1. **`ISearchableChannel` no longer exists.** The interface was removed in 10.9. Even in 10.8, it was only used to set a `CanSearch` flag. It was never called to perform a search (see §3).
2. **New in 12.0: `ISearchProvider` and `ISearchManager`.** A plugin can now take part in the global search (`/Items?searchTerm=` and `/Search/Hints`). Two strong constraints apply:
   - the provider only returns **GUIDs of items already present in the DB**;
   - an `IExternalSearchProvider` that returns results **replaces** the local search.

   The candidate approach is therefore an `IInternalSearchProvider`, combined with **on-the-fly materialization** of channel items in the DB. This materialization is not verified and must be prototyped in phase 1.
3. **Impossible to forbid transcoding through `MediaSourceInfo`.** `SupportsTranscoding` and `SupportsDirectStream` are rewritten from the user's permissions as soon as a user is known. HLS streams (`hls`, `applehttp`, `dash`) are **never** eligible for direct play in 12.x. Only **progressive MP4** sources are therefore viable without transcoding. Three levers remain:
   - the user policy;
   - an HTTP filter on the plugin side (NOT VERIFIED);
   - stopping the transcode after it starts (TranscodeKiller model), which violates "never".
4. **No plugin page is visible to a non-administrator** in jellyfin-web 12.4. Android TV displays no plugin page. The only universal input field is the global search.
5. **Recommendation: hybrid "channel + internal search provider"**, without a `.strm` library (see §10).

---

## 1. Project, TFM, NuGet, ABI, plugin model

### 1.1 Server v12.4

- `global.json`: SDK `10.0.0`, `rollForward: latestMinor`.
- `MediaBrowser.Controller/MediaBrowser.Controller.csproj`:
  - `<TargetFramework>net10.0</TargetFramework>`;
  - `<PackageId>Jellyfin.Controller</PackageId>`;
  - `<VersionPrefix>12.4.0</VersionPrefix>`.
- `SharedVersion.cs`: `AssemblyVersion("12.4.0")`.
- `Directory.Packages.props`: `Microsoft.AspNetCore.Authorization` and `Microsoft.Extensions.DependencyInjection` at `10.0.14`.

### 1.2 Published NuGet packages (verified on api.nuget.org on 2026-11-19)

- `Jellyfin.Controller`: published 12.x versions: `12.0.0-rc1` to `rc7`, `12.0.0`, `12.1.0`, `12.2.0`, `12.3.0`, **`12.4.0`**. 12.4.0 was published on 2026-10-26.
- `Jellyfin.Model`, `Jellyfin.Common`, `Jellyfin.Extensions`, `Jellyfin.Database.Implementations`: same series, up to `12.4.0`.
- Nuspec of `jellyfin.controller/12.4.0`:
  - `net10.0` group;
  - depends on `Jellyfin.Naming`, `Jellyfin.Common`, `Jellyfin.Model` and `Jellyfin.MediaEncoding.Keyframes` at 12.4.0;
  - depends on `Microsoft.Extensions.Configuration.Binder` at 10.0.14.
- **`Jellyfin.Api` is not published on NuGet** (HTTP 404). The `ClaimsPrincipalExtensions` and `InternalClaimTypes` helpers therefore cannot be referenced (see §7).

### 1.3 `targetAbi`

- `Emby.Server.Implementations/Plugins/PluginManager.cs` (approx. L745-755): `new LocalPlugin(dir, _appVersion >= targetAbi, manifest)`.
- The server checks **a lower bound only**. There is no upper bound.
- A 10.11 plugin would therefore be loaded, then fail at type loading: `TypeLoadException` → `Malfunctioned` (`ApplicationHost.GetTypes`, `CreateInstanceSafe`).
- The 12.0 notes, "Platform" section, state: "The server now targets .NET 10. Plugins have to be retargeted and rebuilt".
- Official plugins compatible with 12 (reading the `build.yaml` files via `gh api`, 2026-11-19):

  | Plugin | `targetAbi` | `framework` |
  |---|---|---|
  | opensubtitles | `12.0.0.0` | `net10.0` |
  | kodisyncqueue | `12.0.0.0` | `net10.0` |
  | tvheadend | `12.0.0.0` | `net10.0` |
  | fanart | `12.0.0.0` | `net10.0` |
  | anidb | `12.0.0.0` | `net10.0` |
  | playbackreporting | `12.0.0.0` | `net10.0` |
  | transcodekiller | `12.0.0.0` | `net10.0` |
  | trakt | `12.1.0.0` | `net10.0` |
  | reports | `12.2.0.0` | `net10.0` |

- **Recommendation:**
  - `targetAbi: "12.4.0.0"`;
  - `framework: "net10.0"`;
  - `Jellyfin.Controller` and `Jellyfin.Model` **pinned at `12.4.0`** with `<ExcludeAssets>runtime</ExcludeAssets>`.

  The APIs used (`ISearchProvider`, channels) are identical from v12.0 to v12.4 (same blob SHA for `ISearchProvider.cs` and `IExternalSearchProvider.cs`). A `targetAbi 12.0.0.0` is therefore possible, but it was not tested.

### 1.4 Official template `jellyfin-plugin-template`

- **The template is not up to date for version 12.**
  - `template:build.yaml` contains `targetAbi: "10.11.0.0"` and `framework: "net9.0"`.
  - The csproj is `net9.0`, with `Jellyfin.Controller`/`Jellyfin.Model` `10.11.5` and `ExcludeAssets=runtime`.
- The Renovate PR #104 "Update Jellyfin to v12" is open (branch `renovate/major-jellyfin-12.4.0`). It changes **only** the package versions: neither the TFM nor `targetAbi`.
- **Do not copy the template as is.**
- Recommended current project model, from `jellyfin-plugin-opensubtitles` and `jellyfin-plugin-transcodekiller`:
  - `net10.0`, `Nullable` and `TreatWarningsAsErrors` enabled, `AnalysisMode=AllEnabledByDefault`;
  - StyleCop, SerilogAnalyzer and MultithreadingAnalyzer analyzers;
  - web pages as `EmbeddedResource`;
  - `Directory.Build.props` for the version.
- The official plugins use `Version="12.*-*"` (floating version). We prefer to pin `12.4.0` to get reproducible builds.
- `kodisyncqueue` adds `<FrameworkReference Include="Microsoft.AspNetCore.App" />`, required for ASP.NET controllers.

### 1.5 Plugin API changes between 10.11 and 12

Sources: 12.0 notes, "Plugin changes" and "New plugin APIs" sections, and `diff -r` between v10.11.11 and v12.4.

- `ISearchEngine`/`SearchEngine` are replaced by `ISearchManager`/`SearchManager` and `SqlSearchProvider`. **`ISearchProvider` is new** (see §3).
- `IUserManager.Users`/`UsersIds` become `GetUsers()`/`GetUsersIds()`. `RenameUser`, `ResetPassword` and `ChangePassword` now take an id.
- Some members of `IItemRepository` were moved to `IItemPersistenceService`, `IItemCountService` and `INextUpService`.
- The signature of `IDtoService.GetBaseItemDtos` changed.
- Removed:
  - `IAuthenticationProvider.HasPassword`;
  - `DtoExtensions.AddClientFields`;
  - `AlphanumericComparator`;
  - the `ISubtitleWriter`s;
  - `SubtitleOptions`.
- `IHasEmbeddedImage` is new. It is reserved for plugins built into the server; an external plugin keeps `imagePath` in `meta.json`.
- `LocalPlugin.RestartRequired` is new (`MediaBrowser.Common/Plugins/LocalPlugin.cs`).
- `MediaBrowser.Controller/Channels/*`: **no signature change** between v10.11.11 and v12.4. Only XML comments were added (verified by `diff -ru`).
- `MediaBrowser.Model/Dto/MediaSourceInfo.cs`: identical between v10.11.11 and v12.4.
- `StreamBuilder.cs` and `MediaInfoHelper.cs` changed (see §5, `ManifestContainers`).
- "Legacy" authorization is disabled by default (PR #15559). The `/emby` and `/mediabrowser` prefixes are removed.

---

## 2. Channels (`IChannel` and associated interfaces)

### 2.1 The interfaces still exist (`MediaBrowser.Controller/Channels/`, v12.4)

- `IChannel.cs`:
  - properties `Name`, `Description`, `DataVersion`, `HomePageUrl`, `ParentalRating`;
  - methods `GetChannelFeatures()`, `IsEnabledFor(string userId)`, `GetChannelImage(ImageType, CancellationToken)`, `GetSupportedChannelImages()`;
  - method `Task<ChannelItemResult> GetChannelItems(InternalChannelItemQuery, CancellationToken)`.
- `InternalChannelItemQuery.cs`: `FolderId` (string), **`Guid UserId`**, `StartIndex?`, `Limit?`, `SortBy?`, `SortDescending`.
  - **Warning:** `ChannelManager` only fills in `UserId`, `SortBy` (null), `SortDescending` (false) and `FolderId` (`src/Jellyfin.LiveTv/Channels/ChannelManager.cs`, approx. L866-874).
  - **`StartIndex` and `Limit` are never passed.** The channel must return the complete list of a folder, and pagination is then done in the DB.
- `ChannelItemInfo.cs`:
  - general fields: `Id` (becomes the `ExternalId`), `Name`, `Type`, `MediaType`, `ContentType`, `FolderType`, `ImageUrl`, `Overview`;
  - dates and duration: `RunTimeTicks`, `DateCreated`, `DateModified`, `PremiereDate`;
  - metadata: `People`, `Tags`, `Genres`, `Studios`, `ProviderIds`;
  - playback: **`MediaSources`**, `IsLiveStream`, `HomePageUrl`, `Etag`.
- `IRequiresMediaInfoCallback.cs`: `Task<IEnumerable<MediaSourceInfo>> GetChannelItemMediaInfo(string id, CancellationToken)`.
  - The `id` parameter is the `ExternalId`. **No user is passed.**
  - `ChannelManager.GetChannelItemMediaSourcesInternal` (approx. L404-416) caches the result in memory for **5 minutes per `ExternalId`, shared between all users**.
- `ISupportsLatestMedia.cs`: the `GetLatestMedia(...)` method is **never called**.
  - The only caller of the name is `UserLibraryController.GetLatestMedia`, unrelated.
  - `ChannelManager` only uses the interface as a flag (approx. L187, L588, L632).
  - `RefreshLatestChannelItems` simply walks the root and the subfolders.
- `ISupportsMediaProbe.cs`: marker interface. If present and the item has a path, the server does not save the provided `MediaSources` and probes the media (ffprobe) (approx. L1016, L1177-1184).
- `IHasCacheKey.cs`: `string? GetCacheKey(string? userId)`. The key is added to the cache file name (approx. L911-914), which makes it possible to separate lists per user.
- Other interfaces present: `ISupportsDelete`, `IHasFolderAttributes`, `IDisableMediaSourceDisplay`.
- **`ISearchableChannel` does not exist in v12.4.** `ChannelSearchInfo.cs` remains, with no usage at all (empty grep).

### 2.2 Registration

- `ChannelManager` receives `IEnumerable<IChannel>` through dependency injection in its constructor (`ChannelManager.cs` L81). It is registered by `src/Jellyfin.LiveTv/Extensions/LiveTvServiceCollectionExtensions.cs` L33.
- `IChannel` is **not** discovered by `GetExports<>` (`ApplicationHost.FindParts`, L720-749).
- The plugin must therefore register it in `IPluginServiceRegistrator.RegisterServices(IServiceCollection, IServerApplicationHost)` (`MediaBrowser.Controller/Plugins/IPluginServiceRegistrator.cs`): `services.AddSingleton<IChannel, OdyseeChannel>()`.

### 2.3 Persistence and identifiers

- **Channel items are persisted in the DB.** `GetChannelItemEntityAsync` (approx. L966-1197) calls `_libraryManager.CreateItem(item, parentFolder)` or `UpdateToRepositoryAsync`, with `ChannelId`, `ParentId` and `ExternalId = info.Id`.
- The `MediaSources` are saved in `<InternalMetadataPath>/.../channelmediasourceinfos.json` (`SaveMediaSources`, approx. L344-367).
  - Consequence: **a stream URL containing a token would be written to disk and shared between users.** No secret must ever be put there.
- **Id computation** (approx. L933-962, L604-609):
  - `Id = _libraryManager.GetNewItemId(info.Id + channel.Name + "16", typeof(T))`;
  - Channel Id = `GetNewItemId("Channel " + Name, typeof(Channel))`.

  Ids are stable as long as the following remain unchanged:
  - the Odysee `Id`;
  - the channel `Name`;
  - the chosen .NET type (`Video`, `Movie`, `Episode`... depending on `ContentType`).

  Renaming the channel or changing the `ContentType` changes **all** the Ids.
- **Purge:** at each refresh of a folder, the items of that parent that are absent from the new result are **deleted** (`deadIds`, approx. L741-768).
- **File cache:** 3 h (`CacheLength`, L97), stored in `CachePath/channels/<channelId>/<version>/<hash>.json`.
  - If the cache is fresh, the channel is not called and the result comes from the DB (`query` by parent).
  - Without `IHasCacheKey`, the cache is shared by all users.
- **Pitfalls:**
  - **Item present in two folders:** a single claim is a single row in the DB, with a single `ParentId`. Its parent flips at each listing (`forceUpdate` on `ParentId`). During the cache window, the item may disappear from the other folder.
  - **Per-user lists:** folders specific to a user (subscriptions, private playlists) must have a **user-specific `FolderId`** (for example `subs:<userId>`). Otherwise, one user's listing purges what another sees.
  - **Privacy:** materialized items are **visible to anyone who sees the channel** (via `/Items/{id}` and the SQL search, see §3). A user's private content must never be materialized.
- **Synchronous navigation:** `Folder.GetItemsInternal` and `Channel.GetItemsInternal` call `GetChannelItemsInternal(...).GetAwaiter().GetResult()` (`MediaBrowser.Controller/Entities/Folder.cs` L1106-1123, `Channel.cs`). Odysee latency therefore applies directly to navigation.
- **Visibility:**
  - `Channel.IsVisible(user)` checks `BlockedChannels`, `EnableAllChannels` and `EnabledChannels`.
  - `IChannel.IsEnabledFor(userId)` filters the list of channels (`GetChannelsInternalAsync`, approx. L221-238).

---

## 3. Global search (decisive question)

### 3.1 `ISearchableChannel`: dead code, then removed

- The interface is present in v10.8.13 (`gh api .../ISearchableChannel.cs?ref=v10.8.13`). Absent in v10.9.11, v10.10.7, v10.11.11 and v12.4 (HTTP 404 or empty grep).
- In v10.8.13, its only usage was `CanSearch = provider is ISearchableChannel` (`Emby.Server.Implementations/Channels/ChannelManager.cs` L590). The 10.8 `SearchEngine` did not query channels.
- **No path, in either 10.x or 12.x, queries a channel live during a search.**

### 3.2 Search paths in v12.4

- `Jellyfin.Api/Controllers/SearchController.cs` (`[Authorize]`, L30): `/Search/Hints` calls `_searchManager.GetSearchHintsAsync(...)` (L104).
- `Jellyfin.Api/Controllers/ItemsController.cs` L353-375: if `searchTerm` is provided, the controller calls `_searchManager.GetSearchResultsAsync(...)` with `Limit = limit*3`. Then:
  - the returned Ids become `ItemIds`, loaded from the DB by `folder.GetItems(query)`;
  - if no result is found, the controller falls back to `SearchTerm` in SQL (L447).
- `Emby.Server.Implementations/Library/Search/SearchManager.cs`:
  - `AddParts` sorts by `Priority` and separates `IExternalSearchProvider` and `IInternalSearchProvider` (L57-69).
  - `GetSearchResultsAsync` (L78-121) queries both families in parallel. **If the external providers return at least one result, only those results are returned** (L110-113). Internal results, including SQL, are only used when the external providers return nothing.
  - Internal providers: scores are merged (best score per Id, `CollectFromProvidersAsync` L266-297), then limited to `Limit ?? 100`.
  - External providers are filtered according to the user's rights (`FilterByUserAccessAsync`, L123-175). Internal providers must filter themselves, as `SqlSearchProvider.ApplyUserAccessFilter` does.
  - `GetSearchHintsAsync` (L178-264) reloads the items through `_libraryManager.GetItemList(new InternalItemsQuery(user){ ItemIds = ... })`.
  - Any provider exception is logged and ignored (L319-323).
- `SqlSearchProvider.cs`: `IInternalSearchProvider`, `Priority 100`, `CleanName`/`OriginalTitle`/`SortName` query on `BaseItems`. Scores: 100 (exact), 80, 75, 50.
- **Conclusion:** `/Search/Hints` and `/Items?searchTerm=` query **only the DB**, plus the registered providers. They never query a channel live.

### 3.3 Extension point: `ISearchProvider` (new in 12.0)

- The 12.0 notes confirm it: "Search providers, letting plugins extend or replace how search results are produced".
- `MediaBrowser.Controller/Library/ISearchProvider.cs`:
  - `string Name`, `MetadataPluginType Type`, `int Priority`;
  - `Task<IReadOnlyList<SearchResult>> SearchAsync(SearchProviderQuery, CancellationToken)`;
  - `bool CanSearch(SearchProviderQuery)`.
- `IExternalSearchProvider.cs`: `IAsyncEnumerable<SearchResult> SearchAsync(...)`. `IInternalSearchProvider.cs`: marker interface.
- `SearchResult.cs`: `(Guid ItemId, float Score)`. **Ids only.**
- `SearchProviderQuery.cs`: `SearchTerm`, `Guid? UserId`, `IncludeItemTypes`, `ExcludeItemTypes`, `MediaTypes`, `Limit`, `ParentId`.
- **Discovery:** `ApplicationHost.FindParts` L748 calls `Resolve<ISearchManager>().AddParts(GetExports<ISearchProvider>())`.
  - A concrete public class in the plugin assembly is enough.
  - It is instantiated by `ActivatorUtilities.CreateInstance(ServiceProvider, type)` (`CreateInstanceSafe`, L312-345). **Constructor injection works** for registered services.
- **Stability:** the blob of `ISearchProvider.cs` is identical from v12.0 to v12.4. The blob of `SearchManager.cs` only changed in v12.1: deduplication of alternate versions in `FilterByUserAccessAsync`, with no impact on the API.

### 3.4 Consequences for Odysee

- **Results must exist in the DB before being returned.** An Odysee provider must therefore, during `SearchAsync`:
  1. query Odysee;
  2. **materialize** the results as items in the DB;
  3. return their Ids.
- **Item creation:** `GetChannelItemEntityAsync` is `private`. The only public entry point is `IChannelManager.GetChannelItemsInternal(InternalItemsQuery, ...)`.
  - It takes the `FolderId` from `parentItem.ExternalId`, where `parentItem` is a folder **already in the DB**.
  - Lead to prototype (**NOT VERIFIED**):
    1. create via `ILibraryManager.CreateItem` a channel `Folder` (`ChannelId` = Odysee channel, `ExternalId = "search:<term hash>"`) under a "Searches" folder;
    2. call `GetChannelItemsInternal` with `ParentId` = this folder, which triggers our `GetChannelItems(FolderId="search:…")` and the persistence;
    3. return the Ids.
  - Pitfall: the `deadIds` purge of the parent folder would delete the search folders that the root does not list (see §2.3).
  - **No clean method was verified.**
- **Use `IInternalSearchProvider`, not `IExternalSearchProvider`.**
  - An external provider that returns results hides the user's entire local library in the search.
  - An internal provider is merged with SQL. Moderate scores (≤ 50) are needed so as not to override local matches.
  - Risk: if another plugin installs an external provider that returns results, the Odysee results disappear.
- **Access control:** for an internal provider, `SearchManager` does not filter, and the downstream query with `ItemIds` skips `TopParentIds` (`LibraryManager.AddUserToQuery`, L2090-2121). The provider must itself check `Channel.IsVisible(user)` and `IsEnabledFor`.
- **Request volume:**
  - Web: the search page waits for a 500 ms delay (`web:src/apps/legacy/routes/search.tsx` L22). It launches about 7 `/Items?searchTerm=` requests in parallel (`web:src/apps/legacy/features/search/api/*.ts`).
  - Android TV: one request per row type, about 15 types, `limit=25` (`atv:.../ui/search/SearchViewModel.kt` L24-37, `SearchRepository.kt`).
  - A **strict `CanSearch`** is therefore needed: only answer if `IncludeItemTypes` is empty or contains `Video`/`Movie`/`Episode`, or if `MediaTypes` contains `Video`. A **cache and deduplication per (user, term)** are also needed.
- **Row where items appear:** channel items of type `Video` (`ChannelMediaContentType.Clip`) appear in the "Videos" row.
  - Web: `useVideoSearch.ts` uses `mediaTypes=[Video]` and `excludeItemTypes=[Movie,Episode,TvChannel]`.
  - Android TV: same special case, `SearchRepository.kt` L44-49.
- **Bonus (deduced from the code):** channel items **already materialized** by an earlier navigation are already found by `SqlSearchProvider`.
  - Their `TopParentId` is the channel (`ItemPersistenceService.cs` L342 and `BaseItem.IsTopParent`, L774, `Channel` = top parent).
  - Channels are part of the user views when `IncludeExternalContent` is active (`UserViewManager.cs` L118-127).
- **Other extension point:** no other search extension point was found (grep `ISearch*`). `ISimilarItemsProvider` concerns recommendations, not search.

---

## 4. Native library alternative

- **`.strm`** (`MediaBrowser.Controller/Entities/BaseItem.cs` L1263-1274): if `IsShortcut` is true, the source takes `Path = ShortcutPath`, `IsRemote = true` and `Protocol = Http`. Local paths are rejected.
- **`MediaSourceManager.GetPlaybackMediaSources`** (`Emby.Server.Implementations/Library/MediaSourceManager.cs` L182-197): for **every** `.strm`, or if no video stream is known, a playback triggers `RefreshMetadata` with `EnableRemoteContentProbe = true`. It is a remote ffprobe at every playback.
- **Available extension points** (`ApplicationHost.FindParts` L731-745, via `GetExports`):
  - `IItemResolver`, `IResolverIgnoreRule`, `ILibraryPostScanTask`;
  - `IMetadataProvider`, `IImageProvider` (including `IRemoteImageProvider`), `IExternalId`, `IExternalUrlProvider`;
  - **`IMediaSourceProvider`**: dynamic sources at playback time, for any item.
- **Advantages:**
  - native SQL search and standard "library" views;
  - metadata through providers;
  - no 3 h channel cache.
- **Drawbacks:**
  - The content is **shared by all users** who have access to the library.
  - The administrator must create the library.
  - Files must be written and maintained on disk, which goes against "no full download" but remains acceptable since a `.strm` contains only a URL.
  - The URLs are frozen in the file.
  - A remote ffprobe is launched at every playback.
  - Indexing goes through scans.
  - **No per-user content.**
  - Search only covers what has already been written. The materialization problem is the same, only heavier: file, then scan.
- **`BaseItem`s created directly by the plugin, without a channel:** possible via `ILibraryManager.CreateItem`. However, a `TopParentId` present in the user's views is needed to pass the access filters. The channel provides this mechanism for free.

---

## 5. Direct play and transcoding

### 5.1 `MediaSourceInfo` (`MediaBrowser.Model/Dto/MediaSourceInfo.cs`, v12.4)

- Fields: `Protocol`, `Id`, `Path`, `Container`, `Size`, `IsRemote`, `RunTimeTicks`, `Bitrate`, `MediaStreams`, `RequiredHttpHeaders`, `TranscodingUrl`, `TranscodingContainer`, `TranscodingSubProtocol`, `RequiresOpening`, `RequiresClosing`, `LiveStreamId`, `IsInfiniteStream`, `ETag`, `TranscodeReasons`...
- Playback flags: `SupportsTranscoding`, `SupportsDirectStream`, `SupportsDirectPlay`, `SupportsProbing`.
- The constructor (L16-28) initializes `SupportsTranscoding`, `SupportsDirectStream`, `SupportsDirectPlay` and `SupportsProbing` to `true`.

### 5.2 The plugin does not control these flags

- `MediaSourceManager.GetStaticMediaSources` (L405-417) overwrites the flags as soon as a user is known:
  - `SupportsTranscoding = user.HasPermission(EnableVideoPlaybackTranscoding)`;
  - `SupportsDirectStream = user.HasPermission(EnablePlaybackRemuxing)`.
- `GetPlaybackMediaSources` applies the same rule to dynamic sources (L213-226).
- `MediaInfoHelper.SetDeviceSpecificData` (`Jellyfin.Api/Helpers/MediaInfoHelper.cs` L182-345):
  - recomputes `SupportsDirectPlay = (PlayMethod == DirectPlay)` and `SupportsTranscoding` (L277-305);
  - forces `EnableDirectStream = false` unless `ForceDirectStream` ("direct-stream http streaming is currently broken");
  - with `ForceRemoteSourceTranscoding` and `IsRemote`, forces transcoding (L307-319).
- **Conclusion:** at the `MediaSourceInfo` level, the plugin **cannot** forbid transcoding or remux.

### 5.3 HLS not eligible for direct play (new in 12.0)

- `MediaBrowser.Model/Dlna/StreamBuilder.cs` L29: `ManifestContainers = "hls,applehttp,dash"`.
- L722-729: `isEligibleForDirectPlay = false` if `Container` is one of these containers.
- The constant is absent in v10.11.11 and present from v12.0 to v12.4. It corresponds to PR #17768 ("unplayable direct played manifests").
- In addition, `SupportsDirectStream(path, Http)` returns `false` if the URL contains `.m3u` (`MediaSourceManager.cs` L282-301).
- A remote HLS source can therefore only be played through **ffmpeg remux or transcoding** (`TranscodingUrl`), which is **forbidden by the specification**.
- **Only progressive MP4 sources (HTTP Range) are viable.** The availability of stable MP4 URLs on the Odysee side is a matter for `odysee-expert` (NOT VERIFIED here).

### 5.4 Playback failure: no clean error

- `PlaybackErrorCode.NoCompatibleStream` is set **only if no source is found** (`MediaInfoHelper.GetPlaybackInfo`, L103-109).
- A source whose client profile prevents direct play, with transcoding forbidden, is returned with all flags at `false` and without `TranscodingUrl`.
- **The failure is handled by the client** (deduced from the code, NOT VERIFIED by test). The web client displays a generic error.
- For a channel item without a saved source, `BaseItem.GetMediaSources` (L1180-1213) falls back to `GetVersionInfo` (L1221-1247). This produces a source with `Id = item.Id` and `Path = item.Path`. If `Path` is empty, the source becomes `Type = Placeholder`. The static list is therefore never empty.

### 5.4 bis Interaction between static and dynamic sources

This point is deduced from the code and **NOT VERIFIED**. It is the first test of phase 1.

`GetPlaybackMediaSources` (L177-235) first takes the static sources, then adds the dynamic sources (`IRequiresMediaInfoCallback`). It then sorts with `SortMediaSources`, which **discards `Placeholder` sources** (L617-642). `item.Path` equals `MediaSources[0]?.Path` (`ChannelManager` approx. L1117-1131).

**Model A, static only.** `ChannelItemInfo.MediaSources` contains a stable MP4 URL, without a token, with a non-null `Path` and `MediaStreams` filled in. There is no `IRequiresMediaInfoCallback`.
- This is the simplest model.
- Limit: saved sources are only rewritten if `isNew` or `forceUpdate`, i.e. if `DateModified`, the parent or other fields change (approx. L1172-1185). A modified CDN URL remains stale until then.

**Model B, dynamic only.** `MediaSources` stays empty and the URLs are resolved at playback time by `IRequiresMediaInfoCallback`.
- `item.Path` is null. The fallback static source is therefore a `Placeholder`: the condition at L183 (`mediaSources[0].Type != Placeholder && …`) short-circuits before `item.Path.EndsWith(".strm")`, hence no NRE. The sort then removes the `Placeholder`, and only the dynamic sources remain.
- Limits:
  - no user context;
  - global 5-minute cache;
  - the `MediaStreams` must be provided in the dynamic source.

**To be avoided: static and dynamic together.** `NormalizeMediaSources` (L418-446) is called separately on each list. Each one assigns `Id = itemId` to its first source without an Id, which produces **two sources with the same Id** and indeterminate behavior on the client side.

**Remote probe.** If the first non-`Placeholder` static source contains no video stream, each playback triggers a refresh with a remote probe (L182-197). The plugin must therefore **provide `MediaStreams`** (video and audio codec, resolution) and **not implement `ISupportsMediaProbe`**.

### 5.5 Direct URL or server proxy

- **Web** (`web:src/components/playback/playbackmanager.js`):
  - `supportsDirectPlay()` (L611-630) gives the player `mediaSource.Path`, i.e. the direct Odysee URL, if all these conditions are met:
    - `SupportsDirectPlay`;
    - `Protocol === 'Http'`;
    - `RequiredHttpHeaders` empty;
    - `IsRemote` is false, or the host supports `RemoteVideo`. `RemoteVideo` is absent on Tizen, webOS and Opera TV (`web:src/components/apphost.js` L266-268).
  - If `SupportsDirectStream` and `SupportsTranscoding` are both false, it is accepted outright. Otherwise, `isHostReachable` answers true for a remote source.
  - Failing that, the web client uses `/Videos/{id}/stream.{container}?Static=true` (L2884-2903).
- **Android TV**:
  - Old player (`atv:app/.../ui/playback/PlaybackManager.kt` L36-50): `source.isRemote && source.path != null` gives the direct URL. Otherwise `/Videos/{id}/stream?static=true`.
  - New player (`atv:playback/jellyfin/.../JellyfinMediaStreamResolver.kt` L31-48): **always** `/Videos/{id}/stream?static=true`, hence a server proxy.
  - Which of the two players is active by default: NOT VERIFIED.
- **`static=true` server proxy**:
  - `Jellyfin.Api/Controllers/VideosController.cs` L456-459: if `InputProtocol == Http`, the server calls `FileStreamResponseHelpers.GetStaticRemoteStreamResult`.
  - It does a byte relay, **without ffmpeg** (`Jellyfin.Api/Helpers/FileStreamResponseHelpers.cs` L29-80).
  - Only **`User-Agent` and `Range`** are forwarded upstream. The other `RequiredHttpHeaders` are lost.
  - This is not transcoding, but the NAS bandwidth is consumed.

### 5.6 How to forbid transcoding (including remux)

| Option | Effect | Limit |
|---|---|---|
| a. **User policy**: `EnableVideoPlaybackTranscoding = EnableAudioPlaybackTranscoding = EnablePlaybackRemuxing = false`, `ForceRemoteSourceTranscoding = false` (`MediaBrowser.Model/Users/UserPolicy.cs` L144, `PermissionKind`) | Only reliable native lever | Global to the user, not specific to the plugin. To be documented |
| b. **ASP.NET filter in the plugin**: `IStartupFilter` or middleware registered in `IPluginServiceRegistrator`. It rejects the transcoding routes (`/Videos/{id}/master.m3u8`, `/main.m3u8`, `/hls1/...`, `/stream` without `static=true`, equivalent `/Audio/...`) for items with `ChannelId == Odysee`. It can also rewrite the `PlaybackInfo` response to remove `TranscodingUrl` | Preventive | **NOT VERIFIED**, phase 1 prototype. Technical feasibility is supported by `Program.cs` L178-181 (`appHost.Init(services)` in the same container as the web host) |
| c. **Stop after start**, official model `jellyfin-plugin-transcodekiller`: `ISessionManager.PlaybackProgress` then `ITranscodeManager.KillTranscodingJobs` | Works | **ffmpeg starts anyway**, which violates "never". Only as a safety net |

---

## 6. Playback tracking

- **UserData keys:** `BaseItem.GetUserDataKeys` (L1766-1780) returns `[ExternalId, Id]` for a channel item.
- **Progress:**
  - `ISessionManager` exposes the `PlaybackStart`, `PlaybackProgress` and `PlaybackStopped` events (`MediaBrowser.Controller/Session/ISessionManager.cs` L27-37).
  - `SessionManager.OnPlaybackProgress` (L971-1000) calls `UpdatePlayState`, then `SaveUserData`.
  - `OnPlaybackStopped` (L1176-1203) follows the same pattern.
- **Resume:** `Video.SupportsPlayedStatus = true` and `SupportsPositionTicksResume = true` except for some `ExtraType`s.
  - `UserDataManager.UpdatePlayState` (L455-490) **needs `RunTimeTicks`**, to be provided in `ChannelItemInfo.RunTimeTicks`.
  - It applies `MinResumePct`, `MaxResumePct` and `MinResumeDurationSeconds`.
- **Persistence and consistency between clients:** the state is stored in the DB, `UserData` table, per user and per item. It is therefore common to all clients (deduced from the code).
- **Surviving the purge:** when an item is deleted, `ItemPersistenceService` (L119-132) **detaches** the UserData: `ItemId = PlaceholderId`, `RetentionDate = now`.
  - They are **reattached** when an item with the same key (`ExternalId`) is recreated (L225-305).
  - The `CleanupUserDataTask` task deletes UserData detached for more than 90 days. It **has no default trigger** (`Emby.Server.Implementations/ScheduledTasks/Tasks/CleanupUserDataTask.cs` L54-75).
  - Resume therefore survives the purge of channel folders, provided the `ExternalId` remains stable.

---

## 7. User interface and authorization

- **Plugin pages (`IHasWebPages`, `MediaBrowser.Model/Plugins/IHasWebPages.cs`, `PluginPageInfo`)**: fields `Name`, `DisplayName`, `EmbeddedResourcePath`, `EnableInMainMenu`, `MenuSection`, `MenuIcon`.
  - `Jellyfin.Api/Controllers/DashboardController.cs` L49-50: the **list** `GET /web/ConfigurationPages` requires `[Authorize(Policy = Policies.RequiresElevation)]`, hence an administrator.
  - `GET /web/ConfigurationPage?name=` (L73-94) **has no `[Authorize]` attribute**. The resource is therefore served without authentication: never put sensitive data in it.
- **jellyfin-web 12.4**: the `configurationpage` route is mounted under `<ConnectionRequired level='admin' />` (`web:src/apps/dashboard/routes/routes.tsx` L18-50). The plugin menu (`EnableInMainMenu`) is only found in the dashboard drawer (`web:src/apps/dashboard/components/drawer/sections/PluginDrawerSection.tsx`).
  - **No plugin page or menu mechanism for non-administrators**: empty grep in `apps/legacy`, `apps/modern` and `components/router`.
- **Custom links (12.0, "Custom links can be added to the Modern layout")**: these are `menuLinks` in jellyfin-web's `config.json` (`web:src/types/webConfig.ts` L18, `apps/modern/components/AppToolbar/userViews/UserViewNav.tsx` L64-83).
  - The file is configured by the administrator on the server, not by the plugin.
  - It could point to an HTML page served by a plugin controller, outside the single-page application. Obtaining the user's token in that page is not verified: **NOT VERIFIED**.
- **Script injection into the web index** (third-party example `jellyfin-binge-buddy`, `IStartupFilter` and middleware): **rejected**, because it amounts to modifying the client.
- **ASP.NET plugin controller for authenticated users: possible.**
  - Assemblies containing a `ControllerBase` are added through `AddApplicationPart` (`ApplicationHost.GetApiPluginAssemblies`, L1010-1021; `Jellyfin.Server/Extensions/ApiServiceCollectionExtensions.cs` L160).
  - A plain `[Authorize]` applies the `DefaultPolicy` (`ApiServiceCollectionExtensions.cs` L65-67, `DefaultAuthorizationRequirement`), which checks:
    - that it is an authenticated user;
    - that they are not disabled;
    - remote access;
    - the parental schedule.
  - Named policies are in `MediaBrowser.Common/Api/Policies.cs`, for example `RequiresElevation`.
- **Current UserId:** the helpers `ClaimsPrincipalExtensions.GetUserId` and `InternalClaimTypes.UserId = "Jellyfin-UserId"` are in `Jellyfin.Api`, which is not on NuGet. Two methods remain:
  - `IAuthorizationContext.GetAuthorizationInfo(HttpRequest)` (`MediaBrowser.Controller/Net/IAuthorizationContext.cs` L16-23), which returns `AuthorizationInfo.UserId`;
  - direct reading of the `"Jellyfin-UserId"` claim.
- **Android TV v0.20.0:**
  - no plugin page or WebView: empty grep `ConfigurationPage`/`WebView`;
  - channels are browsed as folders via `/Items?parentId=` (`atv:.../ui/browsing/GenericFolderFragment.kt`);
  - no search field specific to a channel; only the global search exists.
- **Jellyfin Android** (jellyfin-android): it is a WebView container of jellyfin-web. The behavior is probably identical to the web client, but **NOT VERIFIED** (repository not cloned).
- **The only universal input field: the global search**, via `ISearchProvider` (see §3).

---

## 8. Paths and storage

- `MediaBrowser.Common/Configuration/IApplicationPaths.cs`: `ProgramDataPath`, `DataPath`, `CachePath`, `PluginsPath`, `PluginConfigurationsPath`, `TempDirectory`, `ImageCachePath`...
- `Emby.Server.Implementations/AppBase/BaseApplicationPaths.cs`:
  - `DataPath = <ProgramData>/data`;
  - `PluginsPath = <ProgramData>/plugins`;
  - `PluginConfigurationsPath = <PluginsPath>/configurations`;
  - `ImageCachePath = <CachePath>/images`.
- `BasePlugin<T>`:
  - `ConfigurationFilePath = PluginConfigurationsPath/<Assembly>.xml` (`BasePluginOfT.cs` L131);
  - `DataFolderPath = PluginsPath/<AssemblyName>[_<version>]` (L49-57), i.e. **the plugin's installation folder**, probably replaced during an update (NOT VERIFIED).
- **Per-user data:** no dedicated API. Recommendation:
  - store under `DataPath/odysee/users/<userId>.json` (or a small DB), protected, never logged;
  - **do not** use `PluginConfiguration`, readable by administrators through the API and served as XML;
  - **do not** use `DataFolderPath`.
- The disk cache can go under `CachePath/odysee/`, and the native channel cache is under `CachePath/channels/`.

---

## 9. Notable 12.0 changes for plugins

Source: GitHub release notes "12.0". The blog was not consulted (NOT VERIFIED).

- Move to .NET 10: plugins must be recompiled.
- Uninstall plugins before the migration.
- Search providers (`ISearchProvider`), similarity providers, `IComicProvider`, batch APIs in `IUserDataManager`/`ILibraryManager`, `ILocalizationManager.GetServerLocalizedString`.
- Legacy authorization disabled by default. `/emby` and `/mediabrowser` removed.
- `GetItems` becomes asynchronous and applies `recursive` with `includeItemTypes`.
- Disabled plugins are no longer re-enabled at restart.
- HLS controllers are hidden in the OpenAPI specification.
- Fix "unplayable direct played manifests" (PR #17768): HLS is no longer played directly (see §5.3).

---

## 10. Architecture recommendation

**Recommended choice: hybrid "channel + `IInternalSearchProvider`".** The `.strm` library is ruled out.

| Criterion | Channel only | `.strm` library | **Hybrid (channel + search)** |
|---|---|---|---|
| Global search | Only what has already been browsed | Only what has been written then scanned | Live Odysee, via materialization (prototype) |
| Per-user lists | Yes, with per-user `FolderId` and `IHasCacheKey` | No | Yes |
| ffprobe probe at playback | Avoidable by providing `MediaStreams` | **At every playback** | Avoidable |
| Installation by the administrator | None | Library and folder to create | None |
| Playback resume | Yes (UserData by `ExternalId`) | Yes | Yes |
| Files on disk | No | Yes | No |

Limits common to all options: transcoding cannot be controlled through `MediaSourceInfo`, HLS excluded, no user interface beyond search and navigation.

**Fallback:** if the materialization prototype fails, we switch to the **channel only**. The global search then only covers content already browsed, via `SqlSearchProvider`. The `.strm` library remains ruled out in all cases: ffprobe probe at every playback, no per-user content, and administration to plan.

---

## 11. Known limitations of a server-only plugin

1. No plugin page or menu for non-administrators, neither on the web client nor on Android TV. The per-user Odysee login interface remains to be designed (`auth-expert`).
2. No search field inside a channel. Only the global search exists.
3. The search only returns items in the DB: materialization is necessary (NOT VERIFIED). It adds latency and burst requests (web: 7, Android TV: about 15).
4. A third-party plugin's `IExternalSearchProvider` can mask the Odysee results.
5. Materialized items are shared: any user who sees the channel sees their metadata.
6. `IRequiresMediaInfoCallback` does not know the user, and its 5-minute cache is global. Per-user Odysee rights, such as paid or members-only content, cannot be checked at playback: they must be excluded upstream.
7. Transcoding and remux cannot be forbidden by the plugin via `MediaSourceInfo`. The user policy and an HTTP filter are needed (NOT VERIFIED). Stopping after start is only a safety net.
8. HLS, applehttp and DASH cannot be played directly in 12.x. Only progressive MP4 works, if the client can decode the codecs. Otherwise, the error is displayed on the client side and is not a clean `NoCompatibleStream`.
9. Some clients go through the server's `static=true` proxy (new Android TV player, hosts without `RemoteVideo`), which consumes NAS bandwidth. Only `User-Agent` and `Range` are forwarded.
10. Synchronous channel navigation, with no pagination passed to the channel, with a 3 h cache and a per-folder purge.
11. Ids depend on the channel name and the item type: they must never be changed after publication.
12. Stream URLs are persisted on disk (`channelmediasourceinfos.json`, JSON cache): no token must appear in the URLs.
13. A choice must be made between static sources (stable URL, rewritten only on `forceUpdate`) and dynamic sources (no user, 5-minute cache). The two must never be combined, because that produces duplicate Ids (§5.4 bis).

---

## Mandatory report

### 1. Objective

Study feasibility on the Jellyfin 12.4 side: project model, channels, search, library alternative, direct play without transcoding, playback tracking, user interface and paths.

### 2. Work done

- Read-only cloning of jellyfin v12.4, v10.11.11, jellyfin-web v12.4, jellyfin-androidtv v0.20.0, the template and 3 official plugins.
- Querying NuGet and the GitHub API.
- Reading and grepping the code, then writing this document.

### 3. Files created or modified

`docs/phase0/jellyfin12-study.md`, the only file created.

### 4. Tests run

None: no build, no execution, no Docker.

### 5. Test results

Not applicable. All behavior conclusions are deduced from the code. Those that are not confirmed are marked NOT VERIFIED.

### 6. Problems encountered

- The official template has not been migrated to version 12.
- `ISearchableChannel` is absent.
- `Jellyfin.Api` is not published on NuGet.

### 7. Identified risks

- On-the-fly materialization of search results not proven.
- Impossible to forbid transcoding at the plugin level.
- HLS excluded.
- Content shared between users.
- No user context at playback.
- Combined static and dynamic sources, which produce duplicate Ids.
- Stale static URLs.

### 8. Remaining tasks (phase 1)

- Prototype:
  - (0) source models A (static) and B (dynamic) from §5.4 bis;
  - (a) an `IInternalSearchProvider` that materializes the results via `IChannelManager.GetChannelItemsInternal`;
  - (b) an anti-transcoding filter (`IStartupFilter`);
  - (c) MP4 direct play on web, Android TV (both players) and Android.
- Have `odysee-expert` confirm the existence of stable progressive MP4 URLs without a token.
- Have `auth-expert` design a login flow without a user page.

### 9. Agent recommendation

Hybrid "channel + `IInternalSearchProvider`", with `targetAbi 12.4.0.0`, `net10.0` and packages pinned at 12.4.0. Progressive MP4 sources only, with `MediaStreams` and `RunTimeTicks` filled in. Documented user policy without transcoding, and HTTP filter as a safeguard. The `.strm` library is ruled out.
