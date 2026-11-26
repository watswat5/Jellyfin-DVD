# Roadmap

Ordered so that each step is useful by itself and nothing has to be redone for the next one.

## 0.1: server and web client (done)

- DVD engine on the server, HLS output, protocol version 1.
- Web player with keyboard, mouse and touch input.
- Disc button on item pages in the Jellyfin web client.
- Test disc generator, protocol test, browser tests, dev server.

## 0.2: make it comfortable

- [ ] Try the official Android and iOS apps on real devices; fix what touch and small screens need.
- [ ] Try a range of commercial discs; collect and fix the oddities (multi-angle, seamless
      branching, discs that rely on player region or parental settings).
- [ ] Settings page in the Jellyfin dashboard (languages, session limit, ffmpeg).
- [ ] Report playback to Jellyfin: resume point, watched state, active-streams entry.
- [ ] Publish a plugin repository manifest so the plugin installs from the Jellyfin catalogue UI.
- [ ] CI builds for the plugin zip.

## 0.3: the original look

- [ ] Decode the disc's subpictures on the server and send the real highlight artwork as an
      overlay image per button state (`overlayPath` in the state, optional for clients).
      Highlights stay instant because the client still does the compositing.
- [ ] Subtitles in the feature, burned in from the same decoder, plus `audio` and `subtitle`
      inputs for switching tracks without going through the disc's menu.
- [ ] Use Jellyfin's hardware-acceleration settings for encoding.

## 0.4: Android TV

- [ ] Fork `jellyfin-androidtv` and add DVD mode ([plan](../clients/androidtv/README.md)).
- [ ] Sideloadable debug builds from CI.
- [ ] Offer the protocol to other native clients (Swiftfin, Findroid, Kodi add-on).

## Later, maybe

- Bundle libdvdnav for common platforms so nothing has to be installed on the server.
- Lower latency transport (WebRTC or low-latency HLS) if one second after a button press feels slow.
- Blu-ray menus. Different engine (libbluray, HDMV; BD-J needs a Java runtime), same protocol idea.
