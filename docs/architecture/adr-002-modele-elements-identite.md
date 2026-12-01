# ADR-002 — Item model, identity, retention, per-user content, search, restricted content

Amended on 2026-11-20 (security review)

Amended on 2026-11-22 (L0 results)

Amended on 2026-11-23 (L7 results)

Amended on 2026-11-24 (v0.2.0 step A: one private channel per user, §9; replaces §1 "channel name", §2, the
parentless folder of §3 and the parentless search folders of §7)

- Status: **proposed** (phase 2, 2026-11-20), amended by the phase 2 security review (findings RS-H1, RS-M3,
  RS-M4, RS-M5, RS-M6, RS-F1, RS-F7, RS-F9), then by the results of batch L0 (`docs/phase3/l0-results.md`, L0.6 and
  L0.9) and the human decision of 2026-11-22 on "Continue Watching" (`docs/decisions.md`)
- Author: Jellyfin architect
- References: phase 0 audit (M4, M5, M6), `prototype-results.md` (lines 2, 8, 9b-9d), `jellyfin12-study.md` §2, §3, §6,
  phase 2 security review, `docs/phase3/l0-results.md` (batch L0, 2026-11-20 and 2026-11-22).

Conventions: `File.cs Lx` = jellyfin v12.4 (`83d0d0e`). The findings of the phase 2 security review are
prefixed `RS-` (RS-H1, RS-M1 to RS-M9, RS-F1 to RS-F10) so as not to confuse them with those of the phase 0 audit
(M1 to M6, F1 to F11).

## Context

### Channel mechanics in v12.4 (read in the code)

- **Identity.**
  - Item Id = `GetNewItemId(externalId + channelName + "16", typeof(T))` (`ChannelManager.cs` L941-951);
    channel Id = `GetNewItemId("Channel " + Name, typeof(Channel))` (L604-609).
  - `GetNewItemId` = MD5 of `type.FullName + key`. The key is lowercased if case-sensitive Ids are
    disabled (`LibraryManager.cs` L797-816): a lowercase hexadecimal `claim_id` is not affected.
  - With `ExternalId = claim_id` (prototype), the Id is **computable without a secret**. Yet some routes answer without
    authentication depending on whether the item exists: `GET /Items/{id}/Images/{type}` (`ImageController.cs`
    L552-553, no `[Authorize]`) returns 200 or 404, and an unknown Id on `/Videos/{id}/stream` throws
    `ResourceNotFoundException` (`StreamingHelpers.cs` L110-111), rendered as a 404 `text/plain` "Error processing
    request." (`ExceptionMiddleware.cs` L93-98, L132). A computable Id therefore gives an **anonymous oracle** of what the
    household watched or searched (security review, RS-M3). Fixed in §1.
  - The UserData keys of a channel item are `[ExternalId, Id]` (`BaseItem.cs` L1766-1778): changing the formula
    of the `ExternalId` would orphan all existing resume positions.
- **One item = one database row, with a single `ParentId`.** Each listing of a folder reassigns the parent
  (`forceUpdate` if `ParentId` differs, `ChannelManager.cs` L1088-1096).
- **Purge per folder.** After each fresh listing, `existingIds = _libraryManager.GetItemIds(query)`, then
  deletion of any child absent from the new result (`ChannelManager.cs` L755-776).
  - `query` carries the user. `GetItemIds` then only applies `AddUserToQuery` (`LibraryManager.cs` L1910-1918):
    parental control, tags, libraries. There is no filtering by owner.
  - `DeleteItem` also deletes a folder's children **recursively**, as well as the metadata folder where the
    copied thumbnails are located (`LibraryManager.cs` L553-605).
- **3 h listing cache** per (channel, user if `IHasCacheKey`, folder) (`ChannelManager.cs` L97, L806,
  L905-916). During these 3 h, the folder is read from the database, and the channel is not called.
  - The cache file name only depends on the channel Id, the MD5 of the folder's `ExternalId`, the
    `IHasCacheKey` key, `DataVersion` and the sort order (`GetChannelDataCachePath`, `ChannelManager.cs` L900-935).
  - If the file is less than 3 h old, `GetChannelItems` returns `null` (L810-826, L835-850): **no item is created
    nor purged**, and only the children present in the database are returned.
  - A folder refreshed "on demand" twice in under 3 h therefore does not see its second refresh.
- **Global lock**: all listings of all channels are serialized (`ChannelManager.cs` L54, L833). A reentrant call
  to `GetChannelItemsInternal` **from** `IChannel.GetChannelItems` would therefore block indefinitely.
- **User data (UserData).**
  - Keys of a channel item: `[ExternalId, Id]` (`BaseItem.cs` L1766-1778).
  - When an item is deleted, its UserData is **detached** (`ItemId = PlaceholderId`,
    `ItemPersistenceService.cs` L94-132), then **reattached** when an item with the same key is recreated and refreshed
    (`ItemPersistenceService.cs` L221-305, called by `MetadataService.cs` L317). The refresh is queued
    when a channel item is created (`ChannelManager.cs` L1188-1191). **VERIFIED (L0.6, 2026-11-22)**: item
    purged then recreated under the parentless folder, `PlaybackPositionTicks=30198111270` reattached after the
    refresh, effective resume in Firefox at 3,019.8 s (Q10 answered).
  - `CleanupUserDataTask` (90 days) has no default trigger (`jellyfin12-study.md` §6).
- **Database cleanup**: `CleanDatabaseScheduledTask` only deletes items whose `ParentId` is
  set **and** points to a missing item (`BaseItemRepository.TranslateQuery.cs` L970-973,
  `CleanDatabaseScheduledTask.cs` L47-101). **A parentless folder and its children survive.** **VERIFIED (L0.6,
  2026-11-22)**: folder and child intact after the library scan (post-`CleanDatabaseScheduledTask`
  task), "Actualiser les chaînes" (refresh channels) and a full restart.
- **Top-level parent and user queries** (read in the code, confirmed by L0.6):
  - `GetTopParent()` looks for the first `IsTopParent` ancestor (`Channel`, `BasePluginFolder`…) (`BaseItem.cs`
    L770-794, L2948-2956). An item whose parent chain does not contain the channel therefore has `TopParentId = NULL`;
  - any recursive user query without `ParentId` or `ItemIds` ("Continue Watching", home rows, global
    filters) receives `TopParentIds = the user's views` (`LibraryManager.AddUserToQuery` L2097-2120);
  - **an item under a parentless folder is therefore excluded from these queries**. VERIFIED (L0.6, 2026-11-22): kept
    item and search folder item absent from `/UserItems/Resume`, from
    `/Items?Recursive=true&Filters=IsResumable` and from `/Items?Recursive=true&IncludeItemTypes=Video`; visible
    only by their Id (`/Items?ids=`, `/Users/{id}/Items/{id}`). Control: a "Trending" item written through the
    same path appears in `/UserItems/Resume`.
- **Available events**:
  - `IUserDataManager.UserDataSaved` (`IUserDataManager.cs` L20);
  - `ILibraryManager.ItemRemoved` (`ILibraryManager.cs` L46);
  - `ISessionManager.PlaybackStopped` (`ISessionManager.cs` L37).

  Reading user data: `IUserDataManager.GetUserData(User, BaseItem)` (L47).
- **Parental control**: `ChannelItemInfo.OfficialRating` (`ChannelItemInfo.cs` L39) is copied onto the item
  (`ChannelManager.cs` L1039) and evaluated by `BaseItem.IsParentalAllowed` (`BaseItem.cs` L1898-1950). The channel's rating
  comes from `IChannel.ParentalRating` (`ChannelManager.cs` L499, L523-530).
- **Search**:
  - `ItemsController` passes `HttpContext.RequestAborted` to the search manager (`ItemsController.cs` L370);
  - `SearchManager` runs internal providers in parallel with SQL and ignores their exceptions
    (`SearchManager.cs` L78-121, L300-321);
  - the results of an internal provider are **not** filtered by rights (`jellyfin12-study.md` §3.2).
- **Jellyfin playlists**: visible only to their owner, unless shared or `OpenAccess`
  (`Playlist.cs` L234-260). The official `IPlaylistManager` API offers `CreatePlaylist` (L27),
  `AddItemToPlaylistAsync` (L67) and `RemoveItemFromPlaylistAsync` (L75).

### Prototype findings

- Items that left a folder disappear from "Continue Watching" (`prototype-results.md`,
  findings).
- Search creates one permanent folder per term, with no purge. The term is in clear text in `ExternalId`, and the folder
  Id is computable from the term (audit M5).
- The first search call only returns items already in the database (line 8).
- No mature content filter in search, no `OfficialRating` (M4).
- Paid and members-only content is excluded, without an explicit error (M6, §5.2/§7.4 not satisfied).

### Findings of batch L0 (`docs/phase3/l0-results.md`, throwaway prototype, Jellyfin 12.4.0 in container)

- **L0.6, retention**: same Id after recreation, resume position reattached, second recreation in under 3 h thanks to the
  generation suffix (`retention:2`, `gen=2`), survival of cleanup, channel refresh and restart.
  **Refuted on a single criterion**: the recreated item does not appear in "Continue Watching" (`TopParentId = NULL`, fact
  above). Same finding for any item of a search folder.
- **Human decision of 2026-11-22** (`docs/decisions.md`, last line): this limitation is **accepted and
  documented**, rather than a shared "En cours" folder that would expose to each user what the
  others are watching (option A of L0.6 rejected). Options C (per-user playlist) and D (child folder of the channel, which
  amounts to A) are not retained; C was not prototyped.
- **L0.9, first search call almost empty**: two causes measured (see §8).

## Decision

### 1. Identity

| Element | Value | Rule |
|---|---|---|
| Channel name | `"Odysee"` | **Never change it**: it goes into the Id of all items and of the channel |
| .NET type | `Video` (`ContentType = Clip`, `MediaType = Video`) | Never change it (same reason); appears in the "Vidéos" row of the search (`jellyfin12-study.md` §3.4). `Clip`: see §6 bis |
| `ChannelItemInfo.Id` hence `ExternalId` (**RS-M3**) | `hex(HMAC-SHA256(identityKey, "odysee:item:" + claim_id))[0..32]` (32 lowercase hexadecimal characters) | Stable as long as the key is stable, key of the UserData, **not computable without the key**. The Jellyfin Id (`GetNewItemId(ExternalId + "Odysee" + "16")`, `ChannelManager.cs` L941-951) therefore is not either |
| `ProviderIds["Odysee"]` | `claim_id` | Allows finding an item's claim (§1 b). Visible only to authenticated users who see the item |
| Id of fixed folders | `trending`, `recent` | Public constants (public content, no oracle) |
| Id of the retention folder | `ExternalId = retention:<generation>` (§3 bis); Jellyfin Id of the folder (created by the plugin, §3) = Guid drawn from the first 16 bytes of `HMAC-SHA256(identityKey, "odysee:folder:retention")` | Constant analyzable prefix, suffix incremented at each refresh; Id not computable without the key |
| Id of per-user folders (phase 5, §4) | `u:<HMAC-SHA256(identityKey, "odysee:folder:user:" ‖ userId)[0..26] in base32>:<list>:<generation>` | Analyzable `u:` prefix, opaque part under the "folder" domain |
| Id of search folders | `search:<fingerprint>:<random>` (§7) | Never the term in clear text; fingerprint under the search key (§7), distinct from the identity key |

Domain separation: `"odysee:item:"` for items, `"odysee:folder:"` for folders, `"odysee:check"`
for the check value (§1 a). The same input never produces the same digest in two domains.

A unit test pins the formula with a **fixed test key** (expected value for a given `claim_id` and key).
Any change to the name, type, domain or truncation makes the CI fail.

#### 1 a. Identity key (`DataPath/odysee/keys/identity.key`)

- `DataPath` always means `IApplicationPaths.DataPath`, resolved at runtime: it is `/config/data/data` in the
  LinuxServer image, and not `/config/data` (VERIFIED, L0.8, 2026-11-22; see ADR-004, Context).
- 32 random bytes (`RandomNumberGenerator`), created at first startup only.
- `DataPath/odysee` and `keys/` folders created with **0700** before any file, file with **0600** from creation
  (`UnixCreateMode`, temporary file included), atomic write (temporary file in the same folder, flush, then
  rename). Same rules as ADR-004 §3 (RS-M7).
- Never in `PluginConfiguration`, never logged, never returned by an API.
- **Never silently regenerated.** A new key changes all `ExternalId`s, therefore orphans all
  resume positions (`BaseItem.cs` L1766-1778) and creates duplicates. At startup:

  | Situation | Behavior |
  |---|---|
  | Key missing, no Odysee item in the database, no check value in the configuration | First startup: key created, check value `hex(HMAC(key, "odysee:check"))[0..16]` (non-secret) written to `PluginConfiguration` |
  | Key unreadable, of the wrong size or with permissions that cannot be fixed | **Channel disabled** (`IsEnabledFor` false, search silent, relay refused), error at startup, alert on the administration page (ADR-006) |
  | Key missing **while** Odysee items exist in the database or a check value is configured (case of a restore: Jellyfin's backup does not copy `DataPath/odysee`, `BackupService.cs` L407-456, whereas the restore copies back `Data`, L156) | Same: channel disabled and alert. The administrator restores the file, or explicitly accepts a new key (administration action that announces the loss of resume positions) |
  | Key present but inconsistent: different check value, or `HMAC(key, claim)` different from the `ExternalId` for a sample of 5 Odysee items in the database (claim read from `ProviderIds["Odysee"]`) | Same |

- **Only items in the new format count** for these checks: an "Odysee item in the database" is an item
  of the Odysee channel whose `ExternalId` has the new form (32 lowercase hexadecimal characters). Items inherited from the
  prototype (`ExternalId` = 40-hexadecimal `claim_id`) trigger neither the missing-key alert nor the consistency
  sample. They are leftovers of the test environment: they are purged at the next listing (`deadIds`), and their
  resume positions are lost (test environment only, no installation outside testing exists).
- The key must appear in the backup and restore documentation (ADR-004 §3).

#### 1 b. Finding the claim from the `ExternalId`

- The dynamic callback receives `item.ExternalId` (`ChannelManager.cs` L392-393), which is no longer the claim. The plugin
  computes the Jellyfin Id with `ILibraryManager.GetNewItemId(externalId + "Odysee" + "16", typeof(Video))`
  (`ILibraryManager.cs` L545), reads the item (`GetItemById`, L201), then `ProviderIds["Odysee"]`.
- It validates the claim format (40 lowercase hexadecimal characters) and checks **in constant time** that the truncated
  `HMAC(key, "odysee:item:" + claim)` equals the `ExternalId`. Otherwise: empty list, no network call.
- A bounded in-memory dictionary (`ExternalId → claim`, filled at mapping time) avoids the database read in the usual
  case; it is only a cache, the HMAC check always applies.
- Same rule for the image provider (ADR-005 §1) and for retention (§3).

#### 1 c. Anonymous refusals indistinguishable from an unknown Id

- For an **anonymous** request (no `Jellyfin-UserId` claim), **any refusal by the plugin** on an Odysee item
  produces exactly the response of an unknown Id: the plugin throws `ResourceNotFoundException`
  (`MediaBrowser.Common/Extensions/ResourceNotFoundException.cs` L8), which the host renders as a 404 `text/plain`
  (`ExceptionMiddleware.cs` L93-98, L132). Never a distinctive 401 or 403 (ADR-003 §3a). **Amended on
  2026-11-23 (L7 results)**: for the stream routes, the plugin runs the host's action with a random Id instead of
  throwing the exception, which reproduces the "unknown Id" response specific to each route (parity verified on
  16 routes, ADR-003 §3a).
- The refusal of an authenticated user for lack of visibility (`IsVisibleStandalone` false) follows the same rule.
- Limit: `GET /Items/{id}/Images/{type}` stays anonymous in the host (`ImageController.cs` L552-553); the plugin does not
  filter it, because clients load images without a token. The protection relies on the non-computable Id.

### 2. Channel tree: identical for all users

- Root (without `IHasCacheKey`): **"Trending"** and **"Recent"**, 20 items each. `ChannelManager` passes neither
  `StartIndex` nor `Limit` (`jellyfin12-study.md` §2.1), so each folder returns its full list.
- **No folder specific to a user in the channel tree**, neither at the root nor below it. Proof, through the
  purge described above:
  1. Bob's listing computes `existingIds` over the children visible to Bob;
  2. Alice's own folders are visible to Bob (no owner filter);
  3. they are therefore absent from Bob's result, then deleted with their children.

  Each listing by a user would thus erase the other users' folders, which detaches their UserData and erases
  their thumbnails.
- Sub-folders per Odysee channel (public catalog): later, under a fixed folder, if they are shared by all.

### 3. Retention: items with progress no longer disappear

**Mechanism: retention registry + hidden parentless `retention` folder, rebuilt after each deletion.**

1. **Registry** (`RetentionRegistry`, file `DataPath/odysee/retention.json`, permissions 0600).
   - It contains a list of `claim_id`s with their date of last activity. **No user Id.**
   - It is fed by `IUserDataManager.UserDataSaved` for Odysee items whose state becomes "resume in
     progress" (`PlaybackPositionTicks > 0` and not watched), "watched" or "Jellyfin favorite".
   - The plugin only reads `UserItemData`: it never writes to the UserData and never modifies the database
     directly.
2. **`retention` folder**: parentless `Folder`, `ChannelId` = Odysee channel, `ExternalId = "retention:<n>"`
   (generation, see §3 bis), neutral name. It is created by `ILibraryManager.CreateItem(folder, null)`, like the prototype's search folder, which
   proved visible and readable in container (line 8). It is invisible in navigation, and protected from
   `CleanDatabaseScheduledTask` (no parent, so never a "dead parent"). VERIFIED (L0.6, 2026-11-22): child
   recreated with `ParentId` = `retention` folder, folder and child intact after cleanup and restart.
3. **Folder content** (`GetChannelItems(FolderId = "retention")`): the registry's claims **that are not in the
   database, or that are already children of `retention`**. They are hydrated by `claim_search` with `claim_ids`, in batches of
   50, with no stream call. This rule never "steals" an item still present in "Trending" or in a
   search (no pointless parent switch). An item already a child of `retention` stays in the result as long as
   it is in the registry, otherwise it would be purged.
4. **Trigger**: `ILibraryManager.ItemRemoved` for an Odysee item whose claim is in the registry. The plugin
   waits 30 s (debounce), then launches in the background `IChannelManager.GetChannelItemsInternal(ParentId =
   retention)`.
   - The item is recreated with the **same Id** and the same `ExternalId` (HMAC of the claim under the identity key, §1; the
     registry only contains `claim_id`s, the `ExternalId` is recomputed); its UserData is reattached at
     refresh (fact cited above). If the identity key is missing or inconsistent (§1 a), retention
     is suspended along with the channel.
   - **The recreated item no longer appears in "Continue Watching"** (nor in the other recursive user queries),
     durably and no longer "for a few seconds": its `TopParentId` is null (Context, L0.6). Limitation
     accepted by the human on 2026-11-22 (point 6).
   - **Never a reentrant call** from `GetChannelItems` (global lock, L54/L833).
   - A daily task also goes over the folder again, to catch up on a missed event, for example at restart.
5. **Registry pruning** (daily task). A claim is kept if at least one user
   (`IUserManager.GetUsers()` + `IUserDataManager.GetUserData`) has on it:
   - a resume in progress;
   - a "watched" less than 30 days old (administrator setting);
   - a Jellyfin favorite.

   Ceiling: 2,000 claims, the oldest being removed first. A claim removed from the registry is purged from the folder
   at the next listing. Its UserData stays detached, then reattached if the item ever reappears.
6. **Access point for the user: accepted limitation (L0.6, human decision of 2026-11-22).**
   - **What retention guarantees**: the same Id, the progress (`PlaybackPositionTicks`) and the resume. When
     the user reopens the video, through the global search or through any path that designates it by its Id, playback
     restarts from the position recorded by Jellyfin. VERIFIED (L0.6, 2026-11-22).
   - **What it does not guarantee**: a kept item (that left "Trending" or "Recent") or one found by
     search **does not appear in the "Continue Watching" row**. VERIFIED (L0.6, 2026-11-22), cause in the Context.
     An item still present in "Trending" or "Recent" appears there normally (`prototype-results.md`
     line 9b, L0.6 control).
   - The global "Favoris" and "Vus" filters rely on the same type of recursive query: these items are
     **very probably excluded from them too** (inferred from the same `TopParentIds` filter; absence observed in
     `Filters=IsResumable` and `IncludeItemTypes=Video`, the "Favoris" and "Vus" filters themselves **NOT VERIFIED**).
     They are therefore not presented as access points.
   - **There is no navigable "En cours" folder in the channel.** This folder would be common to all
     users: Bob would see there what Alice is watching (leak, reason for the human's choice); a per-user version
     would be purged by the others (§2).
   - The limitation appears in the user documentation and in the requirements matrix (README §4).

### 3 bis. Folders refreshed on demand: generation suffix (against the 3 h cache)

- **Problem**: an on-demand refresh (retention, relaunched search, per-user lists) arriving
  less than 3 h after the previous one hits a fresh cache file. It recreates nothing (fact cited in the Context).
  Without a fix:
  - a kept item deleted a second time would not be recreated (its resume position would stay detached);
  - a search purged then relaunched within 3 h would be empty.
- **Decision**: the `ExternalId` of these folders carries a **generation suffix**, and the channel parses the prefixes
  (`retention:`, `search:`, `u:`) while ignoring the suffix.
  - **Retention**: before each refresh, `ExternalId` goes from `retention:<n>` to `retention:<n+1>`, through the
    official API (`folder.UpdateToRepositoryAsync`). The folder Id does not change, the cache file name
    changes. The counter `n` is persisted in the registry.
  - **Search**: `search:<fingerprint>:<random>`, with a new random value at each folder creation. The (user, term) → folder
    mapping stays in memory (§7).
  - **Per-user lists** (§4): same treatment.
- **Rejected**: a counter in `IHasCacheKey`. It would invalidate the cache of **all** folders, including
  "Trending", hence purges and recreations in series.
- The old cache files, which are small, are deleted by `DeleteCacheFileTask` after 30 days
  (`DeleteCacheFileTask.cs` L83-87).
- **VERIFIED (L0.6, 2026-11-22)** for retention: second deletion 4 min after the first, recreation through
  `retention:2` (`gen=2`), same Id. The reverse check (without suffix, recreation blocked by the 3 h cache) was not
  replayed: it remains **inferred from the code** (Context).

> §5.4 forbids creating an independent favorites system. The Jellyfin favorite is a native server mechanism:
> it is not created by the plugin, which only uses it to keep the item from disappearing. It is never
> presented as an Odysee favorite.

### 4. Per-user content (subscriptions, Odysee favorites, playlists, history): design for phase 5 onwards

- **In V1: no per-user content.** Anonymous mode alone is available while waiting for the `client_id`
  (`docs/decisions.md`, 2026-11-19).
- **Design retained for what follows** (to be prototyped at batch L5-0):
  1. **Materialization**: a hidden parentless folder **per user and per list**, with
     `ExternalId = "u:<opaque user fingerprint>:subs:<generation>"` (HMAC of the user Id under the identity
     key, domain `"odysee:folder:user:"`, §1).
     - Its purge only touches its own children.
     - Items are shared: they are public Odysee metadata.
     - The same claim present for Alice and for Bob changes parent at each listing. If it is purged from a folder, it
       is recreated at the other user's next listing, and its resume position is kept thanks to the reattachment by `ExternalId` and
       the retention registry.
     - This parent movement is **accepted** and measured in the prototype.
  2. **Navigation**: a **Jellyfin playlist per user**, owned by that user ("Odysee —
     Subscriptions"), maintained by the plugin through `IPlaylistManager`. It is only visible to its owner
     (`Playlist.cs` L234-260).
     - Alice's membership of her subscriptions is thus never exposed to Bob.
     - The priority clients display playlists in their native views: **NOT VERIFIED** for Android TV.
  3. **Never any materialized private content**: unpublished collections, `c:unlisted` content, raw
     Odysee history. Any item in the database is visible to everyone who sees the channel (`jellyfin12-study.md` §2.3).
  4. **Consequence for resume**: progress stays per user (UserData), independent of the folder or
     playlist that brought the item into the database. It survives parent changes thanks to the registry (§3).
  5. **Purge on disconnection or user deletion (RS-M6)**: explicit list, executed after the
     tombstone of the secret store has been passed (ADR-004 §4):
     - the user's Odysee playlist(s) (`IPlaylistManager`);
     - their `u:` folders (`ILibraryManager.DeleteItem`, children included);
     - their search folders (§7) and their fingerprint → term entries;
     - their cache entries indexed by their fingerprint (ADR-004 §5) and their quota counters.
- **Rejected**: a user-specific `FolderId` under a common folder, with `IHasCacheKey` (cross purge, §2).

### 5. Mature content (M4)

- **Excluded by default everywhere**, and this is not adjustable by a user.
  - Catalog: `claim_search not_tags`, with the frontend's mature list (`FE/ui/constants/tags.ts`). The prototype
    only took part of it (`mature`, `nsfw`, `porn`, `xxx`); the full list is to be copied by the Odysee
    expert, its completeness is **NOT VERIFIED**.
  - Search: `nsfw=false` on the lighthouse side (`api-inventory.md` §2.1).
  - **Defense in depth**: the guard re-evaluates the normalized tags (ADR-003 §9) at mapping and at read time.
- **Documented limit**: only the claim's tags are seen. An entire channel marked mature, or a badly
  tagged video, passes the filter.
- **Note v0.3.0 (2026-11-25): A4 repealed by the user.** No `OfficialRating` is set any more (videos,
  folders, channel: `ParentalRating = GeneralAudience`, i.e. a null rating, `ChannelManager.cs` L523-532, v12.4); the
  setting is removed. The host only copies `OfficialRating` onto a NEW item (`ChannelManager.cs` L1027-1040):
  items already in the database are cleaned once by `StoredItemMaintenance`. Consequence: a profile that blocks
  "unrated items" does not see Odysee content. The paragraph below is historical.
- **`OfficialRating`** (historical, v0.1-v0.2): each item receives a fixed rating, chosen by the administrator, and the channel the
  same `ParentalRating`.
  - Reason: unrated content depends on each user's "block unrated items" setting, whereas
    a rating lets the parent restrict access by the usual maximum age.
  - **Proposed default value: `PG-13`** (third-party, unmoderated generated content). This is **human decision A4**.
  - Search items, parentless in navigation, carry their own rating: they depend on no
    inheritance.

### 6. Paid, members-only, rental content: displayed as unavailable

- **Decision**: when such a claim appears in a result (search, and later channels or subscriptions), it is
  **displayed as unavailable** rather than hidden:
  - title prefixed `[Payant]`, `[Membres]` or `[Location]`;
  - first line of the description: "Contenu payant sur Odysee : lecture impossible dans Jellyfin. Aucun achat
    n'est jamais effectué par Jellyfin." (Paid content on Odysee: playback impossible in Jellyfin. No purchase
    is ever made by Jellyfin.), followed by the odysee.com link;
  - tag `odysee:indisponible`;
  - **no playback source**: the dynamic callback returns an empty list after the guard (ADR-003 §2), never
    calling `get` nor the RSS route;
  - `PlaybackInfo` returns `NotAllowed` (ADR-003 §7).
- This is the best possible answer to §5.2/§7.4 with native clients. The "Lecture" (Play) button stays displayed by the
  clients (the server cannot hide it), but it produces an explicit error, and the title announces
  the unavailability before the click.
- "Trending" and "Recent" keep `fee_amount "<=0"` and `not_tags c:*` on the query side: these lists serve to
  discover playable content. Administrator setting "Display paid and members-only content as
  unavailable" (enabled by default; disabled, they are excluded as in the prototype): **decision A5**.
- `c:unlisted` (unlisted) and scheduled content stay **excluded**. Unlisted content must not
  be exposed, and scheduled content does not yet have a public existence.
- The odysee.com link of the description is **built by the plugin** from the validated name and `claim_id`
  (guard, ADR-003 §9), never copied from a publisher field (§6 bis).
- **For a connected user (phase 5) with a purchase or membership**: playback stays **impossible**.
  - Server-to-server playback of protected content is not verified and is probably blocked
    (`api-inventory.md` §7); the RSS route returns 404 for these claims (§4.3).
  - The rights can be *read* (`customer/list`, `membership_v2/check`), and the message can say so ("acheté sur
    Odysee — lecture impossible via Jellyfin" (purchased on Odysee — playback impossible via Jellyfin)).
  - Requirement §1.8: **partial** (display and verification of rights possible, playback impossible without an
    official Odysee route).

### 6 bis. Produced fields: no publisher URL, plain text, no host probe (RS-F1, RS-F7)

- **No publisher-supplied URL in any produced field** (`ChannelItemInfo` and `MediaSourceInfo`), and not
  only in `ImageUrl` (ADR-005 §1). In particular `People`: `PersonInfo.ImageUrl` would be copied onto the Person
  entity (`LibraryManager.cs` L3915-3921, called by `ChannelManager.cs` L1165-1167), then downloaded by
  `ConvertImageToLocal` via `GET /Persons/{name}/Images/{type}`, an anonymous route (`ImageController.cs` L1176-1177): this is
  E1 through another door. The plugin does **not** fill `People` in V1; the Odysee channel goes into `Studios` (text).
- **Reflection test**: it walks all properties of type `string`, collection of `string` or nested object
  (`PersonInfo`, `MediaSourceInfo`, `MediaStream`) of the objects produced by `ClaimMapper` from a fixture in which
  **every** publisher text field contains a trap URL (`https://piege.invalid/…`), and fails if the trap string
  appears anywhere other than in the whitelist:
  - `Overview`, after conversion to plain text (below), where the URL is only non-clickable text;
  - no other exception. The odysee.com link built by the plugin (§6) and `HomePageUrl` (if set, built
    by the plugin from the `claim_id`, never from the publisher) never contain the trap string.
- **`ISupportsMediaProbe`: never.** Its presence would make the host register sources and probe the item
  (`ChannelManager.cs` L1016, L1177), hence ffprobe on a remote source. An architecture test checks that
  `OdyseeChannel` does not implement it.
- **`ContentType = Clip`** (`ChannelMediaContentType`, hence type `Video`, `ChannelManager.cs` L1006-1012): no
  `Movie` nor `Episode`, which third-party metadata providers would try to identify (they are active for a
  channel item when `EnableMediaSourceDisplay` is false, `BaseItemManager.cs` L36-37, L58-62).
- **`Overview` as plain text (RS-F7)**: jellyfin-web 10.11 renders `Overview` as Markdown with HTML allowed then
  DOMPurify (`itemDetails/index.js` L896, according to the review); the behavior of jellyfin-web 12.4 is
  **NOT VERIFIED**. The plugin therefore converts the description to plain text:
  - tags removed and HTML entities decoded then re-encoded as text;
  - neutralization of `![` (Markdown image, which would cause a browser GET to a publisher host) and of
    `<` (replaced by `‹` or escaped);
  - Markdown links `[text](url)` reduced to `text (url)`, not interpretable;
  - bounded length (4,000 characters).

### 7. Search result lifecycle (M5)

| Aspect | Decision |
|---|---|
| Folder | A hidden folder **without parent per (user, term)**: `ExternalId = "search:" + fingerprint + ":" + random`, with fingerprint = `base32(HMAC-SHA256(search_key, userId ‖ 0x00 ‖ normalized_term))[0..26]` and a new random value at each creation (§3 bis). Id = `GetNewItemId("odysee-search:" + fingerprint + ":" + random, typeof(Folder))` |
| Term | **Never stored in the database nor on disk.** Fingerprint → term table in memory only (lifetime of 1 h). After a restart, the folder with no entry returns an empty list: its children are purged, which is acceptable for a search |
| Search key | 32 random bytes, `DataPath/odysee/keys/search.key`, permissions 0600 (created under the rules of ADR-004 §3, RS-M7), never in the configuration. Without the key, Bob cannot compute Alice's folder. **Distinct from the identity key (§1 a)**: search folders are ephemeral, so this key can be regenerated without damage (existing folders are purged), whereas the identity key must never be |
| Items | Shared (public metadata). **No parent switch**: the folder listing only returns claims **absent from the database**, or already children of this folder. The provider returns the Ids of **all** results, including those already in the database, computed by the formula of §1 (HMAC under the identity key, then `GetNewItemId`) and verified in the database |
| User (RS-M5) | Determined **only** by `OdyseeIdentityResolver` (ADR-004 §5) from the `Jellyfin-UserId` claim of the request principal, and not from `SearchProviderQuery.UserId`. The latter comes from the `userId` parameter (`ItemsController.cs` L263-265, L360-363), which an administrator can make designate another user (`RequestHelpers.cs` L67-85); an API key gives `Guid.Empty`. If `SearchProviderQuery.UserId` differs from the principal, or if the request comes from an API key or is anonymous: search handled as **anonymous** (no per-user folder, anonymous quotas). The principal is read through `IHttpContextAccessor` (registered by the host, `Startup.cs` L67; resolution from a provider discovered by `GetExports`: inferred from the code, **NOT VERIFIED**, L0.11). As a fallback, without HTTP context: anonymous search |
| Visibility between users | The provider only returns the Ids to the user who searches, after `Channel.IsVisible(user)` and `IsParentalAllowed`. Documented residual leak: a materialized item remains findable through Jellyfin's SQL search for another user who sees the channel. Bob can therefore learn that a public video X was materialized by someone. He cannot know the term |
| Quota | At most 20 items per folder; **10 folders per user, 50 in total**; least-recently-used eviction. These values are provisional and **to be measured** (RS-F9, batch L12): number of folders actually created by a Web and Android TV search session, database cost |
| New-terms quota (RS-H1) | At most **6 new terms per user and per 10 min** (a term already cached for 5 min does not count) and 20 for the anonymous user taken globally; beyond that, the provider only returns the results already in the database, without an Odysee call, and counts a refusal per user fingerprint (ADR-006 §3). Prevents one account from exhausting the household's API budget through burst searches |
| Purge | Background task every 15 min: deletion (`ILibraryManager.DeleteItem`, official API) of the folders unused for more than 1 h, which also purges their children that stayed under that parent. Claims in the retention registry are recreated under `retention` through the mechanism of §3 |
| "Continue Watching" (L0.6) | **Accepted limitation** (human decision of 2026-11-22): an item materialized by search has `TopParentId = NULL` and does not appear in "Continue Watching", even after a partial playback. Its progress and resume are kept (reopening the video from the search resumes at the right position). VERIFIED (L0.6, 2026-11-22, item `cf1b…` of a search folder, resume set by `POST /UserItems/{id}/UserData`) |
| Thumbnails | Deleted with the item (metadata folder, `LibraryManager.cs` L557-579) |
| Concurrency | A single materialization in progress per (user, term), shared by the ~7 Web requests and the ~15 Android TV requests (`jellyfin12-study.md` §3.4). Odysee responses (lighthouse + `claim_search`) are cached for 5 min **per term**, common to all users, so as not to multiply calls |
| `CanSearch` | Taken from the prototype: term of 3 characters or more, `Video` requested or no type, `MediaTypes` empty or `Video`, `ParentId` empty or equal to the channel |
| Errors (RS-M4) | `SearchAsync` **never throws**, cancellation included: `SearchManager` catches `Exception`, including `OperationCanceledException`, and logs a Warning **with the term** (`SearchManager.cs` L319-323). The provider catches everything, returns the partial list available (§8) and counts the error |
| Score | ≤ 40, so as not to overwhelm local matches (SQL: 100/80/75/50) |
| Search by URL or by Id | If the term is an `odysee.com/...` URL, an `lbry://...` URL or a 40-hexadecimal-character `claim_id`, `resolve` or `claim_search claim_ids` replaces lighthouse (§5.3: "identifiers, URLs") |

### 8. First search call almost empty: bounded wait covering the creation refresh

- **Causes: VERIFIED (L0.9, 2026-11-22)**, two causes measured with timestamps (`l0-results.md` L0.9):
  1. **Client abandonment.** The provider waits for materialization with the cancellation token of the HTTP request
     (`ItemsController.cs` L370). With `curl --max-time 0.5`, the wait is interrupted after 492 ms by an
     `OperationCanceledException`, which `SearchManager` swallows (`SearchManager.cs` L319-323): Warning
     `Search provider "Odysee" failed for term "…"` and empty list. Materialization continues (ending at 1,434 ms) and
     benefits the next call (20 Ids in 3 ms).
  2. **Items created but not yet refreshed.** Without abandonment, the provider returns **20 Ids** from the first call
     (1.4 to 2.1 s), but the user query `/Items?ids=…` of the search only shows **1 to 3** of them. The others
     appear at the pace of the creation refresh (5, 7, 9, 18 then 20 items in 6 to 20 s). They are
     nonetheless in the database and visible by `ParentId` or by `/Users/{id}/Items/{id}`. The exact predicate that hides them
     was not identified: **NOT VERIFIED**.
- **Decision**:
  1. The provider waits for the shared materialization **at most 6 s** (technical setting of 2 to 10 s). It ignores
     the request cancellation so as not to lose the work, but not to hand control back: on cancellation, it
     **returns the partial list without throwing** (RS-M4), so that the term does not appear in the host's Warning.
     The `Search provider "Odysee" failed` Warning observed in L0.9 comes from the prototype letting the
     cancellation exception propagate: this is **exactly the behavior forbidden by RS-M4** (V13), and not a normal
     behavior to tolerate.
  2. **The bounded wait also covers the creation refresh of the returned items** (L0.9, second cause):
     an item is only handed back as "available" once refreshed (images included), otherwise the search query does not
     show it. Mechanism to validate at batch L5: refresh the created items oneself before handing control back
     (through the official metadata provider manager API), or at least queue them at high priority.
     Without this, the first call will remain almost empty even within the 6 s.
  3. At the deadline, it returns the Ids **already available**: results already in the database, and items created **and
     refreshed** along the way, thanks to an incremental materialization that publishes Ids as it goes.
  4. **The "in flight" entry (materialization shared per user and term) is never removed as long as
     materialization continues**, in particular not in a `finally` of the provider that hands control back or is
     cancelled. Prototype defect observed in L0.9: the entry was removed on client abandonment while
     materialization continued, so that a following call could launch a second materialization. It
     is removed by the materialization itself, at its end (success, failure or Odysee timeout).
  5. Materialization finishes in the background and caches its result for 5 min.
  6. "Search served partially" and "materialization duration" counters (ADR-006).
- The 6 s delay stays under the wait observed on the Web (results in 2 to 3 s at the third call, line 8). The
  materialization of 20 items is bounded by the Odysee timeouts (15 s) and by the circuit breaker (ADR-001 §5).

## 9. Private per-user channels (v0.2.0, step A)

Sources: `docs/phase3/v02-spike-results.md` (S1 to S7, container), jellyfin v12.4 (`83d0d0e`). Plan:
`bright-munching-wall.md` (user decisions: per-user history invisible to others, covering all
videos watched).

**Model.**
- The plugin always registers **32** `IChannel`s (`ItemIdentity.MaxSlots`), one per slot
  (`PluginServiceRegistrator`). The adjustable capacity `UserChannelSlots` (2 to 32, 12 by default) only limits
  **new** assignments, hot, without restart. Reducing the capacity never removes an assigned slot.
  Reason for not registering only N channels: a channel without a provider is erased with all its items by
  the host's task after the library scan (`ChannelPostScanTask.cs` L44-95).
- `IsEnabledFor(userId)` is only true for the slot's owner (`ChannelManager.cs` L219-237). It assigns
  the first free slot at a user's first request (S3), and only if (security review v0.2, M3,
  `SlotAssignment`): the user exists (`IUserManager.GetUserById`), is not disabled, has access to the slot's channel
  according to their channel policy (same rule as `Channel.IsVisible`, `Channel.cs` L28-42), and is
  the principal of the interactive request in progress. Never from a background task ("Actualiser les chaînes") nor for an
  arbitrary Guid: `HttpContext` propagates to tasks launched from a request, only the equality of the principal
  counts. Same rule for the `ody:` search. Pool full: no Odysee channel for that user, without error;
  the state is shown to the administrator (`/Odysee/Admin/Stats`, `PrivateChannels`, with the indexes of the assigned
  slots). `POST /Odysee/Admin/Slots/Release` (`RequiresElevation`, `{"Slot":n,"Confirm":"RELEASE_PRIVATE_CHANNEL_SLOT"}`,
  no user Id or name) puts a slot into purge. Automatic release after a long inactivity:
  not done (see `docs/PLAN.md`).
- `UserSlotStore` (`DataPath/odysee/slots.json`, 0600, atomic write): owner = fingerprint
  `HMAC(slots key, "odysee:slot-owner:" + userId)`, never the Id in clear text; assignment generation per slot,
  **drawn at random** at each assignment (16 previous ones kept for the identity key census), never
  +1. An assignment whose `slots.json` could not be written is cancelled (otherwise, after a restart, the next user
  would receive the same scope). A free slot whose channel still contains rows goes back into purge instead of
  being assigned (maintenance probe; failed probe: no assignment).
  Unreadable file, missing file while the `slots` key exists, or recreated `slots` key: all slots
  go into purge with a fresh generation (never a redistribution, which would give one user another
  user's channel, nor a generation that would restart from 1). Provider names are also recorded in `slots.json`:
  an unreadable `slots` key disables the channels without changing their names (otherwise the host's task would erase
  the channels left without a provider). FAIL CLOSED (review v0.2, E1): channel Ids are then deduced from these
  recorded names, every item of these channels is foreign to ALL (filter) and is still recognized as an Odysee item (read
  guard: refusal), no scope is handed out.
- Release: event `IEventConsumer<UserDeletedEventArgs>` (published by `UserManager.cs` L415, resolved in the
  container by `EventManager.cs` L46-52) **and** a sweep every 5 min of existing users. The sweep reads
  the user list under the store lock and releases nothing if it is empty (host not ready) or if more than
  max(2, 25%) of the assigned slots would leave at once (alert without personal data + recent error;
  manual release possible). The slot goes to `Purging`; maintenance deletes ALL items of the channel
  through `ILibraryManager.DeleteItem` (same procedure as `ChannelPostScanTask.CleanChannel`), the registries
  (`retention-sNN.json`, `channels-sNN.json`) and the in-memory searches, then frees it **only if both
  registry files are really gone** (otherwise a new attempt at the next pass). Deleting a registry
  takes the gate of its writes; a registry is tied to the scope of its slot (`Scope` field): content of another
  scope or without scope is emptied, write ignored if the slot was freed or reassigned in the meantime. The
  deleted user's playlist is deleted by the host (`UserController.cs` L164).

**Identity (replaces §1 for private channels).**

| Element | Value |
|---|---|
| Provider name (`IChannel.Name`) | `odysee-` + 20 hex of `HMAC(slots key, "odysee:channel-name:" + slot)`. Never "Odysee" (trap S1: `GetChannelProvider` also compares names case-insensitively, `ChannelManager.cs` L1195-1208). Test: `PrivateChannelTests.ProviderNames_AreOpaque_Unique_StableAndNeverTheDisplayName` |
| Displayed name | "Odysee": the `Channel` entity is renamed by `ILibraryManager.UpdateItemAsync` and its `Name` field locked (`LockedFields`). `GetChannel` only rewrites `Name` if it is empty (L502-505) |
| Scope | `s<slot>g<generation>` (`ItemIdentity.SlotScope`) |
| `ExternalId` of a video | `HMAC(identityKey, "odysee:slot-item:" + scope + ":" + claim_id)[0..32]` |
| `ExternalId` of ALL folders (fixed ones included) | `HMAC(identityKey, "odysee:slot-folder:" + scope + ":" + key)[0..32]`, keys `subscriptions`, `creators`, `trending`, `recent`, `search`, `kept`. No more constant Id (`trending`) |

A new occupant changes generation, hence all Ids: it inherits no row, even if the purge failed.
Defense in depth (review v0.2, M1 e): a channel item whose `ExternalId` does not verify for the CURRENT scope
(video, channel folder, fixed folder) is foreign to everyone, owner included.

**Private channel root**: Subscriptions, Channels (empty at step A, filled at step B), Trending, Recent,
Search, Kept. Every video has the private channel as `TopParentId`: it appears in the "Continue Watching" of its sole
owner, whatever its origin (S4). No more parentless folder.
- **Search**: a single "Search" folder; it lists the union of the user's live searches (memory,
  1 h), most recent first. The term is never in the database (no folder per term). A search requires a
  session identity equal to the requested user (no more anonymous search). `SearchPurgeService` rereads the folder
  when the set of live searches of a slot changes.
- **Kept** (§3 adapted): one registry per slot (`retention-sNN.json`), fed only by the
  owner's data; a watched video that leaves its list is recreated under "Kept" (same `ExternalId`, hence same
  Id and UserData reattached).
- **3 h cache**: `IHasCacheKey` = user + slot epoch. The plugin increments the epoch before each of
  its background listings (replaces the generation suffix of §3 bis).
- **History**: private Jellyfin playlist "Odysee history" per user (`IPlaylistManager`, S6): all
  the private channel's videos started or watched, most recent first (200 at most). Updated 10 s after
  `UserDataSaved`, rebuilt at startup then every 6 h. Only items of the slot's channel are added
  (S6: the host accepts another user's item).

**Isolation: four layers (S2).**
1. Non-computable Ids (above).
2. Channel guard: a listing requested by another user throws an exception (never an empty list, which
   would purge the owner's items); empty `UserId` accepted (host tasks).
3. `BlockedChannels`: **not applied** (decision). A non-empty list replaces the `EnableAllChannels` /
   `EnabledChannels` check (`Channel.cs` L28-42): a user limited to certain channels of other plugins would regain
   access there, and the dashboard's access editor does not show it (S7). Layer 4 covers the routes that
   `BlockedChannels` covered, and more.
4. Global MVC filter `PrivateChannelAccessFilter` (order -1000, before the read filters): any bound argument
   carrying the Id of a private channel, folder or item whose owner is not the principal is replaced
   by a random Id, hence exactly the host's response for an unknown Id; the responses `BaseItemDto`,
   `QueryResult<BaseItemDto>`, `SearchHintResult` and `SessionInfoDto` (`/Sessions`: `NowPlayingItem`,
   `NowViewingItem`, `PlaylistItemId`, `PlayState` replaced by an empty state, entries of `NowPlayingQueue`) are
   filtered. API key
   and anonymous own nothing. Host request bodies walked over 3 levels (DTO collections
   included): any `Guid` property, list of `Guid` or `string[]` of Guids, whatever its name
   (`PlayRequestDto.PlayingQueue`, `PlaybackProgressInfo.NowPlayingQueue[].Id`…); settings bodies (`*Policy`,
   `*Configuration`, `*Options`) never modified.
   VERIFIED in container (2026-11-24): bob against alice's Ids, responses identical to an unknown Id on
   `/Items/{id}`, `/Items?ids=`, `/Items?parentId=` (folder and channel), `/Channels/{id}/Items` (root and folder),
   `/UserItems/{id}/UserData`, `/Users/{id}/Items/{id}`, `/Items/{id}/PlaybackInfo`, `/Videos/{id}/stream`,
   `/Items/{id}/Similar`, `/Items/{id}/Ancestors`.

**Residuals.**
- `Image` controller: only RENDERING (GET/HEAD of a route carrying `{imageType}`, anonymous in the host) is exempted;
  whoever knows an item's Id gets its thumbnail, as in v0.1.0. The Id cannot be obtained from any filtered response.
  Image writes and `GET /Items/{id}/Images` (which exposes `ImageInfo.Path`) go through the filter (whether the latter
  route is authenticated is NOT VERIFIED in the host sources; to be confirmed in container).
- An administrator keeps Jellyfin's power to act **on behalf of** a user through means outside the API (database,
  files); through the API, their principal only owns their own channel.
- Leaf Guids (arguments or properties) whose name contains `user`, `session`, `device`, `livestream`, `tuner`
  or `provider` are not inspected; an isolated string only is if its name ends with `Id`/`Ids`. Beyond
  3 levels of body: not inspected.
- WebSocket notifications: `LibraryChangedNotifier.FilterItem` only forwards `SourceType.Library` items
  (`LibraryChangedNotifier.cs` L355-367): no channel item is notified to other users (VERIFIED by
  reading).
- WebSocket "Sessions" messages (dashboard) and the administrator's activity log ("playback started"):
  outside MVC, not filterable by the plugin; they may show the title of the video another user is watching
  (NOT VERIFIED in container). The HTTP `/Sessions` response, however, is filtered.
- `slots` key lost AND `slots.json` without recorded names: the channels are no longer recognized (no computable Id);
  with the names (normal case), isolation stays closed.
- `slots.json` restored from an older backup: not detected as such; the randomly drawn generations,
  the probe of remaining rows before assignment, the scope-bound registries and the scope verification of
  items prevent inheritance, but a restored owner may find a slot that has since been reassigned then
  purged (their rows are gone).
- Total results (`TotalRecordCount`): corrected only by the number of items removed from the page.

**Migration v0.1.0 → v0.2.0** (`PrivateChannelMaintenance`, once, `UserChannelMigrationVersion`): deletion
through the host's API of the shared "Odysee" channel (`76d3c4b7…`), of its items and of its parentless folders
(`retention:`, `search:`), and of the shared registry `retention.json`. The playback positions of old videos are
lost (different `ExternalId`); no per-user migration.

## 10. Channels, Subscriptions, `ody:` search (v0.2.0, step B)

Sources: spike S5 (`docs/phase3/v02-spike-results.md`), jellyfin v12.4 (`83d0d0e`), api-inventory §2.1 (lighthouse
`claimType=channel`, tested on 2026-11-24) and §2.2. Plan: `bright-munching-wall.md` §3-4.

**Model.**
- **Channel** = ordinary folder of the private channel (`ChannelItemType.Folder`, `ChannelFolderType.Container` →
  `Folder` entity). `MusicArtist` forbidden (S5: MusicBrainz call, leak through `/Search/Hints`); `Series` rejected (series
  rendering, TMDB/TVDB providers not verified).
- `ExternalId` = `HMAC(identityKey, "odysee:slot-folder:" + scope + ":channel:" + claim_id)[0..32]`
  (`ItemIdentity.CreatorFolderKey`); "Found channels" sub-folder: key `search-channels`. Same rules as §9:
  not computable, changes with the slot's generation.
- Name = cleaned channel title (`TextSanitizer.SanitizeLine`: no tag nor URL), failing that `@name`, failing that
  "Chaîne Odysee". `ProviderIds["OdyseeChannel"]` = the channel's claim_id: a key DISTINCT from the videos'
  (`Odysee`), which no playback, retention or history component reads. `ImageUrl` never set:
  thumbnail served by `OdyseeImageProvider` (Odysee's resizer, anti-SSRF fetcher) after verification of
  the channel folder's external Id (`IItemIdentityVerifier.IsAuthenticChannelFolder`).
- Content of a channel: `claim_search` `channel_ids=[id]`, `order_by release_time`, `fee_amount "<=0"`, guard on
  each claim (`FolderCatalog.GetChannelVideosAsync`), bounded 5 min memory cache, never a stream or RSS call.
- Channel guard (`ClaimAccessGuard.IsListableChannel`): valid claim_id, `value_type "channel"`, valid `@…` name,
  readable tags, neither mature, nor `c:unlisted`, nor `c:private`.

**"Channels" folder.** Registry per slot `DataPath/odysee/channels-sNN.json` (0600, atomic write, 500 at
most, eviction of the least recently encountered among NON-favorites; unreadable file set aside). It is
fed by the signing channels of the videos listed in the slot's channel (`signing_channel`) and by the
channels found by `ody:`. Listing "Channels" makes NO Odysee call. The registry is deleted with the slot
(`PrivateChannelMaintenance`): the next occupant inherits neither the channels nor the favorites.

**Favorite and "Subscriptions".**
- The favorite is the Jellyfin heart (`IsFavorite`, per user) on the channel's folder; no parallel favorites
  system. The registry only keeps a MIRROR of the heart (protection against eviction and memory when the folder
  is not in the database, for example deleted by `deadIds` then recreated: the host then reattaches the UserData by
  `ExternalId`, `BaseItem.GetUserDataKeys` and `ItemPersistenceService` v12.4).
- Reading: `IUserDataManager.GetUserData(owner, folder)` for each known channel (`ChannelFavoritesHost`);
  folder absent: last known value. Tracking: `UserDataSaved` on an authentic channel folder of the owner
  → mirror updated and slot cache epoch raised (otherwise the host's 3 h listing cache would freeze
  "Subscriptions").
- Content: `claim_search` `channel_ids` in batches of 20, `order_by release_time`, free, guard, merge by decreasing
  date, 50 videos at most, 100 favorite channels at most (5 requests), 5 min cache (key: fingerprint of the sorted
  channels). A channel that is un-favorited leaves the list at the next listing; its watched videos move into "Kept"
  (§3, §9): verified by reading only (`RetentionService.OnUserDataSaved` and `OnItemRemoved` track every non-folder
  item of the slot's channel, whatever its folder; `RetentionCatalog.GetEntriesAsync` only depends on
  the registry and on presence), not exercised in container for "Subscriptions" or a channel folder. Host listing without a user: slot owner, otherwise exception (never an empty list).

**`ody:` search.**
- `OdyseeSearchProvider.CanSearch` is false unless the term starts with the prefix (`ody:` by default, adjustable:
  2 to 8 characters among ASCII letters, digits and `:` in v0.2-v0.3, 2 to 12 with `-` since v0.4.0; case-insensitive, spaces tolerated). Without the prefix:
  no Odysee call, no entry, no quota consumed (checked again in `SearchAsync`). The useful term is
  what follows the prefix (at least 3 characters); fingerprints, cache and quotas apply to it. Setting
  `OdyseeSearchEnabled` false: no Odysee search at all (never a fallback to search without a prefix).
- With prefix: videos (lighthouse `claimType=file`, unchanged) and, in parallel, channels (lighthouse
  `claimType=channel`, 10 at most, hydrated by `claim_search claim_ids` and guarded). A failure of the
  channel search does not affect the videos. The provider only returns videos; the channels found enter the registry and
  the "Found channels" sub-folder (always present at the top of "Search", memory only, 1 h), where the heart can be
  set. Web search does not surface folders (S5): documented limitation.
- Unchanged: term never stored nor logged, quotas, cancellation, mandatory session identity.
- Counters: `SearchPrefixMiss` (requests without a prefix ignored; the Web client launches ~7 per keystroke input),
  `SearchChannelsFound`.

**Isolation.** The new Ids are items of the slot's channel (`ChannelId`): `PrivateChannelAccessFilter`
covers them like the others (tests `CreatorFolderIsolationTests`).

**Verified in container (2026-11-24, dev ZIP 0.2.0.0, alice and bob, container then restored identically:
`Loaded plugin: Odysee 0.1.0.0`, channel `76d3c4b7…`, plugin folder identical).**
- Without prefix (`/Items?searchTerm=linux`, `searchTerm=bitcoin news`, `/Search/Hints`): `Search` 0 calls,
  `Catalog` 0 calls, `SearchPrefixMiss` 3.
- `ody: linux`: 20 videos (description with "Chaîne : …"), 10 channels (`SearchChannelsFound` 10), 2 lighthouse
  calls and 2 `claim_search`. "Search" contains "Found channels" (10 folders); "Channels" 20 folders,
  without Odysee call.
- alice sets the heart on the "Linux" channel: alice's "Subscriptions" = 4 videos; bob's "Subscriptions" empty,
  bob's favorites 0. Heart removed: alice's "Subscriptions" empty at the next listing.
- bob against alice's Ids (channel folder, "Found channels", "Subscriptions"): responses identical to an unknown
  Id (status, body except for the `traceId`) on `/Items/{id}`, `/Items?ids=`, `/Items?parentId=`,
  `/Channels/{alice's channel}/Items?folderId=`, `/UserItems/{id}/UserData`, `/Users/{bob}/Items/{id}`,
  `POST /UserFavoriteItems/{id}` (404). Known exception (§9, residual): `/Items/{id}/Images/Primary` (exempted `Image`
  controller) returns the channel folder's thumbnail to whoever knows its Id.
- Playback: `PlaybackInfo` (DirectStream, no transcoding), `Range: bytes=0-1` → 206, 2 bytes; resume at 25%
  visible in alice's "Continue Watching" only. Session total: 2 lighthouse calls, 5 `claim_search`, 1
  RSS resolution.

**Residuals.**
- New videos of a favorite channel: visible at the latest when the host's 3 h listing cache expires
  (the heart, for its part, rereads immediately).
- First creation of many channel folders: one thumbnail per folder, `claim_search` per channel if the URL
  is no longer in memory (5 min); bounded by the plugin's Odysee rate.
- `/Items/{id}/Images/Primary`: see above (same residual as §9). This 200 also shows that a channel
  folder's thumbnail is indeed served end to end.
- The slots' cache epoch lives in memory: after a restart, it restarts from 0 and the host's 3 h disk cache
  written under epoch 0 may serve an old "Subscriptions" again for up to 3 h (a heart set afterwards raises
  the epoch and corrects it).
- The "Chaîne : …" line of the description only reaches videos created after the update: the host only writes
  `Overview` at creation (`ChannelManager.cs` L1027-1033, v12.4).
- Settings `OdyseeSearchEnabled` and `SearchPrefix` (administration page): unit-tested, NOT VERIFIED in
  container.
- Android / Android TV: rendering of channel folders and of the heart NOT VERIFIED.

### v0.4.0 note (2026-11-26): optional folders and channel-only search

- Ids unchanged. Hiding "Trending" or "Recent" (`ShowTrending`, `ShowRecent`) only leaves the folder out of the root.
  Its external Id (`HMAC(…, "trending"|"recent")`) stays the same, so showing it again recreates the same Jellyfin
  Id. The host deletes the hidden folder and its videos; watched ones are recreated under "Kept" with the same Ids
  (§9, retention).
- `DataVersion` = `9-<language>-<language epoch>-<folder epoch>`: `FolderEpoch` is plugin-managed and grows at each
  visibility change, so the 3 h listing cache never hides the change.
- `ody-chan:` searches channels only. Its search folder fingerprint uses its own HMAC domain
  (`odysee:search-folder-channels:`), never shared with `ody:` for the same term. The term key (Odysee cache) is the
  same.
- `Series` is still not used for channels. Spike v0.4 (`docs/phase3/v04-spike-results.md`): TMDb and OMDb are called
  on the creator name, and the type is part of the Jellyfin Id (`GetNewItemId(key, type)`), so switching would change
  existing Ids.

## Rejected alternatives

| Alternative | Reason for rejection |
|---|---|
| Navigable "En cours" folder per user in the channel | Purged by the other users' listings (§2) |
| Common navigable "En cours" folder (option A of L0.6) | Leak between users (what each one watches). Only option that would have made kept items visible in "Continue Watching"; **rejected by the human on 2026-11-22** in favor of the documented limitation (§3 point 6) |
| Jellyfin playlist "Odysee — En cours" per user (option C of L0.6) | Workaround for the inferred `TopParentIds` filter, **NOT VERIFIED**, not prototyped; not retained by the decision of 2026-11-22. Could be reexamined with the L5-0 prototype (per-user playlists, §4) |
| Materialize retention and search under a child folder of the channel (option D of L0.6) | This folder must be returned by the root, otherwise `deadIds` purges it with its children: amounts to option A (leak) |
| Put watched items back into "Trending" to avoid their purge | Pollutes a public list; still purged when they are no longer in it |
| Repair from `GetChannelItems` (reentrant call) | Blocks on the global `ChannelManager` lock L54/L833 |
| Write to the UserData or to the database | Forbidden (MASTERPROMPT §8) and unnecessary: native reattachment is enough |
| Search folder per term common to all, term in clear text (prototype) | M5: term in the database, computable folder, no purge |
| Hide paid content (prototype) | §5.2/§7.4: the user does not know why the content is missing. Kept only as an administrator option |
| `.strm` library | Rejected in phase 0 (ffprobe at each playback, no per-user content) |

## Consequences

- Resume (position and Id) survives leaving "Trending" and the purge of searches (VERIFIED, L0.6).
  **Accepted limitation** (human decision of 2026-11-22): kept items and search results
  do not appear in the "Continue Watching" row; the user finds them through search, and playback resumes
  at the right position. The registry is plugin data, without user Id.
- The registry, the search key and the **identity key** are files under `DataPath/odysee/`, to be documented
  for backup and uninstallation. Jellyfin's native backup does not copy them (`BackupService.cs`
  L407-456): **losing the identity key orphans all Odysee resume positions**. The plugin detects it and disables the
  channel rather than regenerating the key (§1 a).
- The `claim_id` is no longer readable in the `ExternalId`; it remains in `ProviderIds["Odysee"]`. Any code that
  assumed `ExternalId == claim_id` (prototype: `ClaimMapper`, `ItemIdentity`) must be reviewed.
- Per-user content depends on a mechanism (per-user playlists) whose display on Android TV
  is not verified. If it does not work out, subscriptions will remain **impossible** to present natively per
  user.
- The residual leak (existence of materialized public items) is documented in the threat model.

## Verification

| # | Check | Type | Owner |
|---|---|---|---|
| V1 | Id formula pinned with a fixed test key (expected value for a claim and a key); distinct `odysee:item:`/`odysee:folder:` domains; channel name and type unchanged | Unit | test expert |
| V1 bis | Identity key: created with 0600 under 0700 folders; missing with Odysee items in the database, truncated, or inconsistent with the sample → channel disabled, alert, **no** new key written; first startup → key + check value; prototype database (items with 40-hexadecimal `ExternalId` only, no key) → normal first startup, old items purged at the next listing | Unit + container | security expert |
| V1 ter | Dynamic callback with a forged `ExternalId` (valid claim but wrong HMAC) → empty list, zero network calls | Unit | security expert |
| V1 quater | Anonymous: `/Videos/{id}/stream` on an existing Odysee item and on an unknown Id → identical responses (status, `Content-Type`, body); same for each action refused by the plugin | Container | security expert |
| V2 | Item watched to 30%, left "Trending" (forced listing without it): deleted, then recreated under `retention` in under 60 s, same Id, `PlaybackPositionTicks` kept, playback reopened at the right position; **absent** from `/UserItems/Resume` (accepted limitation, §3 point 6: the test fails if this behavior changes without the documentation being reviewed). **Repeat less than 3 h later** (second recreation, generation suffix). VERIFIED (L0.6, 2026-11-22) on the prototype: same Id, `PlaybackPositionTicks=30198111270` reattached, Firefox resume at 3,019.8 s, absence from `/UserItems/Resume`, `retention:2` 4 min after the first recreation; to be replayed on the batch L4 code | Container (script) | orchestrator |
| V2 bis | Search purged then relaunched less than 3 h later: non-empty results. Not played in L0 | Container | orchestrator |
| V3 | Parentless folder and children intact after `CleanDatabaseScheduledTask`, "Actualiser les chaînes" and a restart. VERIFIED (L0.6, 2026-11-22) on the prototype: intact, registry reloaded at restart; to be replayed on the batch L4 code | Container | Docker expert |
| V4 | Search: no term in the database (`grep` of the SQLite database and of `CachePath/channels`); the folder Id cannot be computed without the key | Container + unit | security expert |
| V5 | Quota and purge: a user's 11th search, eviction; folder inactive for 1 h deleted; item with resume in progress recreated under `retention` | Unit + container | backend |
| V6 | First call: Odysee results **visible** (refreshed) at the first `/Items?searchTerm=` if materialization and refresh fit in 6 s; client that abandons at 0.5 s → no host Warning, the next call reuses the in-flight materialization (a single series of Odysee calls). Cause measured: VERIFIED (L0.9, 2026-11-22), two causes (client abandonment, items not refreshed) | Container | orchestrator |
| V7 | No parent switch: a claim present in "Trending" and in a search stays in "Trending" | Container | orchestrator |
| V8 | Mature content: fixture of a claim tagged `NSFW` with U+200B, refused; `OfficialRating` present; a user limited to `PG` sees neither the channel nor the search items | Unit + container | security expert |
| V9 | Paid claim (anonymized real fixture) in a search: title `[Payant]`, `PlaybackInfo` → `NotAllowed`, **zero** RSS request nor `get` (spy HTTP handler) | Integration | security expert |
| V10 | L5-0 prototype: per-user playlist visible only to its owner on Web, Android and Android TV | Container + human | library expert, human |
| V11 | RS-F1: reflection test on the "trap URL in every field" fixture; `People` empty; `OdyseeChannel` does not implement `ISupportsMediaProbe`; `ContentType = Clip` | Unit | security expert |
| V12 | RS-F7: `Overview` containing `![x](https://piege.invalid/a.png)`, `<img src=…>`, `<script>`, HTML entities → plain text without `![` or `<`; display in jellyfin-web 12.4 without a request to the trap host | Unit + headless browser | security expert |
| V13 | RS-M4: `SearchAsync` with an already cancelled token, an Odysee client that throws, a timeout exceeded → no exception, partial list; no `SearchManager` Warning containing the term in the captured logs | Unit + container | backend |
| V14 | RS-M5: search by an administrator with `userId=<Bob>`, by an API key, anonymously → handled as anonymous, no Bob folder or quota touched | Integration + container | security expert |
| V15 | RS-H1: a user's 7th new term in 10 min → no Odysee call, refusal counted; other users are not affected | Unit (`FakeTimeProvider`) | backend |
| V16 | RS-M6: a user's disconnection → that user's playlists, `u:` folders, search folders and cache entries deleted, those of others intact | Container | test expert |
| V17 | §8 (L0.9): token cancelled during materialization → the "in flight" entry remains present until materialization ends; a second concurrent call waits for the same materialization (a single `claim_search`); a created item is only published after its refresh | Unit (`FakeTimeProvider`) + container | backend |
