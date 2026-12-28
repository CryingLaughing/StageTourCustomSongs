# Audio decoder for Windows x64

Build with Visual Studio 2022 C++ Build Tools, a Windows SDK, CMake 3.22 or
newer, and the Windows `tar.exe`. Download these upstream releases into
one folder.

- [libogg 1.3.6](https://downloads.xiph.org/releases/ogg/libogg-1.3.6.tar.gz)
- [Opus 1.6.1](https://downloads.xiph.org/releases/opus/opus-1.6.1.tar.gz)
- [opusfile 0.12](https://downloads.xiph.org/releases/opus/opusfile-0.12.tar.gz)
- [dr_mp3.h, pinned revision dfbebc36](https://raw.githubusercontent.com/mackron/dr_libs/dfbebc36e7a17a0f9511798c1bd77d96f0e74413/dr_mp3.h) (MIT-0). Save the original bytes as dr_mp3.h.

Run this command from the mod source folder.

```powershell
.\Native\Build.ps1 -ArchiveDirectory .\dependency-downloads
```

The script verifies the SHA-256 hashes of the three archives and the pinned header. Its
default output is `release/Native/StageTourOpusDecoder.dll`. Put the DLL
under `Native` inside the mod's plugin directory. Include all three Xiph
license notices when distributing it. [Opus licensing information](https://opus-codec.org/license/)

The DLL links the three Xiph libraries and the MSVC runtime statically.
It also compiles `dr_mp3.h` into the same DLL under the MIT No Attribution
(MIT-0) option in the header. Keep the existing DLL name for both formats.
It decodes local Ogg Opus files to 48 kHz signed 16-bit stereo without
OpusURL, OpenSSL or a separate decoder installation.

For MP3 playback the DLL uses dr_mp3 at the recording's native sample rate.
It accepts Xing or Info headers with recognised LAME, Lavc or Lavf timing
data and trims encoder delay and end padding. Other MP3s use FMOD.
The mod reads the timing data when it opens a loose or packaged audio
stream. Existing library entries need no changes.
