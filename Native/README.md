# Opus decoder for Windows x64

Build with Visual Studio 2022 C++ Build Tools, a Windows SDK, CMake 3.22 or
newer, and the Windows `tar.exe`. Download these upstream releases into
one folder.

- [libogg 1.3.6](https://downloads.xiph.org/releases/ogg/libogg-1.3.6.tar.gz)
- [Opus 1.6.1](https://downloads.xiph.org/releases/opus/opus-1.6.1.tar.gz)
- [opusfile 0.12](https://downloads.xiph.org/releases/opus/opusfile-0.12.tar.gz)

Run this command from the mod source folder.

```powershell
.\Native\Build.ps1 -ArchiveDirectory .\dependency-downloads
```

The script checks the archives against the published SHA-256 hashes. Its
default output is `release/Native/StageTourOpusDecoder.dll`. Put the DLL
under `Native` inside the mod's plugin directory. Include all three Xiph
license notices when distributing it. [Opus licensing information](https://opus-codec.org/license/)

The DLL links the three Xiph libraries and the MSVC runtime statically.
It decodes local Ogg Opus files without OpusURL, OpenSSL, or a separate
decoder installation. PCM output is signed 16-bit stereo at 48 kHz.
