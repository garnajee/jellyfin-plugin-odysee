# v0.4.2 — Compatibility with the Meilisearch plugin

Date: 2026-11-26. Branch `fix/channel-images-meilisearch`. Environment: `docker/test` (Jellyfin 12.4.0,
`lscr.io/linuxserver/jellyfin:12.4ubu2604-ls60`, arm64), users admin, alice, bob.

## Verdict

**Odysee v0.4.1: PARTIAL.** It works with the Meilisearch plugin's default matching strategy (`last`). With `frequency`,
or as soon as Meilisearch matches the words of a prefixed term, Jellyfin drops every `ody:` result and shows
Meilisearch's matches instead (reproduced, see V3).

**Odysee v0.4.2: COMPATIBLE.** The Odysee search is now an external search provider. Its results are merged with
Meilisearch's and listed first (reproduced with `frequency` and `last`, V5). No leak between users (V4, V6). No Odysee
call from indexing (V2).

Tested versions: Meilisearch plugin **1.12.1.7** (release ZIP, SHA-256
`f4a4f2bd37c3fc2631a8ab059b49fd6e4199ac64ff246c0176b3ebdeba3c3f41`, same as the published `.sha256`), source at tag
`1.12.1.7` (commit `7ddbf3a`). Meilisearch server `getmeili/meilisearch:v1.58.0`, local only (test network, no published
port, throwaway master key in a 0600 file, `MEILI_NO_ANALYTICS=true`).

## How the Meilisearch plugin hooks in (static analysis, tag 1.12.1.7)

| Point | Finding | Source |
|---|---|---|
| ABI | `targetAbi: 12.0.0.0`, `net10.0`, `Jellyfin.Controller 12.0.*`. Loads on 12.4: `Loaded plugin: Meilisearch 1.12.1.7` | `src/build.yaml`, release `meta.json`, container log |
| Search hook | `MeilisearchSearchProvider : IExternalSearchProvider`, `Priority => 10`. Registered with `AddSingleton<ISearchProvider>`. No MVC filter, no controller replaced: `/Search/Hints` and `/Items?searchTerm=` stay Jellyfin's | `src/MeilisearchSearchProvider.cs`, `src/PluginRegister.cs` |
| Query sent | Raw `query.SearchTerm` (with our prefix), type filter from `IncludeItemTypes`/`MediaTypes`, `parentId` filter, `matchingStrategy` from the settings (`last` by default, or `all`, `frequency`), limit 50, 5 s timeout | `src/MeilisearchSearchProvider.cs` L54-185, `src/Config.cs` |
| Indexing | Reads `BaseItems` straight from the EF Core database (`EfCoreIndexer`): all items of 33 types, including `Video`, `Folder`, `Channel`, `Playlist`. Full reindex as `ILibraryPostScanTask`, scheduled task (no default trigger), `GET /meilisearch/reindex`, and at startup; live updates on `ItemAdded`/`ItemUpdated` (5 s batches) and `ItemRemoved` (2 s batches) | `src/EfCoreIndexer.cs`, `src/Indexer.cs`, `src/ItemUpdateQueue.cs`, `src/ItemRemovalQueue.cs`, `src/UpdateMeilisearchIndexTask.cs` |
| Data sent to Meilisearch | `guid, type, parentId, name, overview, originalTitle, seriesName, studios, genres, tags, communityRating, productionYear, path, artists, albumArtists, criticRating, isFolder, tagline, sortName` | `src/EfCoreIndexer.cs` `ToMeilisearchItem` |
| Other host services | None of `IChannelManager`, `IMediaSourceManager`, `IProviderManager`, `GetChannelItems`, `RefreshMetadata` (grep of `src/`) | grep |

## Jellyfin 12.4 search dispatch (the cause)

`Emby.Server.Implementations/Library/Search/SearchManager.cs` (tag `v12.4`, commit `83d0d0e`):

- `AddParts` (L56-68) splits the providers into external (`IExternalSearchProvider`) and internal
  (`IInternalSearchProvider`, our provider up to v0.4.1, and `Database`).
- `GetSearchResultsAsync` (L76-121) runs both groups in parallel. It filters the external results by user access
  (`FilterByUserAccessAsync`, L122-173: `SearchQueryAccessFilter` + `ApplyAccessFiltering`). **If at least one external
  result is left, it returns them and drops every internal result** (L109-112).
- `CollectFromProvidersAsync` (L266-298) merges several external providers by best score per item, then keeps the
  best `limit` items.

So an internal Odysee provider loses its results whenever Meilisearch keeps one candidate for that user. Our provider
still runs (Odysee call, items created), but its answer is thrown away.

## Container tests

Plugin installed as `/config/data/plugins/Meilisearch_1.12.1.7` (0755/0644). Configuration through
`plugins/configurations/Jellyfin.Plugin.Meilisearch.xml` (URL `http://odysee-meili-test:7700`, index `jellyfin-test`).
`GET /meilisearch/status`: `meilisearchOk: true`, 357 documents at startup. Real searches through Jellyfin Web 12.4 with
Playwright (alice, login form, `#/search.html?query=...`); API checks for bob. `SearchManager` Debug log lines
(`Provider X returned N candidates`, `Dropped N of M`, `No results from external providers`) used as evidence. Screenshots
under `.work/captures-v042/` (not versioned).

### V1. Startup with v0.4.1

`Registered 1 external search providers: Meilisearch (priority 10). Fallback providers: Database (priority 100), Odysee (priority 200)`.

### V2. Indexing makes no Odysee call

Plugin counters (`GET /Odysee/Admin/Stats`) before and after `GET /meilisearch/reindex`: Catalog, Search and Stream
calls unchanged (`[2,2,0]` -> `[2,2,0]`, again `[2,2,0,0,0]` -> `[2,2,0,0,0]` on v0.4.2), no plugin log line during the
reindex. Indexing reads the database only. It indexes the Odysee videos and channel folders of the private channels
(titles visible in the index), and the channel playlists. On v0.4.1 the channel playlists only showed up at the next full
reindex. On v0.4.2 saving the playlist image raises `ItemUpdated`, so they are indexed within a few seconds. Deleted
playlists leave the index (`ItemRemoved`: 388 documents after the startup reindex, 312 after the 20 channel playlists
were swept).

### V3. v0.4.1: `ody:` results dropped with `frequency`

Direct Meilisearch queries (index of the test server):

| Query | `last` (default) | `all` | `frequency` |
|---|---|---|---|
| `ody: linux` | 0 hits | 0 | **64** (channel folders, videos with "linux") |
| `ody-chan: linux` | 0 | 0 | 1 (`Monero Chan` folder) |

In Jellyfin, alice:

- `last`: `ody: linux` -> `Meilisearch returned 0`, `No results from external providers`, `Odysee returned 20`: the 20
  Odysee videos show (`s2-meili-v041-alice-odylinux.png`). `ody-chan: linux` -> 10 channel playlists.
- `frequency`: `ody: linux` -> `Meilisearch returned 46`, `Odysee returned 20`, no fallback line: the page shows 46
  older videos matched by Meilisearch, **not** the 20 Odysee results of the search
  (`s2-meili-frequency-v041-alice-odylinux.png`). `ody-chan: linux` still worked only because the channel playlists were
  not indexed yet (Meilisearch returned 0 for the `Playlist` query).

### V4. v0.4.1: no leak to bob

Unprefixed `linux`, `mabox`, `historique`, playlist names, through `/Search/Hints` and `/Items?searchTerm=` (with and
without `includeItemTypes=Playlist`): bob gets 0 results. Logs: `Dropped 46 of 46`, `Dropped 64 of 64`, `Dropped 22 of 22`,
`Dropped 10 of 10` (playlists): Jellyfin's user-access filter removes alice's channel items and private playlists before
anything else. For alice the same Meilisearch candidates are kept (her own items), as the Database provider would return
them.

### V5. v0.4.2: fixed

`Registered 2 external search providers: Meilisearch (priority 10), Odysee (priority 200). Fallback providers: Database (priority 100)`.

- `frequency`, alice, `ody: linux`: 63 videos, the first 20 are the Odysee results in Odysee's order ("Managing
  Processes On Linux", ...), then Meilisearch's matches (`s2-meili-frequency-v042-alice-ody-linux.png`). `ody: debian`
  (new term, cold): `Meilisearch returned 1`, `Odysee returned 20`, Odysee results first.
- `last`, alice, `ody: linux`: 20 Odysee videos. Unprefixed `torvalds`: 4 of alice's own Odysee videos (Meilisearch).
- `ody-chan: linux`: 10 channel playlists, 9 with the channel thumbnail (the tenth channel has none).
- Alice's results survive `FilterByUserAccessAsync`, both channel items and channel playlists (measured: the 10
  playlists and 20 videos show).

### V6. v0.4.2: no leak to bob

Alice's `ody: linux` + `ody-chan: linux` result Ids (73) compared with bob's answers for `ody: linux`, `linux`,
`Linux Community`, `mabox`, `ody-chan: linux`, through `/Items?searchTerm=` (no type, `Playlist`, `mediaTypes=Video`) and
`/Search/Hints`: **0 Ids in common** in every case. Bob's own `ody:`/`ody-chan:` searches return his own items (same
titles, other Ids, his own playlists `Linux1`...). `torvalds` for bob: 0 (`Dropped 4 of 4`).

### V7. v0.4.2 without Meilisearch

After removing the plugin: `Registered 1 external search providers: Odysee (priority 200). Fallback providers: Database
(priority 100)`. `ody: linux` (20 videos with images), `ody-chan: linux` (10 playlists, 9 thumbnails), unprefixed
`historique` -> Database results (`No results from external providers, using internal provider results`). No call to
TMDb, OMDb, MusicBrainz, TheTVDB, AudioDB or ListenBrainz (hosts blocked in the container's `/etc/hosts` during the tests,
no log line; only `PlaylistXmlProvider` and `PlaylistImageProvider` ran for the playlists).

## Change made (our plugin only)

- `Search/OdyseeSearchProvider.cs`: `IExternalSearchProvider` instead of `IInternalSearchProvider` (never both, it would be
  called twice: `AddParts` uses `OfType` for each group). The streamed `SearchAsync` returns the same list as before.
  Score `150 - i x 0.01` instead of `40 - i x 0.01`: above the 0-100 scale of Meilisearch (ranking score x 100) and SQL
  (100/80/75/50), otherwise the merge (best `limit` by score) could push the Odysee results out. Only prefixed terms are
  answered, so no local search is outranked.
- Behaviour without another external provider: unchanged in practice. A prefixed term is not matched by the SQL provider
  (`Database returned 0` in every test). An empty Odysee answer (unprefixed term) leaves the SQL results.
- Unit test: `SearchLifecycleTests.Provider_IsExternal_SoAnotherExternalSearchPluginNeverDropsItsResults`.
- Decision recorded in `docs/decisions.md` (amends ADR-002 §7).

## Limits and not verified

- With Meilisearch, a prefixed search also lists Meilisearch's incidental matches after the Odysee results (for example
  older Odysee videos of the same user). Harmless, by design of the merge.
- Android / Android TV clients: not tested (same server endpoints).
- Meilisearch plugin versions other than 1.12.1.7, and Meilisearch servers other than v1.58.0: not verified.
- `matchingStrategy: all`: not reproduced in Jellyfin. Direct queries return 0 hits for prefixed terms, the same as `last`.

## Cleanup

Meilisearch plugin folder and configuration XML deleted, server container removed with its volume
(`docker rm -f -v`), `/etc/hosts` blocks removed, throwaway key and session tokens deleted from `/tmp`. Odysee
`0.4.2.0` installed (`Odysee_0.4.2.0`, 0755/0644); `Odysee_0.4.1.0` removed after a copy in `.work/Odysee_0.4.1.0.bak`.
