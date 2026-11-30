# Design: the disc compressor (standalone program)

Status: **built** as described here, including playback in the plugin (see
[ARCHITECTURE.md](ARCHITECTURE.md), "Compressed discs") and compressing from the item page,
which runs `compress` inside the server through `Service/CompressionQueue`; the Jellyfin ripping
page is not built yet. This is the code-level companion to [CONVERT-PLAN.md](CONVERT-PLAN.md), which explains the
idea and the user-facing feature. Written before the code; where details differ, the code wins.

The compressor is a **standalone command-line program**. It produces the converted folder
(and can rip an exact ISO). Playback and the later ripping page reuse the classes marked
*(shared)* below, which live in `DvdMenus.Core` for that reason.

## Commands

```
dvdmenus-convert analyse  <source>                        what is on the disc, what would be done
dvdmenus-convert rip      <drive> <out.iso>               exact decrypted ISO ("Original")
dvdmenus-convert compress <source> <out folder> [options] the converted folder ("Compressed")
dvdmenus-convert verify   <out folder> [--source <src>]   check a converted folder
dvdmenus-convert view     <out folder> [--source <src>]   test viewer in the browser, with menus
```

- `<source>` is an ISO, a `VIDEO_TS` folder (or its parent) or a drive (`/dev/sr1`, `D:`).
  libdvdread opens all three the same way, and decrypts drives through libdvdcss when the system
  has it.
- `compress` options:
  - `--codec av1|h264` (default `av1`), `--crf <n>`, `--preset <n>`;
  - `--grain auto|off|<0-50>`;
  - `--languages en,fr` (keep only these audio and subtitle languages; default all);
  - `--jobs <n>` (titles encoded at once; default 1);
  - `--work <dir>` (temporary files; default next to the output);
  - `--keep-work`, `--dry-run` (print the ffmpeg commands only).
- Exit codes: 0 done, 1 bad arguments, 2 source unreadable, 3 encode failed, 4 verify failed.
- Every command takes `--json` and prints machine-readable progress and results, so the later
  Jellyfin page can drive the same program.

## Projects and folders

```
server/
  DvdMenus.Core/                      existing library (plugin + dev server)
    Native/
      LibDvdNav.cs                    existing
      LibDvdRead.cs                   NEW  file-level reading through libdvdread   (shared)
    Disc/                             NEW  namespace DvdMenus.Core.Disc             (shared)
      DvdSource.cs                    open a disc, read files and blocks
      Ifo/
        IfoReader.cs                  parse VIDEO_TS.IFO and VTS_xx_0.IFO from bytes
        IfoModel.cs                   VmgInfo, VtsInfo, Pgc, CellPlayback, ... (records)
        StreamAttributes.cs           audio / subpicture / video attributes
        LanguageCodes.cs              ISO 639-1 <-> 639-2/B, display names
      NavIndex.cs                     the nav.bin format: read, write, look up
      ConvertedDisc.cs                the index.json model: read, write, validate
      SectorMap.cs                    which ISO sectors belong to which file
      VirtualDisc.cs                  rebuilds the original image for libdvdnav from a converted folder
    Dvd/
      DvdVm.cs                        existing; gains OpenStream(VirtualDisc)
      ConvertedTitleFollower.cs       NEW  keeps the VM in step while a compressed file plays
    Streaming/
      FileHls.cs                      NEW  on-demand HLS (fMP4, stream copy) for a compressed title
    Protocol/
      Messages.cs                     existing; gains MediaHandoff and the position / ended inputs
  DvdMenus.Convert/                   NEW  console program "dvdmenus-convert"
    Program.cs                        argument parsing, command dispatch, exit codes
    Commands/
      AnalyseCommand.cs
      RipCommand.cs
      CompressCommand.cs
      VerifyCommand.cs
    Analysis/
      DiscAnalyzer.cs                 builds a CompressionPlan from the IFOs and a nav pass
      CompressionPlan.cs              records: what will be encoded, kept, skipped
      NavScanner.cs                   one pass over title video: NAV packs, buttons, PTS runs
      ContentTypeDetector.cs          film / video / soft telecine, per title, with ffmpeg idet
    Ripping/
      LibDvdCss.cs                    P/Invoke to the system's libdvdcss (optional)
      Iso9660Reader.cs                file extents from the disc's ISO 9660 directory
      DiscRipper.cs                   sector-by-sector decrypted copy with retries
    Encoding/
      EncoderSettings.cs              codec, CRF, preset, grain, languages
      TitleEncodeJob.cs               encodes one program chain into one .mkv
      PartEncoder.cs                  runs ffmpeg for one continuous run of cells
      VobFeeder.cs                    pushes a run's sectors into ffmpeg
      FfmpegCommandBuilder.cs         builds every ffmpeg argument list (pure, unit tested)
      TrackLabeler.cs                 language, title and disposition for each stream
      ChapterWriter.cs                FFMETADATA chapters from the program map
      SubtitlePalette.cs              IFO YCrCb palette -> RGB for the dvdsub decoder
      PartConcatenator.cs             joins parts into the title file (stream copy)
    Output/
      OutputWriter.cs                 copies menus/IFOs, writes nav.bin, filesystem.bin, index.json
      Verifier.cs                     checks a converted folder against its index (and source)
    Pipeline/
      JobRunner.cs                    runs title jobs with --jobs parallelism
      WorkState.cs                    state.json in the work folder: resume after a crash
      ProgressReporter.cs             console bars or --json lines
    Viewer/
      ViewCommand.cs                  starts the viewer host and opens the browser
      ViewerHost.cs                   ASP.NET Core host on 127.0.0.1, like DvdMenus.DevServer
      ViewerController.cs             the protocol (DvdMenusControllerBase) + title media + debug
      web/viewer.html, viewer.js      the test page: player, debug panel, compare with source
  DvdMenus.Convert.Tests/             NEW  xUnit tests
```

`DvdMenus.Convert.csproj`: `OutputType Exe`, `net10.0`, `AssemblyName dvdmenus-convert`, and a
project reference to `DvdMenus.Core`. It also includes the same `native/out/**` items as the
plugin, so `dotnet publish -r <rid>` ships libdvdnav next to it. It does not reference Jellyfin.
ffmpeg is found with `--ffmpeg <path>`, then `$DVDMENUS_FFMPEG`, then `/usr/lib/jellyfin-ffmpeg/ffmpeg`,
then `ffmpeg` on `PATH`. It needs libsvtav1 (and libx264 for `--codec h264`), which
jellyfin-ffmpeg has. The program checks for them with `ffmpeg -hide_banner -encoders` at startup.

## Core: reading the disc *(shared)*

### `Native/LibDvdRead.cs`

P/Invoke to libdvdread's file API, which the bundled libdvdnav exports (checked: `DVDOpen`,
`DVDOpen2`, `DVDOpenStream`, `DVDOpenFile`, `DVDReadBlocks`, `DVDReadBytes`, `DVDFileSize`,
`DVDFileStat`, `DVDDiscID`, `DVDCloseFile`, `DVDClose`). It uses the same `"dvdnav"` library name
and the same resolver as `LibDvdNav`, so it loads the bundled copy.

```csharp
internal static class LibDvdRead
{
    public const int DomainInfoFile = 0, DomainInfoBackup = 1, DomainMenuVobs = 2, DomainTitleVobs = 3;
    public static extern IntPtr DVDOpen(string path);                              // UTF-8
    public static extern void DVDClose(IntPtr dvd);
    public static extern IntPtr DVDOpenFile(IntPtr dvd, int titleNum, int domain);  // titleNum 0 = VMG
    public static extern void DVDCloseFile(IntPtr file);
    public static extern nint DVDReadBlocks(IntPtr file, int offset, nint count, byte[] buffer);
    public static extern nint DVDReadBytes(IntPtr file, byte[] buffer, nint size);
    public static extern nint DVDFileSize(IntPtr file);                            // in 2048-byte blocks
    public static extern int DVDDiscID(IntPtr dvd, byte[] id16);                   // MD5 of the IFOs
}
```

### `Disc/DvdSource.cs`

The safe wrapper, like `DvdVm` is for libdvdnav. One instance per open disc; not thread-safe, so
each encode job opens its own.

- `static DvdSource Open(string path)`: `DVDOpen`; throws `DiscOpenException` with a readable
  reason (not a DVD, encrypted without libdvdcss, unreadable).
- `byte[] DiscId`: `DVDDiscID`. It identifies the source in `index.json` and the work state.
- `byte[] ReadInfoFile(int vts)`: the whole IFO with `DVDOpenFile(DomainInfoFile)` and
  `DVDReadBytes`; falls back to the `.BUP` (`DomainInfoBackup`) when the IFO is unreadable.
- `TitleVobReader OpenTitleVobs(int vts)` and `MenuVobReader OpenMenuVobs(int vts)`: the VOB set of
  a title set as one sector-addressed file, which is exactly how the IFO's cell sectors count.
  - `int SizeBlocks`;
  - `int Read(int sector, int count, byte[] buffer)`: `DVDReadBlocks`, decrypted by libdvdread on
    drives.

Why not libdvdread's `ifoOpen`: it returns large C structs full of bitfields whose layout depends
on the compiler. As `NavPacket` already does for NAV packs, the IFOs are parsed from their raw
big-endian bytes in managed code.

### `Disc/Ifo/IfoReader.cs` and `IfoModel.cs`

`IfoReader.ReadVmg(byte[] ifo) -> VmgInfo` and `IfoReader.ReadVts(byte[] ifo) -> VtsInfo`. Pure
functions over bytes, so they are easy to unit test with fixture files.

Records (offsets from the DVD-Video IFO layout, as libdvdread's `ifo_types.h` documents them):

| Record | Fields | From |
| --- | --- | --- |
| `VmgInfo` | `TitleSets` count, `Titles: TitleEntry[]` | VMGI_MAT, TT_SRPT |
| `TitleEntry` | `Number`, `Vts`, `VtsTitle`, `Chapters`, `Angles` | TT_SRPT |
| `VtsInfo` | `Video`, `Audio[8]`, `Subpictures[32]`, `TitlePgcs: Pgc[]`, `PartOfTitle: Ptt[][]`, `Cells: CellAddress[]`, `Vobus: int[]` | VTSI_MAT, VTS_PGCIT, VTS_PTT_SRPT, VTS_C_ADT, VTS_VOBU_ADMAP |
| `Pgc` | `Number`, `Programs: int[]` (first cell of each), `Cells: CellPlayback[]`, `CellPositions`, `Palette: uint[16]`, `AudioControl[8]`, `SubpictureControl[32]`, `PlaybackTime`, `NextPgc`, `HasPostCommands` | PGC |
| `CellPlayback` | `FirstSector`, `LastVobuStart`, `LastSector`, `PlaybackTime`, `BlockMode` (angle / normal), `SeamlessPlay`, `StillTime` | C_PBIT |
| `CellAddress` | `VobId`, `CellId`, `StartSector`, `LastSector` | C_ADT |
| `VideoAttributes` | `Standard` (NTSC/PAL), `Aspect` (4:3/16:9), `Width`, `Height`, `LetterboxFlags` | |
| `AudioAttributes` | `Format` (AC-3, MPEG, LPCM, DTS), `Language` (2 letters or null), `CodeExtension`, `Channels`, `SampleRate` | |
| `SubpictureAttributes` | `Language`, `CodeExtension` | |

`PlaybackTime` is BCD with a frame-rate flag. `IfoReader.DecodeTime(uint) -> TimeSpan` handles
both 25 and 29.97 fps. `AudioControl`/`SubpictureControl` say which physical stream (`0x80+n`,
`0x20+n`) a logical track uses in this PGC. Those IDs are what ffmpeg sees.

### `Disc/Ifo/StreamAttributes.cs` and `LanguageCodes.cs`

- `AudioAttributes.Describe() -> string`: "English – Commentary (AC-3 2.0)". Code extensions:
  1 normal, 2 visually impaired, 3 director's comments, 4 alternate director's comments.
- `SubpictureAttributes.Describe()`: extensions: 1 normal, 2 large, 3 children, 5 closed
  captions, 6 large CC, 7 children's CC, 9 forced, 13 director's comments, and so on.
- `LanguageCodes.ToIso6392(string twoLetter) -> string`: "en" → "eng" (Matroska wants 639-2/B;
  "de" → "ger", not "deu"). Unknown or blank codes → "und".

### `Disc/NavIndex.cs`

The `nav.bin` format: every NAV pack (one 2048-byte sector holding PCI and DSI) of the title
video, so libdvdnav can run through titles without the video.

```
magic "DVDMNAV1" | uint32 vtsCount | per VTS: uint32 vts, uint32 packCount,
                                       packCount x { uint32 sector (relative to the title VOB set), byte[2048] }
```

- `NavIndex.Builder.Add(int vts, int sector, ReadOnlySpan<byte> pack)`; `void Write(Stream)`.
- `static NavIndex Read(Stream)`; `bool TryGet(int vts, int sector, Span<byte> dest)` (binary
  search). Sorted by sector so lookups are O(log n) and the file streams in order.

### `Disc/SectorMap.cs`

Where every sector of the original image lives, so a later `VirtualDisc` can rebuild an image
libdvdread accepts.

- `record FileExtent(string Name, int FirstSector, int Blocks)`;
- `SectorMap.FromIso9660(...)` (written by the ripper or from an ISO source);
- `SectorMap.Lookup(int lba) -> (FileExtent? file, int offset)`.

Sectors that belong to no file (volume descriptors, UDF structures, directories) are saved
verbatim in `filesystem.bin`. They are a few hundred KB.

### `Disc/ConvertedDisc.cs`

The `index.json` model (`System.Text.Json` source-generated context, like `Protocol/Messages.cs`):

```jsonc
{
  "format": 1,
  "source": { "discId": "<hex>", "volumeId": "THE_WHITEST_KIDS_U_KNOW_S1D1", "sectors": 3295808 },
  "converter": { "version": "0.1.0", "ffmpeg": "7.1.2-Jellyfin", "settings": { "codec": "av1", "crf": 30, ... } },
  "files":  [ { "name": "VTS_01_1.VOB", "firstSector": 1185, "blocks": 524202, "stored": "nav" },
              { "name": "VTS_01_0.VOB", "firstSector": 426, "blocks": 759, "stored": "file" } ],
  "titles": [ {
      "vts": 1, "pgc": 1, "file": "vts01-pgc01.mkv", "mode": "compressed",       // or "original"
      "content": "film",
      "cells": [ { "cell": 1, "vobId": 1, "cellId": 1, "firstSector": 0, "lastSector": 40211,
                   "fileStartMs": 0, "fileEndMs": 671271,
                   "vobus": [[0, 0], [212, 501], ...] } ],                         // [sector, ms into the file]
      "chapters": [0, 312012, ...],
      "audio": [ { "id": "0x80", "lang": "eng", "title": "English (AC-3 2.0)", "default": true } ],
      "subtitles": [ { "id": "0x20", "lang": "eng", "title": "English", "forced": false } ]
  } ]
}
```

- `stored` per file: `file` (copied under `VIDEO_TS/`), `nav` (title video: only NAV packs, in
  `nav.bin`), or `original` (kept whole because it is interactive; see `NavScanner`).
- `vobus` is the sector → time map the player will use to keep the VM in step. It is stored as
  pairs to stay compact (about 12 000 pairs for a 96-minute film).
- `ConvertedDisc.Validate()` checks internal consistency: cells in order, every compressed title
  has a file, and times only increase.

## Analysis

### `Analysis/DiscAnalyzer.cs`

`CompressionPlan Analyse(DvdSource src, EncoderSettings settings, IProgress<double> progress)`:

1. Parse the VMG and every VTS IFO (`IfoReader`).
2. **Choose the units to encode.** A unit is a title PGC, which plays a sequence of cells.
   - Collect every PGC in every VTS's PGCIT that has cells. That covers the titles in TT_SRPT
     plus PGCs reached only by commands.
   - **Deduplicate**: two PGCs with the same cell list (same `VobId`/`CellId` sequence) share one
     file.
   - **Angle blocks** (`BlockMode` first/middle/last): take the first angle's cells for now, and
     record the others as skipped.
   - Cells with `StillTime > 0` and no audio stay in the unit. ffmpeg encodes the still as one
     frame held for its duration.
3. Run `NavScanner` over each unit's sectors (step 4 needs its result).
4. Mark units `original` if `NavScanner` found buttons in title video (`Interactive`).
5. Run `ContentTypeDetector` on each remaining unit.
6. Apply `--languages` to the audio and subpicture lists, and estimate output sizes (bits/s per
   codec and CRF from the measurements in CONVERT-PLAN step 0, times duration).

### `Analysis/CompressionPlan.cs`

```csharp
public sealed record CompressionPlan(byte[] DiscId, string VolumeId, IReadOnlyList<PlannedTitle> Titles,
                                     IReadOnlyList<SkippedPart> Skipped, long EstimatedBytes);
public sealed record PlannedTitle(int Vts, int Pgc, string FileName, TitleMode Mode, ContentType Content,
                                  IReadOnlyList<CellRun> Runs, IReadOnlyList<long> ChapterStartsMs,
                                  IReadOnlyList<PlannedTrack> Audio, IReadOnlyList<PlannedTrack> Subtitles,
                                  VideoAttributes Video, uint[] Palette);
public sealed record CellRun(IReadOnlyList<CellPlayback> Cells);   // cells whose timestamps continue
```

`analyse` prints this plan as a table (title, length, chapters, tracks, mode, content type,
estimated size).

### `Analysis/NavScanner.cs`

One sequential pass over each title VOB set, reading every sector (`DvdSource.OpenTitleVobs`,
256-block reads). It uses `PsBlock.Classify` to find NAV packs and `NavPacket.TryParse` to read
them. Output per VTS:

- the NAV packs for `NavIndex` (copied out as it goes, so the converter never reads the VOBs twice
  for this);
- `Interactive`: true if any NAV pack in title video has `HighlightStatus != 0` and buttons;
- **runs**: splits each unit's cells where the VOBU PTM jumps between one VOBU's end and the next
  one's start by more than `DvdSession.MaxPtmGap` (9000 ticks, 0.1 s). This is the same rule the
  live player uses. Each `CellRun` then has continuous timestamps, which ffmpeg needs, and runs
  become separate parts (see `PartEncoder`);
- `VobuTimes`: per VOBU, `(sector, VobuStartPtm, VobuEndPtm)`. `index.json`'s `vobus` map comes
  from these after encoding.

A full read of a 7 GB ISO takes about a minute from SSD. From a drive it overlaps with ripping.

### `Analysis/ContentTypeDetector.cs`

`ContentType Detect(DvdSource src, PlannedTitle t)`, where the result is `Film` (hard telecine),
`SoftTelecine`, `Progressive`, `Interlaced` or `Mixed`.

- Samples three 20-second spans (at 10%, 50% and 85% of the title), feeds each through
  `VobFeeder`, and runs
  `ffmpeg -f mpeg -i pipe:0 -map 0:v:0 -vf idet,showinfo -f null -`.
- Parses idet's summary and the per-frame `repeat_pict` from showinfo:
  - mostly repeat flags and progressive frames → `SoftTelecine` (no filter, output at 24000/1001);
  - TFF/BFF with the 3:2 pattern → `Film` (`fieldmatch`, then `decimate`);
  - steadily interlaced → `Interlaced` (`bwdif`);
  - otherwise `Mixed`, which falls back to `Interlaced`, the safe choice. That is logged as a
    hard case.
- The thresholds are constants in this class, tuned on the test discs.

## Ripping (Original)

### `Ripping/LibDvdCss.cs`

P/Invoke to the system's `libdvdcss` (`libdvdcss.so.2`, `libdvdcss.2.dylib`, `libdvdcss-2.dll`),
loaded with `NativeLibrary.TryLoad`. It is never bundled. If it is missing, `rip` still works for
unencrypted discs and says so for encrypted ones.

`dvdcss_open`, `dvdcss_close`, `dvdcss_seek(h, block, flags)`, `dvdcss_read(h, buf, blocks, flags)`,
`dvdcss_error`, `dvdcss_is_scrambled`; flags `SeekKey = 2`, `ReadDecrypt = 1`.

### `Ripping/Iso9660Reader.cs`

`IReadOnlyList<FileExtent> ReadVideoTs(Func<int, byte[]> readSector)`: primary volume descriptor
at sector 16, root directory, `VIDEO_TS` directory, and each file's extent and size. That is what
`isoinfo -l` printed for the Whitest Kids disc. Discs whose ISO 9660 bridge is broken on purpose
are a known hard case. The fallback is reading UDF (to add when a disc needs it).

### `Ripping/DiscRipper.cs`

`RipResult Rip(string device, string outputIso, IProgress<RipProgress> progress, CancellationToken ct)`,
the C# version of the script used for the Whitest Kids rip:

- Reads the volume size from the PVD, then reads every sector in 512-sector chunks. Chunks are
  split at VOB file boundaries.
- At the first sector of each VOB file: `dvdcss_seek(start, SeekKey)` to get that file's title
  key. Reads inside VOBs use `ReadDecrypt`; others use no flags.
- A short read is retried sector by sector, 4 times with backoff. Sectors that still fail are
  written as zeros and listed in `RipResult.BadSectors` with the file and offset they hit.
- Writes `<out>.part` and renames when done. **Resume**: if `<out>.part` exists and `--resume` is
  given, it starts at the `.part`'s length.
- `RipProgress(long sectorsDone, long total, double mbPerSecond, int badSectors)`.

## Encoding (Compressed)

### `Encoding/EncoderSettings.cs`

```csharp
public sealed record EncoderSettings(Codec Codec = Codec.Av1, int Crf = 30, int Preset = 5,
                                     GrainSetting Grain = GrainSetting.Auto, IReadOnlySet<string>? Languages = null,
                                     int Jobs = 1, string FfmpegPath = "ffmpeg");
```

The defaults are placeholders until step 0's measurements. For H.264 they become CRF 19 and
preset `slow`.

### `Encoding/TitleEncodeJob.cs`

`Task<EncodedTitle> RunAsync(PlannedTitle t, CancellationToken ct)`:

1. For each `CellRun`, `PartEncoder.EncodeAsync` → `work/<title>/part-NN.mkv`. Parts already
   recorded as finished in `WorkState` (same settings, file present and checked) are skipped.
2. `ChapterWriter.Write(t, parts)` → `work/<title>/chapters.ffmeta`.
3. `PartConcatenator.Join(parts, chapters, labels)` → `<out>/dvdmenus/<file>.mkv`.
4. Reads the actual start time of every part from the result with
   `ffprobe -show_entries format=start_time`, and turns `NavScanner.VobuTimes` into the
   `cells[].vobus` and `fileStartMs` / `fileEndMs` for `index.json`.

### `Encoding/VobFeeder.cs`

`Task FeedAsync(TitleVobReader vobs, CellRun run, Stream ffmpegStdin, CancellationToken ct)`:

- Reads each cell from `FirstSector` to `LastSector` in 256-block chunks and writes the whole
  packs (video, audio, subpicture, NAV) to ffmpeg's stdin as an MPEG program stream. Writing goes
  through the existing `Streaming/PipeWriter`, so a slow encoder never blocks the reader thread
  on a full pipe.
- Applies the same "drop until the first sequence header" rule as `DvdSession.Feed`, so the
  first frame decodes.
- No pacing: the encoder runs as fast as it can.

### `Encoding/PartEncoder.cs`

`Task<PartResult> EncodeAsync(PlannedTitle t, CellRun run, string output, CancellationToken ct)`:
starts ffmpeg with `FfmpegCommandBuilder.Part(...)`, feeds it with `VobFeeder`, and reads
`-progress pipe:2` lines for the progress bar.
- On a non-zero exit it keeps the last 20 stderr lines in the exception, as `FfmpegRun` does.
- Kills ffmpeg on cancel.

### `Encoding/FfmpegCommandBuilder.cs`

Pure functions that return `List<string>` argument lists. They're unit tested by comparing whole
command lines, and printed by `--dry-run`.

`Part(PlannedTitle t, EncoderSettings s, string output)`:

```
-hide_banner -loglevel warning -progress pipe:2
-fflags +genpts -probesize 64M -analyzeduration 120M
-palette <SubtitlePalette.ToFfmpeg(t.Palette)>          (decoder option for the dvdsub input)
-f mpeg -i pipe:0
-map 0:i:0x1e0                                          video, by MPEG stream id
-map 0:i:0x80 -map 0:i:0x81 ...                         each kept audio stream, by physical id
-map 0:i:0x20 ...                                       each kept subpicture stream
-vf <filter chain by ContentType> , setdar=<4/3|16/9>
-c:v libsvtav1 -preset 5 -crf 30 -pix_fmt yuv420p10le
    -svtav1-params tune=0:film-grain=<n>:film-grain-denoise=1:enable-overlays=1
    -g 240 -force_key_frames <chapter and cell starts relative to the part>
 or -c:v libx264 -preset slow -crf 19 -tune film -pix_fmt yuv420p -g 240 -force_key_frames ...
-c:a copy                                               AC-3, DTS, MPEG audio
-c:a:<i> flac                                           LPCM streams
-c:s dvdsub                                             re-encoded from the decoded bitmaps, so the palette is stored
-max_muxing_queue_size 4096 -f matroska <output>
```

Filter chains: `Film` → `fieldmatch=order=auto:combmatch=full,yadif=deint=interlaced,decimate`;
`SoftTelecine` and `Progressive` → none (plus `-r 24000/1001` for soft telecine); `Interlaced` →
`bwdif=mode=send_field:deint=all`. PAL discs never get decimate.

Film grain `auto`: 8 for `Film` / `SoftTelecine`, 0 for `Interlaced` video sources. This is a
starting point to tune in step 0.

`Concat(parts, chaptersFile, labels, output)`:

```
-f concat -safe 0 -i parts.txt -i chapters.ffmeta
-map 0 -map_metadata -1 -map_chapters 1 -c copy
-metadata:s:a:0 language=eng -metadata:s:a:0 title="English (AC-3 2.0)" -disposition:a:0 default
... one block per stream from TrackLabeler ...
-metadata title=<volume id or the name given> <output>
```

`Probe(path)` → `ffprobe -v error -show_entries format=start_time,duration:stream=index,codec_name -of json`.

### `Encoding/TrackLabeler.cs`

`IReadOnlyList<StreamLabel> Label(PlannedTitle t, SubtitleScan scan)`:
- **audio**: language from `AudioAttributes.Language` via `LanguageCodes`, title from
  `Describe()`, `default` on the first track in the preferred language;
- **subtitles**: language and description from the attributes, `default` off;
- **forced**: a track gets the forced disposition, and is named "English (forced)", when the
  extension says forced (9), or when `SubtitleScan` finds that every subpicture unit in the
  stream uses the forced-start command (`FSTA_DSP`, 0x00). The existing `forced_subs_only`
  handling in `FfmpegRun` relies on the same command;
- ordering: the stream order on the disc.

`SubtitleScan` is filled by `NavScanner`, which already sees every subpicture pack. It counts the
forced and normal display commands per stream.

### `Encoding/SubtitlePalette.cs`

`string ToFfmpeg(uint[] ycrcb16)`: the PGC palette is 16 entries of `0x00YYCrCb`. Converted to
RGB with the BT.601 limited-range matrix, it becomes the comma-separated hex list ffmpeg's dvdsub
decoder takes (`-palette`). When a title's PGCs use different palettes (rare), the first cell's
PGC wins and a warning is logged.

### `Encoding/ChapterWriter.cs`

`void Write(PlannedTitle t, IReadOnlyList<PartResult> parts, string path)`: an `;FFMETADATA1`
file with one `[CHAPTER]` per program. Its `TIMEBASE=1/1000`. The start is the program's first
cell start in output time; the end is the next chapter's start or the title's end. Names are
"Chapter N", since DVDs have no chapter names.

### `Encoding/PartConcatenator.cs`

`void Join(...)`: writes `parts.txt` for the concat demuxer, then runs `Concat`. With one part it
remuxes that part directly with the chapters and labels. Afterwards it checks that the duration
is within 0.5 s of the sum of the parts.

## Output

### `Output/OutputWriter.cs`

`void Write(CompressionPlan plan, IReadOnlyList<EncodedTitle> titles, NavIndex nav, string outDir)`:

```
<out>/VIDEO_TS/VIDEO_TS.IFO, .BUP, .VOB, VTS_xx_0.IFO/.BUP/.VOB    copied byte for byte
<out>/VIDEO_TS/VTS_xx_n.VOB                                         only for "original" titles
<out>/dvdmenus/index.json, nav.bin, filesystem.bin, *.mkv
```

- Everything is written under `<out>.tmp` and renamed at the end, so a half-written folder never
  appears in a library.
- `index.json` is written last; its presence means the folder is complete.

### `Output/Verifier.cs`

`VerifyResult Verify(string outDir, string? source)`. Every check reports pass or fail with
details. The checks:

- `index.json` parses and passes `Validate()`;
- each `.mkv`:
  - its duration matches the PGC's `PlaybackTime` within 1 s (cells with still time excepted);
  - its chapter count matches the programs;
  - its streams match the labels;
- `nav.bin` has one pack per VOBU in each `VTS_VOBU_ADMAP`;
- with `--source`, every kept file's bytes match the source and the disc IDs match.

The later virtual-disc test (CONVERT-PLAN step 3) adds the strongest check: the VM's event log
on the converted folder must equal the one on the source.

## Pipeline

### `Pipeline/JobRunner.cs`

`Task RunAsync(IReadOnlyList<PlannedTitle> titles, EncoderSettings s, CancellationToken ct)`: a
`SemaphoreSlim(s.Jobs)` around `TitleEncodeJob.RunAsync`, longest title first. SVT-AV1 uses all
cores by itself, so the default of 1 is right for a desktop. Ctrl+C cancels the jobs, kills
ffmpeg and leaves the work folder for resume.

### `Pipeline/WorkState.cs`

`work/state.json`: disc ID, settings hash, and the finished parts with their size and duration.
`Load` discards everything if the disc ID or the settings hash differ. `MarkPartDone` is written
atomically (temp file, then rename).

### `Pipeline/ProgressReporter.cs`

- One line per running title, with the stage (analysing, encoding part 2/3, joining), the
  percentage from ffmpeg's `out_time_ms`, speed and ETA.
- An overall line with output-size-so-far against the source size.
- `--json` prints the same data as one JSON object per line.

## Test viewer

`dvdmenus-convert view <out folder> [--source <iso>] [--port 8099]` starts a local web server and
opens the browser on a page that plays the converted folder **with its menus**. It is the first
real use of the virtual disc and the playback handoff, so it also proves the design that the
Jellyfin plugin will use later. It is built from the same parts as `DvdMenus.DevServer`: the
shared protocol controller and the web client's `DvdMenuPlayer`.

### What the page does

- **Plays the disc as a viewer would**: intro, menus with the button overlay, keyboard and mouse
  as in the web client. Choosing a title switches to the compressed file. The end of the title
  goes back to wherever the disc's own logic says.
- **Debug panel** (toggle with `` ` ``):
  - VM state: domain, title, PGC, cell, chapter, the VM's sector and the VOBU's PTM;
  - which source is playing (live menu stream or compressed file), with the file time;
  - **drift**: the VM's time from `vobus` minus the player's file time, which should stay under
    one VOBU (about 0.5 s);
  - the track list with labels and forced flags as `index.json` has them;
  - an event log with times, which can be copied out for bug reports.
- **Compare with the source** (with `--source`): a button opens the same moment of the original
  ISO in a second player beside it, using the existing session code with `SeekTime`. It's for
  checking picture quality, telecine handling, audio sync and that the menus behave the same.
- **Jump list**: every title in `index.json` with its file, length and chapters. Clicking one
  starts that title through the VM (`PlayChapter(title, 1)`), so extras can be checked without
  going through the menus.

### Server side

#### `Disc/VirtualDisc.cs` *(shared)*

`VirtualDisc(string convertedFolder)` loads `index.json`, `nav.bin` and `filesystem.bin`. It
implements libdvdread's stream callbacks so libdvdnav sees the original image:

- `int Seek(ulong bytePosition)` and `int Read(IntPtr buffer, int bytes)`, plus `ReadV` for
  libdvdread's `pf_readv`. They are exposed as `[UnmanagedCallersOnly]` function pointers in a
  pinned `dvd_reader_stream_cb` struct.
- `void ReadSector(int lba, Span<byte> dest)` resolves each sector through `SectorMap`:
  - a filesystem sector → `filesystem.bin`;
  - a kept file (IFO, BUP, menu VOB, or a title kept as `original`) → that file in `VIDEO_TS/`;
  - title video with a NAV pack at that sector → `NavIndex.TryGet`;
  - other title video → a **padding pack**: an MPEG pack header (`00 00 01 BA`, SCR copied from
    the VOBU's NAV pack) followed by a padding stream (`00 00 01 BE`). Demultiplexers skip it.

#### `Dvd/DvdVm.cs` (existing)

Gains `static DvdVm OpenStream(VirtualDisc disc, ...)`, using `dvdnav_open_stream` (added to
`LibDvdNav`). The constructor's settings (no read-ahead, PGC positioning, languages) are moved
into a shared `Configure()`.

#### `Dvd/ConvertedTitleFollower.cs` *(shared)*

Used by `DvdSession` when the disc is a `VirtualDisc`. The session's pump already sees every NAV
packet:

- `bool TryEnter(int vts, int pgc, int cell) -> MediaHandoff?` is called on a cell change into
  title video. If `index.json` has a compressed file for that PGC, it returns the handoff: file,
  start time in the file (from the cell's `fileStartMs` and the current VOBU), and the title's
  time base. The session then stops encoding and holds the pump.
- `void OnPosition(long fileMs)` takes the client's `position` input (about once a second).
  1. Finds the VOBU for that time in `vobus` (binary search).
  2. Lets the pump read forward to that VOBU's sector, discarding blocks. libdvdnav then runs cell
     commands and chapter changes exactly as on the disc.
  3. A backward seek, or a forward jump of more than about 30 s, uses `dvdnav_sector_search`
     instead of reading.
- `void OnEnded()` lets the pump run to the end of the PGC. The post-commands then take the VM
  wherever the disc says (usually a menu), and the session resumes live encoding there.
- Seeks, chapter jumps and audio or subtitle changes made in the player go straight to the file.
  The VM follows through `OnPosition`.

#### `Protocol/Messages.cs` (existing)

These are additions to protocol version 1, so clients that ignore them keep working with ISOs:

- `SessionState.Media`: `MediaHandoff? { string Url, long StartMs, long DurationMs, string Codec, AudioTrack[] Audio, SubtitleTrack[] Subtitles }`.
  It is set while a compressed title plays, and null otherwise.
- New `InputMessage` types: `position` (with `timeMs`) and `ended`.

#### `Streaming/FileHls.cs` *(shared)*

Browsers do not play Matroska, so the viewer serves each compressed title as HLS with fragmented
MP4 segments, made by stream copy. That needs almost no CPU, and hls.js plays AV1 and H.264 from
fMP4.

- `FileHls.Start(string mkv, long startMs, int audioStream)` runs
  `ffmpeg -ss <start> -i <mkv> -map 0:v -map 0:a:<n> -c copy -f hls -hls_segment_type fmp4 -hls_time 4 -hls_playlist_type event ...`.
- Changing audio restarts it at the current position.
- **Subtitles**: DVD bitmap subtitles can't be copied into fMP4. For testing, choosing a subtitle
  track restarts with `-filter_complex [0:v][0:s:<n>]overlay` and a fast H.264 encode
  (`-preset veryfast`). It's slower, but it shows exactly what the subtitles look like. The plugin
  later leaves subtitles to Jellyfin's own player.

#### `Viewer/ViewerHost.cs` and `ViewerController.cs`

- `ViewerHost.Run(string folder, string? source, int port)` builds a `WebApplication` bound to
  `127.0.0.1` only. It registers a `DvdSessionManager`, whose `Create` accepts a converted folder
  (it detects `dvdmenus/index.json` and opens a `VirtualDisc`), and maps the controllers.
- `ViewerController : DvdMenusControllerBase` adds:
  - `POST Sessions`, which opens the folder given on the command line (or `--source` for the
    compare player); paths from the browser are not accepted;
  - `GET Media/{sessionId}/stream.m3u8` and `GET Media/{sessionId}/{segment}` → `FileHls`;
  - `GET Debug/{sessionId}`: VM state, follower state and drift, for the debug panel;
  - `GET Index`: `index.json` for the jump list;
  - `GET web/viewer.html` and `GET web/viewer.js`, served from embedded resources.

### Client side: `viewer.html` and `viewer.js`

- Reuses `DvdMenuPlayer` from `clients/web/dvdmenus.js` for menus, the overlay and keys. This
  needs one addition there, which the plugin needs too: when the state has `media`, it switches to
  a second `<video>` element with its own hls.js instance on the media URL. It sends `position`
  every second and `ended` at the end, and switches back when `media` goes null.
  - Two video elements, so going back to the menu is instant.
  - The menu stream stays loaded but paused while the file plays.
- The debug panel polls `Debug/{id}` twice a second.
- Compare mode runs a second, plain `DvdMenuPlayer` on the source session, side by side, with a
  "sync to left" button that seeks it to the left player's title and time.

## Order of work

| Step | Classes | Result |
| --- | --- | --- |
| 0. Measure | (scripts) | Codec, CRF and grain defaults |
| 1. Read and analyse | `LibDvdRead`, `DvdSource`, `IfoReader`, `IfoModel`, `LanguageCodes`, `StreamAttributes`, `NavScanner`, `DiscAnalyzer`, `analyse` | `analyse` prints a correct plan for Girl Happy, Whitest Kids and the test disc |
| 2. Rip | `LibDvdCss`, `Iso9660Reader`, `DiscRipper`, `rip` | Replaces the script; same ISO bytes as the script's rip |
| 3. Encode one title | `VobFeeder`, `FfmpegCommandBuilder`, `PartEncoder`, `ContentTypeDetector`, `SubtitlePalette`, `TrackLabeler`, `ChapterWriter`, `PartConcatenator`, `TitleEncodeJob` | `compress` makes a correct `.mkv` for one title |
| 4. Whole disc | `NavIndex`, `SectorMap`, `ConvertedDisc`, `OutputWriter`, `JobRunner`, `WorkState`, `ProgressReporter`, `verify` | Complete converted folders that pass `verify` |
| 5. Virtual disc | `VirtualDisc`, `DvdVm.OpenStream`, `dvdnav_open_stream` binding | The VM event log of a converted folder equals the source's |
| 6. Test viewer | `ConvertedTitleFollower`, `MediaHandoff`, `FileHls`, `ViewerHost`, `ViewerController`, `viewer.html/js`, the `media` switch in `DvdMenuPlayer` | `view` plays a converted disc with menus, titles from the compressed files, and drift under 0.5 s |

After that, the Jellyfin side is mostly wiring, because the viewer has already built and tested
the virtual disc, the follower and the client switch. The plugin's `DvdSessionManager` opens
converted folders, and the ripping page runs this program with `--json`.

## Tests (`DvdMenus.Convert.Tests`)

- `IfoReaderTests`: IFOs from the disc `tools/make-test-dvd.sh` builds (committed as fixtures; no
  commercial IFOs in the repository). Covers titles, PGCs, cells, times, languages.
- `LanguageCodesTests`, `StreamAttributesTests`: code tables and descriptions.
- `NavIndexTests`: write, read and look up; sort order; corrupt-file rejection.
- `FfmpegCommandBuilderTests`: whole command lines for each content type and codec.
- `TrackLabelerTests`: forced detection, defaults, language filter.
- `ChapterWriterTests`: chapter times across parts.
- `EndToEndTests` (skipped without ffmpeg): compress the test disc, then `verify`.
- `VirtualDiscTests`: for the test disc, every sector that is stored for real (filesystem, IFOs,
  menus, NAV packs) is byte-identical to the source ISO, and a scripted VM run (play all, menu
  presses) gives the same event log on both.
- `ConvertedTitleFollowerTests`: position reports move the VM to the right VOBU, including
  backward seeks and jumps across cells; `ended` runs the post-commands.
- Viewer: a Playwright script, like `tools/browser-test.py`. It opens `view` on the converted test
  disc, chooses a title from the menu, checks that the media video plays and drift stays under
  0.5 s, waits for the end and checks the menu is back.
- Manual on real discs: Girl Happy (film, one audio track) and the Whitest Kids discs (TV,
  several title sets, short extras).

## Open questions to settle while building

- Whether ffmpeg's dvdsub encoder keeps every bitmap and timing exactly, or whether copying with a
  hand-made Matroska `CodecPrivate` (the `.idx` palette) is needed.
- How ffmpeg's `0:i:` stream-id matching behaves for private-stream-1 IDs on every ffmpeg version
  jellyfin-ffmpeg ships; the fallback is mapping by the probe's index.
- Whether `fieldmatch` + `decimate` handles the mixed soft and hard telecine found on TV discs, or
  whether those titles need `Interlaced`.
- How to treat PGCs that only differ in their cell commands (same video), for the future player:
  probably one file shared by both, which the index already allows.
