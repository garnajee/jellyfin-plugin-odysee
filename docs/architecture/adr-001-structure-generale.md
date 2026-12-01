# ADR-001 — General structure, dependency injection, errors and logging

Amended on 2026-11-20 (security review)

Amended on 2026-11-22 (L0 results)

- Status: **proposed** (phase 2, 2026-11-20), amended by the phase 2 security review (RS-M4, RS-M5, RS-F4, RS-F8;
  `RS-` prefix to distinguish it from the phase 0 audit), then by result L0.7 of batch L0
  (`docs/phase3/l0-results.md`)
- Author: Jellyfin architect
- Target: Jellyfin **v12.4** (`jellyfin/jellyfin@83d0d0e`), `net10.0`, packages `Jellyfin.Controller`/`Jellyfin.Model` 12.4.0

Citation convention: unless stated otherwise, `File.cs Lx` refers to `jellyfin/jellyfin` at tag v12.4, read in
`.work/jellyfin`. "NOT VERIFIED" flags a claim confirmed neither by the code read nor by a real test.
"Inferred from the code" flags a code reading without an execution test.

## Context

- The phase 0 prototype (`src/Jellyfin.Plugin.Odysee/`, 23 files, 2,733 lines, 165 tests) validated the integration
  mechanisms in a 12.4 container (`docs/phase0/prototype-results.md`). Its organization is flat
  and mixes roles:
  - `IOdyseeClient` covers catalog, search and resolution all at once;
  - settings go through the static singleton `Plugin.Instance`;
  - the memory cache is the host's (`AddMemoryCache`, unbounded, audit F11);
  - an HMAC secret is stored in the plugin configuration (audit F6).
- The audit (`docs/phase0/audit-phase0.md`) imposes cross-cutting fixes: SSRF (E1), tokens (M1 to M3),
  logging of RSS resolutions, URL masking (F4, F5).
- The Odysee APIs are not guaranteed third-party APIs (`docs/odysee/api-inventory.md` §0): each call must be
  replaceable without touching the rest of the plugin.
- Extension points actually available in 12.4:
  - `IPluginServiceRegistrator.RegisterServices(IServiceCollection, IServerApplicationHost)`
    (`MediaBrowser.Controller/Plugins/IPluginServiceRegistrator.cs` L11-18);
  - `IChannel` is **not** discovered by `GetExports`: `ChannelManager` receives `IEnumerable<IChannel>` through its
    constructor (`src/Jellyfin.LiveTv/Channels/ChannelManager.cs` L81). It must therefore be registered in the
    registrator (proven by the prototype, scenario 1);
  - `IImageProvider` and `ISearchProvider` **are** discovered by `GetExports` (`ApplicationHost.cs` L738 and L748),
    then instantiated with `ActivatorUtilities`: constructor injection works (`ApplicationHost.cs` L312-345,
    cited in `jellyfin12-study.md` §3.3);
  - `IScheduledTask` is discovered by `GetExports<IScheduledTask>(false)` (`ApplicationHost.cs` L424);
  - the plugin's MVC controllers are added by `AddApplicationPart` (`ApplicationHost.GetApiPluginAssemblies`
    L1010-1021);
  - global MVC filters registered by `Configure<MvcOptions>` are taken into account (prototype, scenarios 3 and 4);
  - `services.AddHostedService<T>()` is used by the host in the same collection (`Jellyfin.Server/Startup.cs`
    L153-155). **Use from a plugin's registrator: VERIFIED (L0.7, 2026-11-22)**:
    `StartAsync` called at each of the 4 container startups, right after `Kestrel is listening`, `StopAsync` called
    at shutdown, and the event subscriptions (`UserDataSaved`, `ItemRemoved`) set up in `StartAsync`
    work (L0.6).
- `Jellyfin.Api` is not published on NuGet (`jellyfin12-study.md` §1.2): the user Id is read from the claim
  `"Jellyfin-UserId"` (constant copied, as in the prototype `OdyseePlaybackInfoFilter.cs`).
- Channel navigation is **synchronous and globally serialized**: `ChannelManager.GetChannelItems` takes a single
  lock for all channels and all users (`ChannelManager.cs` L54 `AsyncNonKeyedLocker(1)`,
  L833), and `Folder.GetItemsInternal` waits for the result synchronously (`jellyfin12-study.md` §2.3). A slow
  Odysee call therefore blocks all channel navigation on the server.

## Decision

### 1. A single assembly, split into layers by namespaces

The plugin stays **a single DLL** (`Jellyfin.Plugin.Odysee.dll`), with no third-party runtime dependency. It is organized
in layers; a layer only depends on the layers below it.

| Layer (namespace) | Role | Depends on |
|---|---|---|
| `Odysee.Abstractions` | Replaceable interfaces of the Odysee APIs + neutral models (`OdyseeClaim`, `ClaimId`, `SdHash`) | nothing |
| `Odysee.Http` | HTTP implementations: SDK proxy (`claim_search`, `resolve`), lighthouse, RSS attachment, later SSO and `api.odysee.com` | Abstractions |
| `Domain` | Pure, testable rules: financial guard (`ClaimAccessGuard`), content policy (mature, paid), tag normalization, item identity | Abstractions |
| `Catalog` | `OdyseeChannel` (`IChannel`, `IRequiresMediaInfoCallback`), folders, `ClaimMapper`, retention service (ADR-002) | Domain, Abstractions |
| `Search` | `OdyseeSearchProvider` (`IInternalSearchProvider`), materialization, search folders (quota, purge) | Catalog |
| `Playback` | Dynamic source factory, MP4 codec probe, signed URL resolver, loopback relay endpoint, playback gate (budget, fair share, single-use tickets), MVC filters | Domain, Security, Caching |
| `Images` | `OdyseeImageProvider` (`IDynamicImageProvider`), anti-SSRF image fetcher | Security, Caching |
| `Auth` | Phase 5: Device Flow, magic link, per-user secret store | Security |
| `Caching` | Bounded disk cache (`CachePath/odysee`), bounded memory cache specific to the plugin | nothing |
| `Security` | Loopback guard, rate limiters, log redaction, URL and IP validation | nothing |
| `Diagnostics` | Counters, response times, ring of latest errors (ADR-006) | nothing |
| `Admin` | Administration controller (`RequiresElevation`), embedded configuration page | Diagnostics, Caching, Configuration |
| `Configuration` | `PluginConfiguration` (no secret) and injectable accessor | nothing |

### 2. Replaceable Odysee client: one interface per capability

`IOdyseeClient` is split into narrow interfaces, so that one route can be replaced (for example the RSS route, if
Odysee removes it or provides an official route) without touching the others:

| Interface | Methods (V1) | Source (api-inventory) | Status |
|---|---|---|---|
| `IOdyseeCatalogApi` | `SearchClaimsAsync(ClaimQuery)` (trending, recent, by channel, by Id), `ResolveAsync(lbryUrl)` | §2.2, §3 (D + O + T) | V1 |
| `IOdyseeTextSearchApi` | `SearchAsync(term, from, size)` → Id only | §2.1 (O + T) | V1 |
| `IOdyseeStreamLocator` | `LocateAsync(VerifiedFreeClaim)` → signed URL + expiration | §4.3 (O + T), RSS route | V1 |
| `IOdyseeThumbnailUrlBuilder` | Resized thumbnail URL | §1 no. 24 (O, NOT VERIFIED in real conditions) | V1 |
| `IOdyseeAuthApi` | Device Flow, refresh, revocation | §5.1 (O + T discovery only) | Phase 5, blocked by the `client_id` |
| `IOdyseeUserDataApi` | Subscriptions, favorites, history, read-only | §6 (O) | Phase 5 onwards |

- `IOdyseeStreamLocator` **only accepts a `VerifiedFreeClaim` type**, which only `ClaimAccessGuard` can produce
  (internal constructor). The rule "never an RSS URL nor a `get` without the guard" is thus enforced by the
  compiler, in addition to the tests (financial invariant, `feasibility-report.md` §5).
- No implementation calls `get`, `purchase_create`, nor any write method listed as forbidden in
  `api-inventory.md` §1. An architecture test checks that these strings are absent from the assembly.

### 3. Dependency injection

- `PluginServiceRegistrator : IPluginServiceRegistrator` registers:
  - the plugin's services as singletons (no per-request state is needed);
  - `IChannel → OdyseeChannel`;
  - the MVC filters (`Configure<MvcOptions>`);
  - the named HTTP clients (§4);
  - the background services (`AddHostedService`, VERIFIED, L0.7). The `IScheduledTask` fallback is not needed for
    this purpose; an `IScheduledTask` discovered by `GetExports` (L424) remains possible for a task that
    the administrator must see or trigger in the dashboard.
- `OdyseeSearchProvider` and `OdyseeImageProvider` are discovered by `GetExports`. They do not need to be
  registered, but their dependencies must be.
- **No more `Plugin.Instance` in the business code.** An `IPluginConfigurationAccessor` reads the configuration (the
  plugin is instantiated by `PluginManager`, outside the service container). Tests inject a fake accessor.
- **No more shared `services.AddMemoryCache()`.** The plugin creates its own `MemoryCache` instances with `SizeLimit`
  (ADR-005), so as not to depend on the host's unbounded cache (audit F11).
- `TimeProvider` is injected everywhere: expiration tests never use the real clock.
- `IHttpContextAccessor` is registered by the host (`Jellyfin.Server/Startup.cs` L67). The search provider
  uses it to read the request principal (RS-M5, ADR-004 §5). Its resolution from a service discovered by
  `GetExports` is inferred from the code; **VERIFIED in container on 2026-11-23** (L0.11: two users get distinct search folders, an API key stays anonymous; Debug log "identité de recherche" (search identity), commit `8e9d40a`).
- **Plugin keys**: a single `PluginKeyStore` loads the identity key (ADR-002 §1 a) and the search key
  (ADR-002 §7) under `DataPath/odysee/keys/`, following the creation rules of ADR-004 §3 (0700/0600, atomic
  write). The startup key of the marker (ADR-003 §3b) stays in memory.

### 4. Outgoing HTTP clients

| Named client | Usage | Redirects | Timeout | Concurrency |
|---|---|---|---|---|
| `odysee-api` | SDK proxy, lighthouse, later SSO and `api.odysee.com` | **none** (`AllowAutoRedirect=false`); an unexpected redirect is an error | 15 s | "API" semaphore: 2 |
| `odysee-rss` | `HEAD` on the RSS attachment: reading the `Location` | none | 10 s | "stream" semaphore: 2 |
| `odysee-media` | Range requests of the MP4 probe (ADR-003) | none | 10 s | "stream" semaphore |
| `odysee-images` | Thumbnails, with anti-SSRF `ConnectCallback` (ADR-005) | none | 10 s | 4 |

- The User-Agent is identifiable: `Jellyfin-Plugin-Odysee/<version> (+https://github.com/garnajee/jellyfin-plugin-odysee)`.
  It never impersonates `Origin`, `Referer`, `LBRY/` nor `Roku/` (forbidden, `api-inventory.md` §4.4).
- The prototype followed redirects on its main client (`PluginServiceRegistrator.cs`,
  `AllowAutoRedirect = true`). This is removed: no known legitimate Odysee response is a redirect, except the
  RSS route, which is handled explicitly.

### 5. Error handling

- **Typed hierarchy**: `OdyseeApiException` with a `Kind` among `Transport`, `Timeout`, `Http(status)`,
  `JsonRpc(code)`, `Parse`, `RateLimited(retryAfter)`, `CircuitOpen`. Exception messages never contain
  a full URL, a token or a raw response body.
- **Retries**: a single retry, with a random delay of 200 to 800 ms, and only for an **idempotent read**
  on a transient error (transport, 502/503/504, JSON-RPC `EOF` error observed in
  `api-inventory.md` §2.2). **Never** an automatic retry on the RSS route nor on a 429.
- **Circuit breaker per capability** (catalog, search, stream): after 5 consecutive failures, open for 60 s, then
  one trial request. It protects navigation, serialized by `ChannelManager`'s global lock (L54, L833):
  without a circuit breaker, an Odysee outage would cost up to 15 s on every folder opened by any user.
- **Behavior per entry point**:
  - **channel**: on failure, the exception **propagates** (prototype behavior kept). An empty list would make
    the existing items of the folder get deleted (`deadIds`, `ChannelManager.cs` L755-776), and therefore dropped
    from "Continue Watching": recreated under the retention folder, they keep their resume position but no longer appear there
    (ADR-002 §3, L0.6);
  - **search**: `SearchAsync` **never throws**, cancellation included; on failure or cancellation, it returns the
    partial list available (sometimes empty) and increments a counter (RS-M4). **Correction**: the initial version
    relied on interception by `SearchManager`; but the latter (`SearchManager.cs` L319-323, `catch (Exception)`,
    which includes `OperationCanceledException`) logs a Warning **with the term in clear text** (L321). Letting
    an exception propagate, even a cancellation one, would therefore get the term logged;
  - **plugin controllers and filters**: precise HTTP code (401, 403, 404, 429, 502, 503) and short text message,
    without internal detail; **exception**: for an anonymous request on an Odysee item, any refusal is the 404 of an unknown
    Id (ADR-002 §1 c, RS-M3);
  - **`PlaybackInfo`**: a `PlaybackErrorCode` (`NotAllowed`, `NoCompatibleStream`, `RateLimitExceeded`,
    `MediaBrowser.Model/Dlna/PlaybackErrorCode.cs` L11-21) rather than a player failure (ADR-003).
- Each Odysee error feeds `Diagnostics` (counter, last timestamped error, no private data, ADR-006).

### 6. Logging

- `ILogger<T>` only, with structured messages. Levels are set as follows:

  | Event | Level |
  |---|---|
  | Startup, configuration loaded, purge executed | Information |
  | Odysee error, circuit breaker open, rate budget exhausted | Warning, at most 1 message per minute and per category to avoid flooding the log |
  | **Each RSS resolution** (claim Id, status, duration, masked URL) | **Debug**, plus the `rss_resolutions_total` counter (prototype-results, line 2) |
  | 401/403 access refusal on the plugin routes (audit F11) | Debug, plus a counter |
  | Request refused by the financial guard | Information, without user data |

- **Mandatory redaction** by a single, tested `LogRedactor`:
  - signed URLs are reduced to `scheme://host/path?***` (prototype `OdyseeUrls.Mask`);
  - the CDN hash segment is additionally replaced by `***` for `secure.odycdn.com/<hash>/…` (audit F4);
  - the following are **never** logged: `rss_sig`, `hash77`, `auth_token`, `access_token`, `refresh_token`, `device_code`,
    `user_code`, `Authorization` header, e-mail address.
- **Search terms**: the plugin only logs their fingerprint (first 8 characters of an HMAC). Jellyfin
  itself logs the term at Debug level (`SearchManager.cs` L312-316): outside the plugin's control, to be documented. The
  host Warning that contains the term (L321) is only emitted if the provider throws: the plugin never throws
  (§5, RS-M4).
- **Host logs outside the plugin's control (RS-F4, RS-F8)**, to be documented for the administrator (do not
  enable the Debug level in production, or treat these logs as sensitive):
  - "Slow HTTP Response" at Debug logs the full URL, hence any `ApiKey=` of the query string
    (`ResponseTimeMiddleware.cs` L51-58);
  - `StreamBuilder` logs `Path` at Debug (`StreamBuilder.cs` L736-741, L1443-1451), hence the loopback address and
    the claim read;
  - channel names placed in `Studios` become Studio entities in the database, which can survive the purge of
    items and reveal the materialized channels, including through a search (persistence and logging of their
    creation by the host: **NOT VERIFIED**, verification L0.12).
- **Automatic test**: the integration tests capture all logs (test log provider) and
  fail if any of the forbidden expressions appears. Extended list (RS-F8): `rss_sig=`, `rss_exp=`, `hash77=`,
  `Bearer `, `auth_token=`, `access_token`, `refresh_token`, `ApiKey=`, `api_key=` (case-insensitive),
  `device_code`, `user_code`, the relay marker prefix `relay/` followed by its value (ADR-003 §3b), any encoded
  plugin key value (hexadecimal or base64), a search term from the fixture, an e-mail.

### 7. Target tree

```
src/Jellyfin.Plugin.Odysee/
  Plugin.cs, PluginServiceRegistrator.cs, OdyseeConstants.cs
  Configuration/        PluginConfiguration.cs, IPluginConfigurationAccessor.cs, configPage.html (EmbeddedResource)
  Odysee/Abstractions/  IOdyseeCatalogApi.cs, IOdyseeTextSearchApi.cs, IOdyseeStreamLocator.cs, Models/*.cs
  Odysee/Http/          SdkProxyClient.cs, LighthouseClient.cs, RssStreamLocator.cs, OdyseeHttpErrors.cs
  Domain/               ClaimAccessGuard.cs, VerifiedFreeClaim.cs, ContentPolicy.cs, TagNormalizer.cs, ItemIdentity.cs
  Catalog/              OdyseeChannel.cs, FolderCatalog.cs, ClaimMapper.cs, RetentionRegistry.cs, RetentionService.cs
  Search/               OdyseeSearchProvider.cs, SearchMaterializer.cs, SearchFolderStore.cs
  Playback/             DynamicSourceFactory.cs, Mp4CodecProbe.cs, CodecStore.cs, SignedUrlResolver.cs,
                        RelayController.cs, PlaybackGate.cs, RelayTicketStore.cs, RelayMarker.cs,
                        StreamGuardFilter.cs, PlaybackInfoFilter.cs
  Images/               OdyseeImageProvider.cs, SafeImageFetcher.cs
  Auth/                 (phase 5) DeviceFlowService.cs, UserSecretStore.cs, OdyseeIdentityResolver.cs
  Caching/              DiskCache.cs, BoundedMemoryCache.cs
  Security/             LoopbackGuard.cs, RateLimiter.cs, LogRedactor.cs, IpAddressPolicy.cs, PluginKeyStore.cs,
                        RedirectTargetValidator.cs
  Diagnostics/          PluginMetrics.cs, RecentErrors.cs
  Admin/                AdminController.cs
tests/Jellyfin.Plugin.Odysee.Tests/              unit (no network)
tests/Jellyfin.Plugin.Odysee.IntegrationTests/   anonymized real JSON fixtures, test MVC host (ADR-008)
tests/fixtures/odysee/                           anonymized real responses
```

**Reused from the prototype** (refactored, not thrown away):

| Prototype element | Becomes | Change |
|---|---|---|
| `ClaimAccessGuard` + 165 tests | `Domain/ClaimAccessGuard` | Hardened (F1, F3, mature), produces `VerifiedFreeClaim` |
| `ClaimMapper` | `Catalog/ClaimMapper` | Dynamic sources, `OfficialRating`, no `ImageUrl` (ADR-003, ADR-005) |
| `OdyseeClient` | `SdkProxyClient` + `LighthouseClient` | Split, no redirect |
| `OdyseeUrls` | `RssStreamLocator` + `LogRedactor` | Whitelist kept |
| `OdyseeStreamResolver` | `SignedUrlResolver` | Cache kept, rate budget added |
| `StreamRouteMatcher` + filters | `StreamGuardFilter` | Matching by action descriptor rather than by path (ADR-003) |
| `OdyseeSearchProvider` | `Search/*` | Bounded wait, quota, purge, term fingerprint (ADR-002) |
| `OdyseeRequestThrottle` | `Security/RateLimiter` | Concurrency + per-window budget |

**Removed**: `PlayTokenService`, `PlayPathBuilder`, the `/Odysee/Play` route, the token-based `/Odysee/Stream` route, the
HMAC secret in the configuration, `AssumedVideoCodec`/`AssumedAudioCodec` as mandatory settings (ADR-003).

## Rejected alternatives

- **Several assemblies** (one per layer): each DLL must be listed in `build.yaml` and in the ZIP, and loading
  risks increase. Namespaces and an architecture test (forbidden dependencies)
  are enough.
- **Third-party libraries at runtime** (Polly, Refit, etc.): they would have to be bundled in the ZIP, with a
  risk of version conflict with the host. The retries and circuit breaker described here fit in fewer than
  200 tested lines.
- **Keeping `IOdyseeClient` monolithic**: replacing the RSS route would force touching the catalog and the search.
- **`IStartupFilter` or middleware** for the guards: rejected from the prototype on, because it is inserted before routing and
  authentication (`Jellyfin.Server/Startup.cs` L173-177, `prototype-notes.md` §3.4).

## Consequences

- The prototype's structure changes substantially, but its tested elements (guard, mapping, URL, resolver, filters)
  are carried over.
- The financial guard becomes a type constraint: a developer cannot obtain a stream URL without going through
  it.
- The circuit breaker may display a channel error for 60 s after a brief Odysee outage. This is intended, because it
  protects the other users of the server.
- `AddHostedService` from a plugin works (VERIFIED, L0.7): the background services (retention, search purge,
  cache sweep) rely on it.

## Verification

| Check | Type | Owner |
|---|---|---|
| Architecture test: no reference from `Domain`/`Odysee.Abstractions` to `Microsoft.AspNetCore`/`MediaBrowser.Controller` | Unit (reflection) | test expert |
| No `"get"` JSON-RPC method string, `purchase_create`, `preference_set`… in the assembly | Unit | test expert |
| `IOdyseeStreamLocator` is only callable with `VerifiedFreeClaim` | Compilation + unit | backend |
| Circuit breaker, single retry, no retry on 429 and RSS | Unit (fake `HttpMessageHandler` + `FakeTimeProvider`) | backend |
| No secret nor signed URL in the captured logs, with the extended list of §6 (RS-F8) | Integration | security expert |
| `SearchAsync` never throws, even with a cancelled token (RS-M4) | Unit | backend |
| `AddHostedService` from the registrator does start in Jellyfin 12.4. VERIFIED (L0.7, 2026-11-22) on the prototype: `StartAsync` at each startup, `StopAsync` at shutdown; to be replayed on the L1/L4 batch code | Container (batch 0) | orchestrator / Docker expert |
| Plugin loading, `Active`, no `Malfunctioned` | Container | Docker expert |
