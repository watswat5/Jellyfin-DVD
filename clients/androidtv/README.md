# Android TV client (planned)

Nothing here is built yet. This is the plan the server and protocol were designed for, so the
Android TV work is an addition to the official app and needs no server changes.

## Why a fork

The phone apps display Jellyfin's web client, so they get DVD menus from `clients/web`. The
Android TV app ([jellyfin/jellyfin-androidtv](https://github.com/jellyfin/jellyfin-androidtv),
GPL-2.0) is native, so it has to implement the [protocol](../../docs/PROTOCOL.md) itself. A debug
build uses its own app id, so the fork installs next to the store version and can be sideloaded
with `adb install`.

## What to add: "DVD mode"

A separate playback screen, used only for DVD items, so the regular player is left alone.

| Protocol element | Android counterpart |
| --- | --- |
| `GET Items/{id}` → `playable` | Show a "Play with menus" action on the item's detail screen. |
| `POST Sessions` | Jellyfin SDK's authenticated HTTP client (it adds the `Authorization` header). |
| `streamPath` (HLS) | Media3 ExoPlayer with `HlsMediaSource`; no headers needed. |
| `State` long-poll | A coroutine looping on OkHttp; keep `seq`. |
| `chapters`, `audioTracks`, `subtitles` | The app's existing chapter, audio and subtitle pickers, sending `chapter`, `audio`, `subtitle`. |
| `ccTimeMs`, `durationMs` | The seek bar and clock ("The clock" in the protocol). |
| `buttons`, `highlighted` | A transparent view over the `PlayerView`, laid out on the video's content rectangle; draw a focus ring on the highlighted button. |
| Rule 1 (apply at `cc`) | Start with the timeout fallback. Later read the discontinuity sequence from the current `HlsMediaPlaylist` for exact timing. |
| Rule 2 (`flushCc`) | `player.seekToDefaultPosition()` once the playlist contains the new stretch. |
| `Input` | Map `KeyEvent`s (below). |
| `DELETE Sessions/{id}` | In `onStop` / when the screen is left. |

### Remote keys

| Key | In a menu | In the feature |
| --- | --- | --- |
| D-pad | `up` `down` `left` `right` | left/right: `seek` by `timeMs` (10 s back, 30 s forward); up/down: show the control bar |
| Centre / Enter | `ok` | `pause` / `play` |
| Back | `back`; if the disc has nowhere to go up, leave DVD mode | show "Disc menu / Stop" |
| Menu, or long-press centre | `menu` (`root`) | `menu` (`root`) |
| Media next / previous | `next` / `prev` | `next` / `prev` |
| Play/Pause | `ok` | `pause` / `play` |

A TV remote is nearly a DVD remote already, which is why this client is the most natural fit.

## Suggested steps

1. Build the unmodified app and sideload it, to have the toolchain working.
2. Add a `DvdMenusApi` (three calls: create, state, input) and a bare `DvdPlaybackFragment` that
   only plays `streamPath`. Menus will play; nothing is selectable yet.
3. Add the overlay view and the two timing rules, so the selected button is visible.
4. Add the key mapping. Menus are now fully usable.
5. Add the entry point on the detail screen, gated on `Items/{id}`.
6. Keep the changes in a small number of new files so rebasing on upstream stays cheap.

`clients/web/dvdmenus.js` is the reference for behaviour: about 500 lines, and `DvdMenuPlayer`
contains everything a native client has to reproduce.
