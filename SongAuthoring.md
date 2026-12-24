# Authoring custom songs for STAGE TOUR

## Prepare a song folder

Use one folder per song, with `song.ini`, a Clone Hero `notes.chart` or `notes.mid`, and backing audio. Name the backing audio `song.wav` for the simplest import. When both chart files are present, the importer tries `notes.mid` first. It falls back to `notes.chart` if the MIDI chart cannot be read or compiled. Include all playable parts in the same chart so that they share one tempo map.

```text
My Song/
├── song.ini
├── notes.chart
└── song.wav
```

A minimal `song.ini` uses a `[song]` section with `name` and `artist`. The index records an ID for each source folder. You can set `id` explicitly when you author a new song. An explicit ID starts with `custom_`, then a letter or digit, and uses lowercase ASCII letters, digits, and underscores, up to 63 characters total.

```ini
[song]
name = My Song
artist = My Artist
id = custom_my_song
```

Optional metadata includes `album`, `album_track`, `genre`, `year`, and `charter`.

For `notes.chart`, use `[Song]` and `[SyncTrack]` sections and a positive `[Song] Resolution`. Put Lead notes in `[EasySingle]`, `[MediumSingle]`, `[HardSingle]`, or `[ExpertSingle]`. Add the difficulty followed by `DoubleBass` for bass, or `DoubleRhythm` for rhythm guitar. Groove displays the available difficulties from the first playable choice.

For `notes.mid`, use a five-fret `PART GUITAR` or the legacy `T1 GEMS` track for Lead, and `PART BASS` or `PART RHYTHM` for Groove. Supported timing is ticks per quarter note, with tempo, time signature, and section markers. Both chart formats support five-fret chords, per-lane sustains, HOPOs, taps, and power phrases.

Set `hopo_frequency` in ticks to control the automatic HOPO window, or use `eighthnote_hopo = 1` for eighth notes. An explicit positive frequency takes precedence. In MIDI, a single note that repeats a fret from the preceding chord normally needs a strum. Authored force and tap markers still apply. Set `sustain_cutoff_threshold` in ticks to trim guitar sustains at or below that length.

If several MIDI tempo or time signature events share a tick, the last change of each type takes effect. On long charts, the scanner warns about optional power or solo markers whose timing cannot fit the native format. It keeps the playable notes at their original times.

For five-fret Lead and Groove, use MIDI note 103 to mark each solo from start to end and note 116 for Star Power. If `song.ini` sets `star_power_note = 103` or the legacy `multiplier_note = 103`, that note marks Star Power only. Legacy `T1 GEMS` tracks default to 103 for Star Power when 116 is absent.

For both chart formats, gameplay lasts until the recording ends or the last playable note or sustain finishes, whichever comes later. All imported parts and difficulties count, including unselected ones. The first `[end]` event can shorten an outro if it leaves at least one quarter note after the final hit or sustain. A later marker by itself cannot extend playback. STAGE TOUR handles the transition to results.

The scanner flags notes that extend more than three seconds past the audio. Check the recording and offset if you hear unexpected silence. Previews still use the recording length.

Open notes appear as a horizontal bar on the five-fret highway. The importer reads `.chart` note `N 7` and MIDI enhanced or Phase Shift open notes. Lead and Groove accept open-only difficulties. Empty difficulties and markers without notes remain unavailable. If an open note shares a tick with a fretted note or chord, the importer keeps the fretted notes and counts the open note as skipped.

Use `song.ini` `delay` in milliseconds for audio alignment. In `notes.chart`, `[Song] Offset` in seconds also applies, and you can add section markers such as `E "section Intro"` in `[Events]`.

For Lead, Groove and Drums in a text chart, write each Star Power phrase as `S 2 length` on each difficulty that should have it. Length is in ticks. A tier with no phrases stays empty, and zero-length markers give no power. The game loads one power list per instrument. If players share a part, it uses the highest difficulty they selected for that part. Expert+ uses Expert's phrases. In MIDI the power track applies to all difficulties on that instrument. Drum note 116 always marks power and 103 marks a solo.

## Practice sections

Put section markers in the chart's `[Events]` section or the MIDI `EVENTS` track. Both `E "section Verse 1"` and the MIDI text event `[prc_verse_1]` display as **Verse 1**. Practice uses the supplied timestamps. If markers share a timestamp, the last one takes priority. Custom names can include punctuation and non-English text.

Without usable section markers, Practice offers ten ranges from **0% - 10%** through **90% - 100%**. These divide chart ticks up to one beat after the last playable note or sustain. Tempo changes can make the ranges different lengths in seconds. Very short recordings use a shorter range if needed to keep every start inside the song.

## Lead and Groove hand positions

For MIDI, place paired notes 40–59 on the five-fret instrument track. Low values place the hand near the nut and high values move it toward the body. On tracks with `[ENHANCED_OPENS]`, note 59 stays an Easy open note. Groove uses the hand cues from the same part as the playable notes, usually bass. Legacy `T1 GEMS` charts can supply positions through `ANIM`.

In a text chart, use `H` events under `[Events]` for Lead. For example, `960 = H 12 0` moves the hand to position 12 at tick 960. The scanner maps positions 0–19 to Stage Tour's 12 positions and holds each until the next change. A position marker never adds a playable note.

If a part has no hand positions, the mod estimates them from the fretted notes when the song loads. Five-fret colours only suggest where to move along the neck. Supply positions if you want the performer to follow a particular fingering. Open notes alone do not move the fretting hand.

## Performance moods

Use descriptive section names such as Intro, Verse, Pre-Chorus, Chorus, Breakdown and Solo. Include the song’s genre in `song.ini` when available. The mod combines these hints with the tempo and relative activity of Lead, Groove and Drums. A mood can continue across several sections. Missing labels or genre information do not prevent the band from performing.

STAGE TOUR chooses the body movements and facial expressions for each mood. Timed lyrics and vocal notes still control lip sync separately. Individual MIDI `[intense]` and `[mellow]` events do not set a mood for the whole band.

## Stage directions

Keep the original MIDI available after importing. On the standard `VENUE` track, supported `[coop_*]` and directed cuts can set camera timing and suggest which performers to show. Legacy camera note 60 can carry simultaneous performer notes 61–64. A request for a particular shot is only a preference. STAGE TOUR chooses the camera, and cuts are spaced at least a second apart.

Supported lighting cues include `[lighting (manual_warm)]`, `[lighting (manual_cool)]`, `[verse]` and `[chorus]`. The mod uses the closest supported STAGE TOUR preset. For a burst, place `[bonusfx]` or `[bonusfx_optional]` on `VENUE`. Both request the venue’s own effect. Leave at least eight seconds between bursts. The game checks band health and decides which devices fire. Fog switches do not trigger bursts.

With venues enabled, the mod uses the beat grid and section starts to fill gaps between camera cues. Parts get close-ups while they play, with priority for solos. STAGE TOUR chooses the angle at each venue. These cues are generated in memory outside Practice and leave the source chart unchanged.

If a chart omits Lead, Groove or Drums, the venue can animate that performer from the beat grid. The mod leaves an existing part alone, including rests and kick-only passages. The extra movements only appear on stage. They don't contribute notes to gameplay, ratings or camera priorities. You don't need to add placeholder parts.

## Drummer movement

For charts with playable drums, the scanner reads hand strikes from MIDI notes 26–32 and 34–51 in `PART DRUMS`. Note 25 controls hi-hat opening and closing. The game's pedal animation follows kick notes. For passages without hand cues, including text charts, the scanner uses the highest drum difficulty with hand hits.

A run of at least four evenly spaced simultaneous snare and hi-hat or snare and ride animation strikes can use the matching hammer-blast clip during playback.

During playback, four or more fast, evenly spaced strikes on the same snare or tom can start a separate roll. An isolated crash or pair of crashes immediately afterwards gets its own cues. The drummer follows MIDI hand cues when available. Otherwise the mod uses the highest available compiled drum part, ignoring kicks and ambiguous yellow pads for roll detection. Existing scans work without reimporting.

The scanner chooses built-in movement patterns and playback speeds from the rhythm and tempo. It stores those cues in the mod's existing compiled chart. There are no extra animation files. The cues never add playable drum hits or change scores.

## Author a lead vocal chart

Use one `PART VOCALS` track in `notes.mid`. Enter paired MIDI note events using pitches 36 through 84 and place each lyric syllable at the start tick of its note. The scanner reads MIDI lyric events and accepts text events at matching note starts. A playable vocal part needs authored phrases and at least one timed lyric syllable on a playable note.

- Use note 105 or 106 to mark vocal phrases. Overlapping phrase markers are combined.
- End a spoken syllable with `#` or `^`. Use `+` for a pitch continuation within the same phrase. A trailing `-` or `=` joins syllables. With `+-`, the continuation carries that join back to the preceding syllable. Combined markers such as `#%` still produce spoken notes.
- For vocal percussion, place paired note 96 hits inside a separate phrase with no sung or spoken notes. The note starts set the clap times. Hits outside a phrase or in a sung or spoken phrase are ignored. Note 97 is sound-only and creates no clap prompt. Claps alone cannot make a vocal part playable.
- Use note 116 to cover every sung or spoken note in a phrase for vocal power. The marker can omit silence before the first note or after the last note. Activation windows come from gaps between vocal phrases.
- Notes that start before time zero or outside the authored vocal phrases are skipped. Unusable vocal charts leave the other playable parts available. Check **View Scan Report** for warnings.

Lead vocal charts work in Standard Quickplay. For solo Karaoke, include a separate `vocals` or `vocals_1` audio file and at least one other playable backing or instrument stem. A combined mix can supply Quickplay audio. Playable harmony parts and `.chart` vocals are outside the supported vocal format. When the scanner imports `notes.chart`, it uses that chart's parts. If the text chart fails, the scanner can import the parts in `notes.mid`.

### Lip sync

Time each syllable to the recorded performance. End a syllable with a hyphen when the word continues on the next note, as in `hel-` and `lo`. Use `+` to extend the same sound across a pitch change. The mod uses these timings and an offline English pronunciation dictionary to choose STAGE TOUR's mouth shapes. Unrecognized words get simpler movements based on syllable timing.

The plugin generates cues in memory when the song loads. Existing mouth animation takes priority. The original files, imported chart and personal best keys stay unchanged. A chart without usable lyrics can still play its other parts.

## Audio files and stems

Keep the original audio beside the chart and `song.ini`. The mod supports WAV, Ogg Vorbis, Ogg Opus, FLAC, MP3, and AIFF. Individual Opus files stream through the included decoder. Files mixed into a single channel can still require temporary audio during playback. Use `song` as the base name for the main backing audio. Additional stems use `guitar`, `bass`, `rhythm`, `keys`, `drums`, `vocals`, and `count-in`. Keep one file per instrument stem. If `guitar` is the only music source, the mod plays it as backing so a missed Lead note cannot silence the song. An optional count-in or crowd file does not change this rule. A separate guitar recording plays through the Guitar channel when other music is present.

If several `song.*` files exist, a saved player choice takes priority, followed by a readable chart declaration. Otherwise the scanner considers readable copies within one second of the longest. It checks file extensions in this order — FLAC, WAV, AIFF, AIF, Opus, Ogg, then MP3. File size and bitrate do not affect the order. Players can override the choice in **View Scan Report → Backing audio**. Only one backing file plays alongside the separate instrument stems.

The count-in is optional. If it cannot be read, the scanner reports a warning and keeps the other playable audio. A count-in alone cannot supply the song length. Restore any missing backing file before scanning.

For a playable Groove part, the mod routes a lone `rhythm` recording to the Bass channel, following Clone Hero’s fallback. If both `bass` and `rhythm` exist, both stay on their own channels. The mod plays each file once.

When one stem has several encodes, the scanner honours a matching chart declaration and otherwise uses the format order above. If an automatic choice fails its duration check, the scanner tries other copies of that part. An explicit player selection for `song.*` stays pinned until changed in **Backing audio**. The scanner does not compare waveforms.

Give each audio file a single role. For example, if `MusicStream` points to `guitar.ogg`, a second encode named `guitar.wav` could contain the same performance. The scanner reserves that part for the backing track to avoid playing it twice.

A song with authored drums can use a combined `drums` file or up to eight numbered drum files such as `drums_1.ogg`, `drums_2.ogg`, and `drums_3.ogg`. A combined file takes precedence when both layouts are present. The game mixes the numbered files into its drum audio channel when starting the song. STAGE TOUR uses its own reactive venue crowd, so a separate `crowd` file is ignored.

For vocals, a matching `VocalStream` declaration takes priority. Otherwise the scanner uses a combined `vocals` file if present and skips numbered copies. With split files, `vocals_1` supplies the lead and `vocals_2` plays with the backing track. The spellings `vocals1` and `vocals2` also work. Declaring part 1 retains part 2 as backing. Declaring only part 2 selects backing vocals alone. The scanner does not assign other numbers automatically.

Karaoke mutes the lead channel. It cannot remove a voice already mixed into `song` or separate singers within a combined `vocals` file. A backing vocal adds no playable part and does not extend the song beyond the other musical tracks.

## Author drum charts

Use `[EasyDrums]`, `[MediumDrums]`, `[HardDrums]`, and `[ExpertDrums]` in a `.chart`, or `PART DRUMS` in MIDI. Include playable hits for each difficulty you want to offer. Pro Drums uses authored cymbal and tom information. Converted five-lane charts can use the native four-pad and cymbal layout. Stage Tour reads Expert flam markers, and the scan reports lower-tier flam markers it cannot represent.

Expert+ includes the extra kicks marked by MIDI note 95 or `N 32` in `[ExpertDrums]`. When an extra kick and a regular kick share a tick, they count as one Expert+ kick. Standard Expert keeps any pads on that tick and skips the kick.

With `notes.chart`, `[Song] MusicStream` can point to another filename for the backing audio in the same song folder. Supported text encodings for `song.ini` and `notes.chart` are UTF-8, UTF-16 with a byte-order mark, and Windows-1252.

## Scan chosen folders

Open **Settings → Custom Songs** and add the song folder or a parent library folder. Choose **Scan Songs** to check subfolders and refresh the library index. Scan again after editing a chart, changing metadata or moving audio. To check one failed import after fixing its files, open **View Scan Report**, select the song and choose **Retry Song**.

Both actions run in the background inside STAGE TOUR and leave your source files unchanged. You don’t need Python or a separate scanner. In Quickplay, turn off **Official songs** in **Sort & Filter** to browse just your imports.

A scanner update keeps personal bests for an unchanged source chart. Changing the playable notes or power phrases can start a separate score record. Editing only the hand or drummer movement cues keeps existing scores.

To preserve an ID automatically, move or rename the unchanged source folder, update the configured library roots if needed, then scan. Preserve file timestamps and keep the old drive connected for this scan. The scanner requires one match in the prior index and one new destination. To set the ID explicitly for a planned move, look up the song's existing ID in `Song Import Cache.json` and use that value in `song.ini`.

## Library index

For diagnostics on a standard Steam installation, look under `%LOCALAPPDATA%\STAGE TOUR\Custom Songs\CustomSongs`. Each indexed song has three generated files.

| File | Purpose |
| --- | --- |
| `manifest.json` | Song identity, display metadata, and available chart difficulties |
| `chart.stsg` | Compiled chart for STAGE TOUR |
| `audio.sources.json` | Absolute source paths for the backing track and its stems |

The original song folder remains the editable source. On another installation, select the folder at its new location and scan again to build that installation's index.

### Package contract

The runtime reads immediate child directories under `CustomSongs`. The directory name and the single key inside the manifest's `Songs` object must match. The manifest requires `"Source": "Base"` and supports `Genres`, which maps each genre to its subgenre list. The scanner writes one native rating object at `Difficulty.Vocals` for an imported lead vocal chart. The game supplies its own vocal difficulty choices.

Custom Songs estimates missing vocal intensities from the compiled vocal chart and song length and saves them with the other intensity ratings. It preserves a positive rating already supplied in `Difficulty.Vocals`. The estimates for Density, Pitch, Breath and Talkie use half-point steps. Peak is the highest of those four values, and the overall rating averages all five. The estimator was calibrated against 95 official songs. It requires no audio analysis or extra files in the song folder.
