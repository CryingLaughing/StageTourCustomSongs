"""Check cosmetic drum upgrades against packages produced before animation support."""

from contextlib import redirect_stdout
from dataclasses import replace
from io import StringIO
import json
from pathlib import Path
from tempfile import TemporaryDirectory
import unittest
from unittest.mock import Mock, patch

from test_chart_accuracy import midi_event, midi_note, midi_source, midi_track
from verify_incremental import create_fixture, folders, update_fixture_metadata
import chart_codec
import song_tool


def legacy_drums(track, encode=chart_codec.drum_track):
    return encode(replace(track, body=[], hats=[]))


class DrumUpgradeTest(unittest.TestCase):
    def setUp(self):
        temp = TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.root = Path(temp.name).resolve()
        self.library = self.root / "Songs"
        self.library.mkdir()
        folders(self.root, self.library)
        self.song = create_fixture(self.library / "Band")

    def scan(self):
        with redirect_stdout(StringIO()):
            self.assertEqual(song_tool.scan(self.root, None), 0)

    def test_text_chart_keeps_score_if_only_labels_and_animations_change(self):
        with (self.song / "notes.chart").open("a", encoding="utf-8") as stream:
            stream.write("\n[ExpertDrums]\n{\n  480 = N 1 0\n  960 = N 2 0\n}\n")
        package = self.root / "CustomSongs" / "custom_scan_fixture"
        # The previous reader displayed a shorter name for the same section.
        with patch.object(song_tool, "CHART_READER_VERSION", 7), patch.object(song_tool, "DRUM_READER_VERSION", 2), \
                patch.object(chart_codec, "drum_track", legacy_drums), \
                patch.object(chart_codec, "section_name", lambda _: b"\x04Open"):
            self.scan()
        before = (package / "chart.stsg").read_bytes()
        self.scan()
        after = (package / "chart.stsg").read_bytes()
        self.assertNotEqual(before, chart_codec.without_drum_motion(after))
        self.assertEqual(chart_codec.with_practice_sections(before, after), chart_codec.without_drum_motion(after))
        manifest = json.loads((package / "manifest.json").read_bytes())
        self.assertEqual(manifest["InstrumentalChartHash"], song_tool.file_hash(before))

    def test_only_cached_drum_songs_recompile_once(self):
        control = create_fixture(self.library / "Guitar")
        update_fixture_metadata(control / "song.ini", id="custom_control")
        with (self.song / "notes.chart").open("a", encoding="utf-8") as stream:
            stream.write("\n[ExpertDrums]\n{\n  480 = N 0 0\n  960 = N 1 0\n  1440 = N 2 0\n  1920 = N 1 0\n}\n")
        package = self.root / "CustomSongs" / "custom_scan_fixture"
        with patch.object(song_tool, "CHART_READER_VERSION", 7), patch.object(song_tool, "DRUM_READER_VERSION", 2), \
                patch.object(chart_codec, "drum_track", legacy_drums):
            self.scan()
        before = (package / "chart.stsg").read_bytes()
        with patch.object(song_tool, "prepare_import", wraps=song_tool.prepare_import) as prepare:
            self.scan()
            prepare.assert_called_once()
            self.assertEqual(prepare.call_args.args[0], self.song)
            self.scan()
            prepare.assert_called_once()
        after = (package / "chart.stsg").read_bytes()
        manifest = json.loads((package / "manifest.json").read_bytes())
        self.assertNotEqual(before, after)
        self.assertEqual(before, chart_codec.without_drum_motion(after))
        self.assertEqual(manifest["InstrumentalChartHash"], song_tool.file_hash(before))
        self.assertEqual(manifest["Songs"]["custom_scan_fixture"]["Chart"]["ChartHash"], song_tool.file_hash(after))
        for record in song_tool.read_cache(self.root).values():
            self.assertEqual(record["drum_reader_version"], song_tool.DRUM_READER_VERSION)
            self.assertEqual(record["chart_reader_version"], song_tool.CHART_READER_VERSION)
        self.assertFalse(song_tool.current_chart_reader({"chart_file": "notes.mid", "chart_reader_version": 7},
                                                       self.song))

    def test_midi_animation_keeps_solo_and_practice_migrations(self):
        ini = {"id": "custom_motion", "name": "Band", "artist": "Test"}
        audio = {"song": self.song / "song.wav"}
        identity = song_tool.audio_file_identity(audio)

        def package(label, solo=False, snare=960, hand=26):
            source = midi_source(
                ini, midi_track("TEMPO", ()), midi_track("EVENTS", [(240, midi_event(1, label))]),
                midi_track("PART GUITAR", midi_note(480, 96) + (midi_note(420, 103, 240) if solo else [])),
                midi_track("PART DRUMS", midi_note(480, 96) + midi_note(snare, 97) + midi_note(snare, hand)
                           + midi_note(1440, 98) + midi_note(1440, 31) + midi_note(1920, 97)),
                midi_track("PART VOCALS", midi_note(360, 105, 480) + midi_note(480, 60, 240)
                           + [(480, midi_event(5, b"word"))]))
            return song_tool.compile_package(source, ini, self.song / "notes.mid", audio, identity, None, None)[1]

        with patch.object(chart_codec, "drum_track", legacy_drums):
            old = package(b"[section old]")
            previous = package(b"[section new]", solo=True)
        first = json.loads(old["manifest.json"])
        animated = package(b"[section old]")
        self.assertNotEqual(animated["chart.stsg"], old["chart.stsg"])
        self.assertEqual(chart_codec.without_drum_motion(animated["chart.stsg"]), old["chart.stsg"])
        current = json.loads(animated["manifest.json"])
        self.assertEqual(current["VocalChartHash"], song_tool.file_hash(old["chart.stsg"]))
        self.assertEqual(current["InstrumentalChartHash"], first["InstrumentalChartHash"])

        # Direct and two-step upgrades must share the same keys, including
        # a prior score migration whose labels predate the solo reader.
        for name, data in old.items():
            (self.root / name).write_bytes(data)
        direct = package(b"[section new]", solo=True)
        for files in (previous, direct):
            song_tool.preserve_score_revisions(self.root, ini["id"], files, upgrading=True)
        for name, data in previous.items():
            (self.root / name).write_bytes(data)
        upgrade = package(b"[section new]", solo=True)
        song_tool.preserve_score_revisions(self.root, ini["id"], upgrade, upgrading=False)
        self.assertEqual(upgrade, direct)
        result = json.loads(upgrade["manifest.json"])
        self.assertEqual(result["VocalChartHash"], song_tool.file_hash(old["chart.stsg"]))
        self.assertEqual(result["NonLeadInstrumentalChartHash"], first["InstrumentalChartHash"])
        self.assertNotEqual(result["InstrumentalChartHash"], first["InstrumentalChartHash"])
        for name, data in upgrade.items():
            (self.root / name).write_bytes(data)
        edited = package(b"[section new]", solo=True, hand=31)
        self.assertNotEqual(edited["chart.stsg"], upgrade["chart.stsg"])
        song_tool.preserve_score_revisions(self.root, ini["id"], edited, upgrading=False, same_source=False)
        revisions = json.loads(edited["manifest.json"])
        for key in ("InstrumentalChartHash", "VocalChartHash", "NonLeadInstrumentalChartHash"):
            self.assertEqual(revisions[key], result[key])
        changed = package(b"[section new]", solo=True, snare=1000)
        expected = changed["manifest.json"]
        song_tool.preserve_score_revisions(self.root, ini["id"], changed, upgrading=False)
        self.assertEqual(changed["manifest.json"], expected)

    def test_late_vocal_percussion_resets_only_singing_after_the_lead_solo_upgrade(self):
        ini = {"id": "custom_claps", "name": "Claps", "artist": "Test"}
        audio = {"song": self.song / "song.wav"}

        def package(label, solo, taps):
            claps = midi_note(2880, 105, 960) + midi_note(3000, 96) + midi_note(3240, 96) if taps else []
            source = midi_source(
                ini, midi_track("TEMPO", ()),
                midi_track("EVENTS", [(240, midi_event(1, label)), (2400, midi_event(1, b"[end]"))]),
                midi_track("PART GUITAR", midi_note(480, 96) + (midi_note(420, 103, 240) if solo else [])),
                midi_track("PART DRUMS", midi_note(480, 96) + midi_note(960, 97) + midi_note(1440, 98)),
                midi_track("PART VOCALS", midi_note(360, 105, 480) + midi_note(480, 60, 240)
                           + [(480, midi_event(5, b"word"))] + claps))
            return song_tool.compile_package(source, ini, self.song / "notes.mid", audio,
                                             song_tool.audio_file_identity(audio), None, None)[1]

        with patch.object(chart_codec, "drum_track", legacy_drums):
            old = package(b"[section old]", False, False)
            previous = package(b"[section new]", True, False)
        for name, data in old.items():
            (self.root / name).write_bytes(data)
        song_tool.preserve_score_revisions(self.root, ini["id"], previous, upgrading=True)
        direct = package(b"[section new]", True, True)
        song_tool.preserve_score_revisions(self.root, ini["id"], direct, upgrading=True)
        for name, data in previous.items():
            (self.root / name).write_bytes(data)
        upgrade = package(b"[section new]", True, True)
        song_tool.preserve_score_revisions(self.root, ini["id"], upgrade, upgrading=False)
        self.assertEqual(direct, upgrade)
        before = json.loads(previous["manifest.json"])
        after = json.loads(upgrade["manifest.json"])
        self.assertEqual(before["GameplayEndMs"], 2500)
        self.assertNotIn("GameplayEndMs", after)
        self.assertEqual(before["InstrumentalChartHash"], after["InstrumentalChartHash"])
        self.assertEqual(before["NonLeadInstrumentalChartHash"], after["NonLeadInstrumentalChartHash"])
        self.assertNotEqual(before["VocalChartHash"], after["VocalChartHash"])
        self.assertEqual(after["VocalChartHash"], song_tool.file_hash(
            chart_codec.without_drum_motion(package(b"[section new]", False, True)["chart.stsg"])))

    def test_parallel_upgrade_excludes_current_and_moved_songs(self):
        entries = [(self.library / str(i), str(i)) for i in range(20)]
        cache = {key: {"chart_reader_version": song_tool.CHART_READER_VERSION, "drum_reader_version": 2}
                 for _, key in entries}
        pending = {str(i) for i in range(17)}
        executor = Mock()
        executor.submit.side_effect = lambda worker, game, source, backing, record: source
        with patch.object(song_tool.os, "cpu_count", return_value=8), \
                patch.object(song_tool, "ProcessPoolExecutor", return_value=executor):
            jobs = list(song_tool.scan_jobs(entries, cache, {}, {"0": "old"}, self.root,
                                            lambda: False, drum_refresh=pending.__contains__))
        self.assertEqual([job for _, _, job in jobs if job], [source for source, _ in entries[1:17]])


if __name__ == "__main__":
    unittest.main()
