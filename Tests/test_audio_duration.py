"""Exercise scanner audio duration, discovery and optional-stem errors."""

import json
from pathlib import Path
from struct import pack
import sys
from tempfile import TemporaryDirectory
import unittest
from unittest.mock import patch
import wave

from verify_incremental import create_fixture

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "Tools"))

from audio_duration import MissingAudioPayload, duration_us, is_ogg_opus
from fmod_audio import AudioInspector
from song_tool import audio_file_identity, compile_package, open_song


def ogg_page(packet, serial, flags, granule=0):
    return pack("<4sBBqIIIBB", b"OggS", 0, flags, granule, serial, 0, 0, 1, len(packet)) + packet


def make_wave(path, seconds, *, rate=8000, channels=1):
    with wave.open(str(path), "wb") as stream:
        stream.setnchannels(channels)
        stream.setsampwidth(2)
        stream.setframerate(rate)
        stream.writeframes(bytes(seconds * rate * channels * 2))


class ClosedNativeInspector:
    def duration_us(self, path):
        raise ValueError(f"Unreadable test audio {path.name}")


class AudioDurationTests(unittest.TestCase):
    def setUp(self):
        temporary = TemporaryDirectory()
        self.addCleanup(temporary.cleanup)
        self.root = Path(temporary.name)

    def test_wave_duration_uses_complete_frames_actually_on_disk(self):
        source = self.root / "truncated.wav"
        make_wave(source, 2, rate=44100, channels=2)
        self.assertEqual(duration_us(source), 2_000_000)
        with source.open("r+b") as stream:
            stream.truncate(44 + 44100 * 4 + 3)
        self.assertEqual(duration_us(source), 1_000_000)

    def test_aiff_uses_present_samples_and_rejects_an_empty_sound_chunk(self):
        source = self.root / "short.aiff"
        rate, count = 8000, 16000
        # An 80-bit AIFF sample rate uses an explicit mantissa and biased exponent.
        common = pack(">HIHHQ", 1, count, 16, 16383 + 12, rate << (63 - 12))
        metadata = b"AIFF" + pack(">4sI", b"COMM", len(common)) + common
        sound_header = pack(">4sIII", b"SSND", 8 + count * 2, 0, 0)
        prefix = pack(">4sI", b"FORM", len(metadata) + len(sound_header) + count * 2) + metadata + sound_header
        source.write_bytes(prefix + bytes(count * 2))
        self.assertEqual(duration_us(source), 2_000_000)
        source.write_bytes(prefix + bytes(rate * 2))
        self.assertEqual(duration_us(source), 1_000_000)
        source.write_bytes(prefix)
        with self.assertRaisesRegex(MissingAudioPayload, "no audio data"):
            duration_us(source)

    def test_flac_streaminfo_alone_is_not_audio(self):
        source = self.root / "header-only.flac"
        packed = 44100 << 44 | 88200
        info = b"fLaC\x80\x00\x00\x22" + bytes(10) + pack(">Q", packed) + bytes(16)
        source.write_bytes(info)
        with self.assertRaisesRegex(MissingAudioPayload, "before its audio frames"):
            duration_us(source)

    def test_vorbis_uses_its_granule_and_ignores_metadata_stream_at_tail(self):
        source = self.root / "vorbis.ogg"
        identification = b"\x01vorbis" + bytes(5) + pack("<I", 48000)
        source.write_bytes(ogg_page(identification, 1, 2)
                           + ogg_page(b"sample", 1, 4, 96000)
                           + ogg_page(b"metadata", 2, 4, 144000))
        self.assertEqual(duration_us(str(source)), 2_000_000)
        self.assertFalse(is_ogg_opus(source))

    def test_opus_can_follow_other_bos_pages_in_an_ogg_file(self):
        source = self.root / "multiplexed.ogg"
        source.write_bytes(ogg_page(b"\x80theora", 1, 2)
                           + ogg_page(b"OpusHead" + bytes(11), 2, 2)
                           + ogg_page(b"data", 2, 4, 96000))
        self.assertIsNone(duration_us(source))
        self.assertTrue(is_ogg_opus(source))
        inspector = AudioInspector(self.root)
        with patch.object(inspector, "_opus_duration", return_value=2_000_000) as decoder:
            self.assertEqual(inspector.duration_us(source), 2_000_000)
            decoder.assert_called_once_with(source.resolve())

    def test_opus_signature_is_not_taken_from_later_data_pages(self):
        source = self.root / "false-opus.ogg"
        source.write_bytes(ogg_page(b"\x80theora", 1, 2) + ogg_page(b"OpusHead", 1, 4))
        self.assertFalse(is_ogg_opus(source))

    def compile(self, folder):
        source, ini, _, chart, paths = open_song(folder)
        identifier, files, _ = compile_package(source, ini, chart, paths, audio_file_identity(paths),
                                                ClosedNativeInspector(), None)
        return source.warnings, json.loads(files["audio.sources.json"]), json.loads(files["manifest.json"])["Songs"][identifier]

    def test_invalid_count_in_is_omitted_with_warning(self):
        folder = create_fixture(self.root / "Song")
        missing = folder / "count-in.ogg"
        original = b"Unreadable optional clip"
        missing.write_bytes(original)
        warnings, stems, entry = self.compile(folder)
        self.assertEqual(set(stems), {"song"})
        self.assertTrue(any("unreadable optional count-in" in warning for warning in warnings))
        self.assertEqual(entry["Song"]["SongLength"], 8000)
        self.assertEqual(missing.read_bytes(), original)

    def test_count_in_alone_is_not_playable_music(self):
        folder = create_fixture(self.root / "Song")
        (folder / "song.wav").rename(folder / "count-in.wav")
        with self.assertRaisesRegex(ValueError, "No original song or instrument audio was found"):
            self.compile(folder)

    def test_legacy_and_split_stems_can_use_different_sample_rates(self):
        folder = create_fixture(self.root / "Song")
        (folder / "song.wav").rename(folder / "guitar.wav")
        make_wave(folder / "drums_10.WAV", 2, rate=48000)
        make_wave(folder / "DRUMS2.wav", 3, rate=44100, channels=2)
        make_wave(folder / "count-in.wav", 9)
        warnings, stems, entry = self.compile(folder)
        self.assertEqual(set(stems), {"guitar", "drums", "count-in"})
        self.assertEqual([Path(path).name for path in stems["drums"]], ["DRUMS2.wav", "drums_10.WAV"])
        self.assertFalse(warnings)
        self.assertEqual(entry["Song"]["SongLength"], 8000)

    def test_bad_split_drums_can_fall_back_to_original_backing(self):
        folder = create_fixture(self.root / "Song")
        make_wave(folder / "drums1.wav", 2)
        (folder / "drums_2.ogg").write_bytes(b"Unreadable split stem")
        warnings, stems, entry = self.compile(folder)
        self.assertEqual(set(stems), {"song"})
        self.assertTrue(any("Ignored split drum audio" in warning for warning in warnings))
        self.assertEqual(entry["Song"]["SongLength"], 8000)

    def test_missing_original_required_audio_still_fails(self):
        folder = create_fixture(self.root / "Song")
        original = folder / "song.wav"
        original.write_bytes(b"Unreadable required backing track")
        with self.assertRaisesRegex(ValueError, "Cannot read original song audio"):
            self.compile(folder)


if __name__ == "__main__":
    unittest.main()
