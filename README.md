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
| Official Android / iOS phone apps | same script (those apps show the web client) | should work, not yet tried on a device |
| Android TV | fork of the official app speaking the same protocol | [planned](clients/androidtv/README.md) |

More detail: [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md). Plans: [docs/ROADMAP.md](docs/ROADMAP.md).

## Requirements

- Jellyfin **12.4** or newer (the plugin targets .NET 10).
- **libdvdnav** installed where the server runs. Debian/Ubuntu: `apt install libdvdnav4`.
  In Docker this has to go into the container, for example with a small image of your own
  (not tried yet):

  ```dockerfile
  FROM jellyfin/jellyfin:latest
  RUN apt-get update && apt-get install -y --no-install-recommends libdvdnav4 && rm -rf /var/lib/apt/lists/*
  ```

- Images that are still CSS-encrypted also need libdvdcss, which this project does not ship; its
  legal status depends on where you live. Backups that were decrypted when they were made need nothing.

## Install

1. Build and package: `tools/package-plugin.sh` (needs the .NET 10 SDK). It writes `dist/jellyfin-dvd-menus_<version>.zip`.
2. Unzip into `<jellyfin data folder>/plugins/DvdMenus_<version>/` and restart Jellyfin.
3. Add the script to the web client, one of:
   - Install the [JavaScript Injector](https://github.com/n00bcodr/Jellyfin-JavaScript-Injector)
     plugin. DVD Menus registers itself with it at startup; nothing else to do.
   - Or add this line by hand through any other way you have of adding a script to the web client:

     ```js
     (function(){var s=document.createElement('script');s.src=ApiClient.getUrl('DvdMenus/web/dvdmenus.js');document.head.appendChild(s);})();
     ```

4. Open a DVD item in your library and press the disc button next to Play.

Settings (menu and audio language, maximum simultaneous sessions, an alternative ffmpeg) live in
the plugin's XML configuration file for now; there is no settings page yet.

### Controls

| | Keyboard / remote | Touch / mouse |
| --- | --- | --- |
| Move in menus | arrow keys | point at a button |
| Select | Enter | tap or click the button |
| Disc menu / top menu | `M` / `T` | buttons in the top bar |
| Chapters | Page Up / Page Down | buttons in the top bar |
| Pause | Space | button in the top bar |
| Go up a level | Backspace | |
| Close | Esc | ✕ |

## What works today

Checked automatically, against a test disc built by `tools/make-test-dvd.sh`, on the dev server and
on a real Jellyfin 12.4 with the real web client in Chrome:

- First-play sequences, animated menus and menus that end in a still.
- Button navigation by keys, by pointing and by tapping; button commands (the test disc uses a
  register to carry "start at chapter 2" from the menu into the title).
- Titles in 4:3 and 16:9, with the stream switching size between menu and feature.
- Chapter skip, seeking, pause, the Menu key, and discs returning to their menu at the end of a title.
- Reacting quickly: after a button press the player skips what it had buffered and shows the new
  content in about a second.
- Only signed-in users who can see an item can start it; idle sessions are closed and cleaned up.

## Known limits

- **Highlights are drawn by the client** as a box around the selected button, not with the disc's
  own highlight artwork. Menus are fully usable but not pixel-identical yet.
- **No subtitles** in the feature, and no audio/subtitle switching outside the disc's own menus.
- **Nothing is reported back to Jellyfin**: no resume point, no "watched" tick, no entry in the
  dashboard's active streams.
- Video is always re-encoded on the CPU (H.264/AAC). DVD resolution makes that cheap, but it
  ignores Jellyfin's hardware-acceleration settings.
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
```

## Licence

GPL-3.0, see [LICENSE](LICENSE). Bundles [hls.js](https://github.com/video-dev/hls.js) (Apache-2.0)
in `clients/web/vendor`.
