"""Stem priority, numbered vocals and targeted incremental upgrades."""

from contextlib import redirect_stderr, redirect_stdout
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

    def test_unreadable_encodes_retry_each_role_and_only_probe_candidates_once(self):
        roles = ("guitar", "drums_1", "vocals_1", "vocals_2", "crowd", "count-in")
        for role in roles:
            (self.song / (role + ".flac")).write_bytes(b"broken")
            make_wave(self.song / (role + ".wav"), 8)
            (self.song / (role + ".ogg")).touch()
        make_wave(self.song / "drums2.wav", 8)
        with patch.object(song_tool, "audio_duration_us", wraps=song_tool.audio_duration_us) as probe:
            paths, duration, _ = self.compile()
        probed = [call.args[0].name for call in probe.call_args_list]
        self.assertCountEqual(probed, ["song.wav", "drums2.wav"] +
                              [role + ext for role in roles for ext in (".flac", ".wav")])
        self.assertEqual(duration, 8000)
        self.assertEqual(paths["drums"], [str(self.song / "drums_1.wav"), str(self.song / "drums2.wav")])
        self.assertEqual(paths["vocals"], str(self.song / "vocals_1.wav"))
        self.assertEqual(paths["backing-vocals"], str(self.song / "vocals_2.wav"))
        for role in ("guitar", "crowd", "count-in"):
            self.assertEqual(paths[role], str(self.song / (role + ".wav")))

    def test_broken_combined_files_fall_back_to_split_parts(self):
        for stem in ("drums", "vocals"):
            (self.song / (stem + ".flac")).write_bytes(b"broken")
            for slot in ("1", "2"):
                make_wave(self.song / (stem + slot + ".wav"), 8)
        paths, _, _ = self.compile()
        self.assertEqual(paths["drums"], [str(self.song / "drums1.wav"), str(self.song / "drums2.wav")])
        self.assertEqual(paths["vocals"], str(self.song / "vocals1.wav"))
        self.assertEqual(paths["backing-vocals"], str(self.song / "vocals2.wav"))

    def test_explicit_stream_owns_its_role_even_with_other_encodes(self):
        for name in ("guitar.wav", "guitar.ogg", "vocals.wav"):
            (self.song / name).touch()
        backing = self.select(musicstream="guitar.ogg", guitarstream="guitar.wav")
        self.assertEqual(backing["song"].name, "guitar.ogg")
        self.assertNotIn("guitar", backing)
        vocal = self.select(vocalstream="guitar.ogg")
        self.assertEqual(vocal["vocals"].name, "guitar.ogg")
        self.assertNotIn("guitar", vocal)
        missing = self.select(musicstream="missing.ogg")
        self.assertEqual(missing["guitar"].name, "guitar.wav")
        self.assertEqual(missing["song"].name, "song.wav")

    def test_broken_custom_mix_and_explicit_backing_part(self):
        chart = self.song / "notes.chart"
        chart.write_text(chart.read_text().replace('MusicStream = "song.wav"',
                         'MusicStream = "mix.flac"\n  VocalStream = "vocals_2.flac"'))
        for path in ("mix.flac", "vocals_2.flac"):
            (self.song / path).write_bytes(b"broken")
        for path in ("vocals.wav", "vocals1.wav", "vocals2.wav"):
            make_wave(self.song / path, 8)
        paths, _, _ = self.compile()
        self.assertEqual(paths, {"song": str(self.song / "song.wav"),
                                 "backing-vocals": str(self.song / "vocals2.wav")})

    def test_music_stream_claims_only_its_numbered_part(self):
        for name in ("vocals_1.wav", "vocals_2.wav", "vocals.wav", "drums1.wav", "drums_2.wav", "drums.wav"):
            (self.song / name).touch()
        second = self.select(musicstream="vocals_2.wav", vocalstream="vocals_1.wav")
        self.assertEqual(second["vocals"].name, "vocals_1.wav")
        self.assertNotIn("backing-vocals", second)
        first = self.select(musicstream="vocals_1.wav")
        self.assertNotIn("vocals", first)
        self.assertEqual(first["backing-vocals"].name, "vocals_2.wav")
        part = self.select(musicstream="drums1.wav")
        self.assertEqual(part["drums"], (self.song / "drums_2.wav",))
        missing = self.select(vocalstream="vocals_2.flac")
        self.assertNotIn("vocals", missing)
        self.assertEqual(missing["backing-vocals"].name, "vocals_2.wav")

    def test_custom_backing_and_explicit_lead_keep_their_roles_when_an_encode_fails(self):
        chart = self.song / "notes.chart"
        chart.write_text(chart.read_text().replace('MusicStream = "song.wav"',
                         'MusicStream = "guitar.flac"\n  VocalStream = "vocals_1.flac"'))
        (self.song / "song.wav").unlink()
        for name in ("guitar.flac", "vocals_1.flac"):
            (self.song / name).write_bytes(b"broken")
        for name in ("guitar.wav", "vocals.wav", "vocals1.wav", "vocals_2.wav"):
            make_wave(self.song / name, 8)
        paths, _, _ = self.compile()
        self.assertEqual(paths, {"song": str(self.song / "guitar.wav"), "vocals": str(self.song / "vocals1.wav"),
                                 "backing-vocals": str(self.song / "vocals_2.wav")})

    def scan(self, expected=0):
        with redirect_stdout(StringIO()) as output, redirect_stderr(StringIO()) as errors:
            result = song_tool.scan(self.root, self.inspector, progress_json=True)
            self.assertEqual(result, expected, errors.getvalue())
        return [json.loads(line) for line in output.getvalue().splitlines()]

    def test_saved_choice_ignores_case_but_never_silently_switches(self):
        (self.song / "song.flac").write_bytes(b"broken")
        self.assertEqual(self.select("SONG.WAV")["song"].name, "song.wav")
        choice = {song_tool.path_key(self.song): "song.flac"}
        path = self.root / song_tool.STEM_CHOICES_FILE
        song_tool.write_json(path, choice)
        issue, = [entry for entry in self.scan(1) if entry.get("status") == "failed"]
        self.assertEqual(issue["backingChoices"], ["song.flac", "song.wav"])
        self.assertEqual(json.loads(path.read_bytes()), choice)

    def test_cached_ignored_stem_is_retried_when_an_alternative_appears_or_disappears(self):
        (self.song / "vocals_1.flac").write_bytes(b"broken")
        self.scan()
        alternative = self.song / "vocals1.wav"
        make_wave(alternative, 8)
        records = song_tool.read_cache(self.root)
        record = records[song_tool.path_key(self.song)]
        record.pop("stem_policy")
        record["quick_stamp"] = song_tool.directory_stamp(self.song)[0]  # v0.6.4 saw both but ignored both.
        song_tool.write_json(self.root / song_tool.CACHE_FILE,
                             {"version": song_tool.CACHE_VERSION, "sources": records})
        self.scan()
        package = self.root / "CustomSongs" / "custom_scan_fixture" / "audio.sources.json"
        self.assertEqual(json.loads(package.read_bytes())["vocals"], str(alternative))
        alternative.unlink()
        self.scan()
        self.assertNotIn("vocals", json.loads(package.read_bytes()))

    def test_old_cross_role_declarations_are_rechecked_once(self):
        other = create_fixture(self.library / "Control")
        update_fixture_metadata(other / "song.ini", id="custom_control")
        for folder in (self.song, other):
            make_wave(folder / "guitar.wav", 8)
        self.scan()
        chart = self.song / "notes.chart"
        chart.write_text(chart.read_text().replace('MusicStream = "song.wav"', 'MusicStream = "guitar.wav"'))
        records = song_tool.read_cache(self.root)
        for folder in (self.song, other):
            record = records[song_tool.path_key(folder)]
            record.pop("stem_policy")
            record["quick_stamp"] = song_tool.directory_stamp(folder)[0]
        song_tool.write_json(self.root / song_tool.CACHE_FILE,
                             {"version": song_tool.CACHE_VERSION, "sources": records})
        with patch.object(song_tool, "prepare_import", wraps=song_tool.prepare_import) as prepare:
            self.scan()
            self.scan()
            self.assertEqual([call.args[0] for call in prepare.call_args_list], [self.song])
        package = self.root / "CustomSongs" / "custom_scan_fixture" / "audio.sources.json"
        self.assertEqual(json.loads(package.read_bytes()), {"song": str(self.song / "guitar.wav")})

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
