# Jellyfin Odysee Plugin

Browse, search and watch free [Odysee](https://odysee.com) videos from your Jellyfin 12 server, with Jellyfin's own resume and watch history. No transcoding, no full downloads.

> [!WARNING]
> **Pre-release, not ready for use.** There is no published version yet, and the repository install URL below does not work yet. See [Project status](#project-status).

## Contents

- [Features](#features)
- [Requirements](#requirements)
- [Installation](#installation)
  - [From the plugin repository (recommended)](#from-the-plugin-repository-recommended)
  - [Manual install (ZIP)](#manual-install-zip)
  - [Update and uninstall](#update-and-uninstall)
- [Usage](#usage)
- [Limitations](#limitations)
- [Project status](#project-status)
- [Development](#development)
- [Security](#security)
- [License](#license)

## Features

- **Odysee channel** in Jellyfin with Trending and Recent videos: title, description, channel, duration, date and thumbnail.
- **Global search**: Odysee results appear in Jellyfin's normal search on every client.
- **Original-quality playback** of the source MP4, with seeking.
- **Jellyfin owns progress**: resume, watched state and "Continue Watching" work per Jellyfin user, across clients.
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

### From the plugin repository (recommended)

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

### Manual install (ZIP)

1. Download `odysee_<version>.zip` from the [Releases](https://github.com/garnajee/jellyfin-plugin-odysee/releases) page.
2. Unzip it into a folder named `Odysee_<version>` inside Jellyfin's plugin directory:
   - LinuxServer Docker image: `/config/data/plugins/`
   - Other installs: `<Jellyfin data dir>/plugins/`. The path is shown under **Dashboard → Paths**.
3. Restart Jellyfin.

### Update and uninstall

- **Update:** with the repository installed, Jellyfin offers new versions under **Dashboard → Plugins**. For a manual install, replace the folder and restart.
- **Uninstall:** go to **Dashboard → Plugins → Odysee → Uninstall**, then restart. Watch progress for Odysee items is removed along with the items.

## Usage

- Open the **Odysee** channel to browse Trending and Recent videos.
- Use Jellyfin's normal **search** to find Odysee videos by title, channel or keyword. The first search for a new term may take a few seconds.
- For guaranteed no-transcoding, an administrator can disable *Allow video playback that requires transcoding* and *Allow video playback that requires conversion without re-encoding* for each user. These options also apply to that user's local libraries.

## Limitations

These come from Jellyfin's plugin model, the clients, or Odysee itself. A server-side plugin cannot work around them.

| Limitation | Why |
|---|---|
| No per-user Odysee login yet | Waiting for an OAuth client ID from Odysee. Anonymous mode only. |
| No likes, comments or subscriptions from Jellyfin | No Jellyfin client has a button a plugin could hook into. |
| Paid and members-only videos can't be played | Shown as unavailable. The plugin never buys content on your behalf. |
| No quality selection | Only the original MP4 plays directly. Odysee's HLS variants would require ffmpeg. |
| Video goes through your Jellyfin server | Odysee's stream URLs expire after about 10 minutes, and browsers would fail to seek after that. Jellyfin relays the bytes without transcoding, so expect upload bandwidth usage on your server. |
| Shared rate limit | Odysee rate-limits by IP address. Everyone in your home shares the same budget of new videos started per minute. |
| Client support | Server-side checks only so far. Android and Android TV still need hands-on testing. |

## Project status

| Phase | Status |
|---|---|
| 0: Feasibility study and prototype | ✅ Done (tag `v0.0.1-poc`) |
| 2: Architecture | 🔄 Security amendments in progress |
| 3: Plugin foundation | 🔄 In progress |
| 4–8: Catalogue, auth, playback, cache | ⏳ Planned |
| First installable release (`v0.1.0`) | ⏳ Not yet |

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
- no secrets or signed URLs are written to logs.

Please report vulnerabilities privately through GitHub Security Advisories, not in public issues.

## License

[MIT](LICENSE). This plugin is not affiliated with Odysee or the Jellyfin project.
