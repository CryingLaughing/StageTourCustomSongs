"""Assemble a source ZIP for STAGE TOUR Custom Songs."""

import argparse
from pathlib import Path, PurePosixPath
import re

from package_windows import LOADER_NOTICES
from package_thunderstore import CMUDICT_NOTICE, OPUS_NOTICES, ROOT, read_manifest, validate_icon, write_zip


SOURCE_FILES = (
    ".gitattributes",
    "BUILD.md",
    "LICENSE",
    "README.md",
    "SongAuthoring.md",
    "build_requirements.txt",
    "manifest.json",
    "package_source.py",
    "package_thunderstore.py",
    "package_windows.py",
    "docs/FirstInstall.txt",
    "docs/PlayerGuide.md",
    "dict/build_pronunciation.py",
    f"dict/{CMUDICT_NOTICE}",
    "dict/LipDictionary.cs",
    "dict/README.md",
    "Native/Build.ps1",
    "Native/CMakeLists.txt",
    "Native/OpusDecoder.c",
    "Native/Mp3Decoder.c",
    "Native/README.md",
    "Runtime/Build.ps1",
    "Runtime/BuildWarning.cs",
    "Runtime/ChartCredits.cs",
    "Runtime/CompilerAttributes.cs",
    "Runtime/CustomSongText.cs",
    "Runtime/CatalogGenres.cs",
    "Runtime/CatalogRecovery.cs",
    "Runtime/CustomSongs.cs",
    "Runtime/DrumActivations.cs",
    "Runtime/IdenticalSongs.cs",
    "Runtime/LongStemMixer.cs",
    "Runtime/FilteredPlaylists.cs",
    "Runtime/FindResetLabel.cs",
    "Runtime/FolderLabels.cs",
    "Runtime/LibraryMetadata.cs",
    "Runtime/LyricPlayback.cs",
    "Runtime/LibraryFilters.cs",
    "Runtime/RatingAudit.cs",
    "Runtime/RatingChart.cs",
    "Runtime/LibraryMenu.cs",
    "Runtime/LibraryFonts.cs",
    "Runtime/MenuMusic.cs",
    "Runtime/MenuShuffle.cs",
    "Runtime/NativeCustomPractice.cs",
    "Runtime/NativeCustomSetlists.cs",
    "Runtime/NativeCustomVocals.cs",
    "Runtime/NativeLibraryView.cs",
    "Runtime/NativePhrases.cs",
    "Runtime/OpusAudio.cs",
    "Runtime/PerformanceBand.cs",
    "Runtime/PerformanceCameras.cs",
    "Runtime/PerformanceCues.cs",
    "Runtime/MoodFit.cs",
    "Runtime/PerformanceMood.cs",
    "Runtime/PerformanceLighting.cs",
    "Runtime/PerformanceDirections.cs",
    "Runtime/SourceDirections.cs",
    "Runtime/PerformanceHands.cs",
    "Runtime/PerformanceReader.cs",
    "Runtime/PerformanceRolls.cs",
    "Runtime/PerformanceVenue.cs",
    "Runtime/PersonalBestStore.cs",
    "Runtime/PlaylistStore.cs",
    "Runtime/PowerPhrases.cs",
    "Runtime/PracticeSections.cs",
    "Runtime/BankPreview.cs",
    "Runtime/PreviewVoice.cs",
    "Runtime/PreviewAudioSource.cs",
    "Runtime/PreviewStemMixer.cs",
    "Runtime/QuickplayArtwork.cs",
    "Runtime/QuickplayCatalog.cs",
    "Runtime/QuickplayPreferences.cs",
    "Runtime/QuickplayEntry.cs",
    "Runtime/QuickplayNavigation.cs",
    "Runtime/QuickplaySearch.cs",
    "Runtime/QuickplayInstrumentPicker.cs",
    "Runtime/QuickplayInstruments.cs",
    "Runtime/QuickplayPersonalBests.cs",
    "Runtime/QuickplayPointerSelection.cs",
    "Runtime/QuickplayRatings.cs",
    "Runtime/RatingIndex.cs",
    "Runtime/ScanRatings.cs",
    "Runtime/SongMetadataIndex.cs",
    "Runtime/SongQuery.cs",
    "Runtime/QuickplayText.cs",
    "Runtime/SettingsEntry.cs",
    "Runtime/BackingMix.cs",
    "Runtime/BackingMatch.cs",
    "Runtime/DrumMixLevel.cs",
    "Runtime/StemMixer.cs",
    "Runtime/StemRouting.cs",
    "Runtime/TourCandidates.cs",
    "Runtime/TourLibraryPicker.cs",
    "Runtime/TourLibraryStore.cs",
    "Runtime/TourPlayback.cs",
    "Runtime/TourSongs.cs",
    "Runtime/VocalIntensity.cs",
    "Runtime/VocalIntensityReader.cs",
    "Runtime/VocalMouthCues.cs",
    "Runtime/TimedLyrics.cs",
    "Tests/PersonalBestProbe.cs",
    "Tests/PlaylistStoreProbe.cs",
    "Tests/ChartCreditsProbe.cs",
    "Tests/ManagedScanner/.gitignore",
    "Tests/ManagedScanner/ManagedScanner.csproj",
    "Tests/ManagedScanner/Program.cs",
    "Tests/TourLibraryProbe.cs",
    "Tests/IdenticalSongsProbe.cs",
    "Tests/LibraryMetadataProbe.cs",
    "Tests/MenuShuffleProbe.cs",
    "Tests/MouthCueProbe.cs",
    "Tests/TimedLyricsProbe.cs",
    "Tests/PerformanceProbe.cs",
    "Tests/NativeMood.cs",
    "Tests/PowerPhrasesProbe.cs",
    "Tests/PracticeSectionsProbe.cs",
    "Tests/RatingChartProbe.cs",
    "Tests/SongMetadataProbe.cs",
    "Tests/CatalogGenresProbe.cs",
    "Tests/CatalogRecoveryProbe.cs",
    "Tests/SongQueryProbe.cs",
    "Tests/SngProbe.cs",
    "Tests/BackingMatchProbe.cs",
    "Tests/DrumMixLevelProbe.cs",
    "Tests/PreviewRangeProbe.cs",
    "Tests/StemRoutingProbe.cs",
    "Tests/VocalIntensityProbe.cs",
    "Tests/dotnet_probe.py",
    "Tests/test_audio_duration.py",
    "Tests/test_chart_accuracy.py",
    "Tests/test_chart_credits.py",
    "Tests/test_chart_performance_equivalence.py",
    "Tests/test_camera_timing.py",
    "Tests/test_chart_timing.py",
    "Tests/test_drum_accuracy.py",
    "Tests/test_drum_motion.py",
    "Tests/test_drum_upgrade.py",
    "Tests/test_duplicate_songs.py",
    "Tests/test_fret_positions.py",
    "Tests/test_identical_songs_reader.py",
    "Tests/test_library_metadata.py",
    "Tests/test_menu_music.py",
    "Tests/test_midi_animation.py",
    "Tests/test_mouth_cues.py",
    "Tests/test_timed_lyrics.py",
    "Tests/test_lyric_camera.py",
    "Tests/test_personal_bests.py",
    "Tests/test_playlist_store.py",
    "Tests/test_performance_cues.py",
    "Tests/test_power_phrases.py",
    "Tests/test_practice_sections.py",
    "Tests/test_song_index.py",
    "Tests/test_rating_chart.py",
    "Tests/test_song_metadata.py",
    "Tests/test_catalog_genres.py",
    "Tests/test_catalog_recovery.py",
    "Tests/test_song_query.py",
    "Tests/test_sng.py",
    "Tests/test_backing_match.py",
    "Tests/test_drum_mix_level.py",
    "Tests/test_preview_range.py",
    "Tests/test_stem_priority.py",
    "Tests/test_stem_routing.py",
    "Tests/test_tour_library.py",
    "Tests/test_vocal_import.py",
    "Tests/test_vocal_percussion.py",
    "Tests/test_vocal_intensity.py",
    "Tests/test_windows_packages.py",
    "Tests/verify_incremental.py",
    "Tools/audio_duration.py",
    "Tools/chart_codec.py",
    "Tools/chart_import.py",
    "Tools/drum_import.py",
    "Tools/drum_motion.py",
    "Tools/fmod_audio.py",
    "Tools/midi_import.py",
    "Tools/song_tool.py",
    "Tools/vocal_import.py",
) + tuple(f"LoaderNotices/{name}" for name in LOADER_NOTICES) + tuple(f"Native/Notices/{notice}" for notice in OPUS_NOTICES)
MACHINE_PATH = re.compile(r"[A-Za-z]:[/\\](?:Users|Games)[/\\]", re.IGNORECASE)


def package(args):
    manifest = read_manifest(ROOT / "manifest.json")
    sources = {PurePosixPath(name): ROOT / name for name in SOURCE_FILES}
    scanner = list((ROOT / "Runtime/Scanner").glob("*.cs"))
    if not scanner:
        raise ValueError("Missing built-in scanner sources in Runtime/Scanner.")
    for path in scanner:
        sources[PurePosixPath("Runtime/Scanner") / path.name] = path
    for entry, path in sources.items():
        if MACHINE_PATH.search(path.read_text(encoding="utf-8-sig")):
            raise ValueError(f"Remove hard-coded machine paths before including {entry}")

    dictionary = ROOT / "dict/Pronunciation.bin"
    with dictionary.open("rb") as resource:
        if resource.read(4) != b"LPD1":
            raise ValueError("Invalid pronunciation dictionary. Rebuild it using dict/build_pronunciation.py.")
    sources[PurePosixPath("dict/Pronunciation.bin")] = dictionary

    if args.icon:
        validate_icon(args.icon)
        sources[PurePosixPath("icon.png")] = args.icon

    output = args.output or ROOT / "release" / f"{manifest['name']}-{manifest['version_number']}-source.zip"
    return write_zip(sources, output)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--icon", type=Path, help="public release icon, 256 x 256 PNG")
    parser.add_argument("--output", type=Path, help="destination ZIP, defaults to the release directory")
    args = parser.parse_args()
    try:
        print(package(args))
    except (OSError, ValueError) as exc:
        parser.exit(1, f"Packaging failed: {exc}\n")


if __name__ == "__main__":
    main()
