# Embedded pronunciation dictionary

`Pronunciation.bin` contains 126,052 primary English pronunciations from Carnegie Mellon University's [CMUdict](https://github.com/cmusphinx/cmudict). The generator keeps the unnumbered pronunciation of each word, removes stress digits and maps ARPABET phones to the mouth shapes below. The pronunciation data retains its [CMUdict license](CMUdict-LICENSE.txt). Include that notice with copies of the data.

[Runtime/Build.ps1](../Runtime/Build.ps1) embeds the table and its license in the plugin. Normal builds and playback use these files offline.

## Reproducing the data

To regenerate the table and license, run these commands from the source root. The script verifies the SHA-256 checksums of the wheel and its dictionary before writing either file. It reads only `cmudict/data/cmudict.dict` and `cmudict/data/LICENSE` from the wheel.

```powershell
py -3.12 -m pip download --no-deps --only-binary=:all: --dest .\build-deps cmudict==1.1.3
py -3.12 .\dict\build_pronunciation.py --wheel .\build-deps\cmudict-1.1.3-py3-none-any.whl
```

The expected SHA-256 of `Pronunciation.bin` is `eb8876b89e71de3bb2dea0d9b0376c43a2dea492e816875d14bf080e1d68d1ea`.

## Lookup and format

`LipDictionary.Lookup` loads the table on the first lookup and compares lowercase keys by ordinal value. A match returns the packed entry's decoded phone IDs. If the word is absent or its vowel count differs from the number of charted syllables, the generator uses pose 13 for each timed syllable.

| IDs | ARPABET phones and use |
| --- | --- |
| 0, 1, 2, 3, 4, 5 | `AA/AE`, `EH`, `AH`, `AO`, `UH/UW`, `IH/IY` |
| 6, 7, 8, 9, 10 | `R`, `W`, `S/Z`, `F/V`, `TH/DH` |
| 11, 12, 13, 14, 15 | `M/B/P`, `SH/ZH/CH/JH`, schwa fallback, `G/K/NG`, `L/N/T/D` |
| 16, 17, 18 | `AY` poses 0→5, `EY` poses 1→5, `OY` poses 3→5 |
| 19, 20 | `AW` poses 0→4, `OW` poses 3→4 |
| 21 | `HH/Y`, consonants without a dedicated native pose |
| 22 | `ER`, a vowel using native pose 6 |

The binary begins with the `LPD1` signature, a little-endian word count, a maximum key length, and a table of offsets for groups of 16 sorted words. Each record has three bytes for the shared prefix length, appended suffix length, and phone count. The ASCII suffix follows, then the phone IDs packed in five-bit units starting at the low bit. Each new group starts with a complete key, which permits binary search and bounded local decoding.
