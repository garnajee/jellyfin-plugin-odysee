# Security policy

## Supported versions

Only the latest release receives fixes.

## Reporting a vulnerability

Please report vulnerabilities privately.
Use [GitHub Security Advisories](https://github.com/garnajee/jellyfin-plugin-odysee/security/advisories/new).
Do not open a public issue for a security problem.

Please include:

- the plugin version and the Jellyfin version;
- what you did, what you expected and what happened;
- whether another user's data was reachable.

You can expect a first answer within a few days.

## Scope

In scope:

- access to another user's private channel, playlists, images or history;
- a way to make the server fetch an internal address (SSRF);
- a path to transcoding, a full download or a purchase;
- a leak of tokens, signed URLs or search terms in logs or responses.

Out of scope: Odysee and Jellyfin themselves. Report those to their own projects.

See also the security notes in the [README](README.md#security).
