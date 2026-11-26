# Container validation of v0.4.0 (optional Trending/Recent, channel-only search)

Date: 2026-11-26 (18:35-18:47), Europe/Paris. Branch `feat/v0.4-folders`, code commit `80742a9`.
Environment: `docker/test` (Jellyfin 12.4.0, image `12.4ubu2604-ls60`, arm64), users admin, alice (slot 1), bob.
ZIP built with `CI=true VERSION=0.4.0 scripts/package.sh` → `artifacts/package/odysee_0.4.0.0.zip`
(SHA-256 `eaf8a517…`, DLL + `meta.json`). Installed in `config/data/plugins/Odysee_0.4.0.0` (folder 0755, files
0644). `Odysee_0.3.0.0` was removed after being copied to `.work/Odysee_0.3.0.0.bak` (outside git), then
`docker restart`. `PLUGIN_DIR=odysee-dev`: the dev mount is ignored by Jellyfin.

**Final state (after a last restart at 18:46): v0.4.0.0 installed and `Active`, `ShowTrending=true`, `ShowRecent=true`,
`FolderEpoch=4`, `SearchPrefix=ody:`, `ChannelSearchPrefix=ody-chan:`, `Language=en`, `DisabledUserIds` empty, users
admin, alice, bob. No Odysee error in the log after the restart.**

Odysee calls during these checks (plugin statistics): 4 `Catalog` calls and 2 `Search` calls (lighthouse) up to the
final restart, then 1 `Catalog` and 1 `Search` for the Web search check (8 bis); 0 `Stream` calls. No stream was read; resume positions were set through the user data
API, never by playing. The spike that came before this validation (v0.3.0 base) is reported in
`docs/phase3/v04-spike-results.md`. This file contains no password or token, and Ids are truncated.

For these checks, `System.Net.Http.HttpClient` logging was raised to `Information` (outgoing request lines, query
strings redacted by .NET). `config/logging.json` was restored before the final restart.

## Results

| # | Scenario | Verdict | Evidence |
|---|---|---|---|
| 1 | Upgrade 0.3.0 → 0.4.0 | **PASSED** | `Loaded plugin: "Odysee" "0.4.0.0"`, status `Active`. New settings present with their defaults (`ShowTrending/ShowRecent=true`, `ChannelSearchPrefix=ody-chan:`, `FolderEpoch=0`). alice's root: same 6 folders and Ids as in v0.3.0 (`bdbe45b5`, `d2ac0d5f`, `e6ce036c`, `46abd80d`, `b881f957`, `6d09f397`) |
| 2 | Admin page (real page, Playwright, admin login, Chromium 1254) | **PASSED** | "Folders" section with both boxes ticked, channel prefix field `ody-chan:`, English labels. 0 console error, 0 page error in every run. Channel prefix `ODY:x` (conflicts with `ody:`): message "The two search prefixes must differ, and neither may start with the other." shown and **no** configuration POST. Channel prefix `c` (too short): blocked by the field's `pattern`, no POST. French labels: checked only by the static unit test (same 101 keys in en and fr); the language was not switched in the container |
| 3 | Server-side validation | **PASSED** | `POST /Plugins/{id}/Configuration` (admin) with `ody:`/`ODY:`, then `ody-chan`/`ody-chan:`, then `ody:`/`toolong-prefix:`: stored as `ody:`/`ody-chan:` each time. A forged `FolderEpoch=77` was ignored (stayed 0) |
| 4 | Hide Trending, watched videos kept | **PASSED** | See 4 below |
| 5 | Show Trending again, hide and show Recent | **PASSED** | Unticked/ticked from the page each time (`FolderEpoch` 1 → 4). Trending came back immediately in alice's root with the same Id `6d09f397` (`/Items/6d09f397…` 200). With Recent hidden, the root listed 5 folders without Recent; with Recent shown again, Recent `e6ce036c` was back. No Odysee call for these root listings |
| 6 | `ody-chan:` channels only | **PASSED** | See 6 below |
| 7 | `ody:` unchanged | **PASSED** | alice `/Items?searchTerm=ody: bitcoin&IncludeItemTypes=Video`: 20 results, all `Video`. Outgoing: 1 lighthouse request + 1 hydration request. The channel half of the search was served from the 5 min cache shared with the earlier `ody-chan: bitcoin` |
| 8 | No Odysee call without a prefix | **PASSED** | alice `/Items?searchTerm=bitcoin` (20 local results: the videos already in her channel, SQL search), `/Search/Hints?searchTerm=bitcoin channel` (0), `/Items?searchTerm=chan: bitcoin` (0): **0** outgoing HTTP requests in the log; `SearchPrefixMiss` counter grew |
| 8 bis | Real Jellyfin Web search page with `ody-chan:` | **PASSED** | Playwright, alice logged in through the Web login page, `#/search?query=ody-chan: monero` (18:49). The page sent 6 `searchTerm=` requests and showed "no result" (alice's browser UI is French: « Aucun résultat trouvé »), with 0 page error. Plugin statistics: +1 `Search` call, +1 `Catalog` call (hydration), `SearchChannelsFound` +10. Found channels then listed 10 Monero channels |
| 9 | Final state after restart | **PASSED** | v0.4.0.0 `Active`, alice's Continue watching (`d86f5f50`, `1d0b0ad8`) and history playlist (9 entries) unchanged |

### 4. Hiding Trending: watched videos come back under "Kept"

Before (alice): Trending `6d09f397` with 20 videos. `d86f5f50` ("26 Ways Marriage…") already had a resume position
(3 898 000 000 ticks). Using `POST /UserItems/{id}/UserData` (no playback), `1d0b0ad8` ("Borescopes…") got a
position of 600 000 000 ticks and `16d373c4` was marked played. After the history debounce, the "Odysee history"
playlist `08ef0c92` had 9 entries, including these 3, and Continue watching listed `d86f5f50` and `1d0b0ad8`.

- 18:38:56: Trending unticked and saved on the admin page (1 configuration POST, `FolderEpoch` 0 → 1).
- 18:39:09: alice's root lists 5 folders, without Trending (new cache key, so no 3 h wait). `/Items/{id}` → 404 for
  the Trending folder and for its videos, watched (`d86f5f50`, `1d0b0ad8`, `16d373c4`) and unwatched (`6491296d`).
- 18:39:40: `Retention ("removed"): slot 1, 9 items` (30 s debounce), then `Odysee history of slot 1:
  resynchronization requested`.
- 18:39:50: `Odysee history of slot 1 updated: 9 videos`.
- 18:40:45:
  - `d86f5f50`, `1d0b0ad8` and `16d373c4` are back with the **same Ids** under Kept `d2ac0d5f`. Their positions are
    unchanged (3 898 000 000 and 600 000 000 ticks) and `16d373c4` is still played.
  - The unwatched `6491296d` stays deleted.
  - Continue watching = `d86f5f50`, `1d0b0ad8`. The history playlist has the same 9 entries, with no duplicate.

### 6. `ody-chan:` searches channels only

- alice `/Items?searchTerm=ody-chan: bitcoin&IncludeItemTypes=Video` → `TotalRecordCount 0`, and
  `/Search/Hints?searchTerm=ody-chan: bitcoin` → 0 (fallback: the global search returns nothing).
- Outgoing requests for this search: exactly 1 lighthouse request and 1 hydration request (`api/v1/proxy`). The
  plugin's `Search` capability counted 1 call. Debug line: `folder Search: 1 items`, meaning only the "Found channels"
  sub-folder, no video. `SearchChannelsFound` = 10.
- Search > Found channels `45c98de0`: 10 channel folders (`ChannelFolderItem`).
- Heart on "Bitcoin" (`345bd56f`): `IsFavorite: true`. Subscriptions `b881f957` then lists one folder, "Bitcoin"
  (`74a75321`), without any Odysee call.
- bob:
  - `/Items/345bd56f…` → 404 and `POST /UserFavoriteItems/345bd56f…` → 404 (unknown Id);
  - `/Items?parentId=45c98de0…` → 400, the same answer as for a random Id;
  - `/Search/Hints?searchTerm=Bitcoin` → 0.

## Not verified here

- French labels of the new settings in the real page (static test only).
- Android and Android TV (unchanged from v0.3.0: not validated).
