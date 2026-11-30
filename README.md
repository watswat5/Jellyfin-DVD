<img src="docs/img/icon.png" alt="" width="96" align="right">

# Jellyfin DVD Menus

Play DVD backups (`.iso` images and `VIDEO_TS` folders) from your Jellyfin library **with their original
menus**: intros, animated menus, scene selection, extras. Discs sit in the same library, next to
ordinary rips, and get one extra button on their item page.

Discs can also be **compressed to around a seventh of their size and keep their menus**: the menus stay
byte for byte, only the film and extras behind them are re-encoded (AV1 or H.264). A compressed
copy and its original show up as one title in Jellyfin, with a picker for which copy to play. See
[Compressed discs](#compressed-discs).

![The DVD menu button on a Jellyfin item page](docs/img/jellyfin-item-page.png)

Status: **early but working** (v0.1). See [what works](#what-works-today) and
[what does not yet](#known-limits).

## How it works

Jellyfin clients only know how to play a stream, and a DVD menu is a small program that waits for
button presses. So the disc runs **on the server**:

1. The plugin runs the DVD's virtual machine with [libdvdnav](https://www.videolan.org/developers/libdvdnav.html), one per viewer.
2. Whatever the disc is showing is encoded with ffmpeg and served as a live HLS stream.
3. The client plays that stream, draws the menu buttons over it, and sends back key presses and taps.

The client side of that is a small, documented [protocol](docs/PROTOCOL.md). Any client that can
play HLS and send HTTP requests can implement it:

| Client | How | Status |
| --- | --- | --- |
| Web browser | script added to the Jellyfin web client | working |
| Official Android app | same script (the app shows the web client) | working (tested on a Galaxy Z Flip6) |
| Official iOS app | same script | should work, not yet tried on a device |
| Android TV | fork of the official app speaking the same protocol | [planned](clients/androidtv/README.md) |

**Apps without the plugin** (the Android TV app today, and other apps with their own player) still
work, without menus:

| What is in the library | What those apps play |
| --- | --- |
| Compressed copy (with or without the ISO) | The main film, in full, like any video file. The copy is the title's default version, so this is what they pick. |
| ISO only | What Jellyfin itself does with an ISO: it reads the disc as one raw stream and stops after the few minutes it guessed from the start of the disc (2.7 minutes of Girl Happy). That is not the plugin, but it is a poor result: compress the disc to fix it. |

More detail: [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md). Plans: [docs/ROADMAP.md](docs/ROADMAP.md)
and [docs/CONTROLS-PLAN.md](docs/CONTROLS-PLAN.md).

## Quick start with Docker

This sets up a complete Jellyfin with DVD menus from nothing. You need
[Docker](https://docs.docker.com/engine/install/) and git.

```sh
git clone https://github.com/watswat5/Jellyfin-DVD.git
cd Jellyfin-DVD
./install.sh
```

The script asks which folder holds your films and DVD backups, builds the image, starts Jellyfin
and checks that the plugin answers. Then:

1. Open `http://<the machine's address>:8096` and finish Jellyfin's first-run setup.
2. Add a Movies library and choose the folder `/media`.
3. Open a DVD item and press the disc button.

Without questions: `./install.sh --media /srv/media --port 8096`. Run it again after `git pull`
to update. Settings and the library database live in `./data` and are kept.

What the image contains ([docker/Dockerfile](docker/Dockerfile)):

- the official `jellyfin/jellyfin` image, unchanged apart from the additions below;
- libdvdnav, the DVD engine: the plugin's own copy (libdvdnav 7, needed for compressed discs),
  with Debian's as a fallback;
- the plugin, built from this repository and copied into Jellyfin's data folder at every start;
- one line added to the web client so it loads the DVD Menus script. No extra plugin is needed.

### Already running Jellyfin in Docker?

Build the image and use it wherever you use `jellyfin/jellyfin` now. Volumes, ports and
hardware-acceleration options stay the same.

```sh
docker build -f docker/Dockerfile -t jellyfin-dvd-menus .
```

Pick the Jellyfin version with `--build-arg JELLYFIN_TAG=12.4` (12.4 or newer).

## Install into an existing Jellyfin

Works with Jellyfin **12.4** or newer on Linux (x64, arm64), Windows (x64) and macOS (Apple
Silicon, Intel). The DVD engine, libdvdnav, is included in the plugin, so nothing else has to be
installed on the server.

1. Get the plugin, one of:
   - From the plugin repository: in Jellyfin go to Dashboard → Plugins → Repositories, add
     `https://raw.githubusercontent.com/watswat5/Jellyfin-DVD/main/manifest.json`, then install
     DVD Menus from the catalogue and restart Jellyfin.
   - From a release: download the zip from the
     [releases page](https://github.com/watswat5/Jellyfin-DVD/releases), unzip it into
     `<jellyfin data folder>/plugins/DvdMenus_<version>/` and restart Jellyfin.
   - From source: `native/build-all.sh` (Docker; Linux and Windows libraries) and
     `tools/package-plugin.sh` (.NET 10 SDK) write `dist/jellyfin-dvd-menus_<version>.zip`.
2. Make the web client load the script, one of:
   - Run `docker/patch-web.sh <jellyfin-web folder>` (on Debian/Ubuntu packages that folder is
     usually `/usr/share/jellyfin/web`). Repeat after each Jellyfin update.
   - Or install the [JavaScript Injector](https://github.com/n00bcodr/Jellyfin-JavaScript-Injector)
     plugin. DVD Menus registers itself with it at startup.
3. Open a DVD item in your library and press the disc button.

The plugin uses its own copy of libdvdnav first and falls back to one installed on the system
(for example on a platform the zip has no copy for). How the copies are built:
[native/build.sh](native/build.sh); versions and checksums: [native/versions.env](native/versions.env).

## On the item page

- **The disc button** (next to the other buttons) opens the disc with its menus. For titles that
  exist only as discs, Jellyfin's own Play is hidden: it would play the raw image without menus.
- **The line beside the buttons** says which copy the disc button plays, for example
  `DVD · Original disc · 4.4 GB` or `DVD · Compressed · AV1 · 651 MB`.
- **Version**: when the library holds the same disc more than once (an ISO and its compressed
  copy), they are one title, and Jellyfin's Version picker chooses the copy. The original is
  picked by default.
- **Audio and Subtitles** list the main film's tracks as the disc names them ("English (AC-3 2.0)",
  "French"). They are chosen in the player or in the disc's own menus, so Jellyfin's pickers for
  them are hidden on disc titles.
- **Compress** (administrators, on an ISO that has no compressed copy yet) makes the compressed
  copy described [below](#compressed-discs) on the server, in a folder named after the title next
  to the ISO. It can delete the ISO afterwards, once the copy has been checked. The page shows the
  progress, and the job carries on when the page is closed. See
  [Compressing from the item page](#compressing-from-the-item-page).

## Compressed discs

`dvdmenus-convert` turns a DVD (an ISO, a `VIDEO_TS` folder or a drive) into a folder that plays
exactly like the disc, menus included, at a fraction of the size. The navigation and menu video
are kept byte for byte; each title (film, episodes, extras) becomes one AV1 or H.264 file with
correctly labelled audio and subtitle tracks and chapters. Examples: a 4.4 GB film became 651 MB,
a 6.7 GB TV disc 862 MB.

```sh
dotnet run --project server/DvdMenus.Convert -c Release -- analyse "Film.iso"
dotnet run --project server/DvdMenus.Convert -c Release -- compress "Film.iso" "/media/Film (1965)"
dotnet run --project server/DvdMenus.Convert -c Release -- verify "/media/Film (1965)" --source "Film.iso"
```

| Command | What it does |
| --- | --- |
| `analyse <source>` | Lists titles, tracks and what `compress` would do. |
| `rip <drive> <out.iso>` | Copies a physical disc to an exact ISO (`--resume` continues). |
| `compress <source> <out folder>` | Writes the compressed folder. `--codec av1\|h264`, `--crf`, `--preset`, `--grain auto\|off\|n`, `--languages en,fr` (keep only these tracks), `--jobs n`, `--dry-run`. |
| `verify <out folder> [--source src]` | Checks the folder against its index and IFO files (files present, durations match the disc); with `--source`, also that the kept navigation and menus are byte for byte the source's. |
| `view <out folder>` | Plays the folder with menus in a browser, without Jellyfin. `--host 0.0.0.0` to open it from another device. |

Needs the .NET 10 SDK and an ffmpeg with libsvtav1 (AV1) or libx264 (H.264): `--ffmpeg <path>`,
`$DVDMENUS_FFMPEG`, Jellyfin's `jellyfin-ffmpeg`, or `ffmpeg` on the PATH. Encoding re-encodes
every title on the disc, so it takes a while; it is done once per disc. Every command takes
`--json` for machine-readable progress.

### Compressing from the item page

Administrators see a **Compress** button beside the disc line of an ISO. It runs the same
`compress` on the server, one disc at a time:

- The copy is written next to the ISO, in a folder named after the title ("Girl Happy (1965)"),
  under a temporary name that the library ignores. It gets its real name only once it has passed
  its check. Then the library is scanned and the copy joins the title as another version.
- **Delete the original** (off by default) deletes the ISO after that check. Without it, both
  copies stay and the Version picker chooses between them. The copy is the default, in the web
  client too; pick the original there to play from the ISO.
- The copy becomes the title's primary version (see the table above), so watched state and other
  user data recorded on the ISO's item stay there and do not show on the title any more.
- Stopping a job, or a server restart, keeps the encoded parts in Jellyfin's cache folder, so
  starting again picks up where it stopped.
- Jellyfin needs write access to the folder the ISO is in. The Docker setup here mounts the media
  folder read-write for that; add `:ro` to the mount in `compose.yaml` if you would rather it could
  not change anything. On Linux the new folder takes the owner of the folder it is in.
- Encoding uses AV1 with the defaults above. The plugin setting `CompressOptions` takes any other
  `compress` options, for example `--codec h264 --crf 22`.

### By hand

Put the output folder in a Jellyfin library, next to the ISO or instead of it, and scan the
library. The converted folder's `dvdmenus/` subfolder holds the compressed files; the plugin keeps
them out of the library so they do not show up as films of their own. Identical discs are matched
by their disc id (a hash of the navigation files, which compression keeps), so the folder can have
any name. Design and details: [docs/CONVERT-PLAN.md](docs/CONVERT-PLAN.md),
[docs/CONVERT-DESIGN.md](docs/CONVERT-DESIGN.md).

## Encrypted discs

Images that are still CSS-encrypted need libdvdcss, which this project does not ship; its legal
status depends on where you live. Backups that were decrypted when they were made need nothing.

## Settings

Menu and audio language, maximum simultaneous sessions, an alternative ffmpeg and the options
for compressing from the item page (`CompressOptions`) live in the plugin's XML configuration file
(`plugins/configurations/Jellyfin.Plugin.DvdMenus.xml` in Jellyfin's data folder) for now; there
is no settings page yet.

### Controls

![The player's controls during the film](docs/img/web-player-controls.png)

While a disc menu is on screen, the arrow keys and Enter belong to the disc, as on a DVD remote.
During the film the keys are the ones Jellyfin's own web player uses.

| | Keyboard / remote | Touch / mouse |
| --- | --- | --- |
| Move and select in disc menus | arrow keys, Enter | tap or click the menu button |
| Disc menu / top menu | `D` / `T` | Menu, Top menu |
| Go up a level in the disc | Backspace | |
| Pause | Space or `K` | pause button |
| Step back 10 s / forward 30 s | Left or `J` / Right or `L` | drag the seek bar |
| Next / previous chapter | Page Up / Page Down | chapter buttons |
| Pick a chapter | `C` | Scenes |
| Pick an audio track | `A` | Audio |
| Pick subtitles | `S` | CC |
| Volume, mute | Up / Down, `M` | |
| Full screen | `F` | full-screen button |
| Close | Esc | ✕ |

## What works today

Checked automatically, against a test disc built by `tools/make-test-dvd.sh`, on the dev server, on
a real Jellyfin 12.4 and on the Docker image started by `install.sh`, with the real web client in
Chrome:

- First-play sequences, animated menus and menus that end in a still.
- Button navigation by keys, by pointing and by tapping; button commands (the test disc uses a
  register to carry "start at chapter 2" from the menu into the title).
- Titles in 4:3 and 16:9, with the stream switching size between menu and feature.
- Chapter skip, pause, the Menu key, and discs returning to their menu at the end of a title.
- A chapter list, seeking to a time, a seek bar with chapter marks, and a clock that matches the
  picture (checked against a timecode burned into the test film).
- Audio tracks: switched through the disc's menu or the Audio list, checked by the pitch of the
  decoded sound.
- Subtitles: drawn into the picture from the disc's own subtitle tracks and colours, switched
  either through the disc's menu or with the CC button, and checked by finding them in the
  decoded video.
- Reacting quickly: after a button press the player skips what it had buffered and shows the new
  content in about a second.
- Only signed-in users who can see an item can start it; idle sessions are closed and cleaned up.
- Compressed discs: menus play from the kept menu video and titles from the compressed files,
  with the disc's own commands deciding what comes next. A viewer test picks a title from the
  menu, checks that the disc's engine stays within half a second of the compressed file, and
  that the disc's menu is back at the end.
- One title for identical discs, the version picker, and the copy each title plays, checked in
  the real web client (`tools/jellyfin-versions-test.js`).
- Compressing from the item page, deleting the ISO afterwards, and the copy then playing as the
  title, in the same browser test (`--compress delete`) on a throwaway Jellyfin.
- Apps without the plugin, simulated through Jellyfin's API with and without AV1 support: a
  compressed copy plays the whole film, either as it is or transcoded to H.264, whether or not the
  ISO is still there.

## Known limits

- **Highlights are drawn by the client** as a box around the selected button, not with the disc's
  own highlight artwork. Menus are fully usable but not pixel-identical yet.
- **Subtitles are part of the picture.** They cannot be restyled or moved. Switching subtitles
  or audio takes about a second.
- **Sound is stereo.** 5.1 tracks are mixed down for now.
- **Seeking is as fine as the disc's tables**, usually within half a second to a few seconds.
- **Compressed folders** are in the library as their main film's file (the longest title, for
  example `dvdmenus/vts01-pgc01.mkv`), so Jellyfin and other apps show that file name as the
  version's name. Only film and home-video libraries do this; in a TV library a compressed folder
  is left to Jellyfin, which cannot play it without the plugin. On a TV disc the main film is the
  longest title, which may be a single episode. Discs can be compressed from the item page, but
  there is no page for ripping a physical disc in a drive yet; use `dvdmenus-convert rip`.
- **Nothing is reported back to Jellyfin**: no resume point, no "watched" tick, no entry in the
  dashboard's active streams.
- Video is always re-encoded on the CPU (H.264/AAC). DVD resolution makes that cheap, but it
  ignores Jellyfin's hardware-acceleration settings.
- The player is still a separate screen with its own controls; Jellyfin's own player does not
  drive the disc yet (step 3 of [the controls plan](docs/CONTROLS-PLAN.md)).
- Tested with a synthetic test disc and a handful of commercial discs (a film, a TV season disc,
  a bonus disc). Commercial discs do strange things; expect bugs, and please report them with the
  server log.
- Session ids work as passwords for their stream (that is what lets ordinary video players fetch
  it). They are long random values, but treat URLs containing them as private.

## Develop

No Jellyfin needed for most work:

```sh
tools/make-test-dvd.sh /tmp/test-dvd.iso        # needs ffmpeg, dvdauthor, genisoimage
dotnet run --project server/DvdMenus.DevServer -- --urls http://127.0.0.1:8097
# open http://127.0.0.1:8097/ and enter /tmp/test-dvd.iso

tools/e2e-test.py http://127.0.0.1:8097/DvdMenus /tmp/test-dvd.iso      # protocol test
tools/browser-test.py http://127.0.0.1:8097/DvdMenus /tmp/test-dvd.iso  # headless Chrome (needs playwright)

dotnet test server/DvdMenus.slnx                                         # unit tests
node tools/viewer-test.js <converted folder>                             # compressed playback (Chrome, Node 22)
node tools/jellyfin-versions-test.js <jellyfin url> <user> <password> <itemId> --pick compressed
```

The dev server opens any path it is given and has no sign-in, so run it only on a machine you trust.

Layout:

```
server/DvdMenus.Core              DVD engine, streaming, protocol endpoints. No Jellyfin dependency.
server/Jellyfin.Plugin.DvdMenus   The plugin: library items, sign-in, configuration, merging identical discs.
server/DvdMenus.Convert           dvdmenus-convert: analyse, rip, compress, verify, view.
server/DvdMenus.Convert.Tests     Unit tests (converter, virtual disc, IFO parsing, ...).
server/DvdMenus.DevServer         Stand-in host for development and tests.
native                            Builds libdvdnav/libdvdread for every platform the plugin ships.
clients/web                       Web player + Jellyfin web client integration (also the phone apps).
clients/androidtv                 Plan for the Android TV fork.
docs                              Architecture, protocol, roadmap.
tools                             Test disc, tests, packaging, release manifest.
docker, compose.yaml, install.sh  Ready-to-run Jellyfin with everything included.
```

## AI usage

This project was built with [Claude Code](https://claude.com/claude-code), Anthropic's AI coding
agent.

- **All code, tests, build scripts and documentation were written by the AI.** The author wrote
  no code.
- **The author directed the work**: chose the features and the order they were built in, made the
  design calls, and set the constraints.
- **The author tested on real hardware** (discs, a phone, a Jellyfin server) and reported what
  was wrong; the AI diagnosed and fixed it, and added automated tests (unit tests, headless
  browser tests) to check its own changes.
- Larger features were split between several AI agents working in parallel on separate branches,
  with one agent coordinating and merging their work.

## Licence

GPL-3.0, see [LICENSE](LICENSE). Bundles [hls.js](https://github.com/video-dev/hls.js) (Apache-2.0)
in `clients/web/vendor`.
