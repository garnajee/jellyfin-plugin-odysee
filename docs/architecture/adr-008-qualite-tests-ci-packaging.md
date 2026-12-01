# ADR-008 — Quality, tests, CI, versioning, packaging and manifest

Amended on 2026-11-20 (security review)

Amended on 2026-11-22 (L0 results)

- Status: **proposed** (phase 2, 2026-11-20)
- Author: Jellyfin architect (solution structure, `Directory.Build.props`, `build.yaml`)
- References: MASTERPROMPT §13, §15, §16, §18; `prototype-notes.md` §1, §4, §6.1; `docs/docker-build-lock.md`.

Conventions: `File.cs Lx` = jellyfin v12.4 (`83d0d0e`).

## Context

- **Prototype**:
  - `Directory.Build.props`: `net10.0`, `Nullable`, `TreatWarningsAsErrors`, `AnalysisMode=AllEnabledByDefault`,
    StyleCop;
  - `global.json`: SDK 10.0.100 with `rollForward: latestFeature`;
  - xUnit tests, no network (165 tests);
  - `scripts/build-plugin.sh` only drops the DLL and `meta.json`.
- **Plugin loading**:
  - `targetAbi` is only a **lower bound** (`PluginManager.cs` L745-755: `_appVersion >= targetAbi`);
  - `meta.json` is rewritten at load time if `manifest.Version == instance.Version.ToString()` or if the Id differs
    (`PluginManager.cs` L633-653). On a read-only mount, the `IOException` is not caught and the plugin
    ends up `Malfunctioned` (`prototype-notes.md` §6.1).
- **Fields of the `meta.json` of an installed plugin** (`MediaBrowser.Common/Plugins/PluginManifest.cs` L33-123):
  `category`, `changelog`, `description`, `guid`, `name`, `overview`, `owner`, `targetAbi`, `timestamp`, `version`,
  `status`, `autoUpdate`, `imagePath`, `assemblies`.
- **Repository manifest**: array of `PackageInfo` (`MediaBrowser.Model/Updates/PackageInfo.cs` L29-81: `name`,
  `description`, `overview`, `owner`, `category`, `guid`, `versions`, `imageUrl`). Each version is a `VersionInfo`
  (`VersionInfo.cs` L17-75: `version`, `changelog`, `targetAbi`, `sourceUrl`, `checksum`, `timestamp`).
  - Installation checks the **MD5 in hexadecimal**, ignoring case (`InstallationManager.cs` L586-594).
  - It then extracts the ZIP into the target folder (L615).
- **Official plugins**: CI through the reusable workflows of `jellyfin/jellyfin-meta-plugins` (`build.yaml`,
  `test.yaml`, `scan-codeql.yaml` of opensubtitles, `.work/jellyfin-plugin-opensubtitles/.github/workflows/`), with an
  integer `version` in `build.yaml`. The conditions for entering the official catalog have not been studied:
  **NOT VERIFIED**, to be done in phase 10.
- **GitHub repository**: `private: true`, `security_and_analysis: null`
  (`gh api repos/garnajee/jellyfin-plugin-odysee`, 2026-11-20). On a private repository, CodeQL code analysis requires
  GitHub Advanced Security / Code Security, a **paid service**: human authorization required (§15).
  Whether it is enabled is not visible through the API: **NOT VERIFIED**, to be confirmed by the human in the settings.
- **`Jellyfin.Api` is not published on NuGet** (`jellyfin12-study.md` §1.2). The real Jellyfin controllers
  therefore cannot be hosted in a test.

## Decision

### 1. Solution structure

```
Jellyfin.Plugin.Odysee.sln
Directory.Build.props        net10.0, Nullable, TreatWarningsAsErrors, AnalysisMode=All, StyleCop,
                             Deterministic, ContinuousIntegrationBuild in CI, version taken from $(Version)
Directory.Packages.props     centralized version management (Jellyfin.* pinned to 12.4.0)
global.json                  SDK 10.0.100, rollForward latestFeature (unchanged)
build.yaml                   package metadata (guid, targetAbi, framework, artifacts)
src/Jellyfin.Plugin.Odysee/
tests/Jellyfin.Plugin.Odysee.Tests/              unit
tests/Jellyfin.Plugin.Odysee.IntegrationTests/   fixtures + test MVC host
tests/fixtures/odysee/                           anonymized real responses
scripts/build-plugin.sh, scripts/package.sh, scripts/container-tests/*.sh
```

- **Locked restore**: `packages.lock.json` + `RestoreLockedMode=true` in CI, for a reproducible build
  (§18).
- **No third-party runtime dependency** (ADR-001). Test dependencies are free of restrictive licenses:
  xUnit, `Microsoft.AspNetCore.Mvc.Testing`, coverlet. FluentAssertions 8 is ruled out because of its commercial
  license.

### 2. Test strategy

| Level | Content | Tools | Where |
|---|---|---|---|
| **Unit** | Domain (guard, normalization, identity), MP4 probe, IP policy, disk cache (temporary file system), limiters (`FakeTimeProvider`), log redaction, mapping, route matrix. Goal: 95% of lines on `Domain`, `Security` and `Playback/Mp4CodecProbe`; 80% overall | xUnit, fake `HttpMessageHandler` | CI |
| **Integration (fixtures)** | Odysee clients replayed on **anonymized real responses**: free `claim_search`, paid LBC, `c:purchase`, `c:members-only`, mature, malformed; lighthouse; 302 RSS headers; `comment.List`. A **spy** HTTP handler proves that no RSS or `get` call is made on protected claims | xUnit | CI |
| **MVC integration** | `WebApplicationFactory` / `TestServer` hosting **the plugin's** controllers and filters, plus **fake controllers** carrying the controller and action names of Jellyfin 12.4 (`Videos.GetVideoStream`, `DynamicHls.GetMasterHlsVideoPlaylist`…), since `Jellyfin.Api` is not on NuGet. Covers: route denial, `static=true`, authentication required, loopback endpoint (IP, `Host`, headers, per-claim and per-hour marker, single-use ticket), `PlaybackInfo` rewriting on all sources and on a copy (RS-M2), anonymous 404 identical to an unknown Id (RS-M3), administration API (`RequiresElevation` simulated) | `Microsoft.AspNetCore.Mvc.Testing` | CI |
| **Drift guard** | A data file lists the real controller and action names of 12.4, with their source line. A verification script, run at each Jellyfin version bump, compares this list with the code of the new version | Script + test | At each version bump |
| **Scripted container** | End-to-end scenarios (ADR-002 to ADR-006, "Verification" column) on `lscr.io/linuxserver/jellyfin:12.4ubu2604-ls60`: loading, navigation, retention, search, route denial, SSRF trap, relay and seeks after 11 min, rate budget, administration. `curl` + `jq` scripts in Bash, with a results log | `scripts/container-tests/` | Local, **orchestrator only**, via `scripts/docker-build-lock.sh` |
| **Real clients** | Web, Android, Android TV (old and new player): redirection to the relay, seeks, error messages, resume at the right position of retained items (their lack of "Resume" is an accepted limitation, ADR-002 §3). Web verified by headless browser in batch L0 (Chromium, which decodes H.264, and Firefox); Android and Android TV by the human (list in `docs/phase3/l0-results.md`) | Human (`docs/decisions.md`, 2026-11-20) | Human |
| **Mutation** | Financial guard and IP policy (Stryker.NET), at least before each release | Manual | Test expert |

- The fixtures are captured by the Odysee expert with a dedicated script (delay ≥ 1.5 s, identifiable User-Agent), then
  **anonymized**: removal of any token, `rss_sig` signature, `hash77`, wallet address and user
  identifier. Each file carries its capture date and its source.

### 3. GitHub Actions CI

File `.github/workflows/ci.yml`:

```yaml
on: { push: {}, pull_request: {} }
concurrency: { group: ci-${{ github.ref }}, cancel-in-progress: true }
permissions: { contents: read }
```

| Step | Fails if |
|---|---|
| `actions/setup-dotnet` (version from `global.json`) | — |
| `dotnet restore --locked-mode` | Mismatch with `packages.lock.json` |
| `dotnet format --verify-no-changes` | Non-conforming style |
| `dotnet build -c Release -warnaserror` (.NET analyzers + StyleCop) | Any warning |
| `dotnet test` (unit + integration) with coverlet coverage and thresholds | Failing test or threshold not met |
| `dotnet list package --vulnerable --include-transitive` | Any reported vulnerability (output text analysis) |
| "Single published DLL" architecture test (no other DLL in `publish/`) | Unexpected DLL |
| `scripts/package.sh`: ZIP + `meta.json` + MD5 + SHA-256 | — |
| `actions/upload-artifact` of the ZIP | **Only if all previous steps succeeded** |

- **CodeQL: not enabled** until the human has authorized a paid service (arbitration A7). As a replacement:
  .NET analyzers in `All` mode, `--vulnerable`, and Dependabot alerts. These are free on private repositories
  according to the GitHub documentation, **NOT VERIFIED** here: activation to be confirmed by the human.
- **No Docker build in CI**: the single-build rule (§13) applies to the local machine, managed by the lock. A
  container test in CI (image pulled, no build) can be added later, without any network call to Odysee
  (fake Odysee). It is not in the first batch.
- CI publishes nothing: no release, no package, no page. Publishing requires human authorization (§15).

### 4. Versioning

| Item | Rule |
|---|---|
| Git tag | `vX.Y.Z`, SemVer, in **0.x** until the first stable release validated by the human |
| Plugin Jellyfin version (assembly, `build.yaml`, `meta.json`, `VersionInfo.version`) | `X.Y.Z.0` (4 parts), derived from the tag in CI (`-p:Version=X.Y.Z.0`) |
| `targetAbi` | `12.4.0.0` (lower bound, minimum version verified). Lowering it to `12.0.0.0` would require testing on 12.0 (`jellyfin12-study.md` §1.3) |
| Jellyfin packages | Pinned to `12.4.0`, `ExcludeAssets=runtime` (unchanged) |
| Jellyfin version bump | Run the drift guard (§2), re-read the points cited in the ADRs, container tests |
| Release note (`changelog`) | Maintained in `build.yaml`, carried over to `meta.json` and to the manifest |

- **End of the prototype's version workaround**: `meta.json` carried `0.0.1` against `0.0.1.0` for the assembly,
  in order to avoid the rewrite on a read-only mount.
  - In the release ZIP, `version` is `X.Y.Z.0`, like the assembly: this is the expected format.
  - The documentation requires a **writable** plugins folder, since Jellyfin rewrites `meta.json`
    (L633-653).
  - The test environment may keep the workaround, but only there.

### 5. ZIP and repository manifest

- **ZIP**: flat, containing `Jellyfin.Plugin.Odysee.dll`, `meta.json` (`guid`, `name` "Odysee", `version`,
  `targetAbi`, `owner`, `category` "Channel", `overview`, `description`, `changelog`, `timestamp`, `status`
  "Active", `autoUpdate`, `assemblies: ["Jellyfin.Plugin.Odysee.dll"]`) and optionally an image.
  - No other DLL: dependencies are provided by the host (`prototype-notes.md` §4).
  - Expected size: under 1 MB.
- **Manual installation** (documentation, phase 10):
  1. unzip into `<PluginsPath>/Odysee_X.Y.Z.0/` (actual path shown by the dashboard, never assumed);
  2. restart Jellyfin.
- **Repository manifest** `manifest.json`: `[ { guid, name, description, overview, owner, category, imageUrl,
  versions: [ { version, changelog, targetAbi, sourceUrl, checksum (hexadecimal MD5 of the ZIP), timestamp (ISO 8601) } ] } ]`.
  It is generated by `scripts/package.sh` from `build.yaml`.
  - **Limit**: as long as the repository is private, `sourceUrl` and the manifest are not reachable by Jellyfin. Only
    manual installation is possible. Publishing (Pages, public release) requires human authorization.
- **Official Jellyfin catalog**: submission requirements to be studied in phase 10 (**NOT VERIFIED**). The plugin will
  never be presented as "official" before acceptance (§16).

## Alternatives ruled out

| Alternative | Reason for rejection |
|---|---|
| Reusable `jellyfin-meta-plugins` workflows + `jprm` | Made for repositories of the jellyfin organization and an integer version; external dependency for CI. Their ZIP and manifest format is reproduced instead. To be reconsidered for an official submission |
| Host the real Jellyfin controllers in the tests | `Jellyfin.Api` absent from NuGet |
| Tests against the real Odysee in CI | Non-deterministic, shared rate limit, ToS; reserved for fixture captures and occasional container tests |
| CodeQL on a private repository without authorization | Paid service (§15) |

## Consequences

- Reproducible builds; artifact produced only when everything is green (§13).
- Real validation of the filters relies on the container (orchestrator) and on the clients (human): CI covers
  the logic, not the integration into the host.
- Distribution through a plugin repository awaits a publication decision from the human.

## Verification

| # | Check | Type | Owner |
|---|---|---|---|
| V1 | CI pipeline green on a branch; artifact absent if a test is deliberately broken | CI | test expert |
| V2 | ZIP installed manually in a writable folder: `Active`, `meta.json` rewritten without error | Container | Docker expert |
| V3 | Manifest MD5 identical to the one computed by `InstallationManager` (test with a local repository served over HTTP in the Docker network) | Container | Docker expert |
| V4 | Two identical builds give the same DLL (deterministic) | CI | test expert |
| V5 | `dotnet list package --vulnerable` integrated and blocking | CI | security expert |
