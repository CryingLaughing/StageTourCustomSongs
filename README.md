# STAGE TOUR Custom Songs

Play your own five-fret Lead charts in local solo Quickplay on the Windows Steam release of STAGE TOUR. Choose one or more Clone Hero song folders in-game. The mod indexes the charts and STAGE TOUR streams the original audio from those folders.

## Compatibility

- STAGE TOUR Steam build `27266962` for Windows x64, Unity `6000.3.19f1` IL2CPP.
- Install the Windows x64 Unity IL2CPP build of **BepInEx `6.0.0-be.793`** separately. [BepInEx build archive](https://builds.bepinex.dev/projects/bepinex_be) · [IL2CPP installation guide](https://docs.bepinex.dev/master/articles/user_guide/installation/unity_il2cpp.html)
- The mod supports the Easy, Medium, Hard, and Expert Lead charts supplied by the song author. It reads Clone Hero `notes.chart` and `notes.mid` files and skips open notes.

## Install and add a song library

1. Install BepInEx in the folder containing `StageTour.exe`.
2. Extract the ZIP into that same folder. The mod goes under `BepInEx\plugins\StageTourCustomSongs`.
3. Launch STAGE TOUR and open **Settings → General → Custom Songs**. Use **Add Folder** for each library you want to scan. To try the bundled **First Light** song, choose **Add Example Song Folder** in the folder browser.
4. Select **Scan Songs**. The scan summary includes its results and the number of open notes skipped. Open **View Scan Issues** if any songs need attention.
5. In solo **Quickplay**, open **Custom Songs** and select a song. You can also choose **Play Custom Songs** in the Custom Songs settings. The game opens its normal difficulty selection.

The game reuses the saved index when you launch it again. Select **Scan Songs** after adding, moving, or editing songs or changing the list of folders. Folder settings and the index are saved under `%LOCALAPPDATA%\STAGE TOUR\Custom Songs` by default. See `SongAuthoring.md` for chart and audio format details.

## Troubleshooting

- If a song is missing, confirm that the original folder still exists and that its library is selected in the game. Run **Scan Songs** and check the scan report, then `BepInEx\LogOutput.log` if you need more detail.
- Each song needs a distinct ID. If you give songs explicit IDs in `song.ini`, make each one unique.
- Backing and stem audio formats are WAV, Ogg Vorbis, FLAC, MP3, and AIFF. Bring external drives online before scanning or playing songs stored there.
- Use extracted song folders. The scanner reports songs that only have unsupported audio, such as Opus. Numbered drum and vocal parts and separate crowd audio are omitted, which may leave some mixes incomplete.
- Custom songs are local solo play. The mod keeps them out of the stock catalog and does not submit custom performances to official leaderboards.
- A game update can change the runtime interfaces used by the plugin. Record the game build and BepInEx version when reporting a problem.

## License

The plugin, scanner code, original example, and documentation are under the MIT license included in the ZIP. The scanner bundles the Python runtime under its own license, included alongside the executable. Use music and charts you created or have permission to use.

Clone Hero’s documented folder layout and in-game scanning workflow informed the mod. The chart reader and menu are an independent implementation. [Clone Hero manual](https://wiki.clonehero.net/books/clone-hero-manual/page/scanning-songs)
