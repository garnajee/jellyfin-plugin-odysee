# Container prototype results — phase 0 (2026-11-19)

Run by the orchestrator on `lscr.io/linuxserver/jellyfin:12.4ubu2604-ls60` (colima, arm64), plugin
built from commit `748bbb1`, `h264`/`aac` test codecs set before the first browse.
Real calls to Odysee, free content only. Component details: [`prototype-notes.md`](prototype-notes.md).

| # | Scenario | Result | Evidence |
|---|---|---|---|
| 1 | Plugin loading, folder mounted read-only | **OK** | Log `Loaded plugin: Odysee 0.0.1`, `/Plugins` → `Active` |
| 2 | Channel navigation (Tendances, Récents) without any RSS request | **OK (navigation) / absence of RSS not proven in the container** | 20 items, metadata (title, duration, ProviderIds `Odysee`=claim_id). The plugin does not log its RSS calls: the absence of a line in the logs is **not proof**. Current guarantee: code review + unit tests (the channel does not call the resolver). Phase 2: log every resolution (masked URL) and count them in the statistics |
| 2b | `Path` stored in the database without a signed URL | **OK** | `http://127.0.0.1:8096/Odysee/Stream/{claimId}?r=…` |
| 3 | `PlaybackInfo` (standard user, MP4/H.264 profile) | **OK** | `SupportsDirectPlay=true`, `SupportsTranscoding=false`, `TranscodingUrl=null`, `Path` = token URL (`u`,`e`,`s`) |
| 3b | `PlaybackInfo` with a client profile unable to play MP4 | **OK server side** | `ErrorCode=NoCompatibleStream`, no `TranscodingUrl`. **Client-side display NOT VERIFIED** (the study indicates a generic message on the Web client) |
| 4 | Transcoding/remux routes for an Odysee item | **OK** | `master.m3u8`, `main.m3u8`, `stream.mp4?VideoCodec=…`, `stream` without `static` → **403**; no ffmpeg process started |
| 5 | Authenticated `/Odysee/Play/{claimId}` | **OK** | 302 to a freshly signed `player.odycdn.com/v6/streams/…`; 401 without authentication |
| 6 | Server relay `static=true` | **OK** | 206, `video/mp4`, correct `Content-Range` |
| 7 | Internal `?r=` route called from outside the container loopback | **OK (refused)** | 401 |
| 8 | Global search (`/Search/Hints`, `/Items?searchTerm=`) | **OK with a limit** | Odysee results in the native search within 2–3 s. **First call for a term: only items already in the database**; creation in the background; 3rd call: 21 results |
| 9 | Seek beyond the signed URL expiry (~10 min) | **OK server side** | `Range` at byte 1.5 GB, at t=0 then t=690 s: raw CDN URL 206 → **403**; `static=true` relay 206 → **206**; plugin token URL (followed with redirect) 206 → **206**. Still to verify: does a browser reuse the CDN URL obtained after the 302 for its subsequent seeks? (Web client test) |
| 9b-web | Chromium browser: seek after signed URL expiry, direct play via 302 | **FAILURE (finding)** | Isolated local simulation (`tests/manual/redirect-seek-test.js`, Chromium 1254): on seek, Chromium reuses the post-redirect URL → 403 → `MEDIA_ERR_NETWORK`. The Web path must go through the server relay (validated in row 9) |
| 9b | Playback resume via Jellyfin (alice) | **OK** | `Sessions/Playing` → `Progress` → `Stopped` at 30%: `UserData.PlaybackPositionTicks=18000000000`, item present in `/UserItems/Resume` |
| 9c | Progress isolation between users | **OK** | Same item, admin: `PlaybackPositionTicks=0` |
| 9d | Stable identifier and progress after server restart | **OK** | After `down`/`up`: same `Id`, same `ProviderIds`, position kept, still in "Reprendre" (Resume) |
| 9e | End-to-end financial guard (`/Odysee/Play`, alice) | **OK** | Paid claim (10 LBC) → **403** `(Paid)`; claim `c:members-only` → **403** `(MembersOnly)`; nonexistent claim / invalid Id → 404. The refusal reason proves the guard decided; the absence of an RSS call relies on the unit tests (see row 2) |
| 10 | Real clients (Jellyfin Web, Android, Android TV) | **NOT TESTED** | Requires a human in front of the clients |
| 11 | Per-user folders / isolation | **NOT COVERED** by the prototype | Phase 2 (architecture) |

## Findings to carry over to phase 2

See also the full audit: [`audit-phase0.md`](audit-phase0.md) (E1 thumbnail SSRF, M1 permanent relay token,
M2 overly permissive `/Odysee/Play` route, M3 bearer client token, M4 mature content, M5 unbounded search).

- **Disappearance of items that left a folder**: Jellyfin deletes channel items that no longer appear
  in a folder (3 h cache). A video that leaves "Tendances" (Trending) may disappear from "Reprendre" (Resume). Phase 2
  must provide a persistent folder (e.g. "En cours / Historique" (In progress / History)) that keeps watched items.
- **Loopback guard on the `?r=` route**: on the real target (DS923+, LinuxServer), `network_mode: host` and DSM's
  built-in reverse proxy are common; external requests may then arrive from 127.0.0.1. To be verified
  **on the NAS** (forwarding headers added by DSM?), not on colima. Potentially high risk.
- **Clients that read `MediaSources` outside `PlaybackInfo`**: they receive the `127.0.0.1` path and cannot play.
  To be included in the client tests.
- **Download and subtitle routes not blocked** for Odysee items.
- **HMAC secret in the plugin configuration**, readable by administrators through the API: to be moved under `DataPath`.
- **Empty codecs by default**: as it stands, nothing is playable without configuration. Wrongly assuming H.264 (HEVC/VP9 file)
  would make the client fail with a generic error, contrary to §7.1. A codec strategy decision is needed
  before freezing the playback architecture.
- Search: wait for item creation (bounded delay) on the first call instead of answering with the database alone.
- Item lists (`/Items?Fields=MediaSources`) expose `SupportsTranscoding=true` (value normalized by
  Jellyfin); only the `PlaybackInfo` response is rewritten. No observed consequence (transcoding routes blocked),
  but worth keeping in mind for clients that do not go through `PlaybackInfo`.
- Actual codec unknown on the Odysee metadata side: a decision is needed (assume H.264/AAC, or probe the MP4
  header once at first playback, without a full download).
