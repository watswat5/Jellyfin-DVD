# Roadmap

Ordered so that each step is useful by itself and nothing has to be redone for the next one.
The milestone numbers below are stages of work, not releases: the first published release,
0.1.0, contains everything marked done.

## 0.1: server and web client (done)

- DVD engine on the server, HLS output, protocol version 1.
- Web player with keyboard, mouse and touch input.
- Disc button on item pages in the Jellyfin web client.
- Test disc generator, protocol test, browser tests, dev server.

## 0.2: subtitles and Docker (done)

- Subtitles burned in from the disc's subpictures, following the disc's menu or the CC button.
- One Docker image with everything included, and `install.sh`.

## 0.3: the player's controls (done)

- Chapter list, audio and subtitle lists, seek bar with chapter marks and an exact clock, seeking
  by time, and the keyboard shortcuts of Jellyfin's web player.

## Next: Jellyfin's own player drives the disc

Step 3 of [CONTROLS-PLAN.md](CONTROLS-PLAN.md): register as a player inside Jellyfin's web
client, which brings its on-screen controls, resume and watched state, and remote control.

## 0.4: make it comfortable

- [x] Official Android app on a real device (works).
- [ ] Official iOS app on a real device.
- [ ] Try a range of commercial discs; collect and fix the oddities (multi-angle, seamless
      branching, discs that rely on player region or parental settings).
- [ ] Settings page in the Jellyfin dashboard (languages, session limit, ffmpeg).
- [x] Bundle libdvdnav for Linux (x64, arm64), Windows (x64) and macOS (arm64, x64).
- [x] Publish a plugin repository manifest so the plugin installs from the Jellyfin catalogue UI
      (a `v*` tag builds, releases and updates `manifest.json`).
- [x] CI builds for the plugin zip (`.github/workflows/build.yml`).

## 0.5: the original look

- [ ] Send the disc's real highlight artwork as an overlay image per button state
      (`overlayPath` in the state, optional for clients). The menu's subpicture is already in
      the picture; what is missing is recolouring the selected button the way the disc asks.
      Highlights stay instant because the client still does the compositing.
- [ ] Use Jellyfin's hardware-acceleration settings for encoding.
- [ ] 5.1 audio passthrough or multichannel AAC.

## 0.6: Android TV

- [ ] Fork `jellyfin-androidtv` and add DVD mode ([plan](../clients/androidtv/README.md)).
- [ ] Sideloadable debug builds from CI.
- [ ] Offer the protocol to other native clients (Swiftfin, Findroid, Kodi add-on).

## Compact discs that keep their menus

- [x] `dvdmenus-convert`: analyse, rip, compress (AV1 or H.264), verify, and a test viewer
      ([plan](CONVERT-PLAN.md), [design](CONVERT-DESIGN.md)).
- [x] The plugin plays compressed folders with their menus.
- [x] An original and its compressed copy are one title with a version picker; the item page says
      which copy plays and lists the disc's tracks.
- [x] Compress an ISO from its item page (administrators), optionally deleting the ISO once the
      copy has been checked; progress on the page, one disc at a time, resumable.
- [ ] A DVD ripping page: insert a physical disc and choose Original (an exact ISO) or Compressed
      (AV1 or H.264, original menus, correctly labelled tracks) ([plan](CONVERT-PLAN.md)).

## Later, maybe

- Lower latency transport (WebRTC or low-latency HLS) if one second after a button press feels slow.
- Blu-ray menus. Different engine (libbluray, HDMV; BD-J needs a Java runtime), same protocol idea.
