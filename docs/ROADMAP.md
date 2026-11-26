# Roadmap

Ordered so that each step is useful by itself and nothing has to be redone for the next one.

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

- [ ] Try the official Android and iOS apps on real devices; fix what touch and small screens need.
- [ ] Try a range of commercial discs; collect and fix the oddities (multi-angle, seamless
      branching, discs that rely on player region or parental settings).
- [ ] Settings page in the Jellyfin dashboard (languages, session limit, ffmpeg).
- [ ] Publish a plugin repository manifest so the plugin installs from the Jellyfin catalogue UI.
- [ ] CI builds for the plugin zip.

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

## Later, maybe

- Bundle libdvdnav for common platforms so nothing has to be installed on the server.
- Lower latency transport (WebRTC or low-latency HLS) if one second after a button press feels slow.
- Blu-ray menus. Different engine (libbluray, HDMV; BD-J needs a Java runtime), same protocol idea.
