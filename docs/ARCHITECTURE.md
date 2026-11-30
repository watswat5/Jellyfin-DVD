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
| `Disc/DvdSource`, `Disc/Ifo/*` | Reads a disc's files through libdvdread and parses its IFO files. |
| `Disc/DiscIdentity`, `Disc/MainTitleTracks` | A disc's id, size, compression and main-film tracks, for the item page. |
| `Disc/ConvertedDisc`, `Disc/VirtualDisc` | A compressed folder's index, and the original image rebuilt from it for libdvdnav. |
| `Dvd/ConvertedTitleFollower` | Keeps the VM in step with a compressed file the client plays. |
| `Streaming/FileHls` | Serves a compressed title's file as fMP4 HLS, copied, made on demand. |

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

### Compressed discs

A folder made by `dvdmenus-convert` keeps the IFO files and menu video byte for byte and replaces
each title's video with one AV1 or H.264 file (`dvdmenus/*.mkv`, listed in `dvdmenus/index.json`).
To play it:

- `VirtualDisc` rebuilds the original image sector by sector from the kept files,
  `filesystem.bin` (the image's filesystem sectors) and `nav.bin` (the titles' navigation packs),
  with padding in place of the title video. libdvdnav opens it through `dvdnav_open_stream`, so the
  disc's program runs unchanged. That needs libdvdnav 7, which the plugin bundles.
- Menus are streamed by the pump as for any disc.
- When the disc enters a title, the session publishes `media` in its state: the client plays the
  title's file (served by `FileHls`) instead of the menu stream and reports its position.
  `ConvertedTitleFollower` moves the VM along with it, so cell commands, chapter changes and the
  end of the title happen as on the disc; when the disc leaves the title, `media` goes away and the
  client switches back. See [PROTOCOL.md](PROTOCOL.md), "Compressed titles".

The converter itself (`server/DvdMenus.Convert`: analyse, rip, compress, verify, view) is
described in [CONVERT-DESIGN.md](CONVERT-DESIGN.md).

### Hosts

`Jellyfin.Plugin.DvdMenus` adds what only Jellyfin knows: turning a library item into a path,
checking that the signed-in user may see it, reading configuration, finding Jellyfin's ffmpeg, and
registering the web script with the JavaScript Injector plugin when it is installed. Its `Library`
folder adds:

- `ConvertedFolderResolver`: adds a compressed folder (in a film or home-video library) as its
  main film's file, `dvdmenus/<longest title>.mkv`, an ordinary video file. Left to itself
  Jellyfin would take the folder for a `VIDEO_TS` rip and try to play its VOB files, which hold
  only the menus once compressed, so apps without the plugin could not play it. `ConvertedFolders`
  maps that file back to its folder, which is what the plugin opens.
- `MergeIdenticalDiscsTask`: after each library scan, DVD items with the same disc id (the MD5 of
  the IFO files, which compression keeps) become versions of one title. A compressed copy is the
  primary version, because apps without the plugin play the primary by default and Jellyfin
  plays an ISO only as one raw stream (a few minutes from the start of the disc). The web client
  follows Jellyfin's Version picker, so it plays the copy by default too.
- `ConvertedFolderIgnoreRule`: keeps a compressed folder's `dvdmenus/` files, and folders still
  being written, out of the library.
- `DiscCatalog`: disc identities, cached by path and modification time.
- `RemovedCopyRescan`: Jellyfin removes a title's other versions with its primary one, so when
  one copy's file is deleted the other would drop out of the library until the next scan; when
  a DVD item is removed while its files are still there, one more scan is queued.
- `CompressionService`: the Compress button's jobs, run one at a time by the converter's
  `CompressionQueue` (`server/DvdMenus.Convert/Service`) inside the server, with Jellyfin's
  ffmpeg. The folder is written as `<name>.dvdmenus-partial` (which the ignore rule hides),
  renamed once checked, and the library is scanned; deleting the ISO, if asked, comes after the
  check. The plugin ships the converter's assembly for this.

`DvdMenus.DevServer` is a stand-in with the same endpoints that opens discs by path. Tests run
against it, and the web player can be developed against it without a Jellyfin install.

## Web client

`clients/web/dvdmenus.js` has two layers:

- `DvdMenuPlayer`: a full-screen player that speaks the protocol. It knows nothing about Jellyfin.
- Jellyfin glue: watches for item pages, asks `Items/{id}` whether the item is a DVD, and adds
  the disc button, the line saying which copy it plays (following Jellyfin's Version picker), the
  disc's own audio and subtitle tracks in place of Jellyfin's pickers on disc-only titles, and,
  for administrators, the Compress button with its progress.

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
