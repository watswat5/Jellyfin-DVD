# Architecture

## The problem

A DVD is interactive: its menus are programs run by a small virtual machine in the player, which
reads button presses and decides what to play next. Jellyfin's model is "the server hands the
client a stream". Its clients have no DVD machine and no way to ask for one, which is why Jellyfin
plays the main title of a disc and nothing else.

## The approach: run the disc on the server

```
            Jellyfin server                                     any client
 ┌──────────────────────────────────────────┐        ┌──────────────────────────────┐
 │ DvdSession (one per viewer)              │        │                              │
 │                                          │  HLS   │  HLS player                  │
 │  libdvdnav ──blocks──▶ ffmpeg ──▶ segments ─────▶ │  (hls.js, ExoPlayer, AVPlayer)│
 │   (DVD VM)     ▲                         │        │                              │
 │      │         │ input                   │ state  │  button overlay              │
 │      └─ buttons, highlight, position ────────────▶│  drawn from button rectangles │
 │                ▲                         │        │                              │
 │                └─────────────────────────── input ─  keys, remote, taps          │
 └──────────────────────────────────────────┘        └──────────────────────────────┘
```

Three choices shape everything else.

**1. HLS as the video transport.** A disc keeps changing what it shows: a 4:3 menu, then a 16:9
feature with different audio, then a still frame. HLS has a standard way to say "the stream
restarts here" (a discontinuity), and every Jellyfin client already contains an HLS player because
that is how Jellyfin itself streams. So no client needs new playback technology.

**2. The client draws the highlight.** The server sends the menu's button rectangles and which one
is selected. Moving the highlight is then instant, with no round trip through the video encoder.
Only pressing a button waits for new video, and the flush rule in the protocol keeps that to about
a second. The cost: for now the highlight is a box, not the disc's own artwork (see the roadmap).

**3. One small protocol, several clients.** The client side is specified in
[PROTOCOL.md](PROTOCOL.md) and nothing in it is specific to browsers. The web client is the first
implementation; a native client replaces the player and the input handling and keeps the rest.

## Server

### `DvdMenus.Core` (no Jellyfin dependency)

| Part | Job |
| --- | --- |
| `Native/LibDvdNav` | P/Invoke bindings for libdvdnav. |
| `Dvd/DvdVm` | Typed wrapper around one libdvdnav handle. |
| `Dvd/NavPacket` | Reads button rectangles and timing out of the disc's navigation packs. |
| `Dvd/PsBlock` | Tells video, audio and subpicture packs apart so one of each can be picked. |
| `Dvd/SubpicturePrimer` | Makes a subtitle stream visible to ffmpeg from the start of a run. |
| `Dvd/DvdSession` | The pump: one thread per session driving the VM, ffmpeg and the published state. |
| `Streaming/FfmpegRun` | One ffmpeg process: DVD program stream in, HLS segments out. |
| `Streaming/HlsRegistry` | Stitches the segments of successive ffmpeg runs into one live playlist. |
| `Dvd/DvdSessionManager` | Creates, finds, limits and reaps sessions. |
| `Api/DvdMenusControllerBase` | The protocol's HTTP endpoints, shared by every host. |

### The pump

`DvdSession` runs one loop on its own thread; it is the only code that touches libdvdnav for that
session, and viewer input is queued to it.

- It asks libdvdnav for the next 2048-byte block or event.
- Video blocks, the blocks of one audio track and the blocks of at most one subpicture stream are
  written to ffmpeg's stdin. Navigation packs are parsed for buttons and timing and then dropped.
- It paces itself with the timing in the navigation packs, staying about 1.5 seconds ahead of
  real time, so a jump never has much stale video in front of it.
- The stream is cut into **runs**, one ffmpeg process each. A run ends when the disc
  - moves to another title set or between menu and title (formats may change): the run is
    finished normally, so everything in it is played;
  - shows a still: the run is finished so the last frame reaches the player, and the pump waits
    for input or for the still's timeout;
  - jumps because of the viewer: the run is killed, and `flushCc` tells clients to skip to the
    next run.
- Every run starts by buffering one unit of video (about half a second) to see which audio track
  is present, then starts ffmpeg with exactly one video and one audio stream. Runs without audio
  get silence, so players never see an audio track appear or disappear.

### Subtitles

DVD subtitles are small pictures ("subpictures") with their own 16-colour palette per programme.
The pump forwards the one stream that should be visible, hands ffmpeg the palette libdvdnav
announces, and ffmpeg overlays it on the original frame before scaling, so placement is exactly
as authored. Whether everything shows or only "forced" subtitles follows the disc's setting, or
the viewer's direct pick.

Subtitles are sparse, and ffmpeg only overlays streams it saw while probing the start of its
input. So each run that carries subtitles starts with a synthetic empty subpicture
(`SubpicturePrimer`) that makes the stream exist from the first byte. If ffmpeg ever fails with
subtitles on, the session carries on without them instead of losing the picture.

The same path draws the base layer of menu subpictures. The recolouring of the selected button
is still done by the client's highlight box (see the roadmap).

libdvdnav reports some viewer-caused jumps as a "hop" and others only as a cell or title-set
change, so the pump remembers that an input which can jump was just applied and treats the next
such change as the viewer's.

### Hosts

`Jellyfin.Plugin.DvdMenus` adds what only Jellyfin knows: turning a library item into a path,
checking that the signed-in user may see it, reading configuration, finding Jellyfin's ffmpeg, and
registering the web script with the JavaScript Injector plugin when it is installed.

`DvdMenus.DevServer` is a stand-in with the same endpoints that opens discs by path. Tests run
against it, and the web player can be developed against it without a Jellyfin install.

## Web client

`clients/web/dvdmenus.js` has two layers:

- `DvdMenuPlayer`: a full-screen player that speaks the protocol. It knows nothing about Jellyfin.
- Jellyfin glue: watches for item pages, asks `Items/{id}` whether the item is a DVD, and adds
  the disc button.

It is embedded in `DvdMenus.Core` and served from `DvdMenus/web/dvdmenus.js`, so there is nothing
to copy into Jellyfin's web folder. The official Android and iOS apps display the web client, so
the same script covers them as long as playback stays in the app's web player.

## Moving to native clients

The order of work follows from the design:

1. **Server + web** (this release). Proves the engine and fixes the protocol.
2. **Phone apps.** No new code expected; test on devices, fix touch details.
3. **Android TV.** A fork of the official app adds a "DVD mode" that implements the protocol with
   ExoPlayer and the remote's d-pad. The server does not change.
   [clients/androidtv/README.md](../clients/androidtv/README.md) maps each protocol element to
   its Android counterpart.

Server improvements (real highlight artwork, subtitles, playback reporting) land behind the same
protocol as optional additions, so each client picks them up when it is ready.
