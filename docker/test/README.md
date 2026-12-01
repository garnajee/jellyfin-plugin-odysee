# Jellyfin 12.4 test environment

Local only (any Docker runtime on a Mac: tested with Kiri and Colima; Docker on CI). Never linked to the NAS or production.
Pinned image: `lscr.io/linuxserver/jellyfin:12.4ubu2604-ls60` (Jellyfin 12.4.0).

## Usage

```bash
docker context use kiri                  # or: colima start --cpu 4 --memory 6 (any Docker runtime works)
cp docker/test/.env.example docker/test/.env   # then choose the test passwords
scripts/test-env.sh pull                 # via scripts/docker-build-lock.sh
scripts/test-env.sh up                   # http://127.0.0.1:8096 (loopback only)
scripts/test-env.sh bootstrap            # wizard, admin, alice, API token
scripts/test-env.sh smoke                # version, /Plugins, logs
scripts/test-env.sh logs | down
FORCE=1 scripts/test-env.sh reset        # deletes docker/test/config/
```

**After a `reset`**: create `docker/test/config/data/plugins` before `up`
(`mkdir -p docker/test/config/data/plugins`). Without this folder, the nested plugin mount
(`/config/data/plugins/Odysee_*`) fails: `mkdirat .../config/data/plugins: no such file or directory`, observed on
2026-11-23. This is the cause of the "second `down`/`up`" seen in batch L0. Then run `up` and `bootstrap`, and
check for the line `Loaded plugin: Odysee <version>`.

`reset` also deletes `config/logging.json`. For the plugin's Debug logs, recreate this file with
`"Jellyfin.Plugin.Odysee": "Debug"` under `Serilog.MinimumLevel.Override`, then restart the container.

`bootstrap` only creates `admin` and `alice`. A second standard user (`bob`) is created through the administration
API (`POST /Users/New`), with a random password kept out of the repository (0600 file under `/tmp`).

**Dynamic source model** (ADR-003 §2, batch L7): on first start, the plugin migrates a database that went through the
prototype's static model. It resets `Path` to null and deletes `channelmediasourceinfos.json` for each Odysee
video, then records `SourceModelVersion=1` in its configuration. Verified in a container on 2026-11-23 on 80 items.
A `reset` is therefore no longer needed for this reason.

`bootstrap` writes the test API token to `docker/test/.env.token` (ignored by git, mode 600).
Only its first 4 characters are displayed. The scripts use `docker compose`, or else
`docker-compose` (the CLI plugin is broken on this Mac).

## Verified paths (image 12.4ubu2604-ls60, arm64)

Source: the image's `/etc/s6-overlay/s6-rc.d/svc-jellyfin/run`, real startup logs and
`docs/phase3/l0-results.md` (L0.8).

| Item | Path in the container |
|---|---|
| Config (`JELLYFIN_CONFIG_DIR`) | `/config` |
| Program data (`JELLYFIN_DATA_DIR`, log "Program data path", `IApplicationPaths.ProgramDataPath`) | `/config/data` |
| **`IApplicationPaths.DataPath`** (plugin data under `DataPath/odysee/...`) | **`/config/data/data`** (observed on 2026-11-22, batch L0.8: Data Protection key ring created under `/config/data/data/...`). The code always reads `IApplicationPaths.DataPath` and never assumes this path |
| Cache (`JELLYFIN_CACHE_DIR`, log "Cache path") | `/config/cache` |
| Logs (`JELLYFIN_LOG_DIR`) | `/config/log` |
| Plugins (observed: existing folder) | `/config/data/plugins` |

Plugin mount: `artifacts/plugin/` (repository) -> `/config/data/plugins/Odysee_0.0.1.0` read-write,
like a real installation: Jellyfin rewrites `meta.json` on load, and a read-only mount makes
the plugin fail (`docker/test/compose.yml`, commit `3f6764e`).
`PluginManager` (v12.4) only scans sub-folders named `*.*` (i.e. with a dot) and reads the version
after the last `_`; `artifacts/plugin/` must contain the DLL and ideally `meta.json`. The folder name
is changed via `PLUGIN_DIR` in `.env`. Changing the plugin requires `scripts/test-env.sh down && up`.
Expected log line: `Loaded plugin: Odysee <version>`.

## Build lock

Every Docker `pull`/`build` goes through `scripts/docker-build-lock.sh` (one at a time), see
`docs/docker-build-lock.md`. `test-env.sh pull` already does this.

## Testing the installation of a published ZIP (ADR-008 V2)

At startup, Jellyfin deletes older versions of the same plugin. The development mount
(`PLUGIN_DIR`, `Odysee_0.0.1.0` by default) skews this sorting and may cause the installed folder to be deleted.
To test a ZIP like a real installation:

```bash
sed -i '' 's/^PLUGIN_DIR=.*/PLUGIN_DIR=odysee-dev/' docker/test/.env   # name without a dot: ignored by Jellyfin
scripts/test-env.sh down
mkdir -p docker/test/config/data/plugins/Odysee_0.1.0.0
unzip -o artifacts/package/odysee_0.1.0.0.zip -d docker/test/config/data/plugins/Odysee_0.1.0.0
scripts/test-env.sh up
```

Verified on 2026-11-24: `Odysee 0.1.0.0 Active`, channel listed.
