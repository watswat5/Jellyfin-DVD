# Plan: Jellyfin's controls drive the disc

Status: **steps 1 and 2 are built and tested; steps 3 and 4 are still plans.**

## Goal

When a DVD plays with menus, the controls people already know from Jellyfin should work and mean
the DVD thing: the seek bar, chapter list and chapter buttons, the audio and subtitle pickers,
pause, the keyboard shortcuts, resume and "watched", and controlling playback from another
device. The disc's own menus stay available at any time.

Today the disc plays in a separate full-screen player. Since step 2 that player has the same
controls and keys as Jellyfin's (table below), but it is still our player: nothing is reported
back to Jellyfin, and Jellyfin's remote control does not reach it. That is step 3.

## What each Jellyfin control becomes

| Jellyfin control | DVD meaning | Server call | In our player |
| --- | --- | --- | --- |
| Play / pause | Pause the disc | `pause` / `play` | works |
| Seek bar, step back / forward | Jump within the current title, by time | `seek` with `timeMs` | works |
| Next / previous chapter | Next / previous programme | `next` / `prev` | works |
| Chapter list ("Scenes") | Play chapter N of the current title | `chapter` | works |
| Chapter marks on the seek bar | Chapter start times of the current title | `chapters` in the state | works |
| Subtitle picker | Choose a subpicture track or off | `subtitle` | works |
| Audio picker | Choose an audio track | `audio` | works |
| Time and duration display | Position and length of the current title | `ccTimeMs`, `durationMs` | works |
| Arrow keys / d-pad, OK, Back | In a menu: move, select, go up. In the film: Jellyfin's usual seek steps and volume | `up` `down` `left` `right` `ok` `back` | works |
| "Menu" (added to the player) | The remote's Menu and Top Menu keys | `menu` | works |
| Stop / closing the player | End the session | `DELETE` | works |
| Resume, watched tick, "now playing" | Position in the main title | Jellyfin's playback reporting | missing |
| Remote control from another device | The same commands, arriving through Jellyfin | via Jellyfin's player | missing |
| Playback speed, quality | Not offered; the stream is always normal speed, DVD quality | | hidden |

In a menu there is nothing to seek and no chapters, so those controls hide and the arrow keys
move the highlight instead. The state's `domain` already tells clients which mode they are in.

## Steps

### 1. Server: give clients what the controls need (done)

All additive to protocol version 1; clients that ignore the new fields keep working.

- State gains, while in a title:
  - `durationMs`: length of the current title;
  - `chapters`: `[{ "number": 1, "startMs": 0 }, ...]`;
  - `audioTracks`: `[{ "id": 1, "lang": "en", "format": "ac3", "channels": 6 }]` and `audio`: the current id.
- Inputs gain:
  - `seek` with `timeMs` (the existing `fraction` stays);
  - `chapter` with `number`;
  - `audio` with `stream`, an override that works like the subtitle one: applied by re-encoding
    from the current spot, and given up when the viewer uses the disc's own audio menu.
- libdvdnav has what this needs (checked in the 6.1.1 build the Docker image uses):
  `dvdnav_describe_title_chapters` for chapter times and title length, `dvdnav_part_play` for
  chapter jumps, `dvdnav_time_search` for seeking by time, `dvdnav_audio_stream_to_lang` and
  related calls for the audio list.
- Tests: extend `tools/e2e-test.py`. The test disc already has three chapters; it needs a second
  audio track with a different tone, so a test can tell which one is playing.

### 2. Our own player: parity with Jellyfin's player (done)

One addition came out of building it: the state's `ccTimeMs`, which lets a client show the exact
time on screen instead of estimating it from the server's reading position.

Small, self-contained, and it gives the Android TV client a complete reference.

- Seek bar with elapsed and total time and chapter marks, seeking by time.
- A chapter list and an audio picker next to the subtitle button.
- The same keyboard shortcuts as Jellyfin's web player while the film plays (space or K to pause,
  left and right to step, F for full screen, M to mute), with the arrows going to the disc while
  a menu is showing.
- Stay out of the way: controls fade as they do now and never cover menu buttons.

### 3. Become a player inside Jellyfin's web client

This is the step that makes Jellyfin's *own* controls drive the disc, instead of ours imitating
them.

Jellyfin's web client loads its players as plugins and has a built-in way in for outside ones
(seen in its plugin manager in 12.4; not a published API): a name listed under `plugins` in its
`config.json` that is also a function on `window` is called to obtain a player class, and that
class is given the client's playback manager, input manager and events. The Docker image already
patches the web client, so it can add that entry.

The DVD player then:

- says it can play an item when `GET Items/{id}` reports it playable and the viewer chose
  "play with menus";
- implements the player methods the playback manager calls: play, pause, unpause, stop, seek,
  current time, duration, volume, and setting the audio and subtitle track. Each one becomes the
  server call in the table above;
- shows the DVD button layer above the video whenever the state has buttons, and takes arrow, OK
  and Back input from Jellyfin's input manager while it does.

What comes with that, without more code on our side: Jellyfin's on-screen controls and chapter
buttons, its track menus, its keyboard and remote handling, playback reporting (resume point,
watched state, the dashboard's active streams) and remote control from other devices.

Things to settle while building it:

- **Whose timeline.** Jellyfin's resume point and its chapter buttons use the chapters it probed
  from the item, which describe the disc's main title. When the disc is playing that title, time
  seeking lines up. When it is playing something else (an extra, a trailer), progress should not be
  reported as progress through the film. Rule to start with: report position only while the
  disc is in the title Jellyfin considers the main one; otherwise report "paused at the last
  known position".
- **Resume.** "Resume" from Jellyfin should skip the menus and start the main title at the saved
  time; "Play with menus" should start the disc from the top as a player would.
- **Menus have no duration.** While `domain` is `menu` the player reports no seekable range, so
  Jellyfin hides its seek bar.
- **Fallback.** The stand-alone player stays as it is and is used when the web client was not
  patched (for example with the JavaScript Injector plugin instead of the Docker image).
- **Web client internals move.** The player interface is not a published API. Pin the Jellyfin
  version the Docker image builds on, and run the browser test against each new version before
  raising it.

### 4. Android TV

The fork maps the same table onto the Android TV app's player controls and remote keys; see
[clients/androidtv/README.md](../clients/androidtv/README.md). Steps 1 and 2 are what it builds on.
Reporting playback there uses the app's existing reporting code with the same timeline rule.

## Order and size

1. Server data and inputs: small, low risk, unblocks everything else.
2. Own player parity: small.
3. Jellyfin web player plugin: the largest piece and the one with unknowns; do a spike first that
   only plays the stream through Jellyfin's controls, before adding menus and reporting.
4. Android TV: after 1 and 2; independent of 3.
