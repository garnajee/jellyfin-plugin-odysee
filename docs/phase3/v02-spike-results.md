# Spike v0.2: one private Odysee channel per user (step 0 of the v0.2.0 plan)

- Date: 2026-11-24. Agent: video playback expert. Branch `feat/v0.2-private-channels`.
- Environment: container `odysee-jellyfin-test`, image `lscr.io/linuxserver/jellyfin:12.4ubu2604-ls60`
  (Jellyfin 12.4.0). Sources read: jellyfin `v12.4` (`83d0d0e`), jellyfin-web `v12.4`.
- **Throwaway** experiment code: commit `988bcd7` (`src/Jellyfin.Plugin.Odysee/Spike/`), removed by `a923dae`.
  - It replaces `OdyseeChannel` with 3 **synthetic** channels, with no network call at all: `SpikeChannel` ×2
    (same class, 2 instances) and `SpikeChannelB` (distinct subclass, same assembly).
  - The 3 channels are registered through `AddSingleton<IChannel>(sp => new SpikeChannel(slot, name, …))`.
  - An in-memory `SpikeSlotStore` assigns a slot on the first request.
  - `SpikeController` (`/OdyseeSpike/*`, admin-only) drives the trials: guard, cache key,
    renaming, `BlockedChannels` and playlists.
- Root of each channel:
  - folders `trending`, `search-x` ("Recherche") and `kept` ("Conservees"), of type `Container`;
  - three "creator" folders: `creator-a` (`Container`), `creator-b` (`MusicArtist`) and `creator-c` (`Series`);
  - `spk-*` videos, which have the **same `ExternalId` in each channel**.
- Channel names:
  - slot 1: `"Odysee 1"`, then the entity is renamed "Odysee";
  - slot 2: `"Odysee​"` (zero-width space);
  - slot 3: `"Odysee 3"`.
- Procedure:
  - container stopped, then `docker/test/config` archived (0600, `/tmp`);
  - `Odysee_0.1.0.0` set aside, trial ZIP `0.2.99.0` installed in `config/data/plugins/Odysee_0.2.99.0`, then
    `Loaded plugin: Odysee 0.2.99.0`;
  - at the end, archive restored as is: `Loaded plugin: Odysee 0.1.0.0` and channel `Odysee`
    `76d3c4b7…` back, plugin folder identical (`diff -rq`).
- Users: alice, bob and admin. Bob's password was reset through the API (`POST /Users/{id}/Password`,
  204). Restoring the archive **undid** this reset: bob got his old password back.
- Odysee calls: **no catalog call** (synthetic channels). However, the v0.1.0 search provider
  stayed active:
  - it returned 0 candidates for the test terms (`Spikevid`, `Zorglubcreator`, `Quokkaunique`, `Historique`);
  - the log shows two `SearchMaterializer: Matérialisation de recherche en échec (ResourceNotFoundException)`
    (search materialization failed),
    because `OdyseeChannel` was not registered;
  - lighthouse was therefore **probably** queried for these 4 terms. The number of requests is **NOT VERIFIED**:
    the Info log does not trace HTTP requests.
- No secret appears in this document.
- Notation: unless stated otherwise, `Lx` refers to jellyfin v12.4 files (`83d0d0e`).

## Summary of verdicts

| Question | Verdict | Consequence |
|---|---|---|
| S1 N channels, `IsEnabledFor` | **CONFIRMED** (with naming constraints) | Unique provider name per slot. Display name "Odysee" obtained by renaming the entity. **No provider may be named "Odysee"** |
| S2 Isolation between users | **Partially REFUTED**: global queries are isolated, direct access by Id leaks | Mandatory fallback: 4 layers (guard, `IHasCacheKey`, `BlockedChannels`, opaque Ids), plus a recommended result filter |
| S3 Assignment on first request | **CONFIRMED** | No cache: visible immediately, without a restart |
| S4 "Continue Watching" (root, Search, Kept) | **CONFIRMED** | Goal no. 1 of the plan is met by the private channel |
| S5 "Channel" folder and favorite | **CONFIRMED for the favorite**. **REFUTED** for Web search with `Container`. `MusicArtist` **forbidden** | Keep `Container`. `Series` is possible, but with reservations |
| S6 Private playlist through `IPlaylistManager` | **CONFIRMED** | The plugin must filter the Ids added (it must only add those of the slot) |
| S7 Administrator-side cost | **REFUTED** (not N entries) | The administrator only sees their own channel; unassigned channels are visible to no one, except through an API key without a user |

**Recommendation: GO with fallback** (details at the end of the document).

## S1. Several `IChannel`s from the same assembly, only one visible per user

**Hypothesis.** `ChannelManager` receives `IEnumerable<IChannel>` (`ChannelManager.cs` L81, L92) and filters the list by
`IsEnabledFor(userId)` when the request carries a user (L219-237). Several instances of the same class are therefore
fine. Channel Id: `GetNewItemId("Channel " + Name)` (L604-609). Item Id:
`GetNewItemId(externalId + channelName + "16")` (L941-951).

**Commands and raw results.**

- `GET /Channels` with the API key, without a user: `Total 3`. We get `'Odysee​' 1c9822b1…`,
  `'Odysee 1' cb4668a8…` and `'Odysee 3' 10a182b4…`. **No call** to `IsEnabledFor` (counter at 0).
- alice, `GET /Channels?userId=alice`: `Total 1`, `'Odysee 1' cb4668a8…`.
- bob: `Total 1`, `'Odysee​' 1c9822b1…`. alice, `GET /UserViews`: `Total 1`, her channel only.
- Same `ExternalId`, distinct Ids per channel:
  - `trending` is `69e72a93…` for alice and `d4d45e52…` for bob;
  - `spk-t1` is `8e578c67…` for alice and `00a314ff…` for bob.
- Both classes (`SpikeChannel` and its subclass `SpikeChannelB`) work the same way.
- Display name:
  - `"Odysee​"` is returned as is (`Name='Odysee​'`, `SortName='odysee​'`). Rendering
    in clients (Android, Android TV, fonts without a glyph for U+200B) is **NOT VERIFIED**;
  - renaming the entity `Odysee 1` to "Odysee" (`ILibraryManager.UpdateItemAsync`, `MetadataEdit`): alice sees
    `'Odysee' cb4668a8…`. Her listings do reach the right provider (log `slot=1`). The name survives
    "Actualiser les chaînes" (Refresh channels) followed by a restart. Whether it holds after the library scan is **NOT VERIFIED**. `GetChannel` only rewrites `Name`
    if it is empty (L502-505);
  - **measured trap**: a 4th provider name equal to "Odysee" (slot 3 renamed on the fly) makes alice's
    listing fail (`HTTP 500`, log `GetChannelItems slot=3 user=0868… guard refused`).
    - Cause: `GetChannelProvider` also compares `Name` case-insensitively, over the providers sorted
      by name (L1195-1208). Alice's entity, named "Odysee", is therefore assigned to the "Odysee" provider.
    - Consequence: the administrator (owner of slot 3) then sees **two** `'Odysee'` channels:
      `76d3c4b7…` (the v0.1.0 channel taken over) and `cb4668a8…` (**alice's**).

**Verdict: CONFIRMED.**

- The provider name (`IChannel.Name`) must be unique and stable: it goes into the Id of the channel and of all its
  items, for example `Odysee-slot-01`.
- The display name "Odysee", identical for everyone, is obtained by renaming the `Channel` entity after it is created.
- Mandatory rule: **no `IChannel.Name` may equal, case-insensitively, the display name of an
  entity**. A collision gives one user another user's channel. An architecture test must check this.
- The v0.1.0 channel (`76d3c4b7…`, name "Odysee") is no longer listed as soon as no provider is named "Odysee". Its
  items remain in the database.
- Fallback if renaming caused problems: "Odysee" + visible suffix (`Odysee 1`) works without any
  manipulation. The invisible character is discouraged: its rendering in clients is not verified.

## S2. Isolation between alice and bob

**Hypothesis (code reading).**

- `IsEnabledFor` is only called in `GetChannelsInternalAsync` (L219-237). Its results feed the user's
  views (`UserViewManager.cs` L118-124), then the `TopParentIds` of every global query
  (`LibraryManager.AddUserToQuery` L2097-2120).
- Search applies the same access filter (`SearchQueryAccessFilter.cs`).
- On the other hand, direct access (`GetItemById(id, user)` then `IsVisibleStandalone`, `BaseItem.cs` L2075-2083,
  `Channel.cs` L26-45) only looks at `BlockedChannels`, `EnabledChannels` and `EnableAllChannels`, never
  `IsEnabledFor`.
- `/Channels/{id}/Items` checks nothing (`ChannelsController.cs` L119-157).

**Preparation.**

- alice: position of 2 min (out of 10) on `t1`, `s1`, `k1` and `ca1` (`POST /UserItems/{id}/UserData`), and `t2`
  marked as played.
- bob: position on his own `t2`.
- Item specific to alice: her `s2`, renamed "Quokkaunique s2".

**Raw results, bob facing alice's items, without protection.**

| Request (bob's token) | Result |
|---|---|
| `/UserItems/Resume` | `Total 1`, his `t2` only |
| `/Items?Recursive=true&Filters=IsPlayed` / `IsResumable` | none of alice's items |
| `/Items?Recursive=true&searchTerm=Spikevid` | 5 items, all from his channel (`Ch=1c9822b1`) |
| `/Search/Hints?searchTerm=Quokkaunique` / `/Items?searchTerm=Quokkaunique` | `Total 0` (alice: `Total 1`). admin, without `BlockedChannels`: `Total 0` |
| `/Items/{alice's t1}` | **200** (title, Id, channel) |
| `/Items?ids={alice's t1}` | **200**, `Total 1` |
| `/Channels/cb4668a8…/Items` (channel Id is **computable**: MD5 of `"Channel Odysee 1"`) | **200**, alice's 6 folders |
| `/Channels/cb4668a8…/Items?folderId=69e72a93…` | **200**, alice's `t1`-`t3`, **served from alice's 3 h cache, without calling the plugin** (no `slot=1 user=4ab7…` line in the log) |
| `/Items?parentId={alice's folder}` | **200**, folder content |
| `/UserItems/{alice's t1}/UserData` | 200, but with **bob's** data (position 0): alice's position does not leak |
| `/Search/Hints?searchTerm=Zorglubcreator` | returns **alice's `Zorglubcreator Beta`** (`Ch=cb4668a8`), `MusicArtist` folder (see S5) |

**Protections tried.**

1. **`BlockedChannels`**: the plugin writes it for bob with the Ids of slots 1 and 3, through
   `user.SetPreference(PreferenceKind.BlockedChannels, …)` then `IUserManager.UpdateUserAsync`.
   - Results: `/Items/{id}` goes to **404**, `/UserItems/{id}/UserData` to **404** and
     `/Items?parentId={alice's channel}` to **401**.
   - Remaining leaks: `/Items?ids=` (200), `/Channels/{id}/Items` (200) and `/Items?parentId={folder}` (200).
   - The preference survives a restart.
   - `UpdatePolicyAsync` never writes `BlockedChannels` (only read: `UserManager.cs` L528). A policy change
     in the dashboard therefore does not erase it, but the administrator does not see it either.
2. **Guard in `GetChannelItems` + `IHasCacheKey`**: `GetCacheKey(userId)` returns `userId`, and the guard throws
   an exception if `query.UserId` is not the slot owner.
   - `/Channels/{alice}/Items` (root or folder): **500**, with the log `guard refused slot=1`.
   - `/Items?parentId={alice's folder}`: **200, `Total 0`**.
   - Alice's items remain intact (`Total 3`, positions kept). The exception prevents the `deadIds` purge
     (L755-776).
   - Without `IHasCacheKey`, the guard is useless for 3 h: bob receives alice's cache.
3. Still open after 1 and 2:
   - `/Items?ids={known Id}` (200 for one of alice's folders or videos);
   - `/Search/Hints` on "by name" types (`MusicArtist`, see S5).

**Verdict: partially REFUTED.**

- `IsEnabledFor` isolates everything that goes through the user's views: "Continue Watching", filters, SQL search
  and home rows.
- It does not isolate direct access by Id.

**Fallback retained (mandatory, several layers).**

1. **Non-computable Ids.**
   - `ExternalId` of the items **and of all folders, fixed ones included** = HMAC(identity key, slot, …).
   - The "Tendances" folder must no longer have the constant `ExternalId` `trending`.
   - The provider name (`Odysee-slot-NN`) remains computable, hence so does the channel Id: layer 2 is
     indispensable.
2. **Guard + `IHasCacheKey`.**
   - Exception (never an empty list) if `query.UserId` is neither empty nor the slot owner.
   - Not to be confused with the empty `UserId` case: tasks and API key without a user.
3. **`BlockedChannels`**: maintained by the plugin for each user, with the Ids of all slots except their
   own. It is updated on every assignment and when a user is created.
   - **Side effect**: a non-empty list **replaces** the `EnableAllChannels`/`EnabledChannels` check
     (`Channel.cs` L28-42).
   - A user restricted by the administrator to certain channels of other plugins would therefore regain access to them.
   - Measure: also add to `BlockedChannels` the other channels that their policy does not allow (computed from
     `EnabledChannels`), or document the limitation.
4. **MVC result filter** (recommended, **NOT TESTED**):
   - it removes from any `BaseItemDto`, `QueryResult<BaseItemDto>` or `SearchHintResult` response the items whose
     `ChannelId` is a slot that does not belong to the user;
   - it closes `/Items?ids=`. The plugin already has global MVC filters (`StreamGuardFilter`, `PlaybackInfoFilter`).

Residual leak if only layers 1 to 3 are kept: the existence and title of an item whose Id is already
known. With layer 1, this Id cannot be computed and cannot be obtained from any filtered response.

## S3. Slot assignment on the first request

**Raw results.**

- `IsEnabledFor` is called **on every request** and for every channel: 3 calls per `/Channels`, and as many per
  `/UserViews`, `AddUserToQuery`, etc.
- Counter: 6 calls after two `/Channels`, 12 after four requests. No cache in `GetChannelsInternalAsync`
  (L152-252).
- `dynamic=false`, admin without a slot:
  - `/Channels`: `Total 0`, `/UserViews`: `Total 0`, `/UserItems/Resume`: `Total 0`, without error;
  - set back to `true`, the admin's next request assigns them to slot 3 and returns `'Odysee 3'` **immediately**.
- After a restart, the in-memory store is empty: whoever calls first receives the first free slot.
  The store **must therefore be persistent**.
- The "Actualiser les chaînes" (Refresh channels) task calls `IsEnabledFor` for each user, and not `GetChannelItems`
  (no folder has automatic refresh).

**Verdict: CONFIRMED.**

- `IsEnabledFor` must be very fast (in-memory, thread-safe dictionary) and never throw (an exception amounts to
  `false`, L233-236).
- No need for a fallback at startup. It remains useful to **pre-assign** on user creation and to
  **release** on deletion: `IEventConsumer<UserCreatedEventArgs>` and `IEventConsumer<UserDeletedEventArgs>`
  (`Jellyfin.Data/Events/Users/*.cs`, published by `UserManager.cs` L365). This subscription by a plugin is
  **NOT VERIFIED** in a container.
- `IUserManager.OnUserUpdated` exists (`IUserManager.cs` L22). `OnUserCreated` does not exist in 12.4.
- User without a slot (pool full): no Odysee channel, without error. It must be shown to the administrator.

## S4. "Continue Watching" for the videos of a private channel

**Raw result**, alice, `GET /UserItems/Resume`: `Total 4`.

- `ca1` comes from the creator folder, `k1` from "Conservees", `s1` from "Recherche" and `t1` from "Tendances". All are
  in `Ch=cb4668a8`, with `Pos=1200000000`.
- Same result with `mediaTypes=Video`, after a restart and after the library scan.
- bob: `Total 1` (his `t2`). admin: `Total 0`.

**Verdict: CONFIRMED.** Any video under a child folder of the private channel appears in the "Continue Watching" of its
owner only. The L0.6 cause (null `TopParentId`) disappears.

## S5. "Channel" folder (creator), favorite and search

**Raw results.**

- Favorite: `POST /UserFavoriteItems/{id}` → 200 for Alpha (`Container`) and Gamma (`Series`).
  - `/Items?Recursive=true&Filters=IsFavorite&ParentId=<channel>`: `Total 2` (Alpha `ChannelFolderItem`, Gamma
    `Series`). Same result without `ParentId`, after a restart.
  - bob: `Total 0`.
- Entity types:
  - `Container` → `Folder` (displayed as `ChannelFolderItem`);
  - `MusicArtist` → **`MusicArtist` entity**;
  - `Series` → `Series` (`ChannelManager.cs` L988-996).
- Search:

| Request (alice, `searchTerm=Zorglubcreator`) | Alpha (`Container`) | Beta (`MusicArtist`) | Gamma (`Series`) |
|---|---|---|---|
| `/Search/Hints` | absent (`Folder` excluded, `SearchManager.cs` L392) | present | present |
| `/Items?Recursive=true&searchTerm=` (no type) | present | present | present |
| Web 12.4 search: `IncludeItemTypes=Movie,Series,Episode,Playlist,MusicAlbum,Audio,TvChannel,PhotoAlbum,Photo,AudioBook,Book,BoxSet` (`web:src/apps/legacy/features/search/utils/search.ts` L125-139) | **absent** | absent | **present** |

- `MusicArtist`:
  - **MusicBrainz call** on the creator name (`[ERR] ArtistMetadataService: Error in MusicBrainz for
    Zorglubcreator Beta`): leak to a third party;
  - **cross-user leak** in `/Search/Hints`: bob receives alice's Beta (`Ch=cb4668a8`). "By name" types
    escape the library filter (`SearchQueryAccessFilter.cs`, `IncludeItemsByName`).
- `Series`: no TMDB call observed in the log for Gamma (TMDB provider active by default: **NOT VERIFIED**
  for a channel item). The item is presented as a series ("Séries" row of the Web search).

**Verdict.**

- **CONFIRMED** for the favorite and for the `IsFavorite` filter (per user, persistent).
- **REFUTED** for "the channel is found by Web search" with `Container`: no `Folder` type is requested
  by the Web client, and `/Search/Hints` excludes `Folder`.
- **`MusicArtist` is forbidden** (third party and leak).

**Fallback.**

- Keep `Container`. Channels found by `ody:` are displayed in the "Recherche" folder of the private channel (the
  search provider only returns videos).
- `Series` option: the channel appears in Web search and in favorites (`Series` types), with a series
  rendering. First verify in a container that no metadata provider (TMDB, TVDB) is called on a
  channel item, and the Android TV display. **NOT VERIFIED**: to be decided in step 3.

## S6. Private playlist created by the plugin (`IPlaylistManager`)

Interface (`MediaBrowser.Controller/Playlists/IPlaylistManager.cs`, v12.4):

- `CreatePlaylist(PlaylistCreationRequest)` (L27), with `Name`, `ItemIdList`, `MediaType = Jellyfin.Data.Enums.MediaType.Video`,
  `UserId`, `Users = []` and `Public = false` (`PlaylistCreationRequest.cs` L16-41);
- `AddItemToPlaylistAsync(Guid, IReadOnlyCollection<Guid>, int? position, Guid userId)` (L67);
- `RemoveItemFromPlaylistAsync(string playlistId, IEnumerable<string> entryIds)` (L75);
- `MoveItemAsync(string playlistId, string entryId, int newIndex, Guid callingUserId)` (L98);
- `GetPlaylists(Guid userId)` (L41).

Implementation: `Emby.Server.Implementations/Playlists/PlaylistManager.cs` (`LinkedChild.Create` with `ItemId`,
L216-262).

**Raw results.**

- Creation for alice with `t1` and `s1`: 200, `Id c1c57a05…`.
  - The server creates `data/data/playlists/Historique Odysee/playlist.xml`, with `OwnerUserId` = alice,
    empty `<PlaylistItems />` (channel items have no `Path`) and `<Shares />`.
- Adding `k1` at position 0: 200.
- **Adding one of bob's items to alice's playlist: 200, accepted.**
- Removal by `entryId`: 200. `PlaylistItemId` is the item's Id here.
- Moving `s1` to index 0: 200.
- Final order: `s1`, `k1`, `t1`, each with `pos=1200000000` and `PlayedPercentage=20`. The progress bar is
  available (per-item `UserData`).
- `/Items?IncludeItemTypes=Playlist&Recursive=true`: alice `Total 1`, bob `Total 0`, admin `Total 0`.
- `/Items/{playlist}`: bob **404**. `/Playlists/{id}/Items`: bob **404**, admin **404**.
- Persistence: 3 items after a restart, after the library scan, and after
  `POST /Items/{id}/Refresh?metadataRefreshMode=FullRefresh&replaceAllMetadata=true`.

**Verdict: CONFIRMED.**

- The plugin can maintain one private playlist per user, absent from other users' views, including
  the administrator's (trial done with `userId` = the administrator). An administrator can still query the
  API **on behalf of** another user (`userId=alice`, `RequestHelpers.GetUserId` L77-84): not tested here, this is
  Jellyfin's trust model. It survives
  a restart, the scan and the forced refresh, despite a `playlist.xml` with no items.
- Obligation for the plugin: **only add Ids from the user's slot**, because `AddItemToPlaylistAsync`
  does not check that the item belongs to their channel.
- The playlist's folder name appears in clear text on disk (`playlists/Historique Odysee`). A neutral
  name is better, with no search term or title.
- Rendering in Android and Android TV clients: **NOT VERIFIED**.

## S7. Administrator-side cost

**Raw results.**

- `/Channels` with the administrator's **session token** and without `userId`: `Total 1` (their slot).
  `RequestHelpers.GetUserId` replaces a missing `userId` with the authenticated user (L67-85).
- The user access page in the Web dashboard calls `getChannels()` with no parameter
  (`web:src/apps/dashboard/features/users/api/useChannels.ts` L8-19).
- `/Channels?userId=alice` by the administrator: alice's channel.
- Only an API key without a user lists the N channels, free slots included (`Total 3`).
- Administrator without a slot: 0 channels.

**Verdict: REFUTED (the feared cost does not exist).**

- The administrator does not see N entries. Unassigned channels are visible to no one in the clients.
- Trade-off: the dashboard's access editor only shows the administrator's channel. Per-channel restrictions are
  therefore managed by the plugin (`BlockedChannels`), not by the UI.
- The N `Channel` entities exist in the database from the first `/Channels`, along with their metadata folders.

## Impact on the v0.2.0 plan

1. **Step 1 (private channels)**:
   - provider name `Odysee-slot-NN`; entity renamed "Odysee" at creation;
   - architecture test: no `IChannel.Name` equal, case-insensitively, to a display name;
   - persistent `UserSlotStore` (without it, a restart redistributes the slots: immediate leak);
   - in-memory `IsEnabledFor`, without exceptions;
   - pre-assignment and release through `IEventConsumer<UserCreatedEventArgs>` / `<UserDeletedEventArgs>` (to be verified
     at the start of step 1).
2. **Security (new sub-step of 1)**: the four layers of S2.
   - HMAC `ExternalId` per slot for **all** folders.
   - Guard with exception + `IHasCacheKey`.
   - `BlockedChannels` kept up to date, with its side effect handled.
   - MVC result filter.
   - Add container regression tests: the 11 requests of the S2 table, with bob's token.
3. **Reusing a slot** (gap in the plan):
   - when a deleted user frees their slot, the new owner **inherits all the database rows** under that channel (Search,
     Kept, the former user's Channels);
   - according to S2 and S4, these rows enter their searches and filters (`TopParentIds`);
   - the channel's children must therefore be deleted before reassigning, and/or an **assignment generation** put in the
     `ExternalId` HMAC. Without it, the new owner gets the same Ids for the same claims.
4. **`ExternalId` formula**:
   - according to S1, the same `ExternalId` already gives distinct Jellyfin Ids per channel, since the provider name
     goes into the hash;
   - putting the slot in the HMAC therefore brings no extra opacity. What matters is an HMAC for
     **all** folders (no more constant `trending`) and the assignment generation of point 3;
   - option to verify (**NOT VERIFIED**): keep the v0.1.0 formula for videos. UserData (keyed by `ExternalId`)
     would then attach without migration, if `GetUserData` resolves them by key for an item of another channel.
5. **v0.1.0 migration**:
   - the v0.1.0 channel ("Odysee", `76d3c4b7…`) disappears from lists as soon as no provider bears that name. Its
     items and their UserData (`ExternalId` keys) remain in the database;
   - an item re-created in a private channel with the **same `ExternalId`** gets the user's UserData back
     (attachment by key, ADR-002, L0.6 finding). But an `ExternalId` that depends on the slot is no longer the
     same: an explicit migration (copying UserData) is needed, or the loss must be accepted;
   - **never reuse "Odysee" as a provider name** (S1 trap);
   - cleanup of the orphan channel is to be designed: `DeleteItem` of the channel and its children.
6. **Step 2 (history)**: the playlist through `IPlaylistManager` is validated. Filter Ids by slot; neutral
   playlist name.
7. **Step 3 (channels)**: `Container` and not `MusicArtist`. Web search will not find channels: present them in the
   "Recherche" or "Chaînes" folder of the private channel. `Series` option to be verified.
8. **Step 4 (`ody:`)**: the search provider must avoid "by name" types. Its candidates go through the
   access filter (`SearchManager.cs` L130-170). Items from another slot are therefore filtered, except "by name"
   types.

## Recommendation

**GO with fallback** for the private channel per user.

- The core of the proposal is verified in a container: one channel per user, "Continue Watching" for all videos
  (Search and Kept included), per-user favorites, private playlist.
- Isolation is **not** provided by `IsEnabledFor` alone. The GO depends on putting the S2 layers in place, to be
  verified by the security review before `v0.2.0`:
  - opaque Ids per slot;
  - guard + `IHasCacheKey`;
  - `BlockedChannels`;
  - result filter.
- Fallback if the security review rejects the residual risk (direct access by Id): private playlists only (history,
  subscriptions) in a shared channel, without "Continue Watching" for search videos. This option is already validated
  by S6.
