"""Stem priority, numbered vocals and targeted incremental upgrades."""

from contextlib import redirect_stdout
from hashlib import sha256
from io import StringIO
import json
from pathlib import Path
import sys
from tempfile import TemporaryDirectory
from types import SimpleNamespace
import unittest
from unittest.mock import Mock, patch

from test_audio_duration import ClosedNativeInspector, make_wave
from verify_incremental import create_fixture, folders, update_fixture_metadata

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "Tools"))
import song_tool


class StemPriorityTests(unittest.TestCase):
    def setUp(self):
        temporary = TemporaryDirectory()
        self.addCleanup(temporary.cleanup)
        self.root = Path(temporary.name).resolve()
        self.library = self.root / "Songs"
        self.library.mkdir()
        self.song = create_fixture(self.library / "Test")
        folders(self.root, self.library)
        self.inspector = ClosedNativeInspector()

    def select(self, backing=None, **metadata):
        return song_tool.select_audio_sources(self.song, SimpleNamespace(metadata=metadata),
                                              backing, inspector=self.inspector)

    def compile(self):
        source, ini, _, chart, paths = song_tool.open_song(self.song)
        identifier, files, _ = song_tool.compile_package(
            source, ini, chart, paths, song_tool.audio_file_identity(paths), self.inspector, None)
        song = json.loads(files["manifest.json"])["Songs"][identifier]["Song"]
        return json.loads(files["audio.sources.json"]), song["SongLength"], source.warnings

    def test_stem_priority_needs_no_duration_probes(self):
        roles = ("guitar", "bass", "rhythm", "keys", "drums", "vocals", "crowd", "count-in")
        extensions = (".flac", ".wav", ".aiff", ".aif", ".opus", ".ogg", ".mp3")
        for role in roles:
            for extension in reversed(extensions):
                (self.song / (role + extension)).touch()
        with patch.object(song_tool, "audio_duration_us", side_effect=AssertionError("duration probe")):
            self.assertEqual(self.select(guitarstream="Guitar.MP3")["guitar"].name, "guitar.mp3")
            for extension in extensions:
                result = self.select()
                for role in roles:
                    self.assertEqual(result[role].name, role + extension)
                    result[role].unlink()

    def test_saved_backing_then_declared_then_full_length_priority(self):
        for name in ("song.flac", "song.opus", "song.ogg"):
            (self.song / name).touch()
        lengths = {"song.flac": 1, "song.wav": 8, "song.opus": 8, "song.ogg": 8}
        self.inspector = Mock()
        self.inspector.duration_us.side_effect = lambda path: lengths[path.name] * 1_000_000
        self.assertEqual(self.select("song.opus", musicstream="song.ogg")["song"].name, "song.opus")
        self.inspector.duration_us.assert_not_called()
        self.assertEqual(self.select(musicstream="song.ogg")["song"].name, "song.ogg")
        self.assertEqual(self.select()["song"].name, "song.wav")

    def test_split_drums_use_one_encode_per_slot_unless_combined(self):
        for name in ("drums_1.wav", "drums1.wav", "drums_1.mp3", "drums_2.ogg", "DRUMS2.opus"):
            (self.song / name).touch()
        self.assertEqual([path.name for path in self.select()["drums"]], ["drums1.wav", "DRUMS2.opus"])
        declared = self.select(drumstream="drums_1.mp3")
        self.assertEqual([path.name for path in declared["drums"]], ["drums_1.mp3", "DRUMS2.opus"])
        (self.song / "drums.ogg").touch()
        self.assertEqual(self.select(drumstream="drums_1.mp3")["drums"].name, "drums.ogg")

    def test_explicit_vocal_declarations_override_combined_and_split_conventions(self):
        for name in ("vocals.wav", "vocals_1.wav", "vocals1.mp3", "vocals_2.ogg", "vocals2.opus", "singer.wav"):
            (self.song / name).touch()
        combined = self.select()
        self.assertEqual(combined["vocals"].name, "vocals.wav")
        self.assertNotIn("backing-vocals", combined)
        custom = self.select(vocalstream="singer.wav")
        self.assertEqual(custom["vocals"].name, "singer.wav")
        self.assertNotIn("backing-vocals", custom)
        split = self.select(vocalstream="./vocals1.mp3")
        self.assertEqual(split["vocals"].name, "vocals1.mp3")
        self.assertEqual(split["backing-vocals"].name, "vocals2.opus")
        backing = self.select(vocalstream="vocals_2.ogg")
        self.assertEqual(backing["backing-vocals"].name, "vocals_2.ogg")
        self.assertNotIn("vocals", backing)

    def test_numbered_parts_work_independently_and_backing_never_extends_music(self):
        lead, backing = self.song / "vocals_1.wav", self.song / "VOCALS2.wav"
        make_wave(lead, 8)
        make_wave(backing, 15)
        paths, duration, warnings = self.compile()
        self.assertEqual((paths["vocals"], paths["backing-vocals"]), (str(lead), str(backing)))
        self.assertEqual(duration, 8000)
        self.assertFalse(warnings)
        (self.song / "song.wav").unlink()
        lead.unlink()
        paths, duration, _ = self.compile()
        self.assertEqual(paths, {"backing-vocals": str(backing)})
        self.assertEqual(duration, 15000)
        backing.rename(lead)
        self.assertEqual(self.compile()[0], {"vocals": str(lead)})

    def test_damaged_numbered_vocals_do_not_break_other_stems(self):
        for name in ("vocals1.ogg", "vocals_2.ogg"):
            (self.song / name).write_bytes(b"broken")
        paths, duration, warnings = self.compile()
        self.assertEqual(set(paths), {"song"})
        self.assertEqual(duration, 8000)
        self.assertTrue(any("optional backing-vocals" in message for message in warnings))
        (self.song / "song.wav").unlink()
        with self.assertRaises(ValueError):
            self.compile()

    def scan(self):
        with redirect_stdout(StringIO()) as output:
            self.assertEqual(song_tool.scan(self.root, self.inspector, progress_json=True), 0)
        return [json.loads(line) for line in output.getvalue().splitlines()]

    def test_only_unknown_vocal_numbers_are_reported(self):
        for name in ("vocals_1.wav", "vocals2.wav", "vocals_3.wav"):
            make_wave(self.song / name, 8)
        for _ in range(2):
            events = self.scan()
            self.assertEqual(events[-1]["unsupportedNumberedStems"], 1)
            self.assertEqual(events[-1]["foldersWithUnsupportedNumberedStems"], 1)
        (self.song / "vocals_3.wav").unlink()
        self.assertEqual(self.scan()[-1]["unsupportedNumberedStems"], 0)

    def test_old_cache_rechecks_only_affected_folders_once(self):
        untouched = create_fixture(self.library / "Untouched")
        update_fixture_metadata(untouched / "song.ini", id="custom_untouched")
        self.scan()
        make_wave(self.song / "vocals_2.wav", 8)
        records = song_tool.read_cache(self.root)
        for folder in (self.song, untouched):
            details = sorted((p.name, p.stat().st_size, p.stat().st_mtime_ns) for p in folder.iterdir())
            old_stamp = sha256(song_tool.json_content(details)).hexdigest()
            records[song_tool.path_key(folder)]["quick_stamp"] = old_stamp
        song_tool.write_json(self.root / song_tool.CACHE_FILE,
                             {"version": song_tool.CACHE_VERSION, "sources": records})
        with patch.object(song_tool, "prepare_import", wraps=song_tool.prepare_import) as prepare:
            self.scan()
            self.scan()
            self.assertEqual([call.args[0] for call in prepare.call_args_list], [self.song])
        package = self.root / "CustomSongs" / "custom_scan_fixture" / "audio.sources.json"
        self.assertEqual(json.loads(package.read_bytes())["backing-vocals"], str(self.song / "vocals_2.wav"))


if __name__ == "__main__":
    unittest.main()
