# Jellyfin Odysee Plugin

Browse, search and watch free [Odysee](https://odysee.com) videos from your Jellyfin 12 server, with Jellyfin's own resume and watch history. No transcoding, no full downloads.

> [!NOTE]
> **v0.4.3 — channel search results (with thumbnails) show in the Jellyfin search as playlists, with Ids nobody can guess; compatible with the Meilisearch plugin; private per-user channels, optional Trending/Recent, anonymous mode.** Validated on Jellyfin 12.4 with Jellyfin Web. Android and Android TV
> are not validated yet, and per-user Odysee sign-in is not available. See [Limitations](#limitations).

## Contents

- [Features](#features)
- [Requirements](#requirements)
- [Installation](#installation)
  - [Manual install (ZIP)](#manual-install-zip)
  - [From the plugin repository](#from-the-plugin-repository)
  - [Update and uninstall](#update-and-uninstall)
- [Usage](#usage)
- [Folders](#folders)
- [Limitations](#limitations)
- [Compatibility with other plugins](#compatibility-with-other-plugins)
- [Administration notes](#administration-notes)
- [Project status](#project-status)
- [Development](#development)
- [Security](#security)
- [License](#license)

## Features

- **Odysee channel** in Jellyfin with Trending and Recent videos (each can be hidden by the administrator, v0.4.0): title, description, channel, duration, date and thumbnail.
- **Odysee search from the Jellyfin search bar**, only when the term starts with `ody:` (for example `ody: linux`): videos appear in the normal results, channels in **Odysee → Search → Found channels**. `ody-chan: linux` looks for channels only and shows each channel found under **Playlists** in the search results (v0.4.1). Other terms never contact Odysee.
- **Channels and subscriptions**: every Odysee channel you meet (in a list or a search) gets a folder in **Odysee → Channels**. Tap Jellyfin's heart on a channel folder and it gets its own folder in your **Odysee → Subscriptions** (v0.3.0: one folder per channel, with its latest free videos). Hearts are per Jellyfin user; there is no Odysee account involved.
- **Per-user switch** (v0.3.0): an administrator can turn Odysee off for selected Jellyfin users.
- **English or French** (v0.3.0): folder names, labels and the admin page follow the language chosen by the administrator (English by default).
- **Original-quality playback** of the source MP4, with seeking.
- **Jellyfin owns progress**: resume position and watched state are kept per Jellyfin user. Videos opened from search, or that have left Trending, keep their position but do not appear in "Continue Watching".
- **Never transcodes**: if a client can't play the original file, playback fails with a clear error instead of falling back to ffmpeg.
- **Paid and members-only content is never played.** The plugin never triggers a purchase.

## Requirements

| | |
|---|---|
| Jellyfin server | **12.4** or later in the 12.x line (`targetAbi 12.4.0.0`) |
| Runtime | .NET 10, bundled with Jellyfin 12 |
| Tested image | `lscr.io/linuxserver/jellyfin:12.4ubu2604-ls60` |
| Network | The server must reach `odysee.com`, `api.na-backend.odysee.com`, `lighthouse.odysee.tv` and `player.odycdn.com` over HTTPS |

## Installation

### Manual install (ZIP)

1. Download `odysee_<version>.zip` from the [Releases](https://github.com/garnajee/jellyfin-plugin-odysee/releases) page.
2. Unzip it into a folder named `Odysee_<version>` inside Jellyfin's plugin directory:
   - LinuxServer Docker image: `/config/data/plugins/`
   - Other installs: `<Jellyfin data dir>/plugins/`. The path is shown under **Dashboard → Paths**.
3. Restart Jellyfin.

### From the plugin repository

1. In Jellyfin, go to **Dashboard → Plugins → Repositories** (or **Catalog → ⚙ Settings**) and add a repository:
   - **Name:** `Odysee`
   - **URL:**
     ```
     https://raw.githubusercontent.com/garnajee/jellyfin-plugin-odysee/main/manifest.json
     ```
2. Open **Catalog**, find **Odysee** under *Channels* and click **Install**.
3. Restart Jellyfin.
4. The **Odysee** channel appears under *Channels* on the home screen.

> [!NOTE]
> This URL only works once the GitHub repository is public and a release is published. Jellyfin downloads the manifest and the ZIP without authentication, so a private repository returns 404.

### Update and uninstall

- **Update:** with the repository installed, Jellyfin offers new versions under **Dashboard → Plugins**. For a manual install, replace the folder and restart.
- **Uninstall:** go to **Dashboard → Plugins → Odysee → Uninstall**, then restart. Watch progress for Odysee items is removed along with the items.

## Usage

- Open the **Odysee** channel to browse Trending and Recent videos.
- To search Odysee, type `ody:` then your terms in Jellyfin's normal **search** (`ody: linux`, `ODY:linux`). The first search for a new term may take a few seconds. Without the prefix, Jellyfin only searches what is already in your library. The prefix can be changed or the Odysee search turned off in the plugin settings.
- To look for channels only, type `ody-chan:` then your terms (`ody-chan: linux`) in Jellyfin's search. No video is searched. Each channel found appears in the results under **Playlists**, named after the channel (v0.4.1). Open one to see the channel's latest free videos; tap its heart to follow the channel in **Subscriptions**. These channel playlists are private to you and temporary: they are removed one hour after you last used them (a channel you hearted stays in **Subscriptions** and **Channels**). The channels are also listed in **Odysee → Search → Found channels**. If Odysee answers slowly (more than about 12 seconds), the first search can show no result: search again a few seconds later.
- Example: `ody: linux` finds videos (and channels, in **Found channels**); `ody-chan: linux` finds channels only, shown as playlists. Both prefixes can be changed by the administrator; the plugin settings page shows the current ones.
- To follow a channel: open **Odysee → Channels** (or **Search → Found channels** after an `ody:` search), then tap the heart on the channel folder. **Odysee → Subscriptions** shows one folder per hearted channel, sorted by name (100 at most); each lists that channel's latest free videos. Remove the heart on the channel folder (in **Channels**) to drop it: its Subscriptions folder disappears at the next refresh, and videos you watched stay in **Kept** and in your history.
- Folder names above are the English ones (default). With French selected they are *Abonnements*, *Chaînes*, *Tendances*, *Récents*, *Recherche*, *Conservées*, *Chaînes trouvées* and the history playlist is *Historique Odysee*.
- For guaranteed no-transcoding, an administrator can disable *Allow video playback that requires transcoding* and *Allow video playback that requires conversion without re-encoding* for each user. These options also apply to that user's local libraries.

## Folders

Each user's private **Odysee** channel contains these folders (English names; French names in [Usage](#usage)).
Every folder is private to its user.

| Folder | What it holds |
|---|---|
| **Trending** | Popular free Odysee videos right now (20). Can be hidden by the administrator. |
| **Recent** | The newest free Odysee videos (20). Can be hidden by the administrator. |
| **Search** | Videos found by your `ody:` searches during the last hour. Watched ones move to **Kept** when they expire. |
| **Search → Found channels** | Channels found by your `ody:` and `ody-chan:` searches during the last hour (all of them, most recent search first). Open one to see its latest free videos; tap the heart to subscribe. |
| **Channels** | Every Odysee channel you have met in a list or a search, up to 500; when full, the channel met least recently that has no heart is dropped. The heart on these folders is what drives **Subscriptions**. |
| **Subscriptions** | One folder per hearted channel, sorted by name (100 at most), each with that channel's latest free videos. |
| **Kept** | Videos you started, finished or hearted that are no longer in their original folder (left Trending, search expired, heart removed, folder hidden). Resume position and watched state are kept. A video stays while it is in progress or hearted, and for 30 days after it was last watched to the end. |

The **Odysee history** playlist (*Historique Odysee* in French), in Jellyfin's playlists, lists the Odysee videos you
watched, ordered by the date you last played them (most recent first). It is private to you and updated automatically.

**Channel playlists** (v0.4.1): each channel found by an `ody-chan:` search becomes a private playlist named after the
channel. This is how the channel shows up in the Jellyfin search: Jellyfin Web shows playlists in its results, but never
channel folders. The playlist is created empty and filled with the channel's latest free videos (20) the first time you
open it. A heart on it is the same as a heart on the channel folder, so it feeds **Subscriptions**. It is removed one
hour after you last used it, or when Jellyfin restarts; a heart you gave it stays on the channel. These playlists also
appear in your **Playlists** library and in the *Add to playlist* menu while they exist. If you add something else to
one, the plugin leaves it to you and never deletes it. Since v0.4.2 each one shows the channel's Odysee thumbnail in the
search results, before you open it. The image is fetched once through the Odysee resizer, with the same safety checks
and 15-minute cache as the other thumbnails, and no extra Odysee call. It is saved in the playlist's own folder and
deleted with the playlist. A channel without a thumbnail keeps Jellyfin's generic playlist icon. Since v0.4.3 the
playlists the plugin creates (channel playlists and **Odysee history**) are stored on disk in an opaque folder
(`odysee-` and 32 hexadecimal characters, different for each user) instead of a folder named after the channel; the
name you see is unchanged.

**Hiding Trending or Recent** (v0.4.0, **Dashboard → Plugins → Odysee → Folders**): the folder disappears from every
private channel at the next browse and makes no more Odysee calls. Videos already watched from it move to **Kept**
within about a minute, with their resume position, watched state, *Continue watching* entry and history. Videos never
watched disappear. Ticking the box again brings the folder back with the same Ids.

## Limitations

These come from Jellyfin's plugin model, the clients, or Odysee itself. A server-side plugin cannot work around them.

| Limitation | Why |
|---|---|
| No per-user Odysee login yet | Waiting for an OAuth client ID from Odysee. Anonymous mode only. |
| No likes or comments from Jellyfin | No Jellyfin client has a button a plugin could hook into. Subscriptions use Jellyfin's own heart on a channel folder and stay on your server (nothing is sent to Odysee). |
| Channels show in the Web search as playlists, and only for `ody-chan:` | Jellyfin Web never shows channel folders in its search (any folder of a plugin channel is reported as `ChannelFolderItem`), and a series would make Jellyfin send the creator's name to TMDb and OMDb (tested, see [`docs/phase3/v04-spike-results.md`](docs/phase3/v04-spike-results.md) and [`docs/phase3/v041-spike-results.md`](docs/phase3/v041-spike-results.md)). So `ody-chan:` shows each channel as a temporary private playlist (see [Folders](#folders)). `ody:` keeps showing videos only; its channels are in **Odysee → Search → Found channels** (for one hour) and **Odysee → Channels**. |
| Private search results | Videos found by your `ody:` searches live in your own private Odysee channel; other users never see them. Search terms are never stored. |
| Subscriptions refresh | Jellyfin caches a channel listing for up to 3 hours. Changing a heart refreshes **Subscriptions** at once; new uploads of hearted channels may take up to 3 hours to show. The heart counts on the channel folder in **Channels**, not on its Subscriptions folder. |
| Odysee items are unrated | Odysee videos, folders and channels carry no parental rating (mature-tagged content is still excluded). A Jellyfin profile set to block unrated items will not see any Odysee content. |
| Paid and members-only videos can't be played | Shown as unavailable. The plugin never buys content on your behalf. |
| No quality selection | Only the original MP4 plays directly. Odysee's HLS variants would require ffmpeg. |
| Video goes through your Jellyfin server | Odysee's stream URLs expire after about 10 minutes, and browsers would fail to seek after that. Jellyfin relays the bytes without transcoding, so expect upload bandwidth usage on your server. |
| Shared rate limit | Odysee rate-limits by IP address. Everyone in your home shares the same budget of new videos started per minute. |
| Client support | Validated on Jellyfin Web (Chromium, Firefox). Android and Android TV are not validated yet. |

## Compatibility with other plugins

### Meilisearch

[jellyfin-plugin-meilisearch](https://github.com/arnesacnussem/jellyfin-plugin-meilisearch) replaces Jellyfin's
database search with a Meilisearch server.

**Verdict: compatible from Odysee v0.4.2 on.** Tested on 2026-11-26 with Jellyfin 12.4.0, Meilisearch plugin 1.12.1.7
(`targetAbi` 12.0.0.0, loads on 12.4) and Meilisearch server v1.58.0. Details:
[`docs/phase3/v042-meilisearch-compat.md`](docs/phase3/v042-meilisearch-compat.md).

- `ody:` and `ody-chan:` work with Meilisearch enabled. The Odysee results come first, followed by any matches
  Meilisearch finds in your library for the same words.
- With Odysee **v0.4.1 or older** (not recommended), Jellyfin drops every Odysee result whenever Meilisearch also finds
  something for the term. With the default *matching strategy* (`last`), Meilisearch finds nothing for `ody: ...` so it
  works. With `frequency` (or a library item containing the word "ody"), `ody:` shows Meilisearch's results instead of
  Odysee's. Update to v0.4.2.
- Searches without a prefix are answered by Meilisearch as usual. They also find the Odysee videos and channel
  playlists that are already in your private channel (titles are indexed like any other item), exactly as Jellyfin's
  own search does. Other users never see them: Jellyfin filters Meilisearch's answers per user (tested with a second
  user), and the Odysee plugin also removes other users' private channel items from every search answer.
- Meilisearch only reads Jellyfin's database. Indexing never contacts Odysee and never starts a playback. Channel
  playlists and search results are temporary, so they come and go in the Meilisearch index; this costs one small index
  update per change.
- No setting to change on either side. Nothing is sent to Odysee by Meilisearch, and the Odysee plugin sends nothing to
  Meilisearch beyond what Jellyfin's database already holds (item names, overviews, paths of your private channel).

## Administration notes

- Settings are under **Dashboard → Plugins → Odysee**: language (English or French), master switch, disk cache size
  (50–500 MB), thumbnail cache duration, playback budget and statistics with recent Odysee API errors.
- **Users** section (v0.3.0): untick a user to turn Odysee off for them (no Odysee channel, search or playback; their
  requests get the same answer as an unknown item). If that user already has a private channel, it is **permanently
  deleted** after a confirmation: Odysee items, *Odysee history* playlist, kept videos, channels and hearts. Ticking
  them again later gives a new, empty channel. Saved separately with **Save users**.
- **Folders** (v0.4.0): untick *Show the Trending folder* or *Show the Recent folder* to hide it from every private
  channel (see [Folders](#folders)). Both are shown by default.
- **Search prefixes** (v0.4.0): `ody:` (videos and channels) and `ody-chan:` (channels only) by default. The settings
  page shows an example built from the current values (for example "`ody: linux`" and "`ody-chan: linux`"). Each is 2 to
  12 characters among letters, digits, `:` and `-`, case-insensitive. They must differ and neither may start with the
  other; the page refuses such a pair and the server resets an invalid value to its default. Upgrade note: a
  general prefix of `od` or `ody` (allowed before v0.4.0) starts `ody-chan:`, so it is reset to `ody:` on the first
  v0.4.0 start. To keep it, set a different channel prefix (for example `chan:`), then set the general prefix again.
- **Language** (v0.3.0): changing it renames the folders at the next browse and the history playlist in place; Ids,
  resume positions and history are kept. Labels of videos already stored (*[Paid]*, channel line) are rewritten in the
  background.
- Refused stream requests are answered exactly like an unknown item; Jellyfin logs each of them as an `ERR` line from
  its exception middleware (path only, no query string). This is expected.
- Keep Jellyfin logging at `Information` in production: at `Debug`, Jellyfin itself logs search terms and internal
  stream paths. If *slow response warnings* are enabled, Jellyfin may log the full URL of slow requests, including a
  search term.

## Project status

| Area | Status |
|---|---|
| Feasibility study, architecture, security reviews | ✅ Done |
| Catalogue, thumbnails, search, playback, admin page | ✅ Done (v0.1.0) |
| Private per-user channels, history playlist, favourite channels, `ody:` search | ✅ Done (v0.2.0) |
| Subscriptions per channel, per-user switch, English/French admin and folders | ✅ Done (v0.3.0) |
| Optional Trending/Recent folders, channel-only search prefix | ✅ Done (v0.4.0) |
| Channels found by `ody-chan:` shown in the Jellyfin search (channel playlists) | ✅ Done (v0.4.1) |
| Android / Android TV validation | ⏳ Pending hands-on tests |
| Per-user Odysee sign-in | ⏳ Waiting for an OAuth client ID from Odysee |
| Official Jellyfin plugin catalogue | ⏳ Not submitted (repository is private) |

The plan, design decisions and test reports are in [`docs/`](docs/). Start with [`docs/PLAN.md`](docs/PLAN.md) and [`docs/architecture/README.md`](docs/architecture/README.md).

## Development

```bash
dotnet build Jellyfin.Plugin.Odysee.sln     # .NET 10 SDK
dotnet test  Jellyfin.Plugin.Odysee.sln
scripts/build-plugin.sh                     # builds the plugin into artifacts/plugin/
scripts/test-env.sh up && scripts/test-env.sh bootstrap && scripts/test-env.sh smoke   # local Jellyfin 12.4 in Docker
```

Docker image builds must go through `scripts/docker-build-lock.sh` so that only one runs at a time. See [`docs/docker-build-lock.md`](docs/docker-build-lock.md).

## Security

The plugin treats every URL and string coming from Odysee as untrusted:

- thumbnails are fetched by the plugin with SSRF protection;
- stream endpoints require a Jellyfin session;
- no secrets or signed URLs are written to logs;
- the playlists it creates get Ids that cannot be guessed (v0.4.3). Jellyfin serves item images without
  authentication and derives a playlist's Id from its folder name; up to v0.4.2 that folder was the channel name or
  "Odysee history", so anyone reaching the server could compute the Id and learn whether a user had searched a given
  channel in the last hour, or fetch the image of a history playlist. The folder name is now derived from the plugin's
  secret identity key and the user's private channel. Remaining: playlists you create yourself, and history playlists
  left behind by earlier versions that the plugin no longer tracks, keep Jellyfin's usual name-based Ids (delete them
  if you do not need them).

Please report vulnerabilities privately through GitHub Security Advisories, not in public issues.

## License

[MIT](LICENSE). This plugin is not affiliated with Odysee or the Jellyfin project.
