# Jellyfin Odysee Plugin

[![CI](https://github.com/garnajee/jellyfin-plugin-odysee/actions/workflows/ci.yml/badge.svg)](https://github.com/garnajee/jellyfin-plugin-odysee/actions/workflows/ci.yml)
[![Release](https://img.shields.io/github/v/release/garnajee/jellyfin-plugin-odysee)](https://github.com/garnajee/jellyfin-plugin-odysee/releases/latest)
[![Downloads](https://img.shields.io/github/downloads/garnajee/jellyfin-plugin-odysee/total)](https://github.com/garnajee/jellyfin-plugin-odysee/releases)
[![Issues](https://img.shields.io/github/issues/garnajee/jellyfin-plugin-odysee)](https://github.com/garnajee/jellyfin-plugin-odysee/issues)
[![Contributors](https://img.shields.io/github/contributors/garnajee/jellyfin-plugin-odysee)](https://github.com/garnajee/jellyfin-plugin-odysee/graphs/contributors)
[![Last commit](https://img.shields.io/github/last-commit/garnajee/jellyfin-plugin-odysee)](https://github.com/garnajee/jellyfin-plugin-odysee/commits/main)
[![Stars](https://img.shields.io/github/stars/garnajee/jellyfin-plugin-odysee?style=flat)](https://github.com/garnajee/jellyfin-plugin-odysee/stargazers)
[![CodeQL](https://github.com/garnajee/jellyfin-plugin-odysee/actions/workflows/codeql.yml/badge.svg)](https://github.com/garnajee/jellyfin-plugin-odysee/actions/workflows/codeql.yml)
[![License](https://img.shields.io/github/license/garnajee/jellyfin-plugin-odysee)](LICENSE)
![Jellyfin](https://img.shields.io/badge/Jellyfin-12.4-00a4dc)
![.NET](https://img.shields.io/badge/.NET-10-512bd4)

Browse, search and watch free [Odysee](https://odysee.com) videos in Jellyfin 12.
Resume and watch history stay with Jellyfin. The plugin never transcodes.

> [!NOTE]
> Tested on Jellyfin 12.4 with Jellyfin Web. Android and Android TV are not validated yet.
> Odysee sign-in is not available. See [Limitations](#limitations) and [Signing in to Odysee](docs/odysee-sign-in.md).

## Contents

- [Features](#features)
- [Requirements](#requirements)
- [Installation](#installation)
- [Usage](#usage)
- [Folders](#folders)
- [What was tested](#what-was-tested)
- [Limitations](#limitations)
- [Compatibility with other plugins](#compatibility-with-other-plugins)
- [Administration](#administration)
- [Project status](#project-status)
- [Development](#development)
- [Security](#security)
- [License](#license)

## Features

- **Private Odysee channel per user.** Nobody else sees your folders, history or hearts.
- **Trending and Recent folders.** The administrator can hide either one.
- **Search from the Jellyfin search bar.** `ody: linux` finds videos and channels. `ody-chan: linux` finds channels only.
- **Channel subscriptions.** Tap Jellyfin's heart on a channel. Its latest videos appear in your Subscriptions.
- **Full history.** Every Odysee video you watch appears in Continue Watching and in a private playlist.
- **Original MP4 playback** with seeking. No transcoding. No full download.
- **Per-user switch.** The administrator can turn Odysee off for chosen users.
- **English or French.** Folder names, labels and the admin page follow the administrator's choice.
- **Safe by design.** Paid and members-only videos are never played or bought. Mature content is excluded.

## Requirements

| Item | Value |
|---|---|
| Jellyfin server | 12.4 or later in the 12.x line (`targetAbi` 12.4.0.0) |
| Runtime | .NET 10, bundled with Jellyfin 12 |
| Tested image | `lscr.io/linuxserver/jellyfin:12.4ubu2604-ls60` |
| Network | HTTPS access to `odysee.com`, `api.na-backend.odysee.com`, `lighthouse.odysee.tv` and `player.odycdn.com` |

## Installation

### From the plugin repository (recommended)

1. In Jellyfin, open **Dashboard → Plugins → Repositories** and add a repository.
2. Name: `Odysee`. URL:
   ```
   https://raw.githubusercontent.com/garnajee/jellyfin-plugin-odysee/main/manifest.json
   ```
3. Open **Catalog**, find **Odysee** under *Channels* and click **Install**.
4. Restart Jellyfin.

### Manual install (ZIP)

1. Download `odysee_<version>.zip` from the [Releases](https://github.com/garnajee/jellyfin-plugin-odysee/releases) page.
2. Unzip it into a folder named `Odysee_<version>` in Jellyfin's plugin directory.
   - LinuxServer image: `/config/data/plugins/`
   - Other installs: `<Jellyfin data dir>/plugins/` (see **Dashboard → Paths**)
3. Restart Jellyfin.

### Update and uninstall

- **Update.** With the repository added, Jellyfin offers new versions under **Dashboard → Plugins**. For a manual install, replace the folder and restart.
- **Uninstall.** Go to **Dashboard → Plugins → Odysee → Uninstall**, then restart. Odysee items and their watch progress are removed.

## Usage

- Open the **Odysee** channel to browse Trending and Recent videos.
- **Search videos and channels.** Type `ody:` and your terms in Jellyfin's search, for example `ody: linux`.
  Videos appear in the results. Channels appear in **Odysee → Search → Found channels**.
- **Search channels only.** Type `ody-chan: linux`.
  Each channel appears under **Playlists** in the results, with its thumbnail.
  Open one to see its latest videos. Tap its heart to subscribe.
- **Without a prefix**, Jellyfin only searches your library. The plugin never contacts Odysee.
- **Slow first search.** If Odysee takes more than 12 seconds, the first search may be empty. Search again.
- **Follow a channel.** Tap the heart on a channel folder in **Channels** or **Found channels**.
  **Subscriptions** then shows one folder per hearted channel. Remove the heart to drop it.
- **Prefixes** are editable in the plugin settings. The settings page shows an example.
- **French names.** With French selected, the folders are *Abonnements*, *Chaînes*, *Tendances*, *Récents*, *Recherche*, *Conservées* and *Chaînes trouvées*. The history playlist is *Historique Odysee*.
- **Guaranteed no transcoding.** Turn off the transcoding and remux options for each user. They also apply to that user's local libraries.

## Folders

Each user has a private **Odysee** channel with these folders.

| Folder | What it holds |
|---|---|
| **Trending** | The 20 most popular free videos. The administrator can hide it. |
| **Recent** | The 20 newest free videos. The administrator can hide it. |
| **Search** | Videos found by your `ody:` searches in the last hour. |
| **Search → Found channels** | Channels found by your `ody:` and `ody-chan:` searches in the last hour. Latest search first. |
| **Channels** | Every channel you have met, up to 500. The heart here drives **Subscriptions**. |
| **Subscriptions** | One folder per hearted channel, sorted by name, 100 at most. Each shows 20 latest free videos. |
| **Kept** | Watched videos that left their original folder. They keep their position and watched state. |

**Odysee history** is a private Jellyfin playlist. It lists the videos you watched, most recent first.

**Kept.** A video stays while it is in progress or hearted. It stays 30 days after you finish it.

**Channel playlists.** Each channel found by `ody-chan:` becomes a private, temporary playlist.
Jellyfin Web shows playlists in its search but never channel folders. That is why.

- It starts empty and fills with the 20 latest videos when you open it.
- Its heart is the channel's heart.
- It disappears one hour after last use, or at restart.
- The channel's thumbnail is fetched once, through the Odysee resizer and the usual safety checks.
- It is stored in an opaque folder name, so nobody can guess its Id.

**Hiding Trending or Recent.** Open **Dashboard → Plugins → Odysee → Folders**.
Watched videos move to **Kept** with their position and history. Unwatched ones disappear.

## What was tested

Checked on Jellyfin 12.4 with Jellyfin Web (Chromium and Firefox), in a container.

- **Install.** Added the repository URL in Jellyfin, installed v0.4.4 from the catalog and restarted. Jellyfin checked the MD5, loaded the plugin and removed the older version.
- **Playback.** Direct play of the original MP4. Seeking after the signed URL expired. Resume. No ffmpeg process.
- **Access.** Anonymous and API-key requests get the same answer as an unknown item. Parental schedule is enforced.
- **Isolation.** A second user cannot reach another user's items, folders, playlists or images by Id.
- **Search.** No Odysee call without a prefix. `ody:` and `ody-chan:` results. No external metadata provider is called.
- **Upgrades.** Each release was upgraded from the previous one. History and resume positions are kept, except where the release notes say otherwise.
- **Admin page.** Language, folders, search prefixes and per-user switch, in a real browser.
- **Meilisearch.** Tested with its plugin and a local server. See [Compatibility](#compatibility-with-other-plugins).
- **Automated.** About 1,300 unit and integration tests run in CI.

**Not tested yet:** Android, Android TV, iOS, a NAS reverse proxy, HTTPS-only setups.
Reports are in [`docs/phase3/`](docs/phase3/).

## Limitations

A server plugin cannot work around these. They come from Jellyfin, the clients or Odysee.

| Limitation | Why |
|---|---|
| No Odysee sign-in | Needs an OAuth client ID from Odysee. See [Signing in to Odysee](docs/odysee-sign-in.md). |
| No likes or comments | No Jellyfin client has a button a plugin can use. |
| Subscriptions stay on your server | They use Jellyfin's heart. Nothing is sent to Odysee. |
| Channels show in search only as playlists | Jellyfin Web never lists channel folders. A series would send creator names to TMDb and OMDb. |
| `ody:` shows videos only in the results | Its channels are in **Found channels**. |
| Odysee items are unrated | A profile that blocks unrated items will not see Odysee. Mature-tagged content is excluded anyway. |
| Paid and members-only videos | Shown as unavailable. Never played, never bought. |
| No quality choice | Only the original MP4 plays directly. HLS would need ffmpeg. |
| Video passes through your server | Odysee URLs expire after about 10 minutes. Jellyfin relays the bytes without transcoding. Expect upload bandwidth use. |
| Shared rate limit | Odysee limits by IP address. Everyone at home shares one budget of new videos per minute. |
| New uploads can be late | Jellyfin caches a channel listing for up to 3 hours. A new heart refreshes at once. |
| Not on Android yet | Android and Android TV are not validated. |

## Compatibility with other plugins

### Meilisearch

[jellyfin-plugin-meilisearch](https://github.com/arnesacnussem/jellyfin-plugin-meilisearch) replaces Jellyfin's database search.

**Compatible from Odysee v0.4.2.** Tested with Jellyfin 12.4.0, Meilisearch plugin 1.12.1.7 and Meilisearch server 1.58.0.
Details: [`docs/phase3/v042-meilisearch-compat.md`](docs/phase3/v042-meilisearch-compat.md).

- `ody:` and `ody-chan:` work with Meilisearch on. Odysee results come first.
- Before v0.4.2, Jellyfin dropped Odysee results whenever Meilisearch found something. Update to v0.4.2 or later.
- Searches without a prefix are answered by Meilisearch as usual.
  They also find Odysee items already in your private channel, like Jellyfin's own search.
- Other users never see them. Jellyfin filters each user's results, and the plugin removes foreign items.
- Meilisearch only reads Jellyfin's database. Indexing never contacts Odysee.
- No setting to change on either side.

## Administration

Open **Dashboard → Plugins → Odysee**.

- **General.** Language, master switch, disk cache size (50–500 MB), thumbnail cache time, playback budget.
- **Statistics.** Cache use, counters and recent Odysee API errors.
- **Users.** Untick a user to turn Odysee off for them.
  Their private channel is **permanently deleted** after a confirmation.
  That covers items, history playlist, kept videos, channels and hearts.
  Ticking them again gives a new, empty channel. Save with **Save users**.
- **Folders.** Show or hide Trending and Recent.
- **Search prefixes.** Defaults are `ody:` and `ody-chan:`.
  Each is 2 to 12 characters: letters, digits, `:` and `-`. Case does not matter.
  They must differ, and neither may start with the other.
  An invalid value is reset to its default.
- **Playback mode.** `Flags` is the default. Jellyfin asks the plugin for the stream and the plugin relays it.
  `PathApiKey` puts your session token in the media path. Use it only if a client refuses `Flags`.
  The token can then appear in proxy logs.
- **Language.** Changing it renames folders and the history playlist. Ids, positions and history are kept.

**Logs.**

- Refused stream requests are logged by Jellyfin as `ERR` lines. This is expected.
- Keep logging at `Information`. At `Debug`, Jellyfin logs search terms and internal stream paths.
- Slow-response warnings may log the full URL of a slow request, including a search term.

## Project status

| Area | Status |
|---|---|
| Feasibility study, architecture, security reviews | ✅ Done |
| Catalogue, thumbnails, search, playback, admin page | ✅ Done (v0.1.0) |
| Private per-user channels, history playlist, favourite channels, `ody:` search | ✅ Done (v0.2.0) |
| Subscriptions per channel, per-user switch, English/French admin and folders | ✅ Done (v0.3.0) |
| Optional Trending/Recent folders, channel-only search prefix | ✅ Done (v0.4.0) |
| Channels found by `ody-chan:` shown in the Jellyfin search, with thumbnails | ✅ Done (v0.4.1–v0.4.3) |
| Meilisearch plugin compatibility | ✅ Done (v0.4.2) |
| Android / Android TV validation | ⏳ Pending hands-on tests |
| Per-user Odysee sign-in | ⏳ Needs an OAuth client ID from Odysee ([details](docs/odysee-sign-in.md)) |
| Official Jellyfin plugin catalogue | ⏳ Not submitted |

The plan, design decisions and test reports are in [`docs/`](docs/).
Start with [`docs/PLAN.md`](docs/PLAN.md) and [`docs/architecture/README.md`](docs/architecture/README.md).

## Development

```bash
dotnet build Jellyfin.Plugin.Odysee.sln     # .NET 10 SDK
dotnet test  Jellyfin.Plugin.Odysee.sln
scripts/build-plugin.sh                     # builds the plugin into artifacts/plugin/
scripts/test-env.sh up && scripts/test-env.sh bootstrap && scripts/test-env.sh smoke   # local Jellyfin 12.4 in Docker
```

Docker image builds must go through `scripts/docker-build-lock.sh`, so only one runs at a time.
See [`docs/docker-build-lock.md`](docs/docker-build-lock.md). Releases are described in [`docs/RELEASING.md`](docs/RELEASING.md).

## Security

The plugin treats every URL and string from Odysee as untrusted.

- Thumbnails are fetched with SSRF protection.
- Stream endpoints need a Jellyfin session.
- Secrets and signed URLs never reach the logs.
- The playlists it creates have Ids nobody can guess.
  Jellyfin serves images without authentication and derives a playlist's Id from its folder name.
  The plugin now names those folders from its secret key and the user's private channel.
  Playlists you create yourself, and history playlists left by older versions, keep Jellyfin's usual Ids.
  Delete them if you do not need them.

Please report vulnerabilities privately through GitHub Security Advisories. Do not use public issues.
See [`SECURITY.md`](SECURITY.md).

## License

[MIT](LICENSE). This plugin is not affiliated with Odysee or the Jellyfin project.
