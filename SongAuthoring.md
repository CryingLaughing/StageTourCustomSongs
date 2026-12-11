# Authoring custom songs for STAGE TOUR

## Prepare a song folder

Use one folder per song, with `song.ini`, a Clone Hero `notes.chart` or `notes.mid`, and backing audio. Name the backing audio `song.wav` for the simplest import. When both chart files are present, the importer uses `notes.chart`.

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

Optional metadata includes `album`, `album_track`, `genre`, `year`, and `charter`. Set `preview_start_time` and `preview_end_time` in milliseconds to choose the preview range. Both times must fall within the audio.

For `notes.chart`, use `[Song]` and `[SyncTrack]` sections and a positive `[Song] Resolution`. Put Lead notes in `[EasySingle]`, `[MediumSingle]`, `[HardSingle]`, or `[ExpertSingle]`. The scanner reads the Lead charts from a multi-instrument file.

For `notes.mid`, use a five-fret `PART GUITAR` track or the legacy `T1 GEMS` track. The importer selects the Lead track from a multi-instrument MIDI. Supported timing is ticks per quarter note, with tempo, time signature, and section markers. Both chart formats support chords, per-lane sustains, HOPOs, taps, and power phrases.

The importer omits open notes and reports how many it skipped. Fretted notes at the same tick and the remaining notes' timing are preserved. Include at least one fretted Lead note.

Use `song.ini` `delay` in milliseconds for audio alignment. In `notes.chart`, `[Song] Offset` in seconds also applies, and you can add section markers such as `E "section Intro"` in `[Events]`. The scanner takes power phrases from the highest Lead difficulty containing them.

## Audio files and stems

Keep the original audio beside the chart and `song.ini`. STAGE TOUR streams WAV, Ogg Vorbis, FLAC, MP3, and AIFF files from that folder. Use `song` as the base name for the main backing audio. Additional playable stems use `guitar`, `bass`, `rhythm`, `keys`, `drums`, `vocals`, and `count-in`. Keep one audio file per stem name. A legacy `guitar.ogg` song folder can use that file as its only music source.

The scanner reports numbered drum and vocal stems such as `drums_1.ogg` and `vocals_2.ogg`. Playback uses one file per supported stem, with separate crowd audio and numbered parts omitted.

With `notes.chart`, `[Song] MusicStream` can point to another filename for the backing audio in the same song folder. Supported text encodings for `song.ini` and `notes.chart` are UTF-8, UTF-16 with a byte-order mark, and Windows-1252.

## Scan chosen folders

Open **Settings → Custom Songs** and add the song folder or a parent library folder. **Scan Songs** visits subfolders and refreshes the library index. After you revise a chart, change metadata, or move an audio file, scan again and open **Custom Songs** in solo Quickplay with Lead selected.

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
