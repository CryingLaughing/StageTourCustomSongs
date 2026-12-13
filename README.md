# ![STAGE TOUR Custom Songs][banner]

Play your **Clone Hero library in STAGE TOUR**. Scan your existing song folders once, then browse them alongside the official songs in Quickplay. Play solo or with up to four people on one PC. Bring your own charts and audio.

[Player guide][guide] · [Steam quick start][steam] · [Release notes][releases] · [Update or uninstall][update] · [Report a bug][issues]

## Download for Windows

**v0.6.1** · Windows x64 · STAGE TOUR on Steam, build `27266962`

Choose **one** ZIP. Both include the same version of Custom Songs.

| First STAGE TOUR mod | Already have BepInEx? |
| :---: | :---: |
| [![Download FULL for Windows][full-button]][full] | [![Download MOD-ONLY for Windows][mod-button]][mod] |
| **FULL** includes BepInEx. Use this for a fresh installation. | **MOD-ONLY** adds or updates Custom Songs if you have [Rebinding][rebind], Custom Songs or a compatible loader. |

Read the [first-install terms][terms] before using FULL. If you find an unfamiliar `winhttp.dll`, `dotnet` folder or loader, [check your setup][install] before replacing files.

This is an unofficial mod for local play. Using it may breach the game's licence or the [Steam Subscriber Agreement](https://store.steampowered.com/subscriber_agreement/). Custom songs stay out of online play, official leaderboards and Tour.

## Install and add a song library

1. **Find the game folder.** Close STAGE TOUR. In your Steam Library, right-click **STAGE TOUR → Manage → Browse local files**.
2. **Extract the ZIP** into the folder containing `StageTour.exe`. Merge the `BepInEx` folders. When updating, replace matching Custom Songs files and leave your other mods and settings in place.
3. **Add your library.** Launch through Steam. Open **Settings → Custom Songs → Add Song Folder**, browse to your main songs folder and choose **Add This Folder**. The scanner checks subfolders too.
4. **Select Scan Songs.** Once it finishes, open **Quickplay → Find** and search for a song you know. Keep the original files available for playback.

Scan again after adding, editing, moving or removing songs. The game remembers the results between launches. [See the illustrated setup guide][scan] for additional libraries and backing audio choices.

| Quickplay with 9,050 songs | Four players on one PC |
| :---: | :---: |
| [![Quickplay filters showing 8,955 custom songs alongside 95 official songs. Custom titles are blurred.][filters]][filters] | [![Lead, Groove, Pro Drums and Drums playing together in Quickplay.][band]][band] |

## What you can play

- **Quickplay** lets each player choose an available part and difficulty. Highlight a song for a preview. In **Sort & Filter**, both sources start enabled. Turn off **Official songs** to see just your imports.
- **Playlists** can mix custom and official songs. Open **More Info → Playlists** to build a set. Each song needs to support everyone's chosen parts and difficulties.
- **Vocals and Karaoke** use timed MIDI vocals. Sing with the band in Quickplay or choose solo Karaoke to mute a separate vocal track. The singer's mouth follows timed lyrics automatically. Lip sync is approximate and adds no files to your library.
- **Judgements and Practice** are solo instrument modes. Check your timing in Judgements or slow down and loop a section in Practice.
- **Personal bests** are local. Finish a solo Standard Quickplay or Judgements run at normal speed without note modifiers. Open **More Info → Intensities** to compare results by instrument and difficulty.

Need different controls? [STAGE TOUR Rebinding][rebind] adds keyboard, gamepad, guitar, drum and MIDI bindings under **Settings → Controls**. The two mods share BepInEx. If either is already installed, use **MOD-ONLY** for the other.

## Compatibility

| Part | Supported charts |
| --- | --- |
| Lead and Groove | Five-fret guitar and bass, including open notes and taps. Groove uses rhythm guitar when bass has no playable part. |
| Drums and Pro Drums | Four pads and kick, with cymbal information for Pro Drums. Five-lane charts convert to the native layout. Expert+ appears when the chart has extra kick notes. |
| Vocals | An authored `PART VOCALS` track in `notes.mid` with notes, lyrics and phrases. Karaoke also needs a separate vocal stem and backing audio. |

Use extracted folders with `notes.chart` or `notes.mid` and audio in WAV, Ogg Vorbis, Opus, FLAC, MP3 or AIFF. The scanner tries `notes.chart` first and can fall back to MIDI. Missing instrument parts and difficulties are greyed out and skipped. Custom Arcade, six-fret, keys and harmony parts are unsupported.

FULL includes **BepInEx 6.0.0-be.793** for Windows x64, Unity IL2CPP. This release targets Unity `6000.3.19f1`. The mod stays inactive if the game's metadata differs from the supported build.

[Supported charts and audio][formats] · [Chart authoring][authoring] · [Build from source][build] · [Standalone BepInEx loader][loader]

## Troubleshooting

**No Custom Songs menu?** Check that `BepInEx` sits beside `StageTour.exe`, with no extra folder in between. After a game update, check `BepInEx\LogOutput.log` for an unsupported build message.

**Missing a song?** Connect the drive, check your library folders, then run **Scan Songs** and open **View Scan Report** in Custom Songs. In Quickplay, use **Reset Filters** to restore both sources.

**Still stuck?** [Check common fixes][help] or [open a GitHub issue][issues]. Include your mod version, game build, BepInEx version, steps to reproduce and any scan message. Remove personal paths from logs and leave out music files and your library index.

## License

**Free for noncommercial community use.** The PolyForm Noncommercial License 1.0.0 permits noncommercial use, modification, and sharing with the required attribution and license notices. Commercial use requires separate permission. [Read the license](https://github.com/CryingLaughing/StageTourCustomSongs/blob/main/LICENSE).

The project license included in the ZIP covers the plugin and scanner source and the documentation. The bundled Python runtime, Opus dependencies and Carnegie Mellon University's CMUdict pronunciation data carry their own notices. The CMUdict notice is included as `CMUdict-LICENSE.txt` beside the plugin. Use music and charts you created or have permission to use.

The noncommercial license applies to downloads starting with v0.4.4. Earlier copies carry the license they were distributed under.

Clone Hero’s documented folder layout and in-game scanning workflow informed the mod. The chart reader and menu are an independent implementation. [Clone Hero manual](https://wiki.clonehero.net/books/clone-hero-manual/page/scanning-songs)

Encore's public implementation also helped identify Stage Tour's instrument and split-stem compatibility requirements. [Encore v0.5.0](https://github.com/lildale03/stagetour-encore/releases/tag/v0.5.0)

[banner]: https://raw.githubusercontent.com/CryingLaughing/StageTourCustomSongs/main/docs/images/custom-songs.png
[guide]: https://github.com/CryingLaughing/StageTourCustomSongs/blob/main/docs/PlayerGuide.md
[releases]: https://github.com/CryingLaughing/StageTourCustomSongs/releases/latest
[update]: https://github.com/CryingLaughing/StageTourCustomSongs/blob/main/docs/PlayerGuide.md#update-or-uninstall
[issues]: https://github.com/CryingLaughing/StageTourCustomSongs/issues
[full-button]: https://raw.githubusercontent.com/CryingLaughing/StageTourCustomSongs/main/docs/images/download-full.svg
[mod-button]: https://raw.githubusercontent.com/CryingLaughing/StageTourCustomSongs/main/docs/images/download-mod-only.svg
[full]: https://github.com/CryingLaughing/StageTourCustomSongs/releases/download/v0.6.1/StageTourCustomSongs-0.6.1-FULL-First-Install-Includes-BepInEx-win-x64.zip
[mod]: https://github.com/CryingLaughing/StageTourCustomSongs/releases/download/v0.6.1/StageTourCustomSongs-0.6.1-MOD-ONLY-Update-win-x64.zip
[rebind]: https://github.com/CryingLaughing/StageTourRebinding
[terms]: https://github.com/CryingLaughing/StageTourCustomSongs/blob/v0.6.1/docs/FirstInstall.txt
[install]: https://github.com/CryingLaughing/StageTourCustomSongs/blob/main/docs/PlayerGuide.md#install-on-windows
[scan]: https://github.com/CryingLaughing/StageTourCustomSongs/blob/main/docs/PlayerGuide.md#add-your-songs
[filters]: https://raw.githubusercontent.com/CryingLaughing/StageTourCustomSongs/main/docs/images/filters.jpg
[band]: https://raw.githubusercontent.com/CryingLaughing/StageTourCustomSongs/main/docs/images/four-player.jpg
[formats]: https://github.com/CryingLaughing/StageTourCustomSongs/blob/main/docs/PlayerGuide.md#which-charts-work
[authoring]: https://github.com/CryingLaughing/StageTourCustomSongs/blob/main/SongAuthoring.md
[build]: https://github.com/CryingLaughing/StageTourCustomSongs/blob/main/BUILD.md
[loader]: https://builds.bepinex.dev/projects/bepinex_be/793/BepInEx-Unity.IL2CPP-win-x64-6.0.0-be.793%2Bdbc82f0.zip
[help]: https://github.com/CryingLaughing/StageTourCustomSongs/blob/main/docs/PlayerGuide.md#troubleshooting
[steam]: https://steamcommunity.com/sharedfiles/filedetails/?id=3854807416
