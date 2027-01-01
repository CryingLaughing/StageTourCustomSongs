# Building STAGE TOUR Custom Songs

Custom Songs 0.6.39 supports the Windows x64 Steam builds `27382270` and `27266962`. A new hash triggers a red main-menu warning and the plugin still attempts to load. The plugin checks the SHA-256 of `StageTour_Data\il2cpp_data\Metadata\global-metadata.dat`. Check the native interfaces and test any new Steam build before adding its fingerprint.

## Build the plugin and decoder

Install a .NET SDK with C# 11 support. Use a local copy of the game with [BepInEx 6.0.0-be.793 for Windows x64 Unity IL2CPP][loader]. Launch it once through Steam to generate `BepInEx\interop`, then close the game. The compiler reads those assemblies from the game directory.

Run the following commands from the source root. Set `$GameRoot` to the folder containing `StageTour.exe`. Follow [Native/README.md](Native/README.md) to install the C++ build tools and put the three decoder source archives and the pinned `dr_mp3.h` header in `dependency-downloads`.

```powershell
$GameRoot = 'X:\SteamLibrary\steamapps\common\STAGE TOUR'
New-Item -ItemType Directory -Force -Path .\release | Out-Null
.\Runtime\Build.ps1 -GameRoot $GameRoot -OutputPath (Join-Path $PWD 'release\CustomSongs.dll')
.\Native\Build.ps1 -ArchiveDirectory .\dependency-downloads
```

`CustomSongs.dll` includes the C# scanner from `Runtime/Scanner`, the pronunciation table and the CMUdict licence. To reproduce the table from the pinned wheel, follow the [dictionary build instructions](dict/README.md). The native build produces `release/Native/StageTourOpusDecoder.dll` for both Opus and MP3 playback. Distribute it with the matching plugin.

## Run the tests

The packaging scripts, tests and reference tools in `Tools` use Python 3.12 and its standard library. Players do not need Python. The managed scanner test harness also needs the .NET 6 runtime. It uses the scanner sources from the plugin and runs outside the game.

```powershell
py -3.12 -m unittest discover -s .\Tests -p 'test_*.py'
$Decoder = (Resolve-Path .\release\Native\StageTourOpusDecoder.dll).Path
dotnet build .\Tests\ManagedScanner -c Release "-p:OpusDecoder=$Decoder"
py -3.12 .\Tests\verify_incremental.py .\Tests\ManagedScanner\bin\Release\net6.0\ManagedScanner.exe $GameRoot .\build\scan-check
```

The incremental test generates temporary charts and silent audio to check scan results, backing selection, cache reuse, library moves and recovery after an interrupted scan. To compare the Python reference implementation, run the last command again with `.\Tools\song_tool.py` as the first argument to `verify_incremental.py`.

### Check split drum playback

Use a real chart with numbered drum files and a separate backing track. In an isolated profile, compare Quickplay with a copy that has one premixed drum file. Load one copy at a time to avoid duplicate filtering. Check the start, a dense passage, a restart and a seek in Practice. Compare the recorded drum hits against the backing at the same song times. Playback counters alone can differ by a mixer block. Check that the drum mix plays as a stream and closes without errors when returning to the library.

In Practice, select a section well into a multitrack song. Check the first pass separately from the first repeat at 80% and 100%. Compare individual playback positions, including muted instruments, then verify audible parts against the original recordings. The backing track can match the chart while other tracks disagree. Check that the selected speed applies before the first playable note and remains correct after a loop and a return to full speed.

Also record the library preview and compare it with the same passage in Quickplay. Use a nonzero preview start and a passage where the drums and another instrument are both audible. Decode the reference files continuously from the start before trimming. Compare the relative timing of each stem in several windows. Silent intros can confirm seek positions and playback clocks, but cannot establish audible sync. Repeat with a backing vocal layered over the main recording and with Opus alongside a file-backed stem.

### Check profile XP on a game update

Use a separate offline profile. Compare the change in profile XP for identical official and custom results. Check solo instruments, vocals with and without a full combo, and bands of two to four players. Round only after applying the band multiplier. For example, 53 Expert Lead hits at 100% accuracy with a full combo earn 17 XP. Ten Beginner vocal phrases with a full combo earn 62 XP after rounding 62.5 to even.

Check that a replay earns XP again, processing the same result twice awards it once, and Practice and fully disabled results give none. Tour should award its own XP once. Turn **Custom Song XP** off in **Settings → Custom Songs → Custom Song Options** and repeat with custom and official songs. Only the custom profile XP award should stop. Check that scores, Tour progress and campaign rewards still apply. Restart to verify the total persists and no custom IDs appear in official song or practice records.

### Check playback timing and compatibility

Compare the second and later power phrases, solos and drum ranges with their source timestamps. The scanner stores instrumental ranges relative to the previous start. `NativePhrases` converts them to gaps from the previous end on the playback copy, after difficulty selection and drum activation generation. Vocal ranges already use the game’s format. Check that the cached chart and score revision remain unchanged.

Check all four **Custom Song Options** on a fresh profile and after a restart. Test the menu with and without playable custom songs. In Standard Quickplay, change one player’s instrument, join a second player and check the song list and search results. Check compatibility with the main Stage Tour Enhancement Mod both alone and alongside Rebinding. The separate Stage Tour Custom Charts add-on should trigger a warning and disable Custom Songs for the session.

## Assemble the ZIPs

Use the tested DLLs and the 256 × 256 release icon. The Thunderstore package uses [BepInExPack IL2CPP 6.0.788](https://thunderstore.io/c/stage-tour/p/BepInEx/BepInExPack_IL2CPP/) as a manager dependency. The packaging script replaces the marked manual installation section in `README.md` with profile instructions. Keep the markers around the manual steps and their link definitions when updating the README.

```powershell
py -3.12 .\package_thunderstore.py --plugin .\release\CustomSongs.dll `
    --opus-decoder .\release\Native\StageTourOpusDecoder.dll --icon .\icon.png
py -3.12 .\package_source.py --icon .\icon.png
```

The scripts write and verify both archives in `release`. Use the verified Thunderstore package as the input to both Windows ZIPs. For FULL, put the [unmodified BepInEx #793 ZIP][loader] in the source root. Omit the `--bepinex` argument to build MOD-ONLY alone.

```powershell
py -3.12 .\package_windows.py --thunderstore .\release\StageTourCustomSongs-0.6.39-thunderstore.zip `
    --bepinex ".\BepInEx-Unity.IL2CPP-win-x64-6.0.0-be.793+dbc82f0.zip" --output-dir .\release\windows
```

Verify a clean FULL install, a MOD-ONLY upgrade and a separate manager profile. Check **Settings → Custom Songs → Scan Songs** and **Retry Song** with only the two release DLLs and the appropriate loader. Keep the test harness, reference tools, game assets and user files out of player downloads.

## Licences and notices

- The project uses the PolyForm Noncommercial License 1.0.0. Retain the required attribution notice when redistributing the mod.
- Include the [CMUdict notice](dict/CMUdict-LICENSE.txt) beside the plugin and the three [Xiph licence notices](Native/README.md) with the audio decoder. The pinned [dr_mp3 header](Native/README.md) uses its MIT-0 option.
- Before redistributing FULL, read the [first-install terms](docs/FirstInstall.txt). Distribute the exact upstream licence texts and [corresponding library sources](https://github.com/CryingLaughing/StageTourCustomSongs/releases/download/v0.6.39/BepInEx-6.0.0-be.793-Library-Sources.zip) with it.

[loader]: https://builds.bepinex.dev/projects/bepinex_be/793/BepInEx-Unity.IL2CPP-win-x64-6.0.0-be.793%2Bdbc82f0.zip
