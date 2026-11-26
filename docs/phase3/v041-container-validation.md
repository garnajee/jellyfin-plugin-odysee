# v0.4.1 container validation

Date: 2026-11-26 (20:06-20:17, Europe/Paris). Branch `fix/channel-search-visibility`.
Environment: `docker/test` (Jellyfin 12.4.0, image `12.4ubu2604-ls60`, arm64), users alice and bob, Jellyfin Web 12.4
driven by Playwright (Chromium 1254) on the real pages. Spike and design: `docs/phase3/v041-spike-results.md`.

## Installation

- `CI=true VERSION=0.4.1 scripts/package.sh` → `artifacts/package/odysee_0.4.1.0.zip`. D1-D9 and C ran on a first
  package; after two late code changes (one failing channel no longer drops the whole list; tests of
  `ChannelPlaylistHost`), the final package (SHA-256
  `7520c499a27d3217c2373e29abc622e270ac4a3c84c50c2b38a9a6693b87b6ea`) was installed the same way and checked with F.
- The v0.4.0 folder was copied to `.work/Odysee_0.4.0.0.bak` (original DLL), then removed. The ZIP was unpacked into
  `docker/test/config/data/plugins/Odysee_0.4.1.0` (folder 0755, files 0644).
- Log: `Loaded plugin: "Odysee" "0.4.1.0"`; `GET /Plugins` → `Odysee 0.4.1.0 Active`.
- Configuration: reset to the defaults through `POST /Plugins/{id}/Configuration` before the work
  (`ChannelSearchPrefix=ody-chan:`, `ShowTrending=true`, `ShowRecent=true`, `Language=en`) and checked again at the end
  (`ody:`, `ody-chan:`, true, true, `en`, search on, plugin on).
- For the proof of "no external provider", `api.themoviedb.org`, `image.tmdb.org`, `www.omdbapi.com`, `omdbapi.com`,
  `musicbrainz.org`, `api.thetvdb.com`, `theaudiodb.com`, `www.theaudiodb.com` and `api.listenbrainz.org` were set to
  `0.0.0.0` in the container's `/etc/hosts`, and `System.Net.Http.HttpClient` logging was raised to `Information`.
  Both were removed at the end (`logging.json` restored, container restarted, 0 such line left in `/etc/hosts`).

## Results

| # | Check | Result | Evidence |
|---|---|---|---|
| D1 | alice types `ody-chan: linux` right after a restart | **Nothing shown the first time** | The Odysee hydration call took 6.7 s (log `Received HTTP response headers after 6735.8932ms`), beyond the provider's 6 s wait; the 10 playlists were created 1.5 s later. Same limit as the first `ody:` search when Odysee is slow. Screenshot `.work/v041/D1-ody-chan-linux-search.png` |
| D2 | Same search again | **10 channels shown** | Section "Listes de lecture" (alice's Web UI is in French): Linux, Linux Community, Riba Linux, LINUX-SAUNA, Mabox Linux, Aprendiendo Linux, Linux clearly explained, DD Linux Zone, @Rosoom-Linux, Made in Linux for Linux. Default query → 10 × `Playlist`; "Videos" query → 0. 0 Odysee call. Screenshot `.work/v041/D2-ody-chan-linux-search.png` |
| D3 | Open "Mabox Linux" (card link, never the play overlay) | **20 videos** | Playlist page "Mabox Linux, 20 pistes, 2h19m". 1 Odysee call (`folder null: 20 items`, `Channel playlist of slot 1 filled: 20 videos`). No playback started. Screenshot `.work/v041/D3-open-open.png` |
| D4 | Heart on the playlist page | **Subscriptions updated** | `favoriteAfterClick true`; Subscriptions `[Bitcoin, Linux]` → `[Bitcoin, Linux, Mabox Linux]`; the "Mabox Linux" folder in Channels has `IsFavorite: true` (`channel favorite copied`). Screenshot `.work/v041/D4-heart-heart.png` |
| D5 | `ody: linux` | **Unchanged** | "Vidéos: 7" (videos only, no playlist section). 1 lighthouse call and 1 hydration call (channel search served from the 5 min cache). Screenshot `.work/v041/D5-ody-linux-search.png` |
| D6 | `linux` without prefix | **0 Odysee call** | No `Sending HTTP request` line. The database search found alice's own channel playlists by name (in "Listes de lecture", and again in "Vidéos" because they are video playlists) and her existing Odysee videos |
| D7 | bob | **Nothing of alice** | bob's Web search "Mabox Linux": no result. API with bob's session on alice's playlist: `/Items/{id}` 404, `/Playlists/{id}/Items` 404, `/Users/{bob}/Items/{id}` 404, `/Items?ParentId={id}` 400; bob lists 0 playlists. `PrivateChannelAccessFilter: 1 Id(s) of another user replaced`. No fill, no Odysee call |
| D8 | External providers | **None called** | Over D1-D7 (606 log lines): 0 `Error in`, 0 `Connection refused`, no request to a blocked host. Providers that ran: `OdyseeImageProvider` 38, `ProbeProvider` 39, `TrickplayProvider` 39, `PlaylistImageProvider` 11, `PlaylistXmlProvider` 10, `FolderImageProvider` 1 |
| D9 | Restart | **Old playlists deleted, heart kept** | Before: 10 tracked playlists. 2 min after the restart: `Channel playlists removed: 10`, `/config/data/data/playlists` back to the 4 history folders, the state file `[]`, alice's old playlist → 404. Subscriptions still `[Bitcoin, Linux, Mabox Linux]` |
| F | Final package: `ody-chan: linux` twice, right after a restart | **10 channels shown both times** | `Loaded plugin: "Odysee" "0.4.1.0"` (20:21:34). First (cold) search and second search: "Listes de lecture: 10". Screenshots `.work/v041/F-final-run1-search.png`, `.work/v041/F-final-run2-search.png` |
| C | Settings page (admin) | **Example shown** | "Example in the Jellyfin search bar: search videos and channels: "ody: linux" · search channels only: "ody-chan: linux" (channels appear under Playlists)". Typing `chan:` updates it to "chan: linux"; typing the invalid `c` shows the default "ody-chan: linux" again. Nothing saved. Screenshot `.work/v041/C-admin-example.png` |

Odysee API calls over D1-D7: 2 lighthouse, 3 hydration or claim_search calls.

## What the user sees

After typing `ody-chan: linux` in the Jellyfin Web search bar, the page shows one row titled "Playlists" ("Listes de
lecture" in French) with one square card per channel found, labelled with the channel name. Before a channel playlist is
opened, its card has Jellyfin's generic playlist icon and a "played" check mark (an empty playlist counts as played).
Opening a card shows the playlist page with the channel's latest free videos and the usual play, shuffle, played and
heart buttons. The heart follows the channel in Odysee > Subscriptions. If Odysee answers slowly (more than about 6 s),
the first search can show "no result"; searching again a few seconds later shows the channels. This happened once in
three cold searches (D1); the README says so.

## Not verified

- French text of the settings example (checked in the code only; the server stayed in English).
- Deletion 1 h after the last use (unit-tested with a fake clock, not waited for in the container).
- Android and Android TV clients.
