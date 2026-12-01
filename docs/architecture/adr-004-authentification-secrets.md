# ADR-004 — Per-user Odysee authentication, secrets, isolation

Amended on 2026-11-20 (security review)

Amended on 2026-11-22 (L0 results)

Amended on 2026-11-23 (L7 results)

- Amendments from the phase 2 security review (`RS-` prefix): RS-M5 (§5), RS-M6 (§4), RS-M7 (§3), RS-F10 (§2).
- Amendments from batch L0 (`docs/phase3/l0-results.md`): L0.8 (Data Protection, real scope of encryption,
  `DataPath`), L0.2 (Q11 for the Web client, §2b).
- Status: **proposed** (phase 2, 2026-11-20). Implementation **blocked by a third party**: OIDC `client_id` to be obtained
  from Odysee. The message has not been sent yet (`docs/decisions.md`, 2026-11-20).
- Author: Jellyfin architect
- References: MASTERPROMPT §6, §10, §11; `api-inventory.md` §5, §6, §7; audit F6; `jellyfin12-study.md` §7, §8.

Conventions: `File.cs Lx` = jellyfin v12.4 (`83d0d0e`).

## Context

- **OIDC Device Flow.** The Keycloak `sso.odysee.com/auth/realms/Users` publishes a `device_authorization_endpoint`, the
  grant type `urn:ietf:params:oauth:grant-type:device_code`, `refresh_token`, PKCE and a revocation endpoint.
  - These endpoints were verified through the discovery document (`api-inventory.md` §5.1, test T).
  - The official Roku application uses it with a public client (`odysee-roku`).
  - **A third-party client must obtain its own `client_id`** from Odysee (README of `oidc-examples`). Reusing
    Roku's would amount to impersonating another client: forbidden.
  - odysee-api rejects any token whose `aud` does not contain `odysee-apis` (`oauth.go`, `checkAuthorization`).
- **Magic link** ("legacy" token `auth_token`, `api-inventory.md` §5.2): only observed, never tested.
  - `user/new` creates an anonymous Odysee user.
  - A reCAPTCHA may be required (`needs_recaptcha`), and a server cannot solve it.
  - The plugin would have to collect the e-mail address.
- **No plugin page for a non-administrator.**
  - The list of configuration pages requires `RequiresElevation` (`DashboardController.cs` L49-50).
  - jellyfin-web mounts `configurationpage` under `ConnectionRequired level='admin'`.
  - Android TV displays no plugin page (`jellyfin12-study.md` §7).
  - The only universal input field is the global search.
- **Every item in the database is visible to everyone who sees the channel** (`jellyfin12-study.md` §2.3; ADR-002 §2).
  A per-user item (for example an item that would display a code) would leak to the other
  users.
- **Per-user communication channels actually available**:
  - `ISessionManager.SendMessageCommand(controllingSessionId, sessionId, MessageCommand, …)` (`ISessionManager.cs`
    L137): message sent to a given session. Display by the target clients: **NOT VERIFIED**;
  - playlist owned by the user, visible to them alone (`Playlist.cs` L234-260, ADR-002 §4).
- **Storage.**
  - `PluginConfiguration` is readable by any administrator via `GET /Plugins/{id}/Configuration`: never put a
    secret in it (audit F6, `prototype-notes.md` §6.3).
  - `BasePlugin.DataFolderPath` is the plugin's installation folder, probably replaced on update
    (`jellyfin12-study.md` §8).
  - `IApplicationPaths.DataPath` (L32) is persistent.
  - **Real value of `DataPath`: `/config/data/data` in the LinuxServer image** (`lscr.io/linuxserver/jellyfin:
    12.4ubu2604-ls60`), not `/config/data`, which is `ProgramDataPath`. VERIFIED (L0.8, 2026-11-22): probe keyring
    created under `/config/data/data/odysee-l0/keys`. In all ADRs, `DataPath/odysee/...` therefore designates
    `IApplicationPaths.DataPath` resolved at runtime; **no path is ever assumed** (ADR-005, fact 6).
- **ASP.NET Data Protection.** No `AddDataProtection` call in the Jellyfin v12.4 sources (empty grep).
  - `AddAuthentication` (`Jellyfin.Server/Extensions/ApiServiceCollectionExtensions.cs` L100) probably registers
    default Data Protection services. Their key ring would then go into the profile of the process
    user, ephemeral in a container if that profile is not mounted: **NOT VERIFIED**.
  - The `Microsoft.AspNetCore.DataProtection` and `.Extensions` assemblies are part of the shared framework
    `Microsoft.AspNetCore.App` (observed locally, 10.0.11). **Present and working in the LinuxServer 12.4
    image: VERIFIED (L0.8, 2026-11-22)**: `DataProtectionProvider.Create` succeeds (runtime 10.0), encryption/decryption
    round trip correct, decryption under a different *purpose* refused.
  - **The master key file is written in clear text**: `key-<guid>.xml` with `encrypted=False`, since no XML
    encryptor is configured. The framework created it as **0600**, but the `keys/` folder it created itself was
    **0755** (umask). VERIFIED (L0.8, 2026-11-22). Anyone who can read the key ring folder can therefore decrypt
    all the secrets.
- **Deletion of a Jellyfin user**: `UserDeletedEventArgs` (`Jellyfin.Data/Events/Users/UserDeletedEventArgs.cs`
  L8), consumable through `IEventConsumer<T>` (`MediaBrowser.Controller/Events/IEventConsumer.cs`). Registration
  from a plugin is inferred from the code, **NOT VERIFIED**.

## Decision

### 1. Authentication modes

| Mode | Status | Detail |
|---|---|---|
| **Anonymous** | **V1, default for every user** | Public catalog, playback of free content. No shared Odysee account: in anonymous mode, no account is used at all |
| **OIDC Device Flow** (`sso.odysee.com`) | Chosen route, **blocked** until the `client_id` | Public client without a secret, PKCE unnecessary (Device Flow), scopes to be defined with Odysee (`openid offline_access` + audience `odysee-apis`) |
| **Magic link** (`auth_token`) | **Conditional fallback**, subject to **human arbitration A2** | Only if Odysee does not issue a `client_id` and the human accepts it. Prototype to be built with the test account: reCAPTCHA, creation of an anonymous user on the Odysee side, token lifetime |
| Username + password | **Never** | §6: do not collect a password to work around the lack of an interface |

### 2. Where the user starts the connection

**a. Main route (certain): administration page, user by user.**

- The plugin configuration page (administrator only, ADR-006) lists the Jellyfin users with their
  state (anonymous, connected, expired), without ever displaying a token.
- The "Connecter" (Connect) button starts a Device Flow **for that user** and displays `user_code` and `verification_uri`
  (`odysee.com/$/activate`).
- The user, often the administrator themselves in a household, enters the code on **any device** with
  **their own** Odysee account.
- The administrator never sees the token obtained. They can only disconnect.
- **Linked account displayed (RS-F10)**: once the connection is obtained, the page displays for that user the **linked
  Odysee name** (display name or default channel, never the e-mail address), so that a link to the wrong account
  is immediately visible. "Déconnecter" (Disconnect) button next to it.
- Limit: an administrator is needed to start the connection. This is documented.
- **Device code phishing (RS-F10)**, documented for the administrator and the user: a third party can
  start their own Device Flow and trick the victim into entering **the third party's** code on `odysee.com/$/activate`;
  the third party would then obtain a token for the victim's Odysee account. Rules displayed next to the code:
  only enter a code displayed by **one's own** Jellyfin administration page, at that moment, and check the
  application name displayed by Odysee; a code received by message, e-mail or from another person must never be
  entered.

**b. Secondary route (to be prototyped, batch L5-0): shared "Se connecter à Odysee" (Sign in to Odysee) item at the root of the channel.**

- The item is identical for everyone and **contains no secret**: only a help text.
- When a user U "reads" it, the `PlaybackInfo` filter recognizes the item and starts a Device Flow for U
  (identity taken from the authenticated session).
- It hands the code **only to U**, through two channels:
  1. `SendMessageCommand` to U's session, with the text "Code Odysee : ABCD-EFGH, à saisir sur
     odysee.com/$/activate (valable N min)" (Odysee code: ABCD-EFGH, to be entered on odysee.com/$/activate (valid for N min));
  2. a playlist of U, visible to them alone, renamed with the code and the connection state.
- The `PlaybackInfo` response is `NotAllowed`: nothing is played.
- **Caveat**: if a client calls `PlaybackInfo` from a simple detail page, opening the page would start a
  Device Flow. **Web: no**, VERIFIED (L0.2, 2026-11-22, 0 `PlaybackInfo` requests on the detail page in 3 attempts).
  Android and Android TV: **NOT VERIFIED** (Q11, human). In case of a problem on these clients, the flow is only started
  on `/Videos/{id}/stream` (actual playback), or no more than once every 10 min per user.
- Same mechanism for a "Se déconnecter d'Odysee" (Sign out of Odysee) item.
- If neither the message nor the playlist shows up on a target client, this route is abandoned for that client,
  and the limitation is documented.

**Never**: a per-user item in the channel, or a code in an item title or description.
It would be visible to the other users (fact cited above). The risk of a leaked `user_code`: another
person could approve it with **their** Odysee account, and U would end up connected to the wrong account. Codes
expire (`expires_in`) and are never logged.

**Ruled out**:

- a "magic" search term: unexpected side effect of a search, and the term is logged by
  Jellyfin at Debug level (`SearchManager.cs` L312-316);
- a plugin HTML page outside the web application, through the `menuLinks` of `config.json`: obtaining the user
  token is unverified, nonexistent on Android TV (`jellyfin12-study.md` §7);
- script injection into the web interface: amounts to modifying the client.

### 3. Secret storage

| Aspect | Decision |
|---|---|
| Location | `Path.Combine(IApplicationPaths.DataPath, "odysee", "users", "<userId N>.bin")`. **One file per Jellyfin user.** Never in `PluginConfiguration` (F6), never in `DataFolderPath`, never in `CachePath` |
| Permissions (RS-M7) | **Folders first**: `DataPath/odysee`, `keys/` and `users/` created as **0700** (`Directory.CreateDirectory(path, UnixFileMode)`) **before** any Data Protection initialization and before any file. **Files created directly as 0600** through `FileStreamOptions.UnixCreateMode`, **temporary files included** (the rename keeps the temporary file's mode). No `SetUnixFileMode` after creation, which would leave a window. **Pre-creating `keys/` as 0700 is mandatory**: left to the framework, this folder is created as 0755 (VERIFIED, L0.8, 2026-11-22), which makes the clear-text master key readable by any system account that reaches the parent folder. At startup: check of the modes, correction with a Warning; a mode that cannot be corrected disables authentication (and the channel for the identity key, ADR-002 §1 a). The Data Protection key ring files written by the framework are protected by the 0700 mode of `keys/`; the framework already creates them as 0600 (VERIFIED, L0.8), the startup check brings them back to it if needed. **ACLs**: on Synology DSM, ACLs may widen access beyond the Unix bits (**NOT VERIFIED**); documented (check the permissions of the mounted folder, V3 bis). On Windows: ACLs inherited from the data folder, documented limitation |
| Encryption | **Data Protection key ring specific to the plugin**: `DataProtectionProvider.Create(new DirectoryInfo(DataPath/odysee/keys), …)`, application name `Jellyfin.Plugin.Odysee`. Each file is protected with a *purpose* tied to the user (`odysee.user-secrets.v1.<userId>`): a file copied to another user cannot be decrypted (refusal of another *purpose* VERIFIED, L0.8, 2026-11-22). The host's key ring is **not** used (location not under our control, fact cited above) |
| Key-encrypting key (RS-M7), optional | The administrator may supply a key-encrypting key **outside `DataPath`** (read-only mounted file, path given by an environment variable, for example a Docker secret): the key ring is then protected by `ProtectKeysWith…` or by equivalent encryption. Without it, the behavior is that of the next row. Exact implementation: **NOT VERIFIED** (the L0.8 test did not try a key-encrypting key; API availability outside Windows to be confirmed in batch L9) |
| Honesty about encryption (real scope, L0.8) | Without a key-encrypting key, **the master key is in clear text on disk** (`encrypted=False`, VERIFIED, L0.8, 2026-11-22), next to the data, under `DataPath/odysee/keys`. Anyone who reads this folder can decrypt everything. Encryption therefore only protects against the copy or exposure of a secrets file **without** the key ring (copy of a single file, configuration export, the plugin's configuration API, partial backup), and against the transfer of a file from one user to another (tied *purpose*). It **does not protect** against access to the `keys/` folder or against full file system access. Real protection comes from permissions (0700 folders enforced by the plugin, 0600 files) and from container isolation. To be written as is in the administrator documentation |
| Content | `access_token`, `refresh_token`, their expirations, Odysee `sub` and a display name for the state. **No e-mail address.** For the magic link fallback: `auth_token` |
| Writing | Atomic (temporary file then rename), under a per-user lock |
| Fallback (RS-M7) | Data Protection is present in the LinuxServer 12.4 image (VERIFIED, L0.8); the fallback remains necessary for other images and in case of a runtime failure. If the Data Protection framework is absent from the image or fails: **refused by default**, authentication is **disabled** (anonymous mode only), error visible on the administration page. Unencrypted 0600 JSON storage is only possible after **explicit acceptance** by the administrator (checkbox with warning, recorded in the configuration), never silently |
| Backup and restore (RS-M7) | Jellyfin's native backup **does not copy** `DataPath/odysee` (`BackupService.cs` L407-456), whereas restore copies back the whole `Data` folder of the archive (L156). Documentation: back up `DataPath/odysee` separately (identity key, ADR-002 §1 a; key ring; secrets) with the same permissions; after restore, check the 0700/0600 modes; a restore without `keys/` makes the secrets undecryptable (reconnection required) and disables the channel until the identity key is restored. A backup that contains these files is as sensitive as the secrets themselves |

### 4. Token lifecycle

- **Device Flow polling**: background service, respecting the returned `interval`, with a 5 s backoff on
  `slow_down`. Abandoned at `expires_in`. At most one pending request per user, and 10 across the whole server.
  Each poll carries a user-specific `CancellationToken`, **canceled** by disconnection, by
  user deletion or by a new "Connecter" (Connect) (RS-M6).
- **Generation and tombstone (RS-M6)**, in the secret store interface **from V1 on** (even if
  authentication stays blocked):
  - each user has a persistent **generation counter**; any long operation (Device
    Flow polling, renewal) reads the generation at the start and may only write if it is unchanged
    (`TryWrite(userId, expectedGeneration, secret)`, comparison under the per-user lock);
  - disconnection and deletion increment the generation and write a **tombstone** (file without
    a secret, 0600) before deleting the secrets file: a Device Flow or renewal in flight that finishes
    afterwards **does not rewrite** the file;
  - the tombstone is lifted only by a new explicit "Connecter" (Connect), which opens a new generation.
- **Renewal**: on use, if the expiration is less than 60 s away, through `grant_type=refresh_token`, under a per-user
  lock (no double renewal). `invalid_grant` failure: "expired" state, file deleted, return to
  anonymous mode, state visible to the administrator and, if route 2b is validated, to the user.
- **Disconnection**: cancellation of in-progress polls, generation incremented and tombstone, revocation of the
  `refresh_token` at the `/revoke` endpoint (observed with Roku, **NOT VERIFIED** for our client), then **deletion of the
  file in all cases**, even if revocation fails (§6). Then, **explicit purge list** (RS-M6,
  ADR-002 §4 point 5): the user's Odysee playlists, `u:` folders, search folders and
  fingerprint → term entries of the user, cache entries indexed by their fingerprint, quota counters.
- **Deletion of a Jellyfin user**: `IEventConsumer<UserDeletedEventArgs>` consumer, which applies the
  same sequence as disconnection (cancellation, tombstone, revocation, deletion, purge list). As a fallback, a daily task deletes the files whose user no longer exists
  (`IUserManager.GetUserById`).
- **Uninstallation**: the documentation says to delete `DataPath/odysee/`. The plugin cannot react
  reliably to its own uninstallation.

### 5. Isolation (§6, §11)

- **The Odysee identity used for a call is always deduced server-side** from the authenticated Jellyfin user,
  through a single `OdyseeIdentityResolver`, covered by tests (RS-M5). **Amended on 2026-11-23
  (L7 results)**: this component is not implemented yet (deferred to batch L9); playback (ADR-003 §3a, §8) reads
  the `Jellyfin-UserId` claim directly from the principal, according to the rules below:
  - it reads **only** the `Jellyfin-UserId` claim of the request principal (`HttpContext.User`, via
    `IHttpContextAccessor`, ADR-001 §3);
  - it **never** uses `SearchProviderQuery.UserId` or the `userId` of `PlaybackInfo`: these values come from a
    request parameter (`ItemsController.cs` L263-265, L360-363; `MediaInfoController.cs` L77, L151-167) that an
    administrator can use to designate another user (`RequestHelpers.cs` L67-85);
  - if the requested `userId` differs from the principal, if the request comes from an **API key** (user `Guid.Empty`) or
    if it is anonymous: **anonymous** identity;
  - the same rule serves the rate budget (ADR-003 §8), quotas and search folders (ADR-002 §7);
  - never from a URL parameter, a client header or a form field.
- Authenticated calls pass the `Authorization` header **per request**, never in the `DefaultRequestHeaders`
  of a shared client.
- **No authenticated response is put in a shared cache.** User data caches are indexed by a
  user fingerprint and emptied on disconnection.
- **No API endpoint returns a token**, even to an administrator. The administration API only returns
  states.
- **Playback stays anonymous on the Odysee side in V1**, even for a connected user (RSS route, ADR-003). A user
  token is **never** passed to `get` or to the RSS route: financial rule (`feasibility-report.md` §5).

### 6. Authenticated Odysee data: read-only

| Data | Endpoint (source) | Status | Planned use | Batch |
|---|---|---|---|---|
| Subscriptions | `api.odysee.com/subscription/list` (TZ l. 2683, 2784) or `preference_get` key `shared` → `subscriptions`/`following` (FE `sync.ts` l. 862-895) | O, untested | Per-user "Subscriptions" list (ADR-002 §4) | Phase 5 onward |
| Odysee favorites | `preference_get` `shared` → `builtinCollections.favorites` | O, untested | Per-user "Favoris Odysee" list (§5.4: only Odysee favorites) | Phase 5 onward |
| Watch later | `builtinCollections.watchlater` | O | Same | Later |
| Published playlists | `claim_search claim_type=collection`, `collection_resolve` | D + O | Public lists (also anonymous) | Phase 4 onward |
| Private playlists | `unpublishedCollections` | O | **Never materialized** (private, ADR-002 §4) | — |
| History | `api.odysee.com/user/view_history` | O | Read only; **never replaces** Jellyfin's progress (§8). No materialization of the raw history | Later |
| Odysee positions | `file/last_positions` | O | **Not used**: Jellyfin is the sole resume authority (§8) | — |
| Purchases and memberships | `customer/list`, `membership_v2/check`, `resolve include_purchase_receipt` | O | Message "purchased / member — playback not possible through Jellyfin" (ADR-002 §6) | Later |

- **Writes forbidden**: `preference_set`, `subscription/new|delete`, `reaction/react`, `comment.Create`,
  `file/view`, `sync/set`, etc. (`api-inventory.md` §1). The frontend may call `preference_set` right after
  `preference_get`: the plugin does not reproduce this behavior. Any future write requires human arbitration
  (ADR-007).
- All these responses must be verified with the dedicated test account (human decision of 2026-11-19) before
  use. Anonymized fixtures are mandatory.

## Alternatives ruled out

| Alternative | Reason for rejection |
|---|---|
| Reuse the `odysee-roku` `client_id` | Impersonation of a third-party client |
| Shared or administration Odysee account | Forbidden (§6) |
| Secrets in `PluginConfiguration` | Readable by administrators through the API (F6) |
| Host's Data Protection key ring | Location not configured by Jellyfin, possibly ephemeral (fact cited above) |
| Login code in a channel item | Visible to the other users |
| Entering a username and password | §6 |

## Consequences

- In V1, **individual authentication is not deliverable** (blocked by a third party): §18 criterion "Functional
  individual authentication" **not met** as long as Odysee has not issued a `client_id`. Anonymous mode is
  deliverable.
- The architecture (`IOdyseeAuthApi` interfaces, secret store, identity resolver) is ready and testable with
  a fake OIDC server, without waiting for Odysee.
- On the administration page, the administrator can start and remove connections, without ever reading a token.
- The user preferences of §10 (connection, disconnection, anonymous mode) can only be carried out **with an
  administrator**, or through route 2b if it is validated on the clients (ADR-006 §3).

## Verification

| # | Check | Type | Owner |
|---|---|---|---|
| V1 | Full Device Flow against a fake OIDC server (success, `authorization_pending`, `slow_down`, `expired_token`, `access_denied`), renewal and revocation | Integration | authentication expert |
| V2 | Alice's file copied under Bob's name: decryption refused | Unit | security expert |
| V3 | 0700/0600 permissions **from creation** (folders before Data Protection, files and temporaries through `UnixCreateMode`, no observable window with a `umask` of 000); correction if permissions are too wide; in a container, `keys/` as 0700 and not 0755 (framework-only value, observed in L0.8) | Unit (Linux) + container | security expert |
| V3 bis | Real permissions and ACLs of the `DataPath/odysee` folder on the DS923+ (mounted folder) | Human on the NAS | human |
| V3 ter | Data Protection unavailable → authentication disabled, no unencrypted file written; after explicit acceptance → 0600 JSON | Unit | security expert |
| V4 | No token in the logs, administration API responses, `PluginConfiguration` or `CachePath` | Integration + container (grep) | security expert |
| V5 | Identity: impossible to act for Bob by passing his Id as a parameter, header or body, **including as an administrator** (`userId=<Bob>`) and through an API key → anonymous (RS-M5) | Integration | security expert |
| V5 bis | RS-M6: disconnection during a pending Device Flow and during a renewal (fake OIDC that answers after the disconnection) → no secrets file rewritten; generation incremented; poll canceled; purge list executed | Integration | authentication expert |
| V5 ter | RS-F10: linked Odysee name displayed after connection; no e-mail; anti-phishing text present next to the code | Container | test expert |
| V6 | Data Protection available in the image `lscr.io/linuxserver/jellyfin:12.4ubu2604-ls60`. VERIFIED (L0.8, 2026-11-22): `DataProtectionProvider.Create` OK, round trip correct, other *purpose* refused, master key in clear text (0600) in a folder created as 0755, `DataPath=/config/data/data`. Key-encrypting key: not tested | Container (L0) | orchestrator |
| V7 | `SendMessageCommand` displayed by Web, Android and Android TV; per-user playlist visible only to its owner | Container + human (L5-0) | human |
| V8 | Deletion of a Jellyfin user: file deleted | Container | test expert |
| V9 | With the test account: real shape of the §6 responses, anonymized into fixtures | Live test | Odysee expert |
