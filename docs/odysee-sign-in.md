# Signing in to Odysee (not implemented)

Status: **not implemented.** The plugin works in anonymous mode only.
This page records what we know and how sign-in could be added.

## Why it matters

Today every user sees the same public Odysee catalogue.
Subscriptions and favourites are local: they use Jellyfin's heart and stay on your server.
Signing in would let each Jellyfin user bring their own Odysee account.

## What a sign-in would give

All of this is read-only. None of it is tested yet, for lack of an account.

| Data | Odysee call (from the official clients) |
|---|---|
| Subscriptions | `subscription/list` |
| Favourites, Watch Later, playlists | `preference_get` with key `shared` |
| Watch history | `user/view_history` |
| Last positions | `file/last_positions` |
| Reactions | `reaction/list` |
| Membership and purchase rights | `membership_v2/check`, `customer/list` |

Sources: [`docs/phase0/odysee-study.md`](phase0/odysee-study.md) and [`docs/odysee/api-inventory.md`](odysee/api-inventory.md).

## What it would not give

- **Likes, comments, follows.** No Jellyfin client has a button a plugin could use.
- **Playing paid or members-only videos.** Odysee may refuse a server even with valid rights. Not verified.
- **Purchases.** The plugin must never buy anything. It never calls `get` on a priced claim, with or without a token.

## The two ways to sign in

### A. OAuth 2.0 device flow (preferred)

- Provider: Keycloak at `sso.odysee.com`, realm `Users`.
- The discovery document lists the device grant, refresh tokens, PKCE and `offline_access`.
- Flow:
  1. The plugin asks for a device code.
  2. The user opens `odysee.com/$/activate` and types the code.
  3. The plugin polls for a token and keeps the refresh token.
- No password ever reaches Jellyfin.
- **Blocker:** it needs a `client_id` issued by Odysee, with the audience `odysee-apis`.
- The `client_id` of the Odysee Roku app must not be reused. That would be impersonation.

### B. Magic link by e-mail (fallback)

- Used by Odysee's own Tizen app.
- Flow: `user/new`, then `user_email/resend_token`, then the user clicks the link in the e-mail, then the plugin polls `user/me`.
- No password is needed, but it is **not documented** and **not tested**.
- The account must already exist, and a reCAPTCHA may be required.
- Decision A2: not implemented unless the owner asks.

A plain username and password form is ruled out. The plugin must never collect a password.

## How it would work in the plugin

The design is in [`docs/architecture/adr-004-authentification-secrets.md`](architecture/adr-004-authentification-secrets.md).

- **Where the user signs in.** Jellyfin has no settings page for non-admin users. The private Odysee channel would hold a "Sign in to Odysee" item. Its description shows the code and the activation URL. A "Sign out" item removes the link.
- **Identity.** Read only from the Jellyfin session. Never from a URL or query parameter.
- **Token storage.**
  - One file per user, under the plugin data folder, mode `0600`.
  - Encrypted with ASP.NET Data Protection when the host provides it. Otherwise the feature stays off unless the administrator accepts clear text.
  - Never in the plugin configuration, never in logs, never in the cache.
- **Sign-out and user removal.** A generation counter per user stops a late refresh from writing the token back. Disabling or deleting a Jellyfin user deletes the tokens.
- **Anonymous mode stays the default.**
- **Rate limit.** Odysee limits by IP address. Authenticated calls share the household budget.

## Test plan

- Build the whole flow against a fake OIDC server (device authorization, token and refresh endpoints). No real credentials in the repository.
- Unit tests for isolation, expiry, refresh, sign-out and the generation counter.
- One manual run with a dedicated test account before any release.

## How to move forward

1. **Ask Odysee for a `client_id`.** The message is drafted in [`docs/odysee/contact-odysee-draft.md`](odysee/contact-odysee-draft.md). Send it through Odysee's help form or its official Discord.
2. Build the flow against the fake server. It can start before Odysee answers.
3. When the `client_id` arrives, add it as a plugin setting. Then test with a dedicated Odysee account.
4. If Odysee refuses, decide whether to add the magic link (B). It is fragile and may break at any time.

## Risks

- Odysee's APIs are used by its own clients but are not a public contract. They can change.
- Odysee's terms of use must be checked again before shipping.
- A leaked token gives access to one Odysee account. Hence the per-user isolation and the encrypted storage.
