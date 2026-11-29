# Jellyfin DVD Menus

Play DVD backups (`.iso` images and `VIDEO_TS` folders) from your Jellyfin library **with their original
menus**: intros, animated menus, scene selection, extras. Discs sit in the same library, next to
ordinary rips, and get one extra button on their item page.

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
3. Open a DVD item and press the disc button next to Play.

Without questions: `./install.sh --media /srv/media --port 8096`. Run it again after `git pull`
to update. Settings and the library database live in `./data` and are kept.

What the image contains ([docker/Dockerfile](docker/Dockerfile)):

- the official `jellyfin/jellyfin` image, unchanged apart from the additions below;
- libdvdnav, the DVD engine (from Debian; the plugin zip also carries its own copy);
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

## Encrypted discs

Images that are still CSS-encrypted need libdvdcss, which this project does not ship; its legal
status depends on where you live. Backups that were decrypted when they were made need nothing.

## Settings

Menu and audio language, maximum simultaneous sessions and an alternative ffmpeg live in the
plugin's XML configuration file for now; there is no settings page yet.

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

## Known limits

- **Highlights are drawn by the client** as a box around the selected button, not with the disc's
  own highlight artwork. Menus are fully usable but not pixel-identical yet.
- **Subtitles are part of the picture.** They cannot be restyled or moved. Switching subtitles
  or audio takes about a second.
- **Sound is stereo.** 5.1 tracks are mixed down for now.
- **Seeking is as fine as the disc's tables**, usually within half a second to a few seconds.
- **Nothing is reported back to Jellyfin**: no resume point, no "watched" tick, no entry in the
  dashboard's active streams.
- Video is always re-encoded on the CPU (H.264/AAC). DVD resolution makes that cheap, but it
  ignores Jellyfin's hardware-acceleration settings.
- The player is still a separate screen with its own controls; Jellyfin's own player does not
  drive the disc yet (step 3 of [the controls plan](docs/CONTROLS-PLAN.md)).
- Only tried with one synthetic disc so far. Commercial discs do stranger things; expect bugs,
  and please report them with the server log.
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
```

The dev server opens any path it is given and has no sign-in, so run it only on a machine you trust.

Layout:

```
server/DvdMenus.Core              DVD engine, streaming, protocol endpoints. No Jellyfin dependency.
server/Jellyfin.Plugin.DvdMenus   The plugin: library items, sign-in, configuration.
server/DvdMenus.DevServer         Stand-in host for development and tests.
clients/web                       Web player + Jellyfin web client integration (also the phone apps).
clients/androidtv                 Plan for the Android TV fork.
docs                              Architecture, protocol, roadmap.
tools                             Test disc, tests, packaging.
docker, compose.yaml, install.sh  Ready-to-run Jellyfin with everything included.
```

## Licence

GPL-3.0, see [LICENSE](LICENSE). Bundles [hls.js](https://github.com/video-dev/hls.js) (Apache-2.0)
in `clients/web/vendor`.
