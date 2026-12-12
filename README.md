# STAGE TOUR Custom Songs

| What's already installed? | Download one ZIP |
| --- | --- |
| First time modding STAGE TOUR, no loader installed | [**FULL** · Includes BepInEx](https://github.com/CryingLaughing/StageTourCustomSongs/releases/download/v0.6.1/StageTourCustomSongs-0.6.1-FULL-First-Install-Includes-BepInEx-win-x64.zip) |
| Custom Songs, the Rebinding Mod or compatible BepInEx already installed | [**MOD-ONLY** · Add or update Custom Songs](https://github.com/CryingLaughing/StageTourCustomSongs/releases/download/v0.6.1/StageTourCustomSongs-0.6.1-MOD-ONLY-Update-win-x64.zip) |

Read the [first-install terms](https://github.com/CryingLaughing/StageTourCustomSongs/blob/v0.6.1/docs/FirstInstall.txt) before using FULL. The loader and runtime have their own licenses. If you have an unfamiliar loader, `winhttp.dll` or `dotnet` folder, check the existing installation before replacing anything.

[Illustrated player guide](https://github.com/CryingLaughing/StageTourCustomSongs/blob/main/docs/PlayerGuide.md) · [Steam quick start](https://steamcommunity.com/sharedfiles/filedetails/?id=3854807416) · [Report a problem](https://github.com/CryingLaughing/StageTourCustomSongs/issues)

Play custom songs in STAGE TOUR on Steam for Windows. Add your existing Clone Hero song folders in-game to play Lead, Groove, Drums, Pro Drums, and lead Vocals with the original audio. Quickplay supports up to four local players. Eligible vocal songs also appear in solo Karaoke.

**Free for noncommercial community use.** The PolyForm Noncommercial License 1.0.0 permits noncommercial use, modification, and sharing with the required attribution and license notices. Commercial use requires separate permission. [Read the license](LICENSE).

## Compatibility

- STAGE TOUR Steam build `27266962` for Windows x64, Unity `6000.3.19f1` IL2CPP.
- FULL includes **BepInEx 6.0.0-be.793** for Unity IL2CPP on Windows x64. [Standalone loader download](https://builds.bepinex.dev/projects/bepinex_be/793/BepInEx-Unity.IL2CPP-win-x64-6.0.0-be.793%2Bdbc82f0.zip) · [Build archive](https://builds.bepinex.dev/projects/bepinex_be)
- The mod checks the installed game's IL2CPP metadata before enabling its features. It stays inactive if the metadata differs from the supported build.
- Five-fret and drum parts in Clone Hero `notes.chart` and `notes.mid` files can supply Easy, Medium, Hard, and Expert charts. Groove uses bass first and falls back to rhythm guitar. Lead and Groove support open notes, including difficulties made up entirely of open notes.
- Drums and Pro Drums use the native four-pad layout. Pro Drums exposes authored cymbals. Expert+ appears when the chart has additional kick notes. Five-lane drum charts are converted to the four-pad and cymbal layout.
- Lead Vocals use the authored `PART VOCALS` track in `notes.mid`. Quickplay supports vocal charts in solo and local co-op. Solo Karaoke requires a separate vocal stem and playable nonvocal backing audio.

## Install and add a song library

1. Close STAGE TOUR. In Steam, right-click **STAGE TOUR → Manage → Browse local files**.
2. Open the ZIP you picked above. Copy its contents into the folder containing `StageTour.exe`. Merge the `BepInEx` folders. When updating, replace the matching files inside `BepInEx/plugins/StageTourCustomSongs`. Leave other mods and your configuration in place.
3. Launch STAGE TOUR and open **Settings → Custom Songs**. For a new library, the mod lists a default folder where you can put your song folders. It uses `Custom Songs` beside `StageTour.exe` when that location is writable, or `Songs` under the mod's data directory otherwise. Use **Add Song Folder** to browse to an existing library or enter its path.
4. Select **Scan Songs**. Open **View Scan Report** to browse songs by category. Failed imports appear first. If a folder has several `song.*` files, the mod checks full-length alternatives in order — FLAC, WAV, AIFF, AIF, Opus, Ogg, then MP3. Saved choices and readable chart declarations take priority. Open **Backing audio** to switch files and save your preference.
5. Open local **Quickplay**, solo **Karaoke**, solo **Judgements**, or solo **Practice**. The **Custom songs** and **Official songs** filters are both checked by default. The total in **Sort & Filter** counts the enabled sources, and the number shown responds to artist, genre, year, length, and instrument filters. **Reset Filters** checks both source boxes again.

Quickplay shows the metadata supplied by each custom song and uses local cover art when available. Place `album.png`, `cover.png`, or `folder.png` next to the song audio. `.jpg` and `.jpeg` covers also work. Formatting tags in titles and artists are removed when the index loads. The instrument and difficulty menus dim and skip options that the chart does not provide.

**Find** reuses the indexed song entries as you type and uses STAGE TOUR's search matching and ordering for both official and custom songs.

Highlight a custom song in Quickplay to hear its preview. Custom previews use the song's saved preview timing and the game's usual preview delay, volume, and fades. Keep the original audio files available so Quickplay can play them.

Custom personal bests are saved after eligible solo Quickplay runs at normal speed. The Quickplay song panel shows the high score, its stars, and any full combo earned for the displayed instrument and difficulty. Open **More Info → Intensities** and select an instrument to see all its charted difficulties. Scores are stored locally in `Local Personal Bests.json` and tied to the chart revision, so editing a chart starts a new record for that version.

For **Vocals**, choose the vocal part in Standard **Quickplay**. Eligible solo runs save a local personal best. Solo **Karaoke** shows custom songs with a playable vocal chart, a separate `vocals` stem, and playable backing audio in another stem. Custom Vocals are unavailable in **Judgements** and **Practice**.

With venues enabled, use the normal stage picker before choosing an instrument. The game controls the camera.

**Lip sync** works automatically on custom songs with timed lead vocals. The mod uses the chart's syllables to animate the onstage singer as the song plays. It works offline, keeps the original files intact and needs no extra scan for vocal charts already imported in v0.6.0.

In **Judgements**, the usual song picker includes custom songs. The game evaluates note timing, shows its accuracy-based score out of 1,000,000, and uses the native Results screen. For eligible solo runs at normal speed, each charted difficulty can show its local high score, best grade, and full-combo status. Judgements records are stored in `Local Judgements Bests.json`.

In **Practice**, choose a custom song from the usual song picker. Use the game's section selection, loop, and speed controls. Charts without section markers can start at the beginning. The game's Results pages show the score and instrument statistics from custom runs.

For local co-op, join in **Quickplay** using the game's player panels. Choose a custom song, then have each player pick their own available instrument and difficulty and ready up.

Open **More Info → Playlists** in local **Quickplay** to queue official and custom songs together, save a named playlist, or open saved playlists in the song list. The game keeps each player's selection through the set, so every custom song in it needs to have that player's instrument and difficulty. Saved playlists are stored in `Local Playlists.json` in the mod's data directory.

Stage Tour calculates intensity ratings from imported Lead, Groove, Drums, and Pro Drums charts as you browse. The mod saves those ratings for future sessions. Ratings are marked **Unrated** while pending or unavailable. Drums and Pro Drums share the game’s rating for the authored chart. Expert+ has no separate native rating.

The game reuses the saved index when you launch it again. Select **Scan Songs** after adding, moving, or editing songs or changing the list of folders. Folder settings and the index are saved under `%LOCALAPPDATA%\STAGE TOUR\Custom Songs` by default. See `SongAuthoring.md` for chart and audio format details.

For libraries last scanned before v0.6.0, **Scan Songs** checks older MIDI imports for lead Vocals and retries previously skipped folders. When both formats are present, the scanner tries `notes.chart` first and uses `notes.mid` if the text chart fails.

If you move or rename an unchanged song folder, preserve the file timestamps, keep the original drive connected and update any affected library paths before scanning. When the scanner can uniquely match the move against the previous index, it keeps the song ID and saved backing choice. The song keeps its place in playlists, and its existing personal bests carry over if the compiled chart is unchanged.

## Troubleshooting

- If a song is missing, confirm that the original folder still exists and that its library is selected in the game. Run **Scan Songs** and check the scan report, then `BepInEx\LogOutput.log` if you need more detail.
- Each song needs a distinct ID. If you give songs explicit IDs in `song.ini`, make each one unique.
- Backing and stem audio formats are WAV, Ogg Vorbis, Ogg Opus, FLAC, MP3, and AIFF. The bundled decoder handles Opus when a song loads. Bring external drives online before scanning or playing songs stored there.
- Use extracted song folders. The game mixes up to eight numbered drum stems when the song has no combined `drums` file. Numbered vocal stems and separate crowd audio are omitted.
- Custom songs are for local play. Official leaderboards receive only official-song performances.
- If **Custom Songs** disappears after a game update, check `BepInEx\LogOutput.log` for an unsupported build message and use a mod release that lists support for your game build. Record the game build and BepInEx version when reporting a problem.

## License

The project license included in the ZIP covers the plugin and scanner source and the documentation. The bundled Python runtime, Opus dependencies and Carnegie Mellon University's CMUdict pronunciation data carry their own notices. The CMUdict notice is included as `CMUdict-LICENSE.txt` beside the plugin. Use music and charts you created or have permission to use.

The noncommercial license applies to downloads starting with v0.4.4. Earlier copies carry the license they were distributed under.

Clone Hero’s documented folder layout and in-game scanning workflow informed the mod. The chart reader and menu are an independent implementation. [Clone Hero manual](https://wiki.clonehero.net/books/clone-hero-manual/page/scanning-songs)

Encore's public implementation also helped identify Stage Tour's instrument and split-stem compatibility requirements. [Encore v0.5.0](https://github.com/lildale03/stagetour-encore/releases/tag/v0.5.0)
