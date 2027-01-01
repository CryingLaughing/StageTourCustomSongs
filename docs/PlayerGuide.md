# STAGE TOUR Custom Songs player guide

Play Clone Hero song folders and `.sng` files side by side. Custom Songs builds a local index and plays audio from the original files. You can point both games at the same library.

[**Custom Songs on Thunderstore**](https://thunderstore.io/c/stage-tour/p/CryingLaughing/StageTourCustomSongs/) · [**Nexus Mods**](https://www.nexusmods.com/stagetour/mods/18) · [GitHub release](https://github.com/CryingLaughing/StageTourCustomSongs/releases/latest) · [Short Steam guide](https://steamcommunity.com/sharedfiles/filedetails/?id=3854807416) · [Report a problem](https://github.com/CryingLaughing/StageTourCustomSongs/issues)

[Install](#install-on-windows) · [Chart compatibility](#which-charts-work) · [Band animations](#band-animations) · [Troubleshooting](#troubleshooting) · [Update or uninstall](#update-or-uninstall)

**New in 0.6.39** — Open [Custom Song Options](#custom-song-options) to change menu music, profile XP and which songs appear in Quickplay. This update also corrects Star Power, solo and drum phrase timing, improves Practice timing and fixes a Quickplay crash with Stage Tour Enhancement Mod. Existing scans, playlists and personal bests carry over.

## What you can do

- [**Add your songs**](#add-your-songs) — Scan your existing Clone Hero library in place.
- [**Browse Quickplay**](#find-a-song) — Preview songs, filter the list and compare intensities.
- [**Play together**](#local-co-op) — Choose parts and difficulties for up to four local players.
- [**Sing**](#vocals-and-karaoke) — Check which songs support Vocals or solo Karaoke.
- [**Start a Tour**](#tour-mode) — Choose All Songs to include compatible custom charts.
- [**Build a playlist**](#mixed-playlists) — Combine official and custom songs in one set.
- [**Practise and track scores**](#scores-and-practice) — Loop sections, check solo records and see which modes award XP.

## Install on Windows

**Custom Songs 0.6.39** supports Steam builds **27382270** and **27266962** of STAGE TOUR on Windows x64.

A red warning above the main menu names any mod that hasn’t been tested on your game version. Custom Songs and Rebinding share one warning when both are untested. The mods still try to load. If something stops working after a game update, check for a mod update.

### Install with a mod manager

Use **r2modman** to install and update Custom Songs without copying files into the game folder. Already installed mods by hand? [Use the manual instructions](#manual-install-from-github-or-nexus-mods) to avoid loading a second copy.

1. Close STAGE TOUR. On [r2modman by ebkr](https://thunderstore.io/package/ebkr/r2modman/), choose **Download**. Open the ZIP and run **r2modman Setup**. The **Risk of Rain 2** page hosts the manager for all supported games.
2. Open r2modman and let the game list load. Search for **STAGE TOUR** and choose **Select game**. If asked, choose **Steam → Select platform**.
3. Choose **Default → Select** or open your usual profile. A profile is the set of mods you play with.
4. Open **Online** and search for **StageTourCustomSongs** by **CryingLaughing**. Choose **Download**, leave the latest version selected and click **Download with dependencies**. r2modman installs the required BepInEx loader for you.
5. Choose **Start modded** in r2modman each time you play. In the game, open **Settings → Custom Songs → Add Song Folder**.

**To update**, close the game and open the same profile. Under **Installed**, expand **StageTourCustomSongs**. If **Update** appears, choose it, then **Download with dependencies**. Use **Update all** only if you want to update every mod in that profile.

**Want both mods?** Install [Rebinding](https://thunderstore.io/c/stage-tour/p/CryingLaughing/StageTourRebinding/) in the same profile. They share one loader.

**STAGE TOUR missing?** Choose **Retry game list update** if r2modman couldn’t load the list.

<a id="manual-install-from-github"></a>

### Manual install from GitHub or Nexus Mods

If you installed with r2modman, [skip to adding songs](#add-your-songs). Use these ZIPs only for a manual installation.

**Before downloading FULL**, read the [first-install terms](https://github.com/CryingLaughing/StageTourCustomSongs/blob/v0.6.39/docs/FirstInstall.txt). You must read and agree to both Microsoft licences for the [.NET runtime](https://github.com/CryingLaughing/StageTourCustomSongs/blob/v0.6.39/LoaderNotices/dotnet-runtime-Windows-LICENSE-MSFT.txt) and [DiaSymReader Native](https://github.com/CryingLaughing/StageTourCustomSongs/blob/v0.6.39/LoaderNotices/Microsoft.DiaSymReader.Native-LICENSE.txt). If you do not agree to both, do not download, use or redistribute FULL.

On [Nexus Mods](https://www.nexusmods.com/stagetour/mods/18?tab=files), the main **Manual** button downloads **FULL**. If you already have BepInEx, open **Files** and choose **MOD-ONLY**. The GitHub links below offer the same two ZIPs.

| What's already installed? | Download one ZIP |
| --- | --- |
| First time modding STAGE TOUR, no loader installed | [**FULL** · Includes BepInEx 6.0.0-be.793](https://github.com/CryingLaughing/StageTourCustomSongs/releases/download/v0.6.39/StageTourCustomSongs-0.6.39-FULL-First-Install-Includes-BepInEx-win-x64.zip) |
| Custom Songs, Rebinding or compatible BepInEx already installed manually | [**MOD-ONLY** · Add or update Custom Songs](https://github.com/CryingLaughing/StageTourCustomSongs/releases/download/v0.6.39/StageTourCustomSongs-0.6.39-MOD-ONLY-Update-win-x64.zip) |

Custom Songs and Rebinding use the same loader. Install **FULL** once, then use **MOD-ONLY** for the other mod. If you find an unfamiliar loader, `winhttp.dll` or a `dotnet` folder, check the existing installation before replacing anything.

1. Close the game. In Steam, right-click **STAGE TOUR → Manage → Browse local files**.
2. Open the ZIP and drag its contents into the folder containing `StageTour.exe`. Keep the folder structure. If Windows asks to merge the `BepInEx` folders, allow it. If an existing loader would be overwritten, stop and check which ZIP you chose.
3. Launch through Steam. Give the game a little longer the first time, then open **Settings → Custom Songs**.

If you prefer to install BepInEx separately, use the [official Windows x64 IL2CPP build #793](https://builds.bepinex.dev/projects/bepinex_be/793/BepInEx-Unity.IL2CPP-win-x64-6.0.0-be.793%2Bdbc82f0.zip) and then MOD-ONLY. The [BepInEx library sources](https://github.com/CryingLaughing/StageTourCustomSongs/releases/download/v0.6.39/BepInEx-6.0.0-be.793-Library-Sources.zip) and GitHub source archives are for developers.

For a manual install, check these two files. The scanner is part of `CustomSongs.dll`.

```text
STAGE TOUR/
├── StageTour.exe
└── BepInEx/
    └── plugins/
        └── StageTourCustomSongs/
            ├── CustomSongs.dll
            └── Native/
                └── StageTourOpusDecoder.dll
```

## Add your songs

**Already have a Clone Hero library?** Choose the parent folder once. The scanner searches its subfolders, including folders inside song packs. You don’t have to add each song separately.

**Scan Songs** and **Retry Song** run in the background inside STAGE TOUR. They leave your song files unchanged and run without Python or a separate scanner program.

1. Go to **Settings → Custom Songs → Add Song Folder**.
2. Browse into your library and choose **Add This Folder**, or paste the full folder path and choose **Add Path**. Repeat for any other libraries.
3. Choose **Scan Songs**. After it finishes, open **Quickplay** and use **Find** to look up a song you know.
4. If **View Scan Report** appears, open it to see failed imports, warnings and information. Choose a category to see the affected songs in alphabetical order. Select a song for details or choose **Retry Song** after fixing its files.

For imported songs in the report, **Scan Details** shows the file used and the playable parts. **Drums only** and **Multiple chart files** are informational. If a song also has a warning, look under that warning. The scanner prefers a playable `notes.mid` and falls back to `notes.chart` if needed. It uses one chart per folder. Run **Scan Songs** once to refresh older reports.

![Custom Songs settings with Custom Song Options, Add Song Folder and Scan Songs](images/settings.jpg)

**Using `.sng` files?** Choose the folder that contains them, then select **Scan Songs**. Keep standard Clone Hero `.sng` packages intact. The mod reads the chart, audio and any supported cover art directly from each package. Extract regular ZIP archives first.

**Starting from scratch?** Bring your own songs. Use one subfolder per loose song. The default library is `Custom Songs` beside `StageTour.exe` when writable, or `Songs` inside the [mod data folder](#your-files). Here’s a typical layout.

```text
Songs/
├── Another Artist - Song.sng
└── Artist - Title/
    ├── song.ini
    ├── notes.chart
    ├── song.ogg
    └── album.jpg
```

`notes.mid` also works. Artwork is optional. A song can have multiple audio tracks. Keep the original files available for previews and playback, including any external drive they live on.

**Multiple backing tracks** — The scanner picks one file when a folder has several encodes such as `song.ogg` and `song.opus`. To switch, go to **View Scan Report → Backing audio**, choose the song and select a filename. The current file appears first. The automatic order for comparable full-length files is FLAC → WAV → AIFF → AIF → Opus → Ogg → MP3. A saved choice or a readable chart declaration takes priority. The mod retries only that song and saves your choice on success. You can switch back the same way.

If the scanner cannot read an automatically selected recording, it tries another available copy of that part. A manual backing choice stays pinned. If that file stops working, choose another file in **Backing audio**. The scanner checks filenames and timing, so a full-length recording can still contain the wrong mix.

**Song endings** — Each song uses one ending for the whole band. Normally the music plays through and any remaining notes or sustains can finish in silence. An authored end marker can shorten an outro. Even a part nobody picked counts toward the ending. If you see **Chart and audio length** in the scan report, check whether the recording matches the chart.

**Large libraries** — The first launch after an update can take longer while the mod builds a local index. You don’t need to rescan to create it. The scanner counts folders before checking individual songs. Full-band charts can take longer to process. Stay on the scan screen until it finishes, or choose **Cancel Scan** to stop. You can leave once the scan stops. Scanning again reuses completed imports. The game log records the elapsed scan time.

**When to rescan** — Scan after adding, moving, editing or removing songs, or changing the list of folders. Unchanged songs can reuse their previous import. The next launch uses the saved index. To stop scanning a folder, select it, choose **Remove Selected Folder**, then scan again. The source files stay in place.

**Moving your library** — Move the folders with their original file timestamps. Keep the old drive connected so the scanner can confirm the originals have moved. If a listed library root changed, add its new location and remove the old entry before selecting **Scan Songs**. A uniquely matched move keeps the song ID and backing choice. The song keeps its place in playlists, and existing personal bests carry over if the compiled chart is unchanged.

## Custom Song Options

Go to **Settings → Custom Songs → Custom Song Options**. Select a row to switch it **On** or **Off**. All four settings start **On**. Changes save automatically.

![Custom Song Options with all four settings switched on](images/custom-song-options.jpg)

| Setting | What it does |
| --- | --- |
| **Custom Menu Music** | Shuffles full songs from your custom library on the main menu. Each chart gets one turn per shuffle. Identical copies and songs that fail to load are skipped. If no custom song can play, the usual menu music returns. Switch this off to use the game’s music. |
| **Custom Song XP** | Awards profile XP for eligible custom songs, including in Tour. Switch this off to keep playing for scores and Tour progress without earning profile XP from custom songs. Official songs are unaffected. |
| **Remember Quickplay Filters** | Restores your song sources, game, folder and other filters across restarts. Turning it off clears the saved filters. Search text is only remembered during the current session. |
| **Hide Unplayable Songs** | Hides custom charts in Standard Quickplay if a player’s part is missing. For example, a Lead player and a drummer will see charts with both parts. You choose difficulty later. Turn this off to browse charts for other instruments. |

**Using Arcade?** With **Hide Unplayable Songs** on, Arcade players can browse charts that offer Lead or Groove. To play one, choose a supported instrument. The mod keeps the game’s normal controller bindings and strumming requirements.

**Looking for a missing song?** The instrument check uses each player’s selected part. Cycling the instrument on the song card only changes the display. **Clear All Filters** resets Find selections. To see charts for other instruments, switch off **Hide Unplayable Songs** here.

## Which charts work?

| In the game | What the mod reads |
| --- | --- |
| Lead | Five-fret guitar, including chords, sustains, hammer-ons, pull-offs and taps. |
| Groove | Five-fret bass, with rhythm guitar as the fallback when bass has no playable part. |
| Drums | Four pads and kick. Five-lane charts are converted to the native layout. |
| Pro Drums | Authored cymbal and tom information. |
| Vocals | Lead vocals from an authored MIDI `PART VOCALS` track with timed lyrics, notes, and phrases. |
| Open notes | For a horizontal strum bar, release all frets and strum. Lead and Groove can contain only open notes. If a fret and an open note share a timestamp, the fret or chord takes priority. |
| Difficulties | Five-fret and drum parts offer Easy, Medium, Hard and Expert where charted. Drums and Pro Drums also offer Expert+ when the Expert chart has extra kick notes. The game supplies its own vocal difficulty choices. Missing parts and difficulties are greyed out and skipped. |

When a folder contains both `notes.mid` and `notes.chart`, the scanner tries the MIDI file first. If it cannot read the MIDI chart or find a playable part, it tries the text chart. All parts come from one file because two versions can use different timings. To keep two distinct charts of the same song, give each version its own complete folder.

**Updating an existing library?** Choose **Scan Songs** to apply the MIDI preference to folders with both formats. You can keep your existing scan for ratings alone.

Custom charts have no playable Harmony, Arcade 4-Lane, Arcade 5-Lane or six-fret guitar parts.

**Star Power and solos** follow their charted times on Lead, Groove and Drums. For a drum chart with at least two Star Power phrases and no activation fills, the mod looks for suitable drum hits near the start of a bar and adds activation opportunities during playback. Existing fills and the notes you play stay as charted.

**Groove audio** — If a song has a Groove chart and a `rhythm` recording but no `bass` recording, the game uses `rhythm` for bass. This lets the game mute that part on a miss and bring it back on the next hit. Songs with both files keep separate channels.

**Audio** — Use WAV, Ogg Vorbis, Ogg Opus, FLAC, MP3 or AIFF. The bundled decoder streams Opus and reads encoder delay and padding from compatible MP3s. This helps previews and Practice start at the intended position. Other MP3 files use the game’s audio engine.

- **Full mixes** can use a single `song` file. If `guitar` is the only music file, it keeps playing when you miss a Lead note. A separate guitar recording plays on the Guitar channel when other music is present.
- **Separate tracks** use the same format order as backing tracks. Some packs include a full WAV or MP3 mix alongside matching WAV instrument tracks. When the mod detects this overlap, it reduces the combined level while keeping the separate parts playable.
- **Drums** use the combined `drums` track when present. Otherwise the mod combines up to eight numbered tracks and limits loud peaks in the mix. The game controls the whole kit together on a miss. Leave the files as they are.
- The mod may prepare a temporary mix when several files share one channel. Your song folder stays untouched. Venues use STAGE TOUR’s own crowd sounds and ignore separate crowd recordings.

**Artwork** — Quickplay waits 33 milliseconds before loading a custom cover in the background. Scrolling to another song restarts the timer. Tour queues all three covers straight away. You can keep your existing scan and the mod leaves your song folders untouched. Use `album`, `cover` or `folder` with a `.png`, `.jpg` or `.jpeg` extension in the song folder. For track names, timing offsets, special notes and exceptions, see the [chart and audio reference](../SongAuthoring.md).

## Find a song

Quickplay uses the playable length for the time display, sorting and length filters. A short outro or a sustain that ends after the recording can change that time. Previews use the original audio.

![Detroit Rock City in Quickplay with Rock Band 1 on the cover and a Harmonix chart credit](images/quickplay.jpg)

### Jump between sections or pick a random song

Highlight a song in **Standard Quickplay** during local play. Leave Search or playlist browsing first. If you sorted by **Playlist**, choose another sort order.

| Control | Action |
| --- | --- |
| Gamepad **D-pad left / right** | Jump to the first song under the previous or next heading. |
| Five-fret guitar **hold Orange + strum up / down** | Jump to the previous or next heading. Look for **Strum to Jump Section**. |
| Five-fret guitar **tap Orange** | Cycle the displayed instrument. |
| **Blue** on a song | Open **More Info**. |

With **Stage Tour Enhancement Mod** installed, hold **Orange** on a song and release it without strumming to add or remove the song from its setlist. Strumming while holding **Orange** jumps between headings and leaves the setlist alone.

Choose **Find → Pick Random Song** to highlight a different song from the filtered list. Find closes so you can hear the preview. Press **Submit** to choose the song. If only the current song matches, it stays selected.

### Search and filter

Open **Find** to sort and filter the list. **Custom songs** and **Official songs** are independent. Both start checked on first use. [Remember Quickplay Filters](#custom-song-options) restores your last selections when you reopen the game. Turn off **Official songs** to browse just your imports. **Clear All Filters** restores both sources and clears the other filters.

- **Filter Games** lists recognised games and song counts. The game label on the cover comes from the chart’s `icon` in `song.ini`. If it’s missing or zero, Quickplay checks the containing folder name. Alternate tags for the same game share a filter, and DLC appears with its game. An unrecognised icon stays under **Other / Custom**.
- **Filter Folders** works independently. Open a pack and choose **Entire folder (includes subfolders)** to include everything below it, or keep browsing to narrow the list. Combining game and folder keeps only songs that match both.
- If a list shows **Loading...**, you can play while the library information loads. Existing scans work without rescanning.
- For a long artist list, choose an initial, select artists and choose **Done**.

![Filter Folders with Entire folder selected above the individual Rock Band packs](images/folders.jpg)

Open **Find → Search** to search within your current filters. Quickplay matches titles and artists by default.

- With the box selected, press **Submit** (green fret) or **Enter** to type. You can also click the box. The blue underline means you're typing. Letters and numbers enter text even if you use them for menu controls.
- Press **Enter** or **Down** to browse from the first match, or **Up** to start at the last match. With no matches, these controls stop typing and leave the box selected. **Escape** stops typing and keeps the text.
- Move up from the first result to select the box again. Press **Back** (red fret) while the box is selected or while browsing results to leave Search.
- While navigating, press **Yellow** or click **Change Search Filter** to choose **Title or Artist**, **Song**, **Artist**, **Album**, **Charter**, **Playlist**, **Genre** or **Source**. Changing fields keeps your text.
- Choose **View active filters** and select a filter to remove it. To clear them all without losing your text, highlight the search box and press **Blue**. On a song, **Blue** opens **More Info**. **Orange** changes instrument when a preview is available.
- On a four-lane Pro Drums kit with default bindings, hit the **yellow cymbal** to change fields. The yellow and blue pads move up and down.
- **Charter** searches chart credits. **Playlist** finds songs in saved STAGE TOUR playlists. **Source** searches for **Custom** or **Official**.
- In **Title or artist**, type `custom` or `official` to narrow the list to one source. Add a name, such as `custom blink-182`, to search within that source. Use quotes around a title that starts with either keyword to search for the literal words.
- After playing a song, return to the same mode to pick up where you left off. Quickplay remembers your search text, search field and selected chart for this session. To turn this off, set **RememberQuery** to **false** in the **Search** section of `BepInEx/config/local.stagetour.customsongs.cfg`.
- If **SongSearch** is installed, it handles search. Disable it to use the built-in search, section jumps and **Pick Random Song**.

**Duplicate charts** appear once in Quickplay and Find. When you run **Scan Songs**, the scanner compares the original `notes.chart` or `notes.mid` files. It keeps the first successfully scanned copy, even if other copies have different recordings, artwork or `song.ini` settings.

**Different charts of the same song** stay visible. When the title and artist match, Quickplay shows **Chart by** on the right of each row with a known author. Open **More Info** to see the credit for a single chart or read a long name. Missing credits stay blank.

![Two Bohemian Rhapsody charts credited to Neversoft and Harmonix](images/search.jpg)

The mod leaves every source folder in place. Saved playlists can still use either copy. Quickplay shares personal bests only when the playable chart revision also matches.

The first number counts songs that match your filters. The second counts songs available from your enabled sources for the current mode and lineup. If both sources are off, you’ll see **0 out of 0**. Choose **Clear All Filters** to show both sources again.

![Find with Pick Random Song highlighted and both song sources enabled](images/filters.jpg)

Highlight a song to hear its preview. The list, intensity sort and filters use the highest available difficulty for each instrument. A song with Expert Lead and Hard Groove uses each part’s own rating. Open **More Info → Intensities** to compare the individual difficulties. Drums and Pro Drums share a rating. Expert+ has no separate rating.

**Scan Songs** starts calculating intensities as songs import. If you already have a library, the mod fills in missing ratings at the menu and saves completed results for next time. Reopen an intensity filter or sort to include newly rated songs.

The **Vocals** graph estimates difficulty from timing, pitches, phrases and unpitched notes. All four difficulties share the same vocal chart and estimate. Official ratings stay unchanged.

A dash **—** means there is no playable chart for that instrument or difficulty. A blank box fills in when the rating is ready. It stays blank if the rating is unavailable.

## Band animations

With venues enabled, custom songs use STAGE TOUR’s own lighting presets. If the original MIDI includes supported stage directions, the game can follow the chart’s camera timing, performer choices and lighting changes. A charted burst can trigger smoke, lasers or fireworks depending on the venue and band health. Keep the original song folder available for these cues.

When the chart leaves the lighting to the game, the mod uses the beat and instrument parts. The lights can change as the count-in gives way to the intro, when instruments join in or when a repeated section changes intensity. Choruses and solos can add short runs of colour on the beat. Existing scans work without any changes to your song files.

![Through the Fire and Flames on Expert Lead in the Arena](images/solo.jpg)

Camera cuts follow the song's beats and sections. STAGE TOUR picks the angles and uses cuts to switch body animations. Close-ups favour parts with notes in the current passage, especially solos.

On a Lead-only chart, you can still see the bassist strumming and the drummer keeping time. If Lead, Groove or Drums is missing, that performer follows the beat while the chart is active and rests during long gaps across all parts. On charts without drums, the drummer follows changes in playing speed and can switch to the ride cymbal for choruses and solos. These movements are approximate. They don't add playable parts or affect which instruments get close-ups. The singer still needs timed lyrics for lip sync.

Lead and Groove each use the hand positions supplied by the chart. When those are missing, the mod estimates where to place the fretting hand from the five fret colours, chords and sustains. The highest charted difficulty guides the stage performance even if you play an easier part. These movements are approximate.

For charted drums, the scanner prefers the chart's hand and hi-hat cues and fills gaps from the highest available drum part. The drummer can play rapid snare and tom rolls separately from the crashes that follow. The game uses rhythmic patterns, so individual stick hits can differ from the notes you play.

**Performance moods** guide the band’s movements and facial expressions. The mod uses genre, section names and changes in instrument activity to choose between Neutral, Light, Serious, Excited, Powerful and Heavy. STAGE TOUR picks the animations. No extra files or settings are needed.

The mod creates mood and camera cues and missing performers' movements in memory as the song loads. They work with your existing scan and leave the original files, playable notes and personal bests alone. Practice keeps its usual view.

## Vocals and Karaoke

When venues are enabled, choose a stage in the usual menu. The vocalist can move their mouth during instrumental play too. The on-screen words appear when playing Vocals or Karaoke.

In Standard **Quickplay**, choose **Vocals** for a song with an imported lead vocal chart. You can sing solo or join the other instruments in local co-op. An eligible solo Standard run saves a local personal best.

Open solo **Karaoke** to browse eligible custom songs. Each song needs a playable vocal chart, a separate lead vocal recording and another track to play as accompaniment. Songs with only a full mix can still offer Vocals in Quickplay.

By default, the scanner uses `vocals` if present and skips numbered copies to avoid playing the same singer twice. Otherwise it treats `vocals_1` as lead and `vocals_2` as backing. Quickplay and previews play both parts. Karaoke mutes the lead and keeps the backing singers. A lone `vocals_2` adds backing audio only. If you add separate vocal tracks to a song, run **Settings → Custom Songs → Scan Songs** to pick them up.

A passage with only the recorded lead can fall silent in Karaoke. To hear the lead, choose **Vocals** in Quickplay. If a backing vocal file goes missing, the other tracks can still play. Karaoke needs at least one working accompaniment track after the lead is muted. Vocals mixed into the backing recording will still be audible.

Choose your microphone in the game’s player settings. Check that the game picks up your voice before starting a song. Microphone response can vary by device. Custom Vocals are unavailable in **Judgements** and **Practice**.

**Vocal percussion** appears as vertical bars during some breaks in the singing. Clap on each bar as it reaches the line. The timing comes from the MIDI chart. In Quickplay, these hits add points.

**Lip sync** uses an existing mouth animation track first, then playable lead vocal notes. Songs without either can still animate the singer using timed lyric events in `notes.chart` or lyric events in the MIDI `PART VOCALS` track. Keep the original song folder available. These lyrics add animation only and do not unlock Vocals or Karaoke. When the camera shows the singer, you can see the character mouth the words even if the recorded vocal stem is muted. The mod works offline and adds no animation files to your library. The game still chooses the camera angles. Mouth movements are approximate, especially for unfamiliar words and songs in languages other than English.

## Local co-op

Each instrument uses the Star Power phrases for its selected difficulty. When two players share the same part on different difficulties, both get the phrases from the higher difficulty. Drums and Pro Drums share a part.

In **Quickplay**, up to four players can join on one PC. Join through the player panels, choose a song, then have each player select an available instrument and difficulty and ready up. Two players can both choose Lead at different difficulties. Drums and Pro Drums can also play together.

![Four native Quickplay highways, from left to right, Lead Expert, Groove Hard, Pro Drums Expert and Drums Medium](images/four-player.jpg)

If the new song lacks your saved instrument, **Ready** opens **Select Instrument**. If only your difficulty is missing, it opens **Select Difficulty**. Choose a playable option and press **Ready** again. Other players who are already ready keep their choices.

Each player gets an individual score on **Results**. Finish a Standard Quickplay song at **100% speed** without note modifiers to save a local band best. Quickplay shows the band score, stars and full combo status whenever two to four players are joined. All lineups share one band record per chart. Solo personal bests stay separate.

![Five-star local band best for Through the Fire and Flames with four players joined](images/band-best.jpg)

Existing scans work as they are. Band records start with your first eligible co-op performance after updating.

Check that each player can join with their own device before choosing a song. Custom songs are for local play only. They stay out of online play and official song leaderboards.

## Tour mode

In **Start New Tour**, choose your difficulty, signature effect and tour size. The fourth column, **Song Library**, sets the song pool for the whole tour.

- **Base Game Only** keeps the original selection. This is the first-time default.
- **All Songs** adds your compatible custom charts. Stage Tour still picks the offers for each gig, so you may get three official songs. The game only offers charted parts at your chosen difficulty. A dash means that part is missing.

**Back** returns to Tour Size. **Continue Tour** keeps the choice for that save. Older tours keep their original song pool. Quickplay filters are independent, and the Arcade tour is unchanged.

The library choice applies to solo Tour. Stage Tour Enhancement Mod manages its own couch and private co-op tours.

On a Hard tour, a Hard-only Lead chart can appear. An Expert-only Lead chart cannot appear for Lead. If a song has both, Stage Tour uses the Expert rating to weight the offer and gives you the Hard chart to play. A part with a pending rating can enter a later draw once the rating is ready.

If a song disappears before you choose it, the game draws another set of offers. If you’ve already picked it, **Continue Tour** keeps your save in place. Restore the original chart, run **Settings → Custom Songs → Scan Songs**, then continue the Tour.

On very short custom tracks, the game skips Crowd Goals that ask you to keep Crowd Energy full for longer than the track lasts.

## Mixed playlists

Open **More Info → Playlists** and choose **Browse song folders** or **Imported playlists**. Imported lists use the chart’s `playlist` tag when present and otherwise group songs by folder. These lists are separate from your saved playlists.

1. Highlight a song in local Quickplay and open **More Info → Add to playlist**. Check the song and artist at the top.
2. Choose **Current setlist** to build a set for this session. Go back to Quickplay and repeat for each song. You can mix official and custom tracks.
3. Choose **Save as playlist**, enter a name and select **Save**. To play the set once without saving, choose **Play** instead.
4. To reopen a saved list, go to **More Info → Playlists**, choose its name and select **Play**. You can also choose **Browse playlists in Quickplay** to see your saved lists in the song browser.

To add a song directly to a saved playlist, choose its name under **Add to playlist**. **New playlist** on this screen starts a playlist with the highlighted song. Opening a list through **Playlists** leaves its songs unchanged.

Select a numbered track to **Move up**, **Move down** or **Remove song**. Only that occurrence changes if a song appears twice. **Playlist options** lets you rename or delete a saved list.

If a song is unavailable, **Play available songs** starts the rest in order and leaves the saved list intact. If all songs are missing, restore the files and scan again. Use **Remove song** only when you want to change the list.

Choose a difficulty available on the first song. Each later custom song tries that same difficulty for your instrument, then steps down one level at a time if needed. For example, if you choose **Lead Expert** and only the middle song lacks Expert, you’ll play **Expert → Hard → Expert** when that song has Hard. A second player on Groove can stay on Expert throughout.

The game keeps each player’s instrument and never moves them above their choice. If you choose Hard and a later song only has Expert, that choice stays greyed out for the set. Choose a part and difficulty that work across the set or change the songs.

## Scores and practice

| Mode | Players | What to expect |
| --- | --- | --- |
| Quickplay | 1–4 local | Play for points and stars. The solo song card shows a saved score, stars and full-combo status for the displayed instrument and difficulty. |
| Karaoke | 1 | Sing an eligible vocal chart with the recorded vocal stem muted. |
| Judgements | 1 | Play nonvocal charts for timing accuracy, scored out of 1,000,000. Scores, grades and full combos are tracked separately from Quickplay. |
| Practice | 1 | Choose a section, loop it or change speed on an instrument chart. Charts without section markers get ten percentage ranges. |

With **Custom Song XP** on, eligible Quickplay, Judgements, Karaoke and Tour results count towards your profile level. Switch it off in [Custom Song Options](#custom-song-options) to stop earning profile XP from custom songs. Tour rewards and progress continue as usual. Practice earns no XP. Custom scores stay off official leaderboards.

With XP enabled in local co-op, the game combines the band’s performance into one award for the active profile. A replay can earn XP even if you don’t beat your best score. No rescan is needed.

For a personal best, finish an eligible solo Standard Quickplay or Judgements run at **100% speed** with **no note modifiers**. Custom vocal personal bests are recorded only in Standard Quickplay. In the song browser, open **More Info → Intensities** and choose an instrument to compare charted difficulty rows. Records are local and tied to the chart revision. Editing the chart can start a new record.

![Judgements showing the five-axis Lead intensity graph and a personal best on Easy](images/judgements.jpg)

## Troubleshooting

| What you see | What to check |
| --- | --- |
| No Custom Songs entry in Settings | For a manual install, check that `BepInEx` sits beside `StageTour.exe`, with no extra folder in between. In a manager, enable both Custom Songs and BepInExPack IL2CPP in your profile and choose **Start modded**. |
| Custom Songs disappeared after a Steam update | Check the [latest release](https://github.com/CryingLaughing/StageTourCustomSongs/releases/latest) and look for Custom Songs errors in `BepInEx\LogOutput.log`. A red warning alone does not disable the mod. |
| Scan won’t start | Open the folder listed in **Settings → Custom Songs** in File Explorer. Reconnect the drive or add the correct location, then choose **Scan Songs**. If the mod asks for a scanner program, update it and restart the game. |
| Amber Enhancement Mod warning | Using both mods may affect performance and compatibility. You can keep playing. If something goes wrong, try again with just Custom Songs enabled. |
| Red warning that Custom Songs is disabled | Remove the separate **Stage Tour Custom Charts** add-on and restart STAGE TOUR. You can keep the main **Stage Tour Enhancement Mod**. |
| No songs in Quickplay | Choose **Clear All Filters**, then switch off **Hide Unplayable Songs** in [Custom Song Options](#custom-song-options) to see charts for other instruments. Check your folder list, reconnect external drives and choose **Scan Songs** if needed. |
| Scanning succeeded but Quickplay only shows official songs | Check that **Custom songs** is enabled in **Find** and that your selected instruments match the charts. If you use an older version, update and restart STAGE TOUR. If a chart still prevents loading, the mod tries to isolate it and verify the remaining library. Check `BepInEx\LogOutput.log` for `Skipped custom song` and the song ID. The mod leaves the original files in place. After repairing a chart, run **Scan Songs** to import the changes. |
| One song is missing | Clear your filters and check **Hide Unplayable Songs** first. Scan the folder containing the `.sng` file. For ZIP archives, extract first and check for `song.ini`, a supported chart and audio in the same folder. Check **View Scan Report** if present. Explicit song IDs must be unique. |
| A Lead difficulty is missing | Check that the chart has Lead notes on that difficulty, then run **Scan Songs**. Check **View Scan Report** for any remaining import errors. |
| A song has no preview or won’t play | Check the original audio still exists. Rescan after moving it. For Opus or MP3, check that `Native/StageTourOpusDecoder.dll` was updated with the plugin. |
| A part or difficulty is greyed out | Look for a playable chart at that difficulty. An audio stem or a difficulty number in `song.ini` alone cannot supply notes. |
| Vocals are missing from Quickplay | Look for a `PART VOCALS` track with notes, lyrics and phrases in `notes.mid`. If the folder also has `notes.chart`, choose **Scan Songs** to apply the MIDI preference. Check **View Scan Report** for a fallback warning. |
| Vocals work in Quickplay but the song is missing from Karaoke | Karaoke needs separate lead vocals and backing audio so the game can mute the lead. If the song has a single mix, choose **Vocals** in Quickplay. |
| A saved set won’t start | Choose **Play available songs** if some tracks are missing, or restore the files and scan again. Check that every player has an instrument and difficulty they can use across the set. |
| A high score seems missing | Check the mode, instrument, difficulty and chart revision. Co-op, Practice and modified runs don’t set solo records. |

### Your files

Paste `%LOCALAPPDATA%\STAGE TOUR\Custom Songs` into File Explorer to find the default data folder. Back up this folder and your original song files separately.

| File or folder | Contents |
| --- | --- |
| `Song Folders.json` and `Song Stem Choices.json` | Library locations and saved backing choices |
| `Local Playlists.json` | Saved playlists |
| `Quickplay Filters.json` | Quickplay selections saved by **Remember Quickplay Filters** |
| `Tour Libraries.json` | Song Library choices for local tours |
| `Local Personal Bests.json` and `Local Judgements Bests.json` | Solo records |
| `Local Band Bests.json` | Local co-op records |
| `Song Metadata Cache.gz` | A compact index for libraries with 128 or more imports. The mod rebuilds it if needed. |
| `Quickplay Rating Cache/` | Saved intensity ratings, including vocal estimates. The mod can rebuild these from your imports. |
| `Last Scan.json` | Latest scan report |
| `Identical Songs.json` | Groups of imports that use the same chart file |
| `Song Import Cache.json` and `CustomSongs/` | Generated import data. Keep your playable source folders elsewhere. |

### Report a problem

[Open a GitHub issue](https://github.com/CryingLaughing/StageTourCustomSongs/issues) with the mod version, game build, BepInEx version, steps to reproduce, and what you expected and saw. For gameplay issues, include the mode, player count, instrument and difficulty. For import issues, include the scan message and chart and audio formats.

A short excerpt from `BepInEx\LogOutput.log` can help. For manual installs, look in the game folder. In a manager, choose **Settings → Browse profile folder**. Remove personal details and full file paths before posting. Please leave the original music and your library index out of public reports.

## Update or uninstall

**r2modman** — Close the game and open **Installed** in the same profile. Expand **StageTourCustomSongs** to update, disable or uninstall it. Keep BepInExPack IL2CPP enabled for any other mods that need it.

**Manual update** — Close the game and extract **MOD-ONLY** from the [latest release](https://github.com/CryingLaughing/StageTourCustomSongs/releases/latest) beside `StageTour.exe`. Merge the `BepInEx` folders and replace only matching Custom Songs files. Keep the shared loader, other plugins and your settings. Version 0.6.39 keeps your existing scan, playlists and personal bests. If you are upgrading from 0.6.34 or earlier, choose **Scan Songs** once to add previously ignored `.sng` files. Extract the entire ZIP to replace both `CustomSongs.dll` and `Native/StageTourOpusDecoder.dll`. The same decoder now handles Opus and compatible MP3 files. If an earlier version left a `Scanner` folder under `StageTourCustomSongs`, the mod ignores it.

**Duplicate installations** — If you have a second copy of the mod, move it outside `BepInEx/plugins` before starting the game. A backup inside the plugins folder can still load. Leave your own song folders in place.

**Disable or remove** — Close the game and move `BepInEx\plugins\StageTourCustomSongs` out of the game folder. Leave other plugins and BepInEx in place. Your source songs and the [mod data folder](#your-files) are separate. Keep both if you plan to reinstall.
