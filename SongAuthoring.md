# Authoring custom songs for STAGE TOUR

## Prepare a song folder

Use one folder per song, with `song.ini`, a Clone Hero `notes.chart` or `notes.mid`, and backing audio. Name the backing audio `song.wav` for the simplest import. When both chart files are present, the importer tries `notes.chart` first and uses `notes.mid` if the `.chart` cannot be imported.

```text
First Light/
├── song.ini
├── notes.chart
└── song.wav
```

`BepInEx\plugins\StageTourCustomSongs\Examples\First Light` contains the editable files for the bundled example. A minimal `song.ini` uses a `[song]` section with `name` and `artist`. The index tracks an automatically assigned ID for each source folder. You can set `id` explicitly to preserve it when you move the song. An explicit ID starts with `custom_`, then a letter or digit, and uses lowercase ASCII letters, digits, and underscores, up to 63 characters total.

```ini
[song]
name = First Light
artist = Custom Songs Contributors
id = custom_first_light
```

Optional metadata includes `album`, `album_track`, `genre`, `year`, and `charter`.

For `notes.chart`, use `[Song]` and `[SyncTrack]` sections and a positive `[Song] Resolution`. Put Lead notes in `[EasySingle]`, `[MediumSingle]`, `[HardSingle]`, or `[ExpertSingle]`. Add the difficulty followed by `DoubleBass` for bass, or `DoubleRhythm` for rhythm guitar. Groove displays the available difficulties from the first playable choice.

For `notes.mid`, use a five-fret `PART GUITAR` or the legacy `T1 GEMS` track for Lead, and `PART BASS` or `PART RHYTHM` for Groove. Supported timing is ticks per quarter note, with tempo, time signature, and section markers. Both chart formats support chords, per-lane sustains, HOPOs, taps, and power phrases.

Open notes appear as a horizontal bar on the five-fret highway. The importer reads `.chart` note `N 7` and MIDI enhanced or Phase Shift open notes. A playable Lead or Groove difficulty needs at least one fretted note. If an open note shares a tick with a fretted note or chord, the importer keeps the fretted notes and counts the open note as skipped.

Use `song.ini` `delay` in milliseconds for audio alignment. In `notes.chart`, `[Song] Offset` in seconds also applies, and you can add section markers such as `E "section Intro"` in `[Events]`. The scanner takes each instrument's power phrases from its highest difficulty containing them.

## Audio files and stems

Keep the original audio beside the chart and `song.ini`. The mod supports WAV, Ogg Vorbis, Ogg Opus, FLAC, MP3, and AIFF. It decodes Opus at song load and streams other supported formats directly. Use `song` as the base name for the main backing audio. Additional stems use `guitar`, `bass`, `rhythm`, `keys`, `drums`, `vocals`, and `count-in`. Keep one audio file per stem name. A legacy `guitar.ogg` song folder can use that file as its only music source.

A song with authored drums can use a combined `drums` file or up to eight numbered drum files such as `drums_1.ogg`, `drums_2.ogg`, and `drums_3.ogg`. A combined file takes precedence when both layouts are present. The game mixes the numbered files into its drum audio channel when starting the song. Numbered vocal stems and separate crowd audio are omitted.

## Author drum charts

Use `[EasyDrums]`, `[MediumDrums]`, `[HardDrums]`, and `[ExpertDrums]` in a `.chart`, or `PART DRUMS` in MIDI. Include playable hits for each difficulty you want to offer. Pro Drums uses authored cymbal and tom information. Expert+ uses authored additional kick notes from Expert. Converted five-lane charts can use the native four-pad and cymbal layout. Stage Tour reads Expert flam markers, and the scan reports lower-tier flam markers it cannot represent.

With `notes.chart`, `[Song] MusicStream` can point to another filename for the backing audio in the same song folder. Supported text encodings for `song.ini` and `notes.chart` are UTF-8, UTF-16 with a byte-order mark, and Windows-1252.

## Scan chosen folders

Open **Settings → Custom Songs** and add the song folder or a parent library folder. **Scan Songs** visits subfolders and refreshes the library index. After you revise a chart, change metadata, or move an audio file, scan again. In solo Quickplay, uncheck **Official songs** in the filters to browse just the custom library.

## Library index

For diagnostics on a standard Steam installation, look under `%LOCALAPPDATA%\STAGE TOUR\Custom Songs\CustomSongs`. Each indexed song has three generated files.

| File | Purpose |
| --- | --- |
| `manifest.json` | Song identity, display metadata, and available chart difficulties |
| `chart.stsg` | Compiled chart for STAGE TOUR |
| `audio.sources.json` | Absolute source paths for the backing track and its stems |

The original song folder remains the editable source. On another installation, select the folder at its new location and scan again to build that installation's index.

### Package contract

The runtime reads immediate child directories under `CustomSongs`. The directory name and the single key inside the manifest's `Songs` object must match. The manifest requires `"Source": "Base"` and supports `Genres`, which maps each genre to its subgenre list.
