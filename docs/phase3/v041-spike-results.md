# v0.4.1 spike: how can a channel found by `ody-chan:` show up in the Jellyfin Web search?

Date: 2026-11-26 (19:30-20:15, Europe/Paris). Branch `fix/channel-search-visibility`, base `fb227bc` (v0.4.0).
Environment: `docker/test` (Jellyfin 12.4.0, image `12.4ubu2604-ls60`, arm64), users alice and bob, Jellyfin Web 12.4
driven by Playwright (Chromium 1254) on the real search page (text typed in the search field). Jellyfin source: tag
v12.4, local checkout `.work/jellyfin` at `83d0d0e`.

## Problem

In v0.4.0, typing `ody-chan: linux` in the Jellyfin Web search showed "no result". The provider returned nothing on
purpose (v0.4 spike: channel folders are `Folder` items, the Web search never shows them, and `Series` calls TMDb/OMDb
and opens empty). The channels were only in Odysee > Search > Found channels, mixed with those of every other channel
search of the last hour. The test server also still had `ChannelSearchPrefix=odychan:`, `ShowTrending=false`,
`ShowRecent=false` and `Language=fr` from earlier validations. They were reset to the defaults (`ody-chan:`, true, true,
`en`) through `POST /Plugins/{id}/Configuration` before the spike. `ItemTextLanguage` (`fr`) was not in the reset list
and was left unchanged.

## Required properties

- (a) The representation is returned by the global search of Jellyfin Web 12.4 and is visible on screen.
- (b) Opening it lists the channel's videos.
- (c) The heart works and feeds "Subscriptions" (identity `channel:<claim_id>`, `ChannelFavoritesHost`).
- (d) It never calls an external metadata provider.
- (e) It is visible only to its owner.

## What the Web search asks for (evidence)

From the `search.*.chunk.js` bundle served by the container (`/usr/share/jellyfin/web`), confirmed by recording every
request of the real search page:

| Request | Parameters | Section |
|---|---|---|
| `GET /Items` | `includeItemTypes=Movie,Series,Episode,Playlist,MusicAlbum,Audio,TvChannel,PhotoAlbum,Photo,AudioBook,Book,BoxSet`, `recursive=true`, `limit=800` | one section per type; the client keeps only items whose `Type` equals the section type |
| `GET /Items` | no type, `mediaTypes=Video`, `recursive=true` | "Videos" |
| `GET /Items` | `includeItemTypes=LiveTvProgram` (several variants) | Live TV |
| `GET /Persons`, `/Artists`, `/Studios` | `searchTerm` | people, artists, studios |

`ItemsController.GetItems` (L352-378, v12.4) sends any `searchTerm` to `SearchManager.GetSearchResultsAsync`, then loads
the returned Ids with `folder.GetItems` for the requesting user. The path is the same whatever provider returned the
Ids (`SqlSearchProvider` or the plugin's internal provider).

## Candidates

### 1. Channel item `ChannelFolderType.PhotoAlbum` (and `MusicAlbum`): rejected, fails (a)

Throwaway build: "Found channels" emitted `PhotoAlbum` folders and the provider returned their Ids for requests asking
for `PhotoAlbum`. `ChannelManager.GetChannelItemEntityAsync` (L988-996) creates a real `PhotoAlbum` entity.

| Check | Result | Evidence |
|---|---|---|
| (a) | **No** | The default query returned the 10 entities, but with `"Type": "ChannelFolderItem"`, so the Web dropped them: screen "Désolé ! Aucun résultat trouvé pour « ody-chan: linux »". Cause: `BaseItem.GetClientTypeName` (L2085-2093) reports every folder of a channel except `Channel`, `Season` and `Series` as `ChannelFolderItem`. `GET /Items?IncludeItemTypes=PhotoAlbum` (alice) also listed the 10 albums as `ChannelFolderItem` |
| (d) | Yes | Only `PhotoAlbumImageProvider` and `OdyseeImageProvider` ran; no `Error in` line with the provider hosts blocked |
| (e) | Yes | bob: `GET /Items/96ab5780…` → 404 |

The same line of `GetClientTypeName` rules out `MusicAlbum` and `MusicArtist` without a container test (`MusicAlbum`
would also call MusicBrainz). After the spike, listing "Found channels" again with the real build deleted the
20 albums created (`/Items/96ab5780…` → 404).

### 2. `Series` (v0.4 spike): rejected

Fails (b) and (d): the Web series page asks for seasons and episodes and is empty, and TMDb/OMDb are called with the
creator's name (`docs/phase3/v04-spike-results.md`). A `Series` in a second channel class without
`IDisableMediaSourceDisplay` would avoid the providers (`BaseItemManager.IsMetadataFetcherEnabled` L34-38), but it would
still open empty unless the videos became `Season`/`Episode` duplicates with other Ids. That would break playback, Kept
and the history, so it was not tried.

### 3. Private Jellyfin playlist per channel: retained, passes (a)-(e)

Each channel found by `ody-chan:` becomes a private playlist of the searching user, named after the channel. The
playlist is created through `IPlaylistManager.CreatePlaylist` (`Public = false`, no share), like "Odysee history". It is
created EMPTY when the search completes and filled with the channel's latest free videos the first time its owner
opens it.

| Check | Result | Evidence |
|---|---|---|
| (a) | **Yes** | Real search page, alice, `ody-chan: linux`: section "Listes de lecture" (Playlists) with 10 cards (Linux, Linux Community, Riba Linux, LINUX-SAUNA, Mabox Linux, Aprendiendo Linux, Linux clearly explained, DD Linux Zone, @Rosoom-Linux, Made in Linux for Linux). The default query returned 10 × `Playlist`, the "Videos" query 0 (no duplicate section). Screenshots `.work/v041/D2-ody-chan-linux-search.png` and `.work/v041/v041-chan-search.png` |
| (b) | **Yes** | Opening "Mabox Linux" through the card link (never the card's play overlay): playlist page "20 pistes", 20 videos listed (`.work/v041/D4-heart-heart.png`). Calls made by the Web when it opens a playlist: `GET /Users/{u}/Items/{id}`, `GET /Items/{id}`, `GET /Playlists/{id}/Items`, plus ancestors, similar, theme media. The plugin fills the playlist before the first of them: `OdyseeChannel … folder null: 20 items`, then `Channel playlist of slot 1 filled: 20 videos`. No playback was started |
| (c) | **Yes** | Heart button on the playlist page → `favoriteAfterClick true`; "Subscriptions" went from `[Bitcoin, Linux]` to `[Bitcoin, Linux, Mabox Linux]`, and the "Mabox Linux" folder under "Channels" carries the heart (`IsFavorite: true`, copied by the plugin). In the first run, the playlists were deleted 2 min later by a bug of the startup sweep (fixed, see below); the hearted channel stayed in "Subscriptions" because the heart had been copied to the channel folder |
| (d) | **Yes** | With `api.themoviedb.org`, `image.tmdb.org`, `www.omdbapi.com`, `omdbapi.com`, `musicbrainz.org`, `api.thetvdb.com`, `theaudiodb.com`, `www.theaudiodb.com` and `api.listenbrainz.org` set to `0.0.0.0` in the container's `/etc/hosts` (TMDb, OMDb, MusicBrainz, AudioDB and ListenBrainz plugins installed and active): 0 `Error in` or `Connection refused` lines. Providers that ran: `PlaylistXmlProvider`, `PlaylistImageProvider` (local), and for the videos `OdyseeImageProvider`, `ProbeProvider`, `TrickplayProvider` (unchanged from v0.4.0) |
| (e) | **Yes** | bob: `GET /Items/{alice playlist}` → 404, `GET /Playlists/{id}/Items` → 404, `GET /Users/{bob}/Items/{id}` → 404, `GET /Items?ParentId={id}` → 400; bob lists 0 playlists and his search for "Mabox Linux" shows nothing. `PrivateChannelAccessFilter` now also treats these playlists as items of alice's slot ("1 Id(s) of another user replaced"), because `UserSlotStore.SlotOfPlaylist` knows them. bob's requests never fill the playlist |

Odysee calls, measured on the HttpClient log (`ThumbnailCacheMinutes=1` on the test server; it only affects thumbnail
traffic, not these API calls):

- `ody-chan: linux` search: 1 lighthouse call and 1 hydration call. Creating the 10 playlists makes no Odysee call.
- First opening of a channel playlist: 1 call (the channel's latest videos, the same call as opening the channel
  folder). Later openings: none. The playlist is never filled for another user.
- Typing at 250 ms per key on the real page: the Web debounces, so only the full term reached the server (1 term, 1
  lighthouse call).

Cost and limits of the retained option:

- Up to 10 playlists per channel-only search, at most 30 per slot (least recently used deleted first). Each one is a
  folder with `playlist.xml` under `/config/data/data/playlists` and a database row. The existing quotas still apply
  (6 new terms per user per 10 min). Worst case: 60 playlists created per user per 10 min, no Odysee call for them.
- Deleted 1 h after their last use (search or opening), when the slot changes owner, and after a restart (only those
  created before it; the list is persisted in `DataPath/odysee/channel-playlists.json`, 0600). The purge runs 2 min
  after startup, then every 15 min. Deletion goes through the existing `DeletePlaylist`, which only removes the
  playlist's own folder.
- A playlist the user changed (an item that is not an Odysee video of the slot) is handed over to the user: the plugin
  no longer tracks or deletes it.
- While they exist, the playlists also appear in the user's Playlists library and in the "Add to playlist" menu, and a
  plain search (without prefix) for the channel name finds them through the database search (in "Playlists" and again
  in "Videos", because they are video playlists; this is how Jellyfin treats any video playlist).
- An empty playlist shows Jellyfin's "played" check mark and a generic icon until it is opened.
- If Odysee answers slowly, the first search can show nothing. In the container validation, the hydration call took
  6.7 s, beyond the provider's 6 s wait (same limit as `ody:` videos). The same search a few seconds later showed the
  10 playlists.
- `ody:` was not changed. Showing channel playlists for `ody:` too would add up to 10 playlists to every video search;
  its channels stay in "Found channels".

Bug found during the spike and fixed: the first purge after startup deleted EVERY tracked playlist, including those
created since the startup. It now deletes only those loaded from the state file (previous run).

## Decision

The private playlist per channel, for `ody-chan:` only. It is the only candidate that passes (a)-(e) on the real page.
Implementation: `ChannelPlaylists`, `ChannelPlaylistHost`, `ChannelPlaylistFillFilter`, `CreatorFavoritesWatcher`
(heart on a channel playlist), `ChannelFavoritesHost` (reads both hearts and copies a heart onto the other item),
`UserSlotStore.SlotOfPlaylist` (isolation), `SearchPurgeService` (deletion). "Found channels" is unchanged (it still
holds every channel of the live searches): its folders must exist while a live search refers to them.
