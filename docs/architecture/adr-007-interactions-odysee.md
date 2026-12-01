# ADR-007 — Odysee interactions (likes, comments, subscriptions, playlists, favorites)

- Status: **proposed** (phase 2, 2026-11-20)
- Author: Jellyfin architect
- References: MASTERPROMPT §5.4, §5.5, §2 ("fundamental compatibility rule"); `feasibility-report.md` §5 ;
  `jellyfin12-study.md` §7, §11 ; `api-inventory.md` §1, §6.

## Context

- **No priority Jellyfin client offers an extension point that lets a server plugin add a button,
  a menu action or an input field** (`jellyfin12-study.md` §7 and §11).
  - No plugin page for non-administrators.
  - No plugin WebView on Android TV.
  - The only universal input field is the global search.
  - Script injection into the web interface is rejected, because it amounts to modifying the client.
- **Native gestures observable on the server side**, which all priority clients expose:
  - **favorite** (heart);
  - **mark as watched or unwatched**;
  - **add to a Jellyfin playlist**.

  The server sees the first two through `IUserDataManager.UserDataSaved` (`IUserDataManager.cs` L20). Their presence
  on Android TV v0.20 and Android: inferred, **NOT VERIFIED** by a client test in this phase.
- **On the Odysee side, every active interaction is a write**: `reaction/react`, `comment.Create` (signed by
  `channel_sign`), `subscription/new|delete`, `preference_set`, `file/view`. These writes are **forbidden** to the
  plugin by the inventory (`api-inventory.md` §1). The frontend itself writes the shared preference right after
  reading it: a concurrent write by the plugin risks overwriting user data.
- **Reading** (comments, subscriptions, favorites, published playlists) is possible: anonymously for
  comments and published playlists, with a token for the rest (blocked by the `client_id`, ADR-004).

## Decision

### Interaction × priority client matrix

Legend:

- **P**: possible with a server plugin alone (existing native mechanism);
- **P\***: technically possible, but requires an **Odysee write** that is forbidden today, hence a **human
  decision A6**;
- **I**: impossible with a server plugin alone;
- **R**: deferred.

| Interaction | Possible mechanism | Android | Android TV | Web | V1 decision |
|---|---|---|---|---|---|
| **See the number of likes** | Append to the description text (`Overview`) at mapping time, from the reaction data (`reaction/list`, POST, O) | P (inferred) | P (inferred) | P | **R**: one more call per item, and a value frozen for 3 h (channel cache) |
| **Like / unlike** | Map the Jellyfin favorite to `reaction/react` | P\* | P\* | P\* | **Not enabled.** Different meaning (a Jellyfin favorite is not an Odysee like) and forbidden write: A6 |
| **Read comments** | First N comments (`comment.List`, anonymous, O + T) appended to the description | P (inferred) | P (inferred) | P | **R** (after V1). Cost: one call per item; frozen text; volume of text to bound |
| **Write a comment / reply** | No native input field; `comment.Create` requires a `channel_sign` signature (key of the user's channel) | **I** | **I** | **I** | **Impossible**, documented |
| **Read subscriptions** | Per-user list (hidden folder + per-user playlist, ADR-002 §4), token required | P subject to L5-0 | P subject to L5-0 (playlist display **NOT VERIFIED**) | P subject to L5-0 | **R**, phase 5 onwards, blocked by the `client_id` |
| **Subscribe / unsubscribe** | Jellyfin favorite set on a channel folder, turned into `subscription/new|delete` or `preference_set` | P\* | P\* | P\* | **Not enabled**: A6 |
| **Odysee favorites (read)** | `preference_get` → `builtinCollections.favorites`, per-user list | P subject to L5-0 | same | same | **R**, phase 5 onwards. §5.4: Odysee favorites only, no parallel system |
| **Odysee favorites (add or remove)** | Jellyfin favorite turned into `preference_set` | P\* | P\* | P\* | **Not enabled**: A6; risk of overwriting the shared preference |
| **Published playlists (read)** | `claim_search claim_type=collection` / `collection_resolve` (anonymous) | P | P | P | **R**, phase 4 onwards, under a fixed shared folder (public content) |
| **Private personal playlists** | `unpublishedCollections` | **I** (never materialized: private, ADR-002 §4) | **I** | **I** | Impossible without leaking between users |
| **Manage one's Odysee playlists** | Jellyfin's "Add to a playlist" turned into an Odysee write | P\* | P\* | P\* | **Not enabled**: A6 |
| **Odysee history** | Read-only; never replaces Jellyfin progress (§8) | — | — | — | **R**, no useful native presentation identified |

### Rules

- **No fake commands** (§5.5): no item, folder or title pretends to offer an action that does not work.
- **Architecture ready for what follows**: `IOdyseeUserDataApi` (read) and, if the human ever authorizes them, a
  separate `IOdyseeUserActionsApi` interface (write). It would be disabled by default, with an audit log of the
  actions and tests that the shared preference is not overwritten.
- No interaction is declared "done" in the requirements matrix (README) until it has been tested
  on the three priority clients.

## Rejected alternatives

| Alternative | Reason for rejection |
|---|---|
| "Button" items in the channel ("Like this video") | Fake or diverted commands; item shared by all users; contrary to §5.5 |
| "Magic" search (`like:<claim>`) | Hidden side effect of a search; term logged by Jellyfin |
| Modify or inject code into the clients | Forbidden (server plugin only) |

## Consequences

- V1: **no active Odysee interaction**. Reading subscriptions, favorites and playlists is planned after
  authentication. Read-only comments and likes are deferred.
- The §5.5 criterion is **partial or impossible** depending on the interaction, as the matrix documents.

## Verification

| # | Check | Type | Owner |
|---|---|---|---|
| V1 | Inventory of native gestures (favorite, watched, playlist) on Android, Android TV v0.20 and Web 12.4 | Human on real clients | human |
| V2 | Architecture test: no Odysee write method callable without the `IOdyseeUserActionsApi` flag (absent in V1) | Unit | test expert |
