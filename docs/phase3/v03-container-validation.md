# Container validation of v0.3.0 (per-channel subscriptions, per-user switch, language)

Date: 2026-11-25 (22:28-22:46), Europe/Paris. Branch `feat/v0.3-ux`, HEAD `d8a4107`.
Environment: `docker/test` (Jellyfin 12.4.0, image `12.4ubu2604-ls60`, arm64). ZIP built with
`CI=true VERSION=0.3.0 scripts/package.sh` → `artifacts/package/odysee_0.3.0.0.zip`
(SHA-256 `d7ae719e…`, DLL + `meta.json`), unzipped into `config/data/plugins/Odysee_0.3.0.0` (folder 0755, files 0644).
`Odysee_0.2.0.0` was removed (copy in `.work/Odysee_0.2.0.0.bak`, outside git), then `docker restart odysee-jellyfin-test`.
`PLUGIN_DIR=odysee-dev`: the dev mount is ignored by Jellyfin.
**Final state (after a last restart at 22:45): v0.3.0.0 installed and `Active`, `Language=en`, `ItemTextLanguage=en`,
`DisabledUserIds` empty, users admin, alice, bob (bob's password unchanged).**

Odysee calls: 27 `Catalog` calls in total, 0 `Search`, 0 `Stream`. 20 of them come from a single listing of
alice's "Channels" folder (see 3, observation O1). No stream was read, not even `Range: bytes=0-1`; playback is
unchanged since v0.2. This file contains no password or token. Ids are truncated.

## Fixes after this validation (2026-11-26)

Branch `feat/v0.3-ux`, commits `6a821a8`..`fca126e`. ZIP rebuilt with `CI=true VERSION=0.3.0 scripts/package.sh`
(final SHA-256 `6da7a5b3…`), reinstalled the same way (DLL + `meta.json` replaced in `Odysee_0.3.0.0`, 0755/0644,
`docker restart`). Final state: v0.3.0.0 `Active`, `Language=en`, `LanguageEpoch=2`, `ItemRatingVersion=2`,
`DisabledUserIds` empty, users admin, alice, bob (the throwaway user `dave` was created then deleted). Odysee calls
during these checks: at most 3 `Catalog` calls per server run (dave's first Trending listing, alice's Subscriptions
re-listings), 0 `Search`, 0 `Stream`.

| # | Fix | Verified in the container |
|---|---|---|
| D1 | `configPage.html`: string form `createElement('input', 'emby-checkbox')`; "Save users" disabled until the list is rendered (also during a save and after a failed reload); visible "Could not load users" message (en/fr) and `console.error`; users loaded even if the settings or statistics fail. Server guard already present (`UserIds` missing or null → 400, covered by `DisabledUsersTests`). Static test in `AdminControllerTests` (no options-object `createElement`, button starts disabled, message in both languages) | **Yes** (Playwright, admin login, Chromium 1254): 4 rows (admin, alice, bob, dave), `is="emby-checkbox"` and upgraded, all ticked. Unticking dave and saving showed the native confirmation, then dave `Disabled`, `HasChannel=false`, his slot 2 purged (6 items + history playlist). Re-ticking and saving re-enabled him without confirmation. 0 console error, 0 page error. With `GET /Odysee/Admin/Users` forced to 500 (route interception): message shown, 0 row, button disabled, a forced click posts nothing. `POST …/Users/Disabled` with `{}`, `{"UserIds":null}`, `{"ConfirmPurge":true}`: 400 each, nothing changed |
| D2 | `LanguageEpoch` (plugin-managed, never taken from a request, +1 when the normalized language changes) is part of `DataVersion` (`8-<language>-<epoch>`) | **Yes**: alice's root listed at 07:44:36 (en), 07:44:39 (fr), 07:44:42 (en): renamed both ways each time, same 6 Ids. A forged `LanguageEpoch=999` in the POSTed configuration was ignored (epoch 0 → 1 → 2). `DisabledUserIds` preserved. 0 Odysee call |
| D3 + R1 | `StoredItemMaintenance` rating cleanup version 2: also unrates the channel entity of every slot and the history playlists registered for the slots, saved with `UpdateToRepositoryAsync` (which also rewrites `playlist.xml`) | **Yes for the playlists**: log `Odysee channels and history playlists unrated: 2`; `08ef0c92` and `afd12e47` have `OfficialRating` and `InheritedParentalRatingValue` NULL in the database and no `ContentRating` in their `playlist.xml`. **Channel entities: unit test only**, the 32 entities were already NULL since the manual "Refresh channels" run, and an administrator cannot edit another user's private channel through the API (404). The orphan v0.2 playlist `c1c57a05` (R2, not registered for a slot, never matched by name) keeps `PG-13` |
| O2 | Root cause: `ILibraryManager.ItemAdded`/`ItemUpdated` are never raised for channel items (`LibraryManager.cs` L2504-2512, L2732-2740, v12.4: `SourceType != Library` is skipped), so the history handlers on those events were dead code (removed). Two more causes found in the container: `IUserDataManager.GetUserData` reads only the rows held by the item object, empty on a recreated video (`UserDataManager.cs` L369-375), and the cached playlist object (`GetItemById`) kept the links the database had dropped when the videos were deleted, so the playlist looked up to date. Fixes: `HistoryResyncSignal` raised by `RetentionService` after each "Kept" listing (debounced pass, then a second pass 2 min later); `GetUserDataBatch`; playlist entries read through `IPlaylistManager.GetPlaylistForUser` (like `GET /Playlists/{id}/Items`), stale cached links removed with the others | **Yes**, final build: alice's history had 7 videos; heart removed at 08:09:50 → 2 left (the 5 videos of the sub-folder deleted, `404`); `Retention (removed)` at 08:10:23, resync requested, 7 watched at 08:10:33, playlist back to 7 entries (no duplicate) at 08:10:34, without any user-data save. The earlier builds failed this check, which led to the two extra fixes |
| R3 | Purge: `DeleteFileLocation=true` only when the playlist folder sits directly in the host's playlists folder (`BasePluginFolder`, `CollectionType=playlists`) and holds nothing but `playlist.xml` (no symlink); otherwise unchanged | **Yes**: dave's folder `playlists/Odysee history1` was deleted with his playlist (`Deleting item path, Type: Playlist`); the other 4 folders are untouched. The older leftover `playlists/Odysee history` (bob's, purged by the previous build) is still on disk |
| O1 | Not changed: the first listing of "Channels" still makes one `Catalog` call per channel folder for the thumbnails | Documented only |


| # | Scenario | Verdict |
|---|---|---|
| 1 | Upgrade 0.2.0 → 0.3.0 | **PARTIAL**: plugin Active, no plugin error, channels, history and resume kept, videos and folders unrated. The **channel entity kept `PG-13`** until the host task "Refresh channels" ran (D3). History playlists stay `PG-13` (R1) |
| 2 | Language en/fr | **PARTIAL**: en by default, en→fr OK everywhere (Ids unchanged). **fr→en: folder names stayed French** until the cache key changed (D2, up to 3 h). Admin page en/fr OK, Users and Language sections present, no console error. `[Paid]`/`[Members]`: not observed |
| 3 | Per-channel Subscriptions | **PASSED**, with a gap when a heart is removed: video briefly 404 and missing from the history playlist (O2) |
| 4 | Per-user disable | REST API: **PASSED** (including purge of a history playlist and of a watched video). Admin page: **FAILED**, no user rows are rendered (D1) |
| 5 | Health | **PASSED** |

## Defects

### D1 (blocking for the admin page): user rows never rendered

**Observed.** On the page (`#/configurationpage?name=Odysee`, admin, Chromium via Playwright), the "Users" /
"Utilisateurs" section shows its text and the "Save users" button, but `#odyUsers` has 0 children. Neither the rows
nor the "no users" text appear. `GET /Odysee/Admin/Users` answers 200 with 3 users. There is no console error and
no `pageerror`. This happens in both en and fr. An administrator therefore cannot disable or re-enable anyone from
the page. Worse, from reading the code (`configPage.html` L419-432): `saveUsers` returns early only when `users` is
null, and `users` is already assigned (L398). Clicking "Save users" on the broken page would therefore post
`UserIds: []` and **silently re-enable every disabled user**, with no confirmation (not clicked here).

**Cause (reproduced in the page).**
- `src/Jellyfin.Plugin.Odysee/Configuration/configPage.html` L408 calls
  `document.createElement('input', { is: 'emby-checkbox' })`.
- jellyfin-web 12.4 overrides `document.createElement` with its web-components polyfill
  (`node_modules.webcomponents.js.bundle.js`). That override expects the second argument to be a string.
- Run in the page, this exact call throws `TypeError: t.toLowerCase is not a function`.
  `document.createElement('input', 'emby-checkbox')` succeeds and gives
  `<input is="emby-checkbox" type="checkbox">`.
- The exception rejects the `loadUsers()` promise. The rejection handler of the `pageshow` chain (L450) only hides
  the loading message, so nothing is logged.
- Introduced by `a872f40`. `56b86fe` kept the call. Unit tests cannot see this because they run without jellyfin-web.

**Suggested fix (not applied).** Use the string form, or create a plain `input` and call
`setAttribute('is', 'emby-checkbox')` before attaching it. Log or toast the rejection in L450. Re-check in a real
browser.

### D2: switching back to a language used in the last 3 h does not rename the folders

**Observed.**
- **en → fr** (22:32:26): alice's root folders were renamed immediately with the same Ids. `46abd80d` Search →
  Recherche, `6d09f397` Trending → Tendances, `b881f957` Subscriptions → Abonnements, `bdbe45b5` Channels → Chaînes,
  `d2ac0d5f` Kept → Conservées, `e6ce036c` Recent → Récents.
- **fr → en** (22:34:41): the history playlist and the video descriptions went back to English. The folders were
  still French at 22:35:05. They became English only at 22:38:57 (`DateLastSaved` of `6d09f397`). By then alice's
  heart changes (scenario 3) had bumped her slot's `CacheEpoch`, which changed the cache key. A later
  "Refresh channels" run does not touch folders.

**Cause.**
- `OdyseeChannel.DataVersion` is `"8-" + Language` (`src/Jellyfin.Plugin.Odysee/Catalog/OdyseeChannel.cs` L111).
  It selects the host's 3 h listing cache directory (`ChannelManager.GetChannelDataCachePath` L900-925, v12.4).
- When that cache file is fresh, `GetChannelItems` returns `null` ("came from cache", `ChannelManager.cs` L806-822).
  `GetChannelItemsInternal` then skips `GetChannelItemEntityAsync` (L740-753), so container folders are never
  renamed (L1044-1051).
- Returning to a language already used in the last 3 h hits the old file. Here alice's `8-en` root file is
  `cache/channels/4f19179c…/a335c9b9…/fda1…`, written at 22:32:14 just before the switch to fr. The `8-fr` file is
  `e9e5e5b8…/fda1…`, written at 22:32:55.
- Without a cache-key change, the folders stay stale until that file expires (3 h). The admin page text ("folder names follow at the next
  navigation") is therefore wrong for a fast back-and-forth.

**Suggested fix (not applied).** Put a value that changes on every language change into `DataVersion` (for example a
counter persisted with `ItemTextLanguage`), or bump every slot's `CacheEpoch` (used by `GetCacheKey`) when the
language changes.

### D3: the channel entity keeps `OfficialRating=PG-13` after the upgrade

**Observed.**
- After the restart, `/Channels?Fields=OfficialRating` returned `PG-13` for alice (`4f19179c`), bob (`ef7a5032`)
  and admin (`4398b6d2`).
- Folders (7) and videos (22 for alice) had no rating. The log reports
  `Stored Odysee videos rewritten: 93 of 93`.
- After a manual run of the host task "Refresh channels" (`POST /ScheduledTasks/Running/<RefreshInternetChannels>`),
  all 32 channel entities are `NULL` in the database (`DateLastSaved` 21:30:12Z) and in the API.

**Cause.**
- `StoredItemMaintenance` only rewrites videos: `LibraryStoredItemHost.GetOdyseeVideos` uses
  `IncludeItemTypes = Video` (`src/Jellyfin.Plugin.Odysee/Catalog/StoredItemMaintenance.cs` L65-70).
- The host only copies `IChannel.ParentalRating` into the entity in `ChannelManager.GetChannel(IChannel, …)`
  (L499, v12.4). That method runs from `RefreshChannels`, not when an existing entity is read
  (`GetAllChannelEntitiesAsync` L324).
- The default trigger of that task is every 24 h (`RefreshChannelsScheduledTask.GetDefaultTriggers`). An upgraded
  server can therefore keep `PG-13` on the channel for up to 24 h, unless an administrator runs "Refresh channels".

**Impact (inferred, NOT VERIFIED).** A user whose parental limit is below PG-13 would not see the channel during that
window. Security is not
affected.

**Suggested fix (not applied).** Also clear the rating of the registered channel entities in `StoredItemMaintenance`,
or document "run Refresh channels after upgrading".

## 1. Upgrade 0.2.0 → 0.3.0

- Before: `Odysee 0.2.0.0 Active`. One channel per user, all rated `PG-13`. Alice's resume: `d86f5f50`
  (3,898,000,000 ticks). Alice's playlists: `08ef0c92` (1 entry, slot playlist) and `c1c57a05` (empty, see R2).
- After: `Loaded assembly "Jellyfin.Plugin.Odysee, Version=0.3.0.0"` from `/config/data/plugins/Odysee_0.3.0.0/`, then
  `Loaded plugin: "Odysee" "0.3.0.0"`. `/Plugins` shows `0.3.0.0 Active`. `ItemRatingVersion=1`.
- Each user (alice, bob, admin) still sees exactly one "Odysee" channel, with the same Id as before.
- Alice's resume is the same item with the same ticks. The history playlist `08ef0c92` keeps its entry, and the
  `/Items?IsPlayed=true` count is unchanged (8).
- Ratings: see D3 for the channel entity; folders and videos are unrated. The channel's `NULL` survived the
  final restart. In the database, the 3 history playlists
  are still `PG-13` (R1).
- At 22:31 (2 min after start), `SearchPurgeService` removed 20 expired search videos (93 → 73 videos). This is
  the normal search TTL purge. Watched or kept items are not affected.

## 2. Language

- Default: `Language=en`, `ItemTextLanguage=en`. Folders: Trending, Recent, Search, Kept, Subscriptions, Channels,
  "Found channels". The playlist was renamed in place at the first sync, 2 min after start (`08ef0c92`, and admin's
  `afd12e47`: "Historique Odysee" → "Odysee history"). The database holds 71 descriptions with `\nChannel: `.
- Method: `GET /Plugins/{guid}/Configuration` with the admin API key, then change `Language` only (in Python, body
  never printed), then `POST` the complete object. `DisabledUserIds` was checked as preserved.
- **en → fr**:
  - Folders renamed with the same Ids (list in D2).
  - The playlist became "Historique Odysee" (same Id).
  - `Stored Odysee videos rewritten: 71 of 73`. The database shows 71 × `\nChaîne : ` and 0 × `\nChannel: `.
  - The channel name "Odysee" is unchanged.
- **fr → en**: playlist and descriptions went back (71 × `Channel: `, 0 × `Chaîne : `). The folders did not (D2).
- `[Paid]` / `[Members]`: **not observed**. No stored item carries those prefixes; the only `[`-prefixed title is a
  creator's own "[Archive] …". No extra Odysee search was spent on this.
- Admin page (Playwright, Chromium 1254, admin login):
  - in fr: headings Général, Cache, Budget de lecture, Utilisateurs, Statistiques, Dernières erreurs API, Aide.
    "Langue" field = Français. 0 console error at login and on the page.
  - in en: General, Cache, Playback budget, Users, Statistics, Latest API errors, Help. "Language" = English.
    0 console error.
  - The Users and Language sections are present, but the user rows are missing (D1).
  - Cosmetic: the Users and Statistics sections are wider than the form above them.
  - The "Identity key problem" heading is in the DOM but hidden (key OK).

## 3. Per-channel Subscriptions

- Hearts were placed from alice's "Channels" folder (`bdbe45b5`, 20 channels): `POST /UserFavoriteItems/{id}` on
  "Mental Outlaw" and "minutephysics" (`ProviderIds.OdyseeChannel` present).
  - Log: `CreatorFavoritesWatcher: … channel favorite changed, "Subscriptions" to be re-read`.
- "Subscriptions" (`b881f957`) right away: 2 sub-folders, `75720511` Mental Outlaw and `6b3a8602` minutephysics.
  Both had a primary image a few seconds later.
- Each sub-folder: 20 videos, and all 20 description lines are `Channel: <that channel>`. That is 1 `Catalog` call
  each. First opening took 2.05 s and 1.27 s; later openings take 30 ms.
- Removing a heart: alice marked one minutephysics video played (`c4787034`), then `DELETE /UserFavoriteItems/…`.
  The next listing of "Subscriptions" contains only Mental Outlaw; the host removed the `minutephysics` folder.
  - The watched video came back in "Kept" with the **same Id** and `Played=true`
    (`RetentionService: … one claim added`).
  - Between the removal and the first listing of "Kept", `GET /Items/c4787034` answered 404 (O2).
  - The video was **not** added to alice's history playlist `08ef0c92` (still only `d86f5f50` at 22:41:57). It
    appeared (`history of slot 1 updated: 2 videos`) only after another user-data save on it (22:42:45), see O2.
- bob: "Subscriptions" 0, favourites 0. bob's folders have their own Ids.
- Cross access by bob (session token) to alice's 2 sub-folder Ids, compared with a random Guid (status + body
  hash, traceId masked). Routes: `/Items/{id}`, `/Items?ParentId=`, `/Items?ids=`, `/Users/{bob}/Items/{id}`,
  `/Items/{id}/PlaybackInfo`, `/Videos/{id}/stream`, `POST /UserFavoriteItems/{id}`.
  - All identical: 404/404, 400/400, 200 empty.
  - Exception: `/Items/{id}/Images/Primary` for the sub-folder that has an image (200 against 404). This is the
    known exemption for anonymous image rendering (ADR-002 §9).

## 4. Per-user disable

- `GET /Odysee/Admin/Users`: anonymous 401, alice 403, bob 403, admin (API key and session) 200. It lists admin,
  alice and bob with `Disabled`, `HasChannel`, `Id`, `Name`, sorted by name.
- `POST /Odysee/Admin/Users/Disabled`:
  - alice 403, anonymous 401.
  - Admin `{"UserIds":[bob]}` without `ConfirmPurge`, while bob had a channel: **400**
    `Purge confirmation required: …`. Nothing changed.
  - With `ConfirmPurge: true`: 200, bob `Disabled=true, HasChannel=false`.
    - Log: `slot 0 released, purge pending`, then the 7 folders were removed, then
      `Slot 0 purged (7 items): free again`.
    - Stats: `AssignedSlots` [0,1,3] → [1,3].
    - bob had no history playlist at that point. Second cycle (22:43-22:44): bob listed his new Trending (1
      `Catalog` call), marked one video `b4cbe603` played, and got `Odysee history created for slot 0: 1 videos`
      (`ff47eb40`). Disabling without confirmation gave 400 again. With confirmation, the log shows
      `Slot 0: Odysee history playlist deleted` and `Slot 0 purged (7 items)`. The playlist and the video are gone
      from the database (3 playlists left). bob's requests on `b4cbe603` (including `PlaybackInfo` and
      `/Videos/{id}/stream`) and on `ff47eb40` give the same answer as a random Guid on all routes. `Stream` and
      `Catalog` call counts did not change. bob was re-enabled again: same slot, no playlist, and none came back
      after the final restart.
- bob while disabled:
  - `/Channels` and `/UserViews` are empty.
  - His former channel and folder Ids give the same response as a random Guid on all 8 routes above.
    Exception: the channel's `Images/Primary` gives 404 with a different body
    (`"Odysee does not have an image of type Primary"`). That body is the same for any slot channel and for
    anonymous callers: the Image exemption again, low impact, since the 32 slot channel entities always exist.
  - `ody: linux` through `/Items?searchTerm=` and `/Search/Hints`: empty, the same as a nonsense term.
  - Odysee calls: `Catalog`/`Search`/`Stream` unchanged.
- alice was unchanged: 73 items, same channel, same resume.
- Re-enabled with `{"UserIds":[]}`: bob gets slot 0 and the channel `ef7a5032` again (slot entity), with **new**
  folder Ids. Channels, Kept and Subscriptions are empty; Search contains only the empty "Found channels". The old
  folder Ids are still unknown (identical to a random Guid).
- Page checkbox: not rendered (D1).

## 5. Health

- `/UserItems/Resume` (5 runs): alice 17-43 ms, bob 15-44 ms, admin 15-18 ms. The first run of each series is the
  slowest.
- "Subscriptions" (alice): 12-56 ms. A sub-folder: 30-46 ms when cached, 1.3-2.1 s on first opening (1 Odysee call).
  Channel root: 11-61 ms.
- `/Odysee/Admin/Stats`:
  - `Enabled`, `IdentityAvailable`, 0 relays, `BudgetFrozen=false`, no refusals.
  - `PrivateChannels` Assigned 3 [0,1,3], Purging 0.
  - Catalog 26 calls at 22:40 (27 at the end), 0 failures (p50 169 ms, p95 1277 ms). Counters: only `SearchPrefixMiss=2` (bob's
    unprefixed searches).
  - `/Odysee/Admin/Errors` = `[]`.
- Log since restart: 0 `WRN`/`ERR` from `Jellyfin.Plugin.Odysee`. The host `ExceptionMiddleware` logged ERR lines
  on `/Items?ParentId=` and `/Videos/{id}/stream`. They are triggered by the isolation probes and appear in
  identical pairs (target Id and random Guid). There are also `Invalid token` lines on `/socket` from a websocket
  client with a stale token (not from the plugin; the client was not identified).

## Observations

- **O1**: the first listing of a "Channels" folder starts one `Catalog` call per channel folder, through
  `OdyseeImageProvider` (20 calls in about 8 s here) to fetch the thumbnails. Later listings make no call. This is
  worth checking against the Odysee budget.
- **O2**: when a heart is removed, the host deletes the sub-folder, and the watched video is unreachable (404) until
  "Kept" is re-read. It then comes back with the same Id and its user data (`Played=true`). It was however
  missing from the history playlist until another user-data save on it. Without that save, it would have waited
  for the next full rebuild (`HistoryPlaylistService.Period` = 6 h, L39).
  - Likely cause (NOT VERIFIED): the debounced sync (10 s) triggered by the played mark ran while the item was
    orphaned, and the item update from the "Kept" re-read did not re-add it.

## Commands (no secrets)

```bash
CI=true VERSION=0.3.0 scripts/package.sh
cp -a docker/test/config/data/plugins/Odysee_0.2.0.0 .work/Odysee_0.2.0.0.bak
rm -rf docker/test/config/data/plugins/Odysee_0.2.0.0
mkdir docker/test/config/data/plugins/Odysee_0.3.0.0
unzip -oq artifacts/package/odysee_0.3.0.0.zip -d docker/test/config/data/plugins/Odysee_0.3.0.0
chmod 0755 …/Odysee_0.3.0.0; chmod 0644 …/Odysee_0.3.0.0/*; docker restart odysee-jellyfin-test
# helper j.sh <anon|admin|alice|bob> <METHOD> <path> [body]: token read from docker/test/.env(.token), never printed
j.sh admin GET /Plugins                                                    # 0.3.0.0 Active
j.sh alice GET "/Channels?userId=$ALICE&Fields=OfficialRating"
j.sh admin POST /ScheduledTasks/Running/<RefreshInternetChannels id>
j.sh admin GET /Plugins/$GUID/Configuration   # then Language changed, full object POSTed back
j.sh alice POST "/UserFavoriteItems/$CREATOR?userId=$ALICE"
j.sh alice GET "/Items?userId=$ALICE&ParentId=$SUBSCRIPTIONS"
j.sh admin POST /Odysee/Admin/Users/Disabled '{"UserIds":["<bob>"]}'                       # 400
j.sh admin POST /Odysee/Admin/Users/Disabled '{"UserIds":["<bob>"],"ConfirmPurge":true}'   # 200
j.sh admin POST /Odysee/Admin/Users/Disabled '{"UserIds":[],"ConfirmPurge":false}'         # re-enable
sqlite3 -readonly "file:docker/test/config/data/data/jellyfin.db?mode=ro" \
  "select Type, OfficialRating, count(*) from BaseItems where ChannelId<>'' group by 1,2;"
```

## Residues

1. **D1**, **D2**, **D3**, **O2**, **R1** (registered playlists) and **R3**: fixed on 2026-11-26, see the table at the top.
2. **R1**: the 3 "Odysee history" playlists (`c1c57a05`, `08ef0c92`, `afd12e47`) are still `PG-13` in the database.
   - Cause: the host sets a playlist's rating from its children (`PlaylistMetadataService`
     `EnableUpdatingOfficialRatingFromChildren`, L49). `BaseItem.UpdateRatingToItems` (L3021, v12.4) keeps the
     current value when no child has a rating (`?? currentOfficialRating`), so the old PG-13 never goes away. The
     plugin does not clear it.
   - Impact (inferred, NOT VERIFIED): hidden from users with a parental limit below PG-13.
3. **R2**: alice owns an orphan empty playlist `c1c57a05`, left over from v0.2 (created 2026-11-24 22:34). It is not
   the slot's playlist, so it is never renamed (still "Historique Odysee").
4. **R3**: the purge deletes the playlist item with `DeleteFileLocation = false`
   (`src/Jellyfin.Plugin.Odysee/Catalog/PrivateChannelMaintenance.cs` L126). That leaves
   `/config/data/data/playlists/Odysee history/playlist.xml` on disk, with the former owner's `OwnerUserId` and no
   items. The playlist did not come back after a restart. NOT VERIFIED: after a full library scan.
5. Test state left behind (2026-11-26 update: alice's heart on "Mental Outlaw" was removed again by the O2 check, and
   7 of her videos are watched): alice's heart on "Mental Outlaw" (Subscriptions has 1 sub-folder); `c4787034` marked
   played and kept; bob marked `b4cbe603` played (since purged); two manual "Refresh channels" runs; bob's folder
   Ids are new (two disable/re-enable cycles); alice's root folders are back to English (admin's were never listed in
   French).
6. Image exemption (ADR-002 §9): `Images/Primary` of a sub-folder is served to anyone who knows the Id. Known.
7. NOT VERIFIED: Android, Android TV; `[Paid]`/`[Members]` labels in each language; the parental-limit impact of D3
   and R1.
