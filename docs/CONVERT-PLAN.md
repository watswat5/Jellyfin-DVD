# Plan: compact discs that keep their menus

Status: **a plan; nothing is built yet.** The code-level design, starting as a standalone program
with a test viewer, is in [CONVERT-DESIGN.md](CONVERT-DESIGN.md).

## Goal

A DVD backup is 4–8 GB of MPEG-2. Convert it once into a folder about a fifth of that size that
still plays with the disc's own menus, intros, scene selection and extras, exactly as the ISO
does now. No manual work: no naming titles, no relabelling audio or subtitle tracks, no deciding
which file is which extra. The disc already knows all of that.

The usual rip-and-convert flow (MakeMKV, HandBrake) throws the menus away, so you end up with
files named "title 07" and have to name, sort and label them by hand. This plan keeps the menus
as they are and replaces only the video behind them.

The end goal is a **DVD ripping page in Jellyfin's dashboard**. Put a physical disc in a drive on
the server, choose **Compressed** or **Original**, press Start, and the disc is read, its menus
kept, its video compressed (or the disc kept as an exact ISO), and the result appears in the
library playing like the original disc. Converting existing ISOs is the
same pipeline without the drive. See [Ripping from a physical disc](#ripping-from-a-physical-disc).

## Idea

A disc has two parts of very different size:

| Part | Size | What happens to it |
| --- | --- | --- |
| Navigation (`.IFO` files) and menu video (`VIDEO_TS.VOB`, `VTS_xx_0.VOB`) | usually 10–100 MB | Kept byte for byte. The engine plays menus as it does today. |
| Title video (`VTS_xx_1.VOB` and up): the film and the extras | almost everything | Encoded once into normal video files (AV1 or H.264) with correct tracks and chapters. |

Re-encoding the VOBs in place, as DVD Shrink did, would mean rewriting every sector address the
navigation points to, and it would have to stay MPEG-2 to remain a valid disc. Splitting the disc
avoids both problems.

To keep the disc's logic exact (what plays after what, what the menu does when a title ends),
the converted folder also keeps the disc's **navigation packets**: the 2 KB block at the start of
every half second of video, which says where the next one is and what the buttons do. That is
about 0.5% of the title video (around 25 MB for a 96-minute film). With them, libdvdnav can run
through a title exactly as on the real disc while the client plays the compact file instead.

## The converted folder

```
Girl Happy (1965)/
  VIDEO_TS/                 the original IFOs and menu VOBs, unchanged
  dvdmenus/
    index.json              disc layout: sectors, cells, titles, which file and time each maps to
    nav.bin                 every navigation packet of the title video, with its sector number
    title-01.mkv            one file per programme chain (title), see "Encoding"
    title-02.mkv
    ...
```

- Jellyfin already treats a folder with `VIDEO_TS` as one DVD item, so the library shows one
  film, not a dozen files. (To check: that it does not also list the `.mkv` files inside.)
- The plugin recognises `dvdmenus/index.json` and plays the folder in "converted" mode.
- `index.json` records the source disc (volume ID and a hash of the IFOs), the converter version
  and the encode settings, so a folder can be checked or re-encoded later.

### Virtual disc

libdvdnav can read a disc through callbacks (`dvdnav_open_stream`; to confirm in 7.0.0). The
plugin gives it a virtual disc assembled on the fly:

- IFO and menu sectors come from the real files in `VIDEO_TS/`;
- navigation packets come from `nav.bin`;
- every other title sector is synthesised as a padding pack.

To libdvdnav this is the original disc, so cell commands, post-commands, chapter jumps, still
frames, seamless branching and parental paths all behave exactly as before. The only difference
is that in a title the session does not encode what it reads. It follows the client's position
in the compact file instead (next section).

## Playback

In a menu nothing changes: live encoding to HLS as today.

When the disc enters a title that has a converted file:

1. The state gains a `media` field: the file's URL, the start time in it, and the mapping from
   file time to title time. The menu stream pauses.
2. The client switches its player to the file. Using the file directly brings Jellyfin's direct
   play, its transcoding for clients that cannot decode the codec, and its subtitle handling.
3. The client sends its position every second or so (a new `position` input). The session keeps
   the VM at the matching navigation packet with `dvdnav_time_search` or by reading forward, so
   chapter numbers, the time display and cell commands stay right.
4. Seeking, chapters, audio and subtitle choices work on the file directly. The session moves the
   VM along so it stays in step.
5. At the end of the file the client sends `ended`. The session lets the VM finish the title.
   Usually that means post-commands send it back to a menu, which arrives on the menu stream as a
   normal state change, and the client switches back.

Because the client switches between two sources instead of splicing one stream, the codec of the
converted files does not matter to the protocol. That is what makes AV1 possible: a live H.264
menu stream and an AV1 film cannot share one HLS stream.

Clients that do not speak `media` (older versions of ours) can be served by remuxing the file into
the live stream when it is H.264, or by refusing converted mode for them. To decide during step 4.

## Encoding

Defaults, all settings exposed:

| | Default | Notes |
| --- | --- | --- |
| Video codec | **AV1 10-bit** (SVT-AV1) | About 40–55% smaller than H.264 at the same quality on DVD material. **H.264** (x264, 8-bit) as the compatibility choice for old TV sticks and iPhones before the 15 Pro. |
| Film grain | AV1 film grain synthesis, strength chosen per disc | Grain is the most expensive thing to keep; synthesis keeps the look of older films for a fraction of the bits. |
| Frame rate | Inverse telecine back to 23.976 fps (`fieldmatch`, `decimate`) for film; `bwdif` deinterlacing for real video content | Detected per title with `idet`. Mixed titles are a known hard case. |
| Resolution | Unchanged (720×480 or 720×576), with the disc's aspect ratio flags | Upscaling only adds bytes. |
| Audio | Copied as it is (AC-3, DTS); LPCM becomes FLAC | Audio is about 3% of a disc; copying keeps receiver passthrough. |
| Subtitles | DVD bitmap subtitles copied, with the disc's palette and the forced flag | No OCR, so nothing to proofread. |
| Chapters | From the IFO | |

### Tracks labelled from the disc

- Audio language, format and channel count come from the IFO's stream attributes.
- The disc's "code extension" marks commentaries and audio description, so they get names like
  "English – Commentary" instead of "Track 3".
- Subpicture streams are named by language, and as "Forced" or "Closed captions" where the disc
  says so.
- Default tracks follow the plugin's language settings, as menus do today.

### Which titles get converted

- Every programme chain that holds title video, once each.
- Titles with buttons during playback (trivia tracks, games, "follow the white rabbit") are
  detected from the navigation packets and **kept as original MPEG-2**. Those sectors are then
  stored for real rather than as padding, and the session streams them as it does today.
- Seamless branching (a theatrical and an extended cut sharing most scenes): first version, one
  file per cut, with the shared scenes stored twice. Later: encode each unique cell once and
  describe a cut as a list of ranges.
- Multi-angle scenes: the default angle at first; all angles later.

## Ripping from a physical disc

The ripping page uses the same converter. Only the source is a drive instead of an ISO.

### What the user sees

A "DVD ripping" page in the dashboard, added by the plugin:

1. **Drives**: every optical drive the server can see, with what is in it. Inserting a disc
   shows its name, read from the disc's volume label and matched against Jellyfin's metadata
   providers, for example "Girl Happy (1965)". The guess is editable before starting.
2. **Start**: choose the library folder and the format, then go. One button. Nothing to pick per
   title or per track. The format is one of:
   - **Compressed** (default): the converted folder described in this plan, about a fifth of
     the disc's size. The encode settings default to the plugin settings and can be changed per
     disc.
   - **Original**: an exact `.iso` of the disc, full size, with no compression and no quality
     loss. It plays with menus as ISOs do today, and can be converted later from the library
     without the disc.

   The plugin settings choose which format is preselected.
3. **Progress**: two bars, reading the disc and compressing, plus an estimate of the time left
   and of the final size. The disc ejects when reading is done, so the next disc can go in while
   the previous one is still compressing.
4. **Queue and history**: discs waiting to compress, finished ones with their saving ("4.4 GB →
   0.7 GB"), and any problems found (unreadable sectors, titles kept as MPEG-2).
5. When a disc finishes, it is checked, placed in the library and scanned, and shows up with its
   art and the disc button like any other.

### How it runs

Reading and compressing happen at the same time, but they are decoupled:

- **Reading** copies the disc sector by sector into a temporary image on the server's disk at
  full drive speed (roughly 10–20 minutes for a dual-layer disc). The menus, the IFOs and
  `nav.bin` are ready as soon as reading finishes.
- **Compressing** starts on each title as soon as its sectors have been read, and trails the
  reader. AV1 is slower than the drive, so compression usually finishes later. The drive is free
  again by then.
- The temporary image is what makes a run resumable after a crash or restart, and what allows a
  re-encode with other settings without the disc. It is deleted after the final check, unless the
  user chose to keep ISOs.
- With **Original**, there is no compression stage. The image itself is checked and moved into
  the library as `<name>.iso`, and the disc is done as soon as reading is. The image is complete,
  not just the sectors the navigation reaches, so it is a faithful copy. Decoy sectors that
  cannot be read are recorded and padded with zeros.

Reading through libdvdnav's view of the disc, not just in sector order, has a useful side effect:

- Many commercial discs have copy protection (ARccOS, RipGuard) that hides decoy titles and
  deliberately unreadable sectors outside the real navigation. The converter only needs the
  sectors the navigation can reach, so it skips those traps.
- Sectors that are genuinely unreadable (scratches) are retried, then recorded and padded. The
  history lists them with the title and time they affect.

### Requirements and limits

- The drive must be attached to the Jellyfin server.
  - Docker: pass it in with `--device /dev/sr0`; the install script can offer this.
  - Windows: drive letters.
  - macOS: `/dev/disk` devices; the system's auto-mount has to be told to let go of the disc.
- **Commercial discs are CSS-encrypted.** Reading them needs **libdvdcss**, which this project does
  not ship. In the US, breaking CSS is restricted by the DMCA even for discs you own, and the rules
  elsewhere vary.
  - libdvdread already loads libdvdcss by itself when the server has it installed (as VLC and
    HandBrake do).
  - The ripping page says clearly when it is missing. It still works for unencrypted discs (home
    videos, many older and independent releases).
- One disc per drive at a time. Several drives can read in parallel. Compression runs one disc at
  a time by default, so the server stays usable.

## Steps

### 0. Measure first

Encode the same 5 minutes of Girl Happy with H.264, HEVC and AV1 at matched quality (a VMAF score
if the ffmpeg build has libvmaf, otherwise PSNR or SSIM plus side-by-side stills). Record the
sizes and encode speeds here. This sets the defaults and tells whether film grain synthesis is
worth its tuning.

### 1. Disc analysis

A `dvdmenus-convert analyse <disc>` command that prints, from the IFOs and a pass over the
navigation packets:

- titles, their programme chains and cells;
- streams with languages and code extensions;
- which titles are interactive;
- branching and angles;
- an estimate of the output size.

This step is also useful on its own as a debugging tool.

### 2. Converter

`dvdmenus-convert <disc> <output folder>` writes the layout above. It needs:

- `nav.bin` and `index.json` from a sector-by-sector pass;
- one ffmpeg job per title, fed by the existing pump (`DvdSession`'s block reader), with forced
  keyframes at chapter and cell starts so seeks and handovers are exact;
- the menus and IFOs copied unchanged;
- a final check that compares durations, chapter times and stream lists with the source.

It is a console project in `server/`, using `DvdMenus.Core` and Jellyfin's ffmpeg.

### 3. Virtual disc reader

Open a converted folder through `dvdnav_open_stream`, as described above.

Test: run the same scripted button presses against the ISO and against its converted folder,
record every VM event (domain, title, PGC, cell, highlight, still), and require them to match.
Start with Girl Happy, then the generated test disc from `tools/make-test-dvd.sh`.

### 4. Playback handoff

- Protocol: the `media` state field, plus `position` and `ended` inputs, added to protocol
  version 1. Clients that ignore them keep playing ISOs as before.
- Web client: switch between the menu stream and the file in `DvdMenuPlayer`, keeping the
  overlay, the controls and the keys working in both.
- Server: keep the VM in step with the client's position, and hand back to the menu at the end.

### 5. Inside Jellyfin

- A scheduled task, "Convert DVDs", run on chosen items or on the whole library, with progress,
  one disc at a time, at low process priority.
- Settings: codec, quality, film grain, which language tracks to keep, and what to do with the
  original (keep it, or delete it after the check passes; keep it by default).
- The converted folder replaces the ISO in the library without losing watched state. (To check
  how Jellyfin keeps an item's identity when its path changes.)

### 6. Ripping page

The dashboard page and the drive layer described in
[Ripping from a physical disc](#ripping-from-a-physical-disc):

- finding drives and detecting disc changes on Linux, Windows and macOS;
- the reader that copies to a temporary image, with retries;
- compression trailing the reader;
- the name guess from Jellyfin's metadata providers, the queue, and eject;
- the Compressed / Original choice. Original needs only the reader and the check, so it can ship
  before steps 2–5 and is a useful first version of the page.

Test with a USB drive passed into the Docker container.

### 7. Hard cases

Shared scenes stored once, all angles, mixed film and video titles, discs that use parental
levels, and PAL discs (25 fps, no telecine).

## Order and size

Steps 0 and 1 are small and answer the open questions. Step 2 gives a useful result on its own:
compact files with correct tracks, even before they play with menus. Steps 3 and 4 are the core
and the largest. Step 5 makes conversion usable for people who are not running commands.

Step 6, the ripping page, is the feature as the user sees it. Compressed rips need everything
before it. Original rips need only the page and the reader, so the page can arrive early with
Original only, and gain Compressed when steps 2–5 are done. Its own parts (drives, reading, the
page) are moderate. Overall it is somewhat more work than the
project so far.

## Open questions

- Does Jellyfin list `.mkv` files inside a `VIDEO_TS` folder as separate items? If so, the files
  move next to `VIDEO_TS` and get hidden another way.
- Confirm that libdvdnav 7.0.0's stream callbacks cover everything the VM reads, including
  `dvdnav_describe_title_chapters`, which reads the IFOs directly.
- How the client handles the switch on each platform: hls.js to the file and back in the web
  client and Android app; ExoPlayer later on Android TV.
- Whether to show the converted main feature as a normal, separately playable version of the
  item, so clients without the plugin still get the film with correct tracks.

## Legal

Converting an ISO needs the same thing playing does: a decrypted backup of a disc you own.

Ripping a physical commercial disc needs libdvdcss, which the user installs separately, as with
VLC or HandBrake. Breaking CSS is restricted by the DMCA in the US even for discs you own, and the
rules differ by country. This project does not ship libdvdcss or any decryption code, and the
ripping page says so plainly when libdvdcss is missing.
