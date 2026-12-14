# Building STAGE TOUR Custom Songs

Build on 64-bit Windows with the Steam build of STAGE TOUR listed under [Compatibility](README.md#compatibility) and the [Windows x64 Unity IL2CPP build of BepInEx `6.0.0-be.793`](https://builds.bepinex.dev/projects/bepinex_be/793/BepInEx-Unity.IL2CPP-win-x64-6.0.0-be.793%2Bdbc82f0.zip). Launch the game once through Steam with BepInEx installed to generate the `BepInEx\interop` assemblies. The build uses those local references. Install a .NET SDK with C# 11 support and 64-bit CPython 3.12. The scanner build configuration uses CPython 3.12.16 and PyInstaller 6.22.3.

v0.6.19 checks the SHA-256 of `StageTour_Data\il2cpp_data\Metadata\global-metadata.dat` before enabling the mod. The accepted fingerprints correspond to Steam builds `27382270` and `27266962`. Updating the fingerprint for another game build requires checking its native interfaces and testing the mod against that build.

Run these PowerShell commands from the extracted source directory. Replace `X:\SteamLibrary\steamapps\common\STAGE TOUR` with the folder containing `StageTour.exe`.

```powershell
$GameRoot = 'X:\SteamLibrary\steamapps\common\STAGE TOUR'
New-Item -ItemType Directory -Force -Path .\release | Out-Null
.\Runtime\Build.ps1 -GameRoot $GameRoot -OutputPath (Join-Path $PWD 'release\CustomSongs.dll')
```

The plugin build embeds `dict/Pronunciation.bin` and the CMUdict license from the source tree. No dictionary download is needed to compile or play. To reproduce the data from the pinned wheel, follow the [dictionary build instructions](dict/README.md).

## Build the scanner executable

The scanner uses Python's standard library and reads supported audio through the game installation when it needs native FMOD metadata. Use an isolated Python environment for the Windows one-file build.

```powershell
py -3.12 -m venv .build-env
$BuildPython = (Resolve-Path .\.build-env\Scripts\python.exe).Path
& $BuildPython -m pip install -r .\build_requirements.txt
New-Item -ItemType Directory -Force -Path .\build | Out-Null
& $BuildPython -m PyInstaller --clean --noconfirm --onefile --noupx `
    --name StageTourSongTool --paths .\Tools --specpath .\build `
    --workpath .\build\pyinstaller --distpath .\release\Scanner .\Tools\song_tool.py
& .\release\Scanner\StageTourSongTool.exe --help
```

Run the scanner regression to check folder discovery, automatic backing selection, index reuse, relocation, ordered parallel imports and recovery after an interrupted batch. It generates temporary charts and silent audio in its scratch directory. The chart compiler and audio metadata tests run without the game. The vocal tests check compiled syllables, pitches, phrase boundaries, power, and whether an invalid vocal track leaves other parts playable.

Large imports use up to four worker processes for chart compilation. The parent installs packages in folder order. Keep the scanner entry point guarded by `multiprocessing.freeze_support()` for the packaged executable.

The unit tests also use the .NET SDK to exercise the lip sync generator on temporary vocal charts. They do not need a game installation or a song library.

```powershell
& $BuildPython .\Tests\verify_incremental.py .\release\Scanner\StageTourSongTool.exe $GameRoot .\.build\scan-check
& $BuildPython -m unittest discover -s .\Tests -p 'test_*.py'
```

The console build lets the plugin receive scan progress through standard output. For packaging, combine the `LICENSE.txt` from the CPython installation that built the scanner with the notices for the dependencies it bundles. The published Windows build includes the [CPython 3.12.16 notices](https://github.com/python/cpython/blob/v3.12.16/Doc/license.rst), [OpenSSL 3.5.9 license](https://github.com/openssl/openssl/blob/openssl-3.5.9/LICENSE.txt), and [libffi notice from CPython's Windows build dependency](https://github.com/libffi/libffi/blob/v3.4.4/LICENSE). Match the notices to your build if it uses other dependencies or versions.

```powershell
$RuntimeLicense = & $BuildPython -c "from pathlib import Path; import sys; print(Path(sys.base_prefix) / 'LICENSE.txt')"
$PythonLicense = Join-Path (Resolve-Path .\build).Path 'Python-LICENSE.txt'
Get-Content -Raw -LiteralPath $RuntimeLicense, .\build\CPython-license.rst, .\build\OpenSSL-LICENSE.txt, .\build\libffi-LICENSE.txt |
    Set-Content -LiteralPath $PythonLicense -Encoding utf8
```

## Assemble the ZIPs

Build the bundled Opus DLL using the instructions in [Native/README.md](Native/README.md). Use an original 256 × 256 `icon.png` for the release. The Thunderstore ZIP includes the plugin, scanner, decoder, license notices and documentation. The source ZIP contains the build scripts and editable source files.

```powershell
& $BuildPython .\package_thunderstore.py --plugin .\release\CustomSongs.dll `
    --scanner .\release\Scanner\StageTourSongTool.exe --icon .\icon.png `
    --opus-decoder .\release\Native\StageTourOpusDecoder.dll --python-license $PythonLicense
& $BuildPython .\package_source.py --icon .\icon.png
```

The scripts write their ZIPs to `release` and verify each archive. Use the verified Thunderstore archive to build the Windows downloads. For FULL, download the [unmodified BepInEx archive](https://builds.bepinex.dev/projects/bepinex_be/793/BepInEx-Unity.IL2CPP-win-x64-6.0.0-be.793%2Bdbc82f0.zip). Keep the exact upstream license texts and the [corresponding library sources](https://github.com/CryingLaughing/StageTourCustomSongs/releases/download/v0.6.19/BepInEx-6.0.0-be.793-Library-Sources.zip) with the distribution. Check the [first-install terms](docs/FirstInstall.txt) before redistributing any loader files.

```powershell
& $BuildPython .\package_windows.py --thunderstore .\release\StageTourCustomSongs-0.6.19-thunderstore.zip --bepinex ".\BepInEx-Unity.IL2CPP-win-x64-6.0.0-be.793+dbc82f0.zip" --output-dir .\release\windows
```

Omit `--bepinex` to build MOD-ONLY alone. Verify a clean FULL install and an upgrade with MOD-ONLY. Never include the loader, development probes, game assets or user files in MOD-ONLY or the Thunderstore archive.

## License provenance

- The mod sources and documentation are under the included PolyForm Noncommercial License 1.0.0. Keep the project's required attribution notice with redistributed copies.
- The pronunciation table derives from Carnegie Mellon University's CMUdict. The [CMUdict notice](dict/CMUdict-LICENSE.txt) is embedded in the DLL and included beside the plugin in the Windows ZIP.
- The scanner bundles CPython and portions of its standard library. The install ZIP includes the Python runtime license and its dependency notices as `Scanner/Python-LICENSE.txt`. [Python 3.12 license](https://docs.python.org/3.12/license.html)
- The frozen scanner uses the standard unmodified PyInstaller bootloader. PyInstaller's bundling exception allows the generated executable to use the project's license while retaining the notices of bundled dependencies. [PyInstaller license](https://pyinstaller.org/en/stable/license.html)
