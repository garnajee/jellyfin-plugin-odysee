# v0.4.3 — Opaque playlist folders: container validation

Date: 2026-12-01. Branch `chore/stylecop-opaque-playlists`. Environment: `docker/test` (Jellyfin 12.4.0,
`lscr.io/linuxserver/jellyfin:12.4ubu2604-ls60`, arm64), users admin, alice, bob. Upgrade from the installed v0.4.2
(`Odysee_0.4.2.0`, kept as `.work/Odysee_0.4.2.0.bak`) to `Odysee_0.4.3.0` (`CI=true VERSION=0.4.3 scripts/package.sh`,
0755/0644, `docker restart`). Scripts and raw results under `.work/v043/` (not versioned), screenshot under
`.work/captures-v043/`.

## The risk (v0.4.2)

Jellyfin serves `GET /Items/{id}/Images/Primary` without authentication. A playlist's folder is named after
`PlaylistCreationRequest.Name` (`PlaylistManager.CreatePlaylist` L83-130, `GetTargetPath` appends `1` when it exists)
and its Id is `GetNewItemId(path, typeof(Playlist))` (`Folder.AddChild` L236): MD5 of the UTF-16LE of the type name +
the path below the program data folder, `/` replaced by `\` (`LibraryManager.GetNewItemIdInternal` L797-818, v12.4).
The plugin named the folder after the channel (`ody-chan:` playlists) or "Odysee history"/"Historique Odysee".

## Fix

- Folder name `odysee-` + first 32 hex characters of `HMAC-SHA256(identity key, "odysee:playlist-folder:" + slot scope +
  ":" + key)`, key = `channel:<claim_id>` or `history` (`ItemIdentity.ComputePlaylistFolderName`, own HMAC domain).
  The playlist is created under that name, then renamed in place to the displayed name (`OpaquePlaylist`). Creation
  fails closed (no playlist) without the identity key or the slot scope.
- The rename sets `Name` on the cached library object and saves it with `ILibraryManager.UpdateItemAsync`
  (`MetadataEdit`). A first build used `IPlaylistManager.UpdatePlaylist`: in the container the migrated history kept
  `odysee-eb11...` as its displayed name, because `UpdatePlaylist` renames a copy read from the database
  (`GetPlaylistForUser`, L62-65) while `AddToPlaylistInternal` queues a `ForceSave` refresh on the cached object (L219,
  L266-272) that saved the old name back. Fixed (commit `fix: rename plugin playlists on the cached library object`);
  a history still showing its opaque folder name is renamed at the next sync.
- Migration: `HistoryPlaylistService.SyncAsync` sees that the registered history is in a legacy folder, creates the
  opaque one from the user data (same list the sync writes), keeps a user-chosen name, registers it, then deletes the
  old one through `DeletePlaylist` (own folder only). Nothing is deleted if the creation fails. Legacy channel
  playlists are removed by the existing startup sweep (created before the last startup).
- Unchanged and name-independent: `IsOwnPlaylistFolder` (folder contents only), `UserSlotStore.SlotOfPlaylist` and
  `PrivateChannelAccessFilter` (registry of Ids), `ChannelPlaylistImages` (writes into `playlist.Path`).

## Results

### C1. Positive control on v0.4.2 (before the upgrade)

The Id recomputed from the folder name equals the real Id for every playlist (formula above, script `jf.item_id`).
`ody-chan: linux` as alice: 10 playlists, folders named after the channels (`Linux`, `Linux Community`...). For each,
the Id recomputed from **the channel name alone** (`/config/data/data/playlists/<name>`) equals the real Id, and the
anonymous image answers **200** for the 9 with a thumbnail (`Linux` = `966f50d5...`, the same Id as in the v0.4.2
report: recreated with the same Id). Alice's registered history: `Historique Odysee1` (Id `08ef0c92...`, recomputable
from that name), 9 entries, anonymous image 200.

### C2. History kept after the upgrade

First startup on v0.4.3: `Odysee history of slot 1 moved to an opaque folder: 9 videos`; slot 3 (another test user, 0
watched videos): its legacy history deleted. Alice's history is now `5d4a36a2...` in
`playlists/odysee-eb11d376974bcf5c7d7e46638244be55`, **9 entries, identical and in the same order** as the v0.4.2
baseline. The old Id `08ef0c92...`: anonymous image 404, item gone. After the rename fix and a restart: displayed name
`Historique Odysee` (configured language French), `playlist.xml` `LocalTitle` matching.

Creation with items (the path the migration uses) after the fix: alice deleted her history through the API, restart:
`Odysee history created for slot 1: 9 videos`, displayed name `Historique Odysee` 20 s later (after the queued
refresh), same 9 entries in the same order, same opaque folder (deterministic per slot scope).

**Second upgrade, final binary** (commit `e4c9c29`, the one installed): alice deleted her history under v0.4.3, v0.4.2
was put back (`.work/Odysee_0.4.2.0.bak`) and restarted: `Odysee history created for slot 1: 9 videos` in the legacy
folder `Historique Odysee1` (Id `08ef0c92...` again, recomputable from the name, anonymous image 200, same 9 entries).
Then `Odysee_0.4.3.0` installed, `Odysee_0.4.2.0` removed, restart: `Odysee history of slot 1 moved to an opaque folder:
9 videos`. Right after and 25 s later: displayed name `Historique Odysee`, folder
`odysee-eb11d376974bcf5c7d7e46638244be55`, the 9 entries identical and in the same order, `playlist.xml` `LocalTitle`
`Historique Odysee`; the legacy Id's anonymous image 404, folder `Historique Odysee1` gone. Final restart: same state,
`Loaded plugin: Odysee 0.4.3.0` only.

### C3. Channel playlists: opaque folders, Id no longer computable from the name

`ody-chan: linux` as alice on v0.4.3: 10 playlists, displayed names unchanged (`Linux`, `Linux Community`, ...), folders
`odysee-e68b713f...`, `odysee-4da2eb63...` (no channel or user name). For every one, the Id recomputed from the channel
name differs from the real Id and its anonymous image answers **404**; the real Id answers 200 for the 9 with a
thumbnail. Bob's search for the same channels gets 10 other opaque folders (0 shared with alice: the folder depends on
the slot scope). Opening `Linux` (fill, 4 videos, queued `ForceSave` refresh): name still `Linux` 20 s later,
`playlist.xml` `LocalTitle` `Linux`.

Jellyfin Web (Playwright, Chromium for Testing, alice, `#/search.html?query=ody-chan: linux`): 10 playlists under
"Listes de lecture", 9 with the channel thumbnail, readable names (`v043-alice-ody-chan-linux.png`); requests only to
`127.0.0.1:8096` and `www.gstatic.com` (Jellyfin Web itself).

### C4. Disk

After the restart sweep: `playlists/` holds `odysee-eb11d376974bcf5c7d7e46638244be55` (alice's history) and two
legacy folders `Historique Odysee` and `Odysee history` (see Residual). With live searches, one `odysee-<32 hex>` folder
per channel playlist; no folder named after a channel or a user.

### C5. Library scan and restart

`POST /Library/Refresh` (completed): all displayed names unchanged (history and the 10 channel playlists). Restart:
the 20 channel playlists of alice and bob removed by the startup sweep (`Channel playlists removed: 20`), anonymous
image of the old `Linux` Id 404.

### C6. Isolation (bob)

On alice's new Ids (two channel playlists, history): `GET /Users/{bob}/Items/{id}` 404, `GET /Playlists/{id}/Items` 404,
image with bob's token 404. Bob's `/Items?searchTerm=` (no type, `Playlist`) and `/Search/Hints` for `ody-chan: linux`,
`linux`, `Linux Community`, `Historique Odysee`, `odysee-`: **0** of alice's Ids.

### C7. External calls

The change adds no network code: `git diff 0703454..HEAD -- src/ | grep -nE "HttpClient|IHttpClientFactory|SendAsync|new Uri"`
returns nothing (host playlist and library APIs only). One fresh `ody-chan: linux` after a restart: plugin counters
Search 1, Catalog 1, Stream 0, disk-cache misses 9 (the 9 channel thumbnails, through the existing anti-SSRF path, 0
refusals); the v0.4.2 report measured the same 9 thumbnail misses for this search. The Search/Catalog counts were not
measured for the same action on v0.4.2 in this session.

## Residual and not verified

- **Orphan legacy playlists** not registered by the plugin are left untouched: in this test server `Historique Odysee`
  (alice, Id `c1c57a05...`, 0 entries, anonymous image still 200, recomputable from the name) and `Odysee history`
  (owner empty), both leftovers of earlier test runs. The plugin never deletes a playlist it does not track. Users can
  delete them; README "Security" says so.
- Legacy channel playlists the user took over (something else added) keep their name-based Id; playlists users create
  themselves always have name-based Ids (host behaviour).
- If a legacy history folder holds a foreign file, `DeletePlaylist` removes the item but keeps the folder; a later scan
  could bring it back as an untracked playlist. Not reproduced (NOT VERIFIED).
- Ids are deterministic per slot scope and channel (or history): the same user and channel get the same Id again after
  expiry or a restart (`7aef7557...` for `Linux`, `5d4a36a2...` for the history). Someone who saw an Id once can keep
  probing it until the slot is reassigned or the identity key is reset.
- `Odysee history` (`ff47eb40...`) has an all-zero owner and is listed for every user; it predates this work.
- Android / Android TV: not tested (no client change).
