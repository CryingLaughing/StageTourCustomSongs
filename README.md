# ![STAGE TOUR Custom Songs][banner]

Play your Clone Hero song folders and `.sng` files in STAGE TOUR. Mix custom and official songs in a setlist, take your band on Tour or play with up to four people on one PC. Watch the band perform with dynamic lighting, camera cuts and drum animations. Bring your own charts and audio.

[**Custom Songs on Thunderstore**](https://thunderstore.io/c/stage-tour/p/CryingLaughing/StageTourCustomSongs/) · [**Nexus Mods**](https://www.nexusmods.com/stagetour/mods/18) · [Player guide][guide] · [Steam guide][steam] · [Report a bug][issues] · [GitHub release][releases]

## New in 0.6.39

- **Custom Song Options** — Shuffle your library on the main menu, choose whether custom songs award profile XP, remember Quickplay filters and hide charts that lack a player’s instrument. [See all four settings](#custom-song-options).
- **Star Power and solos** — Star Power phrases and solos now follow the chart throughout the song on Lead, Groove and Drums. The mod can add missing drum activation fills during play.
- **Practice** — Improves input timing when resuming a section at a different speed on songs with separate audio tracks.
- **Stage Tour Enhancement Mod** — Fixes a crash when opening Quickplay with both mods installed. Leave its separate **Stage Tour Custom Charts** add-on disabled.

## Features

- **Clone Hero libraries** — Scan `.sng` packages directly alongside your existing `notes.chart` and `notes.mid` song folders.
- **In-game scanning** — Scan nested folders and song packs, refresh changed songs and retry individual imports from the scan report.
- **Library filters** — Use **Find → Sort & Filter** to pick a game, a folder or both. Recognised imports show the game on the cover.
- **Quickplay** — Open **Find → Search** and press **Submit** to type. The blue underline shows when typing is active. Press **Yellow** while navigating to choose a search field or remove individual filters. Search respects your active filters.
- **Quickplay shortcuts** — Jump between headings with D-pad left or right, or hold Orange and strum on a five-fret guitar. Choose **Find → Pick Random Song** to pick from your filtered list.
- **Instruments** — Play Lead, Groove (bass), Drums, Pro Drums and Vocals where charted. Unavailable parts and difficulties are greyed out.
- **Chart support** — Play open notes, taps, hammer-ons, pull-offs, solos, Star Power phrases and Expert+ drums.
- **Local co-op** — Play with up to four people on one PC. Two players can choose the same part at different difficulties.
- **Tour** — Choose **Start New Tour → Song Library → All Songs** to include compatible custom songs alongside official tracks.
- **Vocals and Karaoke** — Sing charted vocals in Quickplay. Solo Karaoke can mute a separate lead vocal track while the backing music plays.
- **Practice and Judgements** — Loop a section at a slower speed or test your timing in Judgements.
- **Playlists** — Browse imported playlists and save mixed setlists of official and custom songs. Each player’s chosen difficulty returns when the next chart supports it.
- **Local records** — Track solo scores, stars and full combos by instrument and difficulty. Quickplay also saves a shared band best for two to four players. Judgements keeps separate solo records.
- **Profile XP** — Earn XP from eligible custom songs in Quickplay, Judgements, Karaoke and Tour. You can turn this off without losing scores or Tour progress.
- **Intensities** — Sort and filter by each instrument’s highest charted difficulty. Open **More Info → Intensities** to compare difficulties.
- **Stage performances** — Custom songs can follow charted camera cuts, lighting and stage effects. Where directions are missing, the beat, sections and solos guide the cameras and lights. The band changes its movements and facial expressions with the song’s energy. STAGE TOUR chooses the animations and camera angles. The singer’s lip sync follows vocal notes or timed lyrics, even on guitar-only charts.
- **Audio** — Play full mixes or separate instrument tracks in WAV, Ogg Vorbis, Opus, FLAC, MP3 and AIFF formats.
- **Large libraries** — Browse one entry for identical charts and keep different charts of the same song available.

## Install on Windows

**Custom Songs 0.6.39** supports STAGE TOUR on Steam for Windows x64, builds **27382270** and **27266962**.

A red warning above the main menu names any mod that hasn’t been tested on your game version. Custom Songs and Rebinding share one warning when both are untested. The mods still try to load. If something stops working after a game update, check for a mod update.

<!-- manual-install -->

Use **r2modman** to install and update Custom Songs without copying files into the game folder. Already installed mods by hand? [Use the manual instructions](https://github.com/CryingLaughing/StageTourCustomSongs/blob/main/docs/PlayerGuide.md#manual-install-from-github-or-nexus-mods) to avoid loading a second copy.

1. Close STAGE TOUR. On [r2modman by ebkr](https://thunderstore.io/package/ebkr/r2modman/), choose **Download**. Open the ZIP and run **r2modman Setup**. The **Risk of Rain 2** page hosts the manager for all supported games.
2. Open r2modman and let the game list load. Search for **STAGE TOUR** and choose **Select game**. If asked, choose **Steam → Select platform**.
3. Choose **Default → Select** or open your usual profile. A profile is the set of mods you play with.
4. Open **Online** and search for **StageTourCustomSongs** by **CryingLaughing**. Choose **Download**, leave the latest version selected and click **Download with dependencies**. r2modman installs the required BepInEx loader for you.
5. Choose **Start modded** in r2modman each time you play. In the game, open **Settings → Custom Songs → Add Song Folder**.

**To update**, close the game and open the same profile. Under **Installed**, expand **StageTourCustomSongs**. If **Update** appears, choose it, then **Download with dependencies**. Use **Update all** only if you want to update every mod in that profile.

**Want both mods?** Install [Rebinding](https://thunderstore.io/c/stage-tour/p/CryingLaughing/StageTourRebinding/) in the same profile. They share one loader.

<details>
<summary><strong>Manual installation and updates from GitHub or Nexus Mods</strong></summary>

If you installed Custom Songs manually, extract the entire [**MOD-ONLY**][mod] ZIP to update both the plugin and its audio decoder. Your scan, playlists and personal bests stay in place.

**Before downloading FULL**, read the [first-install terms][terms]. You must read and agree to both Microsoft licences for the [.NET runtime][runtime] and [DiaSymReader Native][reader]. If you do not agree to both, do not download, use or redistribute FULL.

On [Nexus Mods](https://www.nexusmods.com/stagetour/mods/18?tab=files), the main **Manual** button downloads **FULL**. If you already have BepInEx, open **Files** and choose **MOD-ONLY**. The GitHub links below offer the same two ZIPs.

| First mod on a clean game | Adding or updating Custom Songs |
| :---: | :---: |
| [<img src="https://raw.githubusercontent.com/CryingLaughing/StageTourCustomSongs/main/docs/images/Download-FULL.png" width="208" alt="Download FULL ZIP">][full] | [<img src="https://raw.githubusercontent.com/CryingLaughing/StageTourCustomSongs/main/docs/images/Download-MOD-ONLY.png" width="208" alt="Download MOD-ONLY ZIP">][mod] |
| **FULL** includes Custom Songs and BepInEx 6.0.0-be.793 for Unity IL2CPP. Use it only if you have no mod loader. | **MOD-ONLY** is for anyone with [Rebinding][rebind], Custom Songs or compatible BepInEx already installed manually. |

1. Close STAGE TOUR. In Steam, right-click the game and choose **Manage → Browse local files**. Find `StageTour.exe`.
2. Drag the contents of the ZIP into that folder. For **MOD-ONLY**, merge the `BepInEx` folders and replace only matching Custom Songs files. Keep your settings and other plugins.
3. Launch through Steam. The first launch can take a little longer. Open **Settings → Custom Songs**.

**Using both mods?** For manual installs, Custom Songs and [STAGE TOUR Rebinding][rebind] share one loader. Install FULL once, then use the other mod’s MOD-ONLY ZIP. Rebinding adds keyboard, gamepad, guitar, drum and MIDI bindings under **Settings → Controls**.

**Check an existing loader or install BepInEx separately**

If you see `BepInEx`, `winhttp.dll`, `doorstop_config.ini` or `dotnet` and are unsure what’s installed, [check your setup][install] before replacing files. Never overwrite an existing loader.

To install the loader separately on a clean game, use the [official BepInEx #793 Windows x64 IL2CPP ZIP][loader], then add MOD-ONLY. Skip this if you used FULL. [BepInEx library sources](https://github.com/CryingLaughing/StageTourCustomSongs/releases/download/v0.6.39/BepInEx-6.0.0-be.793-Library-Sources.zip) are available separately for developers.

</details>

[full]: https://github.com/CryingLaughing/StageTourCustomSongs/releases/download/v0.6.39/StageTourCustomSongs-0.6.39-FULL-First-Install-Includes-BepInEx-win-x64.zip
[mod]: https://github.com/CryingLaughing/StageTourCustomSongs/releases/download/v0.6.39/StageTourCustomSongs-0.6.39-MOD-ONLY-Update-win-x64.zip
[terms]: https://github.com/CryingLaughing/StageTourCustomSongs/blob/v0.6.39/docs/FirstInstall.txt
[runtime]: https://github.com/CryingLaughing/StageTourCustomSongs/blob/v0.6.39/LoaderNotices/dotnet-runtime-Windows-LICENSE-MSFT.txt
[reader]: https://github.com/CryingLaughing/StageTourCustomSongs/blob/v0.6.39/LoaderNotices/Microsoft.DiaSymReader.Native-LICENSE.txt
[install]: https://github.com/CryingLaughing/StageTourCustomSongs/blob/main/docs/PlayerGuide.md#manual-install-from-github
[loader]: https://builds.bepinex.dev/projects/bepinex_be/793/BepInEx-Unity.IL2CPP-win-x64-6.0.0-be.793%2Bdbc82f0.zip

<!-- /manual-install -->

This is an unofficial mod for local play. Using it may breach the game's licence or the [Steam Subscriber Agreement](https://store.steampowered.com/subscriber_agreement/). Custom songs stay out of online play and official song leaderboards.

## Play your first custom song

**1. Add your library.** Choose **Add Song Folder**, browse to your main songs folder and choose **Add This Folder**. You can use the same folder as Clone Hero. The scanner checks subfolders too.

![Custom Songs settings with Custom Song Options, Add Song Folder and Scan Songs][settings]

**2. Select Scan Songs.** Scans and retries run in the background inside STAGE TOUR. You don’t need Python or a separate scanner. The mod leaves your files unchanged and plays audio from the original folder. [Scan again][scan] after changing your library or folder list.

After a full scan, Quickplay shows the first copy of each chart file. Different charts of the same song stay visible. When the title and artist match, the list shows the chart authors where available. Changing only the recording, artwork or `song.ini` leaves one entry. Your source folders stay intact.

![Detroit Rock City in Quickplay with Rock Band 1 on the cover and a Harmonix chart credit][library]

**3. Find a song.** Open **Quickplay → Find** and search for a song you know. On first use, both song sources are enabled. In **Sort & Filter**, turn off **Official songs** to see just your imports. The first number shows how many songs match your filters. The second counts songs available from the enabled sources for your current lineup.

![Quickplay filters with both Official songs and Custom songs selected.][filters]

| Search by title or artist | Browse a folder |
| :---: | :---: |
| [![Two Bohemian Rhapsody charts credited to Neversoft and Harmonix][search-results]][search-results] | [![Filter Folders with Entire folder selected above the individual Rock Band packs][folder-picker]][folder-picker] |

**4. Choose a part.** Highlight a song for a preview, then select it. Each player can choose an available instrument and difficulty. The menu greys out and skips missing choices. If your previous choice is unavailable, **Ready** opens the picker you need.

## Custom Song Options

Open **Settings → Custom Songs → Custom Song Options**. All four settings start **On** and save automatically.

![Custom Song Options with all four settings switched on][options]

- **Custom Menu Music** shuffles full songs from your library. Switch it off to hear the game’s usual menu music.
- **Custom Song XP** controls profile XP from custom songs, including in Tour.
- **Remember Quickplay Filters** restores your filters when you restart the game. Search text stays in the current session.
- **Hide Unplayable Songs** hides custom charts in Standard Quickplay if a player’s part is missing. Arcade players can browse charts with Lead or Groove. Playing them still requires a supported instrument and the usual controls.

## More ways to play

- **Tour** lets you choose **Base Game Only** or **All Songs** after Tour Size. All Songs adds compatible charts for your chosen difficulty. If a selected chart goes missing, you can restore it and resume the Tour. [How Tour picks songs](https://github.com/CryingLaughing/StageTourCustomSongs/blob/main/docs/PlayerGuide.md#tour-mode)
- **Playlists** can mix custom and official songs. Use **More Info → Add to playlist** to add a song to the current setlist or a saved playlist. Open **More Info → Playlists** to browse song folders and imported playlists or to play or edit a saved list. If a song is missing, choose **Play available songs** to keep it in the saved list and play the rest.
- **Vocals and Karaoke** use timed MIDI vocals. Sing with the band in Quickplay or choose solo Karaoke to mute the recorded lead. With split vocals, backing singers stay audible. The singer's mouth follows timed lyrics automatically. Lip sync is approximate and adds no files to your library.
- **Vocal percussion** shows timed bars during charted breaks. Clap along to earn points in Quickplay.
- **Stage cameras** follow supported MIDI camera cues or cut on the beat and favour active performers. STAGE TOUR chooses the angles and changes body animations during cuts.
- **Band animations** follow charted parts. If Lead, Groove or Drums is missing, the performer can still play along to the beat. Only charted instruments are selectable. [How stage cues work](https://github.com/CryingLaughing/StageTourCustomSongs/blob/main/docs/PlayerGuide.md#band-animations)
- **Intensity ratings** are saved between sessions, including vocal estimates. New scans calculate them as songs import. If you already have a library, missing ratings fill in at the menu without another scan.
- **Judgements and Practice** are solo instrument modes. Check your timing in Judgements or loop a section in Practice. Charts without section markers get ten percentage ranges.
- **Local bests** require a completed Standard Quickplay or solo Judgements run at normal speed without note modifiers. With two to four players, Quickplay shows your band best. When playing solo, open **More Info → Intensities** to compare results by instrument and difficulty.

| Solo and co-op gameplay | Scores and intensities |
| :---: | :---: |
| [![Lead, Groove, Pro Drums and Drums playing together in Quickplay.][band]][band] | [![Lead intensity graph and personal bests by difficulty.][scores]][scores] |
| [![Through the Fire and Flames on Expert Lead in the Arena][solo]][solo] | [![Five-star local band best for Through the Fire and Flames with four players joined][band-best]][band-best] |

## Compatibility

| Part | Supported charts |
| --- | --- |
| Lead and Groove | Five-fret guitar and bass, including open notes, taps and solo markers. Groove uses rhythm guitar when bass has no playable part. |
| Drums and Pro Drums | Four pads and kick, with cymbal information for Pro Drums. Five-lane charts convert to the native layout. Expert+ appears when the chart has extra kick notes. |
| Vocals | An authored `PART VOCALS` track in `notes.mid` with notes, lyrics and phrases. Karaoke also needs a separate vocal stem and backing audio. |

Use standard Clone Hero `.sng` packages or song folders with `notes.chart` or `notes.mid` and audio in WAV, Ogg Vorbis, Opus, FLAC, MP3 or AIFF. If a folder contains both, the scanner prefers `notes.mid` and uses one chart for the whole song. Choose **Scan Songs** to apply this change to existing folders. Custom Arcade, six-fret, keys and harmony parts are unsupported.

[Supported charts and audio][formats] · [Chart authoring][authoring] · [Build from source][build] · [Update or uninstall][update]

## Troubleshooting

**STAGE TOUR missing?** Choose **Retry game list update** if r2modman couldn’t load the list.

**No Custom Songs menu?** In **Installed**, enable Custom Songs and BepInExPack IL2CPP in the same profile and choose **Start modded**. For a manual install, check that `BepInEx` sits beside `StageTour.exe`. After a game update, check `BepInEx\LogOutput.log` for Custom Songs errors.

**Enhancement Mod warning?** An amber message means both mods are running and performance may be affected. If a red message says Custom Songs is disabled, remove the separate **Stage Tour Custom Charts** add-on and restart the game. You can keep the main Enhancement Mod.

**Missing an instrument?** Run **Scan Songs** and open **View Scan Report**. Select a listed song to see which chart loaded and which parts you can play. A drums-only chart is playable even if you usually play Lead.

**Missing a song?** Try **Clear All Filters**, then turn off **Hide Unplayable Songs** in [Custom Song Options](#custom-song-options) to see charts for other instruments. If the song is still missing, reconnect the drive, check your folders, run **Scan Songs** and open **View Scan Report**. For more detail, look for `Skipped custom song` in `BepInEx\LogOutput.log` to find its ID.

**Still stuck?** [Check common fixes][help] or [open a GitHub issue][issues]. Include your mod version, game build, BepInEx version, steps to reproduce and any scan message. Remove personal paths from logs and leave out music files and your library index.

## License

**Free for noncommercial community use.** The PolyForm Noncommercial License 1.0.0 permits noncommercial use, modification, and sharing with the required attribution and license notices. Commercial use requires separate permission. [Read the license](https://github.com/CryingLaughing/StageTourCustomSongs/blob/main/LICENSE).

The GitHub download buttons come from [STAGE TOUR Rebinding][rebind] under its [noncommercial licence](https://github.com/CryingLaughing/StageTourRebinding/blob/main/LICENSE).

Required Notice: Copyright (c) 2026 CryingLaughing and STAGE TOUR Rebinding contributors (https://github.com/CryingLaughing/StageTourRebinding)

The project license included in the ZIP covers the plugin, its built-in scanner and the documentation. The bundled decoder uses Xiph libraries for Opus playback and [dr_mp3](https://github.com/mackron/dr_libs/blob/dfbebc36e7a17a0f9511798c1bd77d96f0e74413/dr_mp3.h) under MIT-0 for MP3 decoding. The Xiph libraries and Carnegie Mellon University’s CMUdict pronunciation data carry their own notices. The CMUdict notice is included as `CMUdict-LICENSE.txt` beside the plugin. Use music and charts you created or have permission to use.

The noncommercial license applies to downloads starting with v0.4.4. Earlier copies carry the license they were distributed under.

Clone Hero’s documented folder layout and in-game scanning workflow informed the mod. The chart reader and menu are an independent implementation. [Clone Hero manual](https://wiki.clonehero.net/books/clone-hero-manual/page/scanning-songs)

Encore's public implementation also helped identify Stage Tour's instrument and split-stem compatibility requirements. [Encore v0.5.0](https://github.com/lildale03/stagetour-encore/releases/tag/v0.5.0)

## AI disclosure

**AI tools wrote all the original code for this mod.** I didn’t write any code myself.

I wanted to play my Clone Hero library alongside the official songs in STAGE TOUR without keeping two copies of my music. I decided how the mod should work, tested it in-game and gave feedback on what needed changing.

[banner]: https://raw.githubusercontent.com/CryingLaughing/StageTourCustomSongs/main/docs/images/custom-songs.png
[guide]: https://github.com/CryingLaughing/StageTourCustomSongs/blob/main/docs/PlayerGuide.md
[releases]: https://github.com/CryingLaughing/StageTourCustomSongs/releases/latest
[update]: https://github.com/CryingLaughing/StageTourCustomSongs/blob/main/docs/PlayerGuide.md#update-or-uninstall
[issues]: https://github.com/CryingLaughing/StageTourCustomSongs/issues
[rebind]: https://github.com/CryingLaughing/StageTourRebinding
[scan]: https://github.com/CryingLaughing/StageTourCustomSongs/blob/main/docs/PlayerGuide.md#add-your-songs
[settings]: https://raw.githubusercontent.com/CryingLaughing/StageTourCustomSongs/main/docs/images/settings.jpg
[options]: https://raw.githubusercontent.com/CryingLaughing/StageTourCustomSongs/main/docs/images/custom-song-options.jpg
[scores]: https://raw.githubusercontent.com/CryingLaughing/StageTourCustomSongs/main/docs/images/judgements.jpg
[library]: https://raw.githubusercontent.com/CryingLaughing/StageTourCustomSongs/main/docs/images/quickplay.jpg
[search-results]: https://raw.githubusercontent.com/CryingLaughing/StageTourCustomSongs/main/docs/images/search.jpg
[folder-picker]: https://raw.githubusercontent.com/CryingLaughing/StageTourCustomSongs/main/docs/images/folders.jpg
[solo]: https://raw.githubusercontent.com/CryingLaughing/StageTourCustomSongs/main/docs/images/solo.jpg
[band-best]: https://raw.githubusercontent.com/CryingLaughing/StageTourCustomSongs/main/docs/images/band-best.jpg
[filters]: https://raw.githubusercontent.com/CryingLaughing/StageTourCustomSongs/main/docs/images/filters.jpg
[band]: https://raw.githubusercontent.com/CryingLaughing/StageTourCustomSongs/main/docs/images/four-player.jpg
[formats]: https://github.com/CryingLaughing/StageTourCustomSongs/blob/main/docs/PlayerGuide.md#which-charts-work
[authoring]: https://github.com/CryingLaughing/StageTourCustomSongs/blob/main/SongAuthoring.md
[build]: https://github.com/CryingLaughing/StageTourCustomSongs/blob/main/BUILD.md
[help]: https://github.com/CryingLaughing/StageTourCustomSongs/blob/main/docs/PlayerGuide.md#troubleshooting
[steam]: https://steamcommunity.com/sharedfiles/filedetails/?id=3854807416
