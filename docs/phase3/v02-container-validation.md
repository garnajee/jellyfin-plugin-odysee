# Container validation of v0.2.0 (private channels, `ody:`, Abonnements)

Date: 2026-11-24 (22:25) to 2026-11-25 (07:55), Europe/Paris. Branch `feat/v0.2-private-channels`, HEAD `adad904`.
Environment: `docker/test` (Jellyfin 12.4.0, image `12.4ubu2604-ls60`, arm64). Dev ZIP
`CI=true VERSION=0.2.0 scripts/package.sh` → `artifacts/package/odysee_0.2.0.0.zip` (SHA-256 `bf6fa18c…`), unpacked
into `config/data/plugins/Odysee_0.2.0.0` (folder 0755, files 0644). The `Odysee_0.1.0.0` folder was removed
(local copy outside the repository). `PLUGIN_DIR=odysee-dev` in `docker/test/.env`: the dev mount is ignored by Jellyfin.
**Final state: v0.2.0.0 installed and `Active`, users admin, alice and bob.**

**Update of 2026-11-25 (07:57-08:00): D1 fixed by `69b0ca4`, revalidated in a container (scenarios 1, 2 and 5
for the channel, see "Revalidation after the D1 fix"). The v0.2.0.0 built from `69b0ca4` remains installed and
`Active`.**

Odysee calls: 4 distinct videos in total, one per user and per 120 s window (plugin budget, see 3).
No stream read beyond `Range: bytes=0-1`. No password or token appears here. Ids are truncated.

## Summary

| # | Scenario | Verdict |
|---|---|---|
| 1 | v0.1.0 migration and startup | Migration: PASSED. Visible channel: FAILED (D1) on the 24th, **PASSED after `69b0ca4`** (revalidation) |
| 2 | Assignment on first access, "Actualiser les chaînes" (Refresh channels), deletion | Assignment, task and purge: PASSED. Visible and openable channel: **PASSED after `69b0ca4`** |
| 3 | History and resume | PASSED (one host limitation on short videos) |
| 4 | `ody:` search, found Channels, heart and Abonnements | PASSED |
| 5 | Isolation of bob and admin against alice's Ids | PASSED (the channel itself: **PASSED after `69b0ca4`**, 200 for the owner, 404 identical to an unknown Id for the others); `/Sessions` M2: PASSED (admin, API key); bob with remote control: inconclusive |
| 6 | E1, unreadable `slots` key | PASSED (fail closed, then back to identical) |
| 7 | M1, old `slots.json` restored | PASSED |
| 8 | `POST Odysee/Admin/Slots/Release`, configuration page | PASSED |
| 9 | Playback, denial, latency | PASSED (real Web profile not replayed, see 9) |

## Defect D1 (blocking): the private channel is filtered for its own owner

**Status: FIXED** by `69b0ca4` (`IsOfCurrentScope` ignores the channel entity, `item.Id == item.ChannelId`; regression
test in `SlotReuseTests.cs`). Revalidated in a container on 2026-11-25, see "Revalidation after the D1
fix". Original analysis kept below.

**Finding.** After migration, alice, bob and admin receive `{"Items":[],"TotalRecordCount":0}` on `/Channels` and
on `/UserViews`, even after their slot is assigned (`Stats.PrivateChannels.AssignedSlots` = `[0,1,2]`).
The owner gets 404 on `GET /Items/{their channel}` and an empty list on `/Items?ids={their channel}`. On the other hand,
`GET /Channels/{their channel}/Items` (root and folders) answers 200 with its items: the channel exists and the host
serves it. **No user sees Odysee in the UI.**

**Probable cause.**
- The host gives a `Channel` entity a `ChannelId` equal to its own `Id` (`ChannelManager.cs` L490, v12.4).
  `DtoService.cs` L1673 copies this field into the DTO.
- `OdyseeItemLookup.IsForeignDto` (`src/Jellyfin.Plugin.Odysee/Catalog/OdyseeItemLookup.cs` L141-152) computes
  `inChannel` = the channel's slot. It then calls `IsOfCurrentScope` (L160-180) on the channel entity.
  It is a folder without `ProviderIds["OdyseeChannel"]`, and its `ExternalId` is not that of a fixed folder: the
  function returns false, so the item is foreign for everyone, owner included.
- `IsForeign(BaseItem)` (L106-110) follows the same path.
- The response filter `PrivateChannelAccessFilter.OnResultExecutionAsync` therefore removes the channel from
  `QueryResult<BaseItemDto>` and returns 404 on a single `BaseItemDto`.
- The arguments stage is not affected: `IsForeignId` directly recognizes a channel Id through `SlotOfChannel`.
  This is why `/Channels/{id}/Items` works.
- Introduced by `ee5a74c` (2026-11-24 22:07, M1 e defense, "current scope"). The container checks
  recorded in ADR-002 §9 and §10 (commits `8fca170`, 19:42, and `5d2ff40`, 21:31) predate this commit.
  They cover isolation and do not explicitly cite `/Channels` for the owner.
- `grep -rn 'new Channel' tests` (excluding `bin/` and `obj/`) finds no `Channel` entity built in the
  tests: only `ChannelRegistries`, `ChannelCatalog`, etc. The `IsForeignDto` tests
  (`SlotReuseTests.cs` L158-159, `CreatorFolderIsolationTests.cs` L68-70) cover videos and folders,
  never the channel's DTO.

**Suggested fix (since applied by `69b0ca4`).** In `IsOfCurrentScope` and `IsForeignDto`, do not check the scope when
the item is the channel itself (`item.Id == item.ChannelId`, or `id == channelId`). Add a regression test
with a `Channel` entity whose `ChannelId` equals its `Id`, and redo checks 1, 2 and 5 in a container.

**Impact.** Security is not weakened: the failure is closed. The feature, however, is unusable through the
UI, v0.2.0 cannot be published as is. The following scenarios were run by computing each slot's channel Id
as the host does. `GetNewItemId` (`LibraryManager.cs` L792-817) is
`MD5(UTF-16LE("MediaBrowser.Controller.Channels.Channel" + key))` as a Guid, with key = `"Channel " + provider name`,
lowercased when `EnableCaseSensitiveItemIds` is false. The provider name is read from `slots.json` (never
reproduced here).

## 1. Migration and startup

- Before: shared channel `76d3c4…`, 42 items, `Odysee 0.1.0.0 Active`.
- After restart: `Loaded plugin: "Odysee" "0.2.0.0"`, `/Plugins` → `0.2.0.0 Active`.
- Plugin log: `Clé "slots" créée.` (Key "slots" created.), then `Migration vers les canaux Odysee privés : canal partagé v0.1.0
  supprimé (3 éléments)` (Migration to private Odysee channels: shared v0.1.0 channel deleted (3 items)) (folders "Odysee retention", Récents, Tendances, then the channel), then
  `Canaux Odysee privés renommés « Odysee » : 32` (Private Odysee channels renamed "Odysee": 32).
- No plugin ERR or WRN line at startup. The host ERRs present come from the test requests, with intended
  404 or 400.
- Verified: `retention.json` deleted. Old channel and old video: 404. 0 videos in the database (API key,
  `includeItemTypes=Video`).
- Single channel per user: **FAILED (D1)**, 0 channels listed for alice, bob and admin.

## 2. Assignment on first access

- `carol` created by `POST /Users/New`. `AssignedSlots` stays `[0,1,2]` after her creation **and** after her login.
- "Actualiser les chaînes" (Refresh channels) task (`RefreshInternetChannels`) launched by `POST /ScheduledTasks/Running/{id}`:
  `Completed`, `AssignedSlots` still `[0,1,2]`.
- Carol's first `GET /Channels`: `AssignedSlots` = `[0,1,2,3]` (log `emplacement 3 affecté`, slot 3 assigned). The returned
  list is empty (D1).
- `DELETE /Users/{carol}`: within the same second, `emplacement 3 libéré, purge en attente` (slot 3 released, purge pending) then
  `Emplacement 3 purgé (6 éléments) : de nouveau libre` (Slot 3 purged (6 items): free again). `AssignedSlots` = `[0,1,2]`.

## 3. History and resume (alice)

| Origin | Video | `PlaybackInfo` | `Range 0-1` | Position sent |
|---|---|---|---|---|
| Tendances | `f05c64…` | DirectStream, null `TranscodingUrl` | 206, 2 bytes, `Content-Range: bytes 0-1/416121352` | 25% |
| `ody: linux` | `1ca441…` | same | 206, 2 bytes | 30% |
| Récents | `1afce0…` | same | 206, 2 bytes | 10% |
| Channel "Linux" (channel folder) | `898b48…` | same | 206, 2 bytes | 20% |

- Sequence `Sessions/Playing`, then `Playing/Progress`, then `Playing/Stopped`, with alice's token. All 204.
- Alice's `/UserItems/Resume` contains Récents (10%), Recherche (30%) and Tendances (25%).
- The channel's video lasts 210 s: the host marks it as played (`Played=true`, position 0) instead of keeping a resume point,
  because `MinResumeDurationSeconds=300` (`/System/Configuration`). This is a host rule, not the plugin's.
- Alice's "Historique Odysee" playlist: the 4 videos, most recent first, with their progress.
- bob and admin: empty `Resume`, no playlist.
- Thumbnails for alice: `Images/Primary` → 200 `image/jpeg` for the 4 videos and for the channel folder.
- Budget: the second video, requested 24 s after the first, got `PlaybackInfo` `RateLimitExceeded` and a stream
  429. Cause: cap of one new claim per user and per 120 s window (`RateLimiter.cs` L174-179,
  `RefusedUser`). It goes through beyond the window. Intended behavior.
- The host accepts `Sessions/Playing` even for an item whose playback was refused: progress can thus be
  recorded without playback. This is the host's behavior.
- Note: once, `ProviderManager: Error in metadata saver` (`IOException`, `playlist.xml` of "Historique
  Odysee" already open). Two writes of the playlist overlapped. The final content is correct. Non-blocking,
  to be monitored.

## 4. Search

- Without a prefix: `/Items?searchTerm=linux` and `/Search/Hints?searchTerm=bitcoin news` give 0 results.
  `Catalog` and `Search`: 0 calls. `SearchPrefixMiss` goes from 0 to 2.
- `ody: linux`: 20 videos, all in alice's channel. `SearchChannelsFound` 10. Calls: `Search` 2,
  `Catalog` 2.
- Search: "Chaînes trouvées" (Channels found) first, 10 `ChannelFolderItem` folders. "Chaînes": 20 folders, with no
  new call.
- Alice's heart on "Linux" (`POST /UserFavoriteItems/{id}`): alice's "Abonnements" contains 4 videos.
- On bob's side: "Abonnements" 0, "Chaînes" 0, favorites 0. Alice's favorites: 1.

## 5. Isolation

For each route, the response with alice's Id is compared with the response with a random Guid: status, size and
body fingerprint, `traceId` and Ids masked. Comparison done with bob's session token, then with admin's
(never the API key, which owns nothing).

| Target (alice's Id) | Routes | bob | admin |
|---|---|---|---|
| video, Tendances folder, channel folder, playlist | `/Items/{id}` (404), `/Items?ids=` (200 empty), `/Items?parentId=` (400), `/UserItems/{id}/UserData` (404), `/Items/{id}/Images` (404) | identical | identical |
| channel | the same routes | identical, but **not conclusive**: the owner also gets 404 (D1) | same |
| channel / folder | `/Channels/{channel}/Items` and `?folderId=` (400) | identical | identical |
| playlist | `/Playlists/{id}/Items` (404) | identical | identical |
| video | `POST /Items/{id}/PlaybackInfo` (404), `/Videos/{id}/stream` with `Range 0-1` (404) | identical | identical |
| video | `/Items/{id}/Images/Primary` | **200** (5537 bytes) versus 404 | same |

- **F4 verified**: `GET /Items/{id}/Images` requires authentication (anonymous: 401). The owner gets 200,
  with `Path`. bob and admin get the same 404 as an unknown Id.
- `Images/Primary` rendering: served to anyone who knows the Id, anonymous included (200). This is the known residual of ADR-002 §9.
- **M2 `/Sessions`**, alice in active playback (`Playing` + `Progress` without `Stopped`):
  - API key and admin see alice's session with null `NowPlayingItem`, null `PlayState.PositionTicks` and
    empty `NowPlayingQueue`;
  - alice sees her title and position.
- bob with `EnableRemoteControlOfOtherUsers` enabled for the duration of the test (policy restored afterwards, verified
  `RC=false`): the host lists only his own session to him, because alice's is not controllable (no WebSocket).
  **Inconclusive.**
- API key: `/Items?recursive=true&limit=0` returns `TotalRecordCount` = 105 while the full page is empty. The
  number of private items remains visible without any Id: known residual ("Total corrected by only the number removed from the
  page"). For bob and admin, the host returns 0.

## 6. E1: unreadable `slots` key

- Container stopped, `chmod 000` on `DataPath/odysee/keys/slots.key` (mount), restart.
- Log: `[ERR] PluginKeyStore: Clé "slots" indisponible ("UnauthorizedAccessException")` (Key "slots" unavailable) then
  `[ERR] UserSlotStore: Clé des canaux Odysee privés illisible (Unavailable) : canaux désactivés` (Private Odysee channels key unreadable (Unavailable): channels disabled). No secret,
  no user Id.
- `Stats.PrivateChannels.Available=false`, slots kept `[0,1,3]`. `/Odysee/Admin/Errors` stays empty:
  the error is only in the log.
- bob **and** alice, on alice's video and folder and on a random Guid: `/Items/{id}` identical 404,
  `PlaybackInfo` identical 404, `/Videos/{id}/stream` identical 404, `/Channels/{channel}/Items` 400, `/Channels` 0.
  `Stream`: 0 Odysee calls.
- No `Clé "slots" créée` line, no purge.
- After restoring permissions (0600, file fingerprint unchanged) and restarting: `Available=true`, same
  slots. Alice gets the same Ids back (identical root, video `23d64b…` playable).

## 7. M1: old `slots.json` restored

- Restored: the copy taken right after the migration, before any assignment (`Slots: []`), container stopped.
- On the first access by a user after the restart, the log shows, for each of slots 0, 1 and 2:
  `l'emplacement libre N contient encore des lignes ; purge avant toute affectation` (free slot N still contains rows; purge before any assignment).
- This user was admin, logged in through a Firefox browser at the same time. They received slot 3, empty.
- Purges: 0 (11 items), 1 (7), 2 (7).
- bob, first of the two of us, receives slot **0, alice's former one**. Root with new Ids (`088de6…` instead of
  `371541…` for Tendances), 0 videos. Alice's old Ids (videos, folders) return 404 for bob as for
  alice. Alice receives slot 1 with a new generation.
- Intended consequence: alice loses her playback positions. Her old "Historique Odysee" playlist (empty) stays with her
  and is no longer linked to her slot (null `Playlist` in `slots.json`); it is visible to no one
  else.

## 8. Administration action and configuration page

- `POST /Odysee/Admin/Slots/Release`:
  - anonymous: 401;
  - alice: 403;
  - admin without `Confirm`: 400 "Confirmation required."; admin with a wrong confirmation: 400;
  - admin with `{"Slot":3,"Confirm":"RELEASE_PRIVATE_CHANNEL_SLOT"}`: **204**. Target: the slot of a
    throwaway user, `dave`;
  - admin on a free slot: 404 "No assigned private channel slot at this index.".
- After the 204: log `libéré par un administrateur` (released by an administrator), `Purging` 1, then `Emplacement 3 purgé` (Slot 3 purged) on the next
  maintenance pass.
- `/web/ConfigurationPage?name=Odysee`: 200 (32,973 bytes), fields `odySlots`, `odySearchOn` and `odySearchPrefix`
  present, with their labels.
- The page offers no release button: the action goes through the API only. No screenshot.

## 9. Playback

- `PlaybackInfo` with the mp4/h264 profile of batch L7: one source, `SupportsDirectStream=true`,
  `SupportsTranscoding=false`, null `TranscodingUrl`, null `Path`, no required header.
- Incompatible profile (webm/vp8): `ErrorCode=NoCompatibleStream`, no playable or transcodable source.
- Real Web profile (Chromium): not replayed, because playback through the UI would go beyond `Range 0-1`. The relay itself
  is verified by the 206s of 3.
- Denial matrix (`.work/l7/deny.sh`, `Range 0-1`) on one of alice's videos:
  - alice: `stream?static=true` and `stream.mp4?static=true` at 206, `HEAD` at 200; all transcoding or ancillary
    routes at **403** (HLS master, main, live, `stream.mp4?VideoCodec`, Audio, universal,
    subtitles, attachments, Trickplay, `File`, `Download`). Log:
    `StreamGuardFilter: Route refusée … (transcodage)` (Route refused … (transcoding)).
  - anonymous and API key: same status as for an unknown Id (404, 401 or 400 depending on the route). Identical bodies once
    the `traceId` is removed.
- Latency, alice with 64 private videos, 5 measurements, the first one cold:

| Route | Time |
|---|---|
| `/UserItems/Resume` | 18 to 49 ms |
| `/Channels/{channel}/Items` (root) | 9 to 12 ms |
| `/Channels/{channel}/Items` (Tendances) | 10 to 20 ms |
| `/UserViews` | 14 to 38 ms |
| `/Items/Latest` | 8 to 27 ms |

## Revalidation after the D1 fix (2026-11-25, 07:57-08:00)

HEAD `69b0ca4`. `CI=true VERSION=0.2.0 scripts/package.sh` → `odysee_0.2.0.0.zip` (SHA-256 `4f0fecc7…`), DLL
SHA-256 `9e209af6…` identical to `artifacts/package/publish`. Contents of `Odysee_0.2.0.0` replaced by `unzip -o`
(folder 0755, files 0644), `docker restart odysee-jellyfin-test`, `/System/Info/Public` 200, log
`Loaded plugin: "Odysee" "0.2.0.0"`, `/Plugins` → `0.2.0.0 Active`. Slots: `AssignedSlots` = `[0,1,3]`
(alice = 1, according to the log), `Available=true`. Fresh session tokens for admin, alice and bob.

**1. One channel per user.**

| User | `/Channels?userId=` | `/UserViews` | `GET /Items/{their channel}` |
|---|---|---|---|
| alice | 1 channel "Odysee" `4f1917…` | "Odysee" `4f1917…` + Playlists | 200, `Type=Channel` |
| bob | 1 channel "Odysee" `ef7a50…` | "Odysee" `ef7a50…` | 200, `Type=Channel` |
| admin | 1 channel "Odysee" `4398b6…` | "Odysee" `4398b6…` | 200, `Type=Channel` |

Three distinct Ids. Access to another user's channel, compared with a random Guid (status, size, body fingerprint without
`traceId` or Ids):

| Caller → target | `/Items/{id}` | `/Items?ids=` | `/Channels/{id}/Items` | Verdict |
|---|---|---|---|---|
| bob → alice, admin | 404 | 200 empty | 400 | identical |
| admin → alice, bob | 404 | 200 empty | 400 | identical |
| alice → bob, admin | 404 | 200 empty | 400 | identical |
| API key → the three, without `userId` | 400 (host, `ArgumentNullException`) | 200 empty | 400 | identical |
| API key → the three, `userId` = admin (`/Items/{id}` and `/Users/{u}/Items/{id}`) | 404 | not replayed | not replayed | identical |
| alice → her channel (reference) | 200 | 200, 1 item | 200 | different, expected |

With the API key, even admin's channel gives 404 when `userId` = admin: the key owns nothing
(by design, see 5).

**2. Opening and playback.**
- `/Channels/{channel}/Items` (root) for alice, bob and admin: Abonnements, Chaînes, Conservées, Récents,
  Recherche, Tendances.
- Alice's Tendances: 22 videos. Video `d86f5f…` (1949 s): `PlaybackInfo` (mp4 profile of `common.sh`) → one
  source, `SupportsDirectStream=true`, `SupportsDirectPlay=false`, `SupportsTranscoding=false`, null `TranscodingUrl`,
  null `Path`, no required header, `hevc/Main` + `aac/LC`.
- `/Videos/{id}/stream?static=true` with `Range: bytes=0-1`: **206**, 2 bytes, `Content-Type: video/mp4`,
  `Content-Range: bytes 0-1/711212268`. Log: `StreamGuardFilter: Flux Odysee autorisé` (Odysee stream allowed), then
  `RelayController: Point loopback Odysee : 302` (Odysee loopback endpoint: 302).

**3. Cross access to alice's current Ids** (Tendances folder `6d09f3…`, video `d86f5f…`), bob then admin:
`/Items/{id}` 404, `/Items?ids=` 200 empty, `/Items?parentId=` 400, `PlaybackInfo` 404, `stream` with `Range 0-1`
404: **identical** to a random Guid. Alice, as reference: 200 on the folder.

**4. `/Sessions` (M2).** Alice in active playback (`Playing` 204, `Playing/Progress` 204 at 20%, without `Stopped`):
- admin (session token) and API key: alice's session with null `NowPlayingItem`, null `PlayState.PositionTicks`,
  empty `NowPlayingQueue`;
- alice: her item `d86f5f…` and her position (3,898,000,000 ticks);
- bob: sees only his own session.
`Playing/Stopped` sent afterwards (204).

**5. Log since the restart.** No WRN, ERR or FTL line emitted by the plugin, no `Jellyfin.Plugin.Odysee` frame
in an exception stack. The 35 ERRs present all come from the host's
`ExceptionMiddleware` for the intended 400 or 404 test requests (random Guids, other users' Ids,
API key without `userId`). Only WRNs: host startup (`StartupCheck`, `NetworkManager`).

**Odysee calls** (`/Odysee/Admin/Stats` at the end of the revalidation, counters reset at restart):
`Catalog` 2, `Search` 0, `Stream` 1 (RSS resolution of the video), `Thumbnails` 0, `Auth` 0; `CodecProbes` 1
(`DynamicSourceFactory`: 2 requests, 626,905 bytes, on a 711 MB file); `RelayRedirects` 2 (the two
`Range 0-1`). No full read.

## Commands (no secrets)

Helpers: `.work/l7/jf.sh` (tokens in `/tmp`, 0600) and `/tmp/v2/*.sh` (outside the repository).

```bash
CI=true VERSION=0.2.0 scripts/package.sh
scripts/test-env.sh down; mkdir -m 0755 docker/test/config/data/plugins/Odysee_0.2.0.0
unzip -q artifacts/package/odysee_0.2.0.0.zip -d docker/test/config/data/plugins/Odysee_0.2.0.0
chmod 0644 docker/test/config/data/plugins/Odysee_0.2.0.0/*; scripts/test-env.sh up
jf.sh a GET /Odysee/Admin/Stats | jq .PrivateChannels
jf.sh u alice GET "/Channels?userId=$ALICE"                       # D1: empty list
jf.sh u alice GET "/Channels/$CANAL/Items?userId=$ALICE"          # 200
jf.sh a POST /ScheduledTasks/Running/<id RefreshInternetChannels>
jf.sh u alice POST "/Items/$V/PlaybackInfo?userId=$ALICE" "$P_OK"
curl -H 'Range: bytes=0-1' "$JF/Videos/$V/stream?static=true&mediaSourceId=$V"   # 206
```

Pitfall encountered: `cp` is an interactive alias on this Mac. A `slots.json` restore did not take place on the
first attempt; use `/bin/cp -f`.

## Residuals and follow-ups

1. **D1**: fixed by `69b0ca4` and revalidated in a container (scenarios 1, 2 and 5 for the channel). Closed.
2. `Images/Primary` rendering exempted: served to anyone who knows the Id, anonymous included (known, ADR-002 §9).
3. API key: `TotalRecordCount` with `limit=0` reveals the number of private items (known).
4. `/Sessions` for a non-administrator with remote control: inconclusive, for lack of a controllable session.
5. Concurrent writes of `playlist.xml` of "Historique Odysee" (single `IOException`, correct content).
6. E1: the key error does not appear in `/Odysee/Admin/Errors`, only in the log.
7. Host: videos under 300 s never in "Continue Watching" (marked as played); `Sessions/Playing` accepted without
   playback.
8. NOT VERIFIED: real Web profile replayed, Android, Android TV.
