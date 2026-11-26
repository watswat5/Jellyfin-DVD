# DVD Menus client protocol, version 1

Everything a client needs to play a disc with menus. It is plain HTTP + JSON + HLS on purpose, so
the web client, the phone apps and a native Android TV client can all use it unchanged.

All paths are relative to the API root: `<server>/DvdMenus` on Jellyfin.

## Overview

```
client                                   server
  | POST Sessions {itemId}  (signed in)    |   opens the disc, starts its virtual machine
  |<-- sessionId, streamPath, state -------|
  | GET stream.m3u8, segments  ----------->|   live HLS of whatever the disc shows
  | GET State?since=N&waitMs=20000 ------->|   long-poll: buttons, highlight, where we are
  | POST Input {action:"down"} ----------->|   key presses, taps
  | DELETE Sessions/{id} ----------------->|   done
```

## Authorisation

- `POST Sessions` and `GET Items/{itemId}` need a normal Jellyfin sign-in
  (`Authorization: MediaBrowser Token="..."`). The user must be allowed to see the item.
- Everything under `Sessions/{id}/` needs **no headers**: the id is 128 random bits and is the
  credential. That lets a `<video>` element or ExoPlayer fetch the stream from a bare URL.
- A session nobody polls for 45 seconds is closed. Polling `State` keeps it alive.

## Endpoints

### `GET Protocol`
`{ "protocol": 1, "server": "0.1.0", "available": true, "reason": null }`.
`available` is false, with a `reason`, when libdvdnav is missing on the server.

### `GET Items/{itemId}` (Jellyfin only)
`{ "itemId": "...", "playable": true }`. Use it to decide whether to offer "play with menus".

### `POST Sessions`
Body on Jellyfin: `{ "itemId": "<guid>" }`. (The dev server takes `{ "path": "/server/path.iso" }`.)

```json
{
  "protocol": 1,
  "sessionId": "9f2c...",
  "streamPath": "Sessions/9f2c.../stream.m3u8",
  "statePath": "Sessions/9f2c.../State",
  "inputPath": "Sessions/9f2c.../Input",
  "state": { ... }
}
```

Check `protocol` and refuse to continue if it is not a version you know.
Errors: 401 not signed in, 404 no such item, 400 not a DVD, 422 the disc could not be opened,
503 libdvdnav missing.

### `GET Sessions/{id}/stream.m3u8`
A live HLS media playlist (MPEG-TS segments of about one second, H.264 + AAC). It has an
`#EXT-X-DISCONTINUITY` wherever the disc changed what it is showing in a way that restarts the
encoder: a different title set (formats can change, e.g. a 4:3 menu and a 16:9 feature), a still
frame, or a jump caused by the viewer. Each stretch between discontinuities has a number, HLS's
*discontinuity sequence*, called **cc** below. `#EXT-X-ENDLIST` appears once the disc stops.

While the disc shows a still, no new segments arrive. Play to the end of what you have and hold
the last frame; do not treat it as an error.

### `GET Sessions/{id}/State?since=<seq>&waitMs=<0..30000>`
Returns the state at once if its `seq` is greater than `since`, otherwise waits up to `waitMs`
for a change and then returns the current state anyway. Loop on it.

```json
{
  "seq": 21,
  "cc": 3,
  "flushCc": 3,
  "domain": "menu",
  "still": true,
  "paused": false,
  "title": 0,
  "chapter": 0,
  "buttons": [
    { "id": 1, "x": 0.1528, "y": 0.3125, "w": 0.6944, "h": 0.1458, "auto": false },
    { "id": 2, "x": 0.1528, "y": 0.5625, "w": 0.6944, "h": 0.1458, "auto": false }
  ],
  "highlighted": 1,
  "subtitles": [ { "id": 1, "lang": "en" }, { "id": 2, "lang": "fr" } ],
  "subtitle": 0,
  "audioTracks": [ { "id": 1, "lang": "en", "format": "ac3", "channels": 6 } ],
  "audio": 1,
  "chapters": [ { "number": 1, "startMs": 0 }, { "number": 2, "startMs": 612000 } ],
  "durationMs": 5820000,
  "ccTimeMs": 612000,
  "timeMs": 3600,
  "position": null,
  "ended": false,
  "error": null
}
```

| Field | Meaning |
| --- | --- |
| `seq` | Goes up whenever something below changes (not for `timeMs`/`position` alone). |
| `cc` | The stretch of the stream this state describes. See "Staying in step". |
| `flushCc` | The latest stretch the viewer jumped to, or -1. See "Staying in step". |
| `domain` | `firstplay`, `menu`, `title` or `stopped`. |
| `still` | The disc is holding a still frame. |
| `buttons` | Menu buttons as fractions of the video frame (0..1, origin top-left). Empty outside menus. |
| `highlighted` | `id` of the selected button, 0 if none. |
| `subtitles` | Subtitle tracks of the current title: `id` and, when the disc gives one, a two-letter `lang`. Empty in menus. |
| `subtitle` | `id` of the track being shown, 0 when subtitles are off. |
| `audioTracks` | Audio tracks of the current title: `id`, `lang`, the `format` on the disc and its `channels` (0 if unknown). Empty in menus. |
| `audio` | `id` of the track being played, 0 when unknown. |
| `chapters` | Chapters of the current title with their start times. Empty in menus. |
| `durationMs` | Length of the current title; null/absent in menus. |
| `ccTimeMs` | Title time of the first frame of stretch `cc`. See "The clock". Null/absent in menus and for a moment after a jump. |
| `title`, `chapter` | Where the disc is. |
| `timeMs` | Where the server is reading in the title: a second or two ahead of the screen. Use "The clock" for display. |
| `position` | 0..1 through the current title; null/absent in menus. |
| `ended` | The disc stopped; the session will not produce more video. |
| `error` | A message for the viewer when the session failed. |

Fields that are null may be **left out** entirely (Jellyfin's JSON settings do that). Ignore
fields you do not know; new ones may be added within version 1.

### `POST Sessions/{id}/Input`
Body `{ "action": "...", ... }`, answer 204. Input is applied in order.

| `action` | Extra fields | Effect |
| --- | --- | --- |
| `up` `down` `left` `right` | | Move the highlight. |
| `ok` | | Press the highlighted button. |
| `button` | `button` (id), `activate` (default true) | Select a button, and press it unless `activate` is false. |
| `pointer` | `x`, `y` (0..1 of the frame), `activate` (default false) | Hit-test a point; select what is there, and press it if `activate`. |
| `menu` | `menu`: `root` (default), `title`, `audio`, `subpicture`, `angle`, `chapter` | The remote's Menu keys. `root` falls back to the top menu on discs without one. |
| `back` | | "Return" / go up one level. |
| `next` `prev` | | Chapter skip. |
| `seek` | `timeMs` (preferred), or `fraction` (0..1 of the title) | Jump within the current title, to the nearest point the disc's tables allow. |
| `chapter` | `number` | Play that chapter of the current title. |
| `audio` | `stream`: a track `id`, or -1 for "whatever the disc chose" | Play that audio track in the current title. |
| `subtitle` | `stream`: a track `id`, 0 for off, -1 for "whatever the disc chose" | Show that subtitle track in the current title. |
| `skip` | | Leave a still frame early. |
| `pause` `play` | | Stop and restart the disc. Pause the player as well. |

Unknown actions are ignored.

### `DELETE Sessions/{id}`
Ends the session and removes its files. Call it when the viewer leaves.

## Subtitles

Subtitles are drawn into the video on the server, from the disc's own subpictures and colours, so
a client has nothing to render and they cannot drift. Changing them re-encodes from the current
spot: expect the same short jump as a chapter skip, announced through `flushCc`.

The disc can switch subtitles itself (its language menu); `subtitle` in the state follows that.
A `subtitle` input overrides the disc's choice until the viewer uses the disc's own menu again or
the title changes to one without that track. Subtitles the disc marks as *forced* show even when
`subtitle` is 0, as on a real player.

## Audio

`audio` works like `subtitle`: the disc's own audio menu sets it, an `audio` input overrides that
until the viewer uses the disc's menu again, and a change re-encodes from the current spot with a
`flushCc`. The stream itself is always stereo AAC for now, whatever the disc holds.

## The clock

To show elapsed time, and to compute targets for relative seeks, use `ccTimeMs`:

    time on screen = ccTimeMs of the stretch being played
                     + (player position - player position where that stretch began)

Keep `ccTimeMs` per `cc` as states arrive, and note where each `cc` starts in your player
(hls.js: the smallest `frag.start` seen for that `frag.cc`). This is exact to within about half a
second and needs no guessing about buffers. A stretch never contains a jump, so the sum stays
right until the next discontinuity.

If your player cannot tell which stretch is on screen, fall back to `timeMs` minus about 1.5
seconds, advanced by your own clock between states. Poll `State` every few seconds (`waitMs`
5000) so that fallback, and `position`, stay fresh.

## Staying in step

The state arrives at once, the video a second or two later. Two rules keep them together:

1. **Apply a state when playback reaches its `cc`.** Draw its buttons once the playing position is
   in discontinuity sequence `cc` or later. (hls.js: `frag.cc` in `FRAG_CHANGED`.) A highlight
   change inside the same `cc` therefore shows immediately, which is what makes menus feel direct.
   If your player cannot tell you the discontinuity sequence, apply the state after a few seconds.
2. **Flush on `flushCc`.** When `flushCc` is higher than the last one you handled, the viewer did
   something and everything buffered before that stretch is stale. As soon as a segment with
   `cc >= flushCc` is buffered, seek to its start. (hls.js: in `FRAG_BUFFERED`, set
   `video.currentTime = frag.start`. ExoPlayer: seek to the live edge / default position.)

`clients/web/dvdmenus.js` is the reference implementation of both rules.

## Versioning

`protocol` is a single integer. Additions that old clients can ignore (new state fields, new
actions) do not change it. Anything else does, and the server will keep answering `GET Protocol`
so clients can tell the viewer to update.
