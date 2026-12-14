"""Per-difficulty power on generated charts and the native playback copy."""

from base64 import b64decode, b64encode
from contextlib import redirect_stdout
from io import StringIO
import json
from pathlib import Path
from struct import pack
import subprocess
from tempfile import TemporaryDirectory
import unittest
from unittest.mock import patch

from dotnet_probe import build_probe
from test_chart_accuracy import Block, blocks, midi_source, midi_track, midi_note
from verify_incremental import create_fixture, folders
from chart_codec import delta_series, unsigned_varint
from chart_import import SourceChart
import song_tool


def data(track):
    block = Block(track)
    powers = block.series(lambda: (block.varint(),))
    return powers, track[block.index:]


def variant(phrases):
    return b64encode(delta_series(phrases, unsigned_varint)).decode()


def band_chart():
    text = "[Song] {\n Resolution = 480\n}\n[SyncTrack] {\n 0 = B 120000\n}\n"
    for part in ("Single", "DoubleBass", "Drums"):
        for tier, markers in (("Easy", "0 = S 2 0"), ("Hard", "480 = S 2 240\n 960 = S 2 480"),
                              ("Expert", "0 = S 2 480")):
            text += f"[{tier}{part}] {{\n {markers}\n 0 = N 1 0\n 480 = N 2 0\n 960 = N 3 0\n}}\n"
    return SourceChart.from_text(text)


class PowerScanTest(unittest.TestCase):
    def test_updated_import_keeps_scores_but_a_power_edit_is_a_new_chart(self):
        with TemporaryDirectory() as temp, redirect_stdout(StringIO()):
            root = Path(temp).resolve()
            source = create_fixture(root / "Source")
            folders(root, source)
            path = source / "notes.chart"
            text = path.read_text() + "\n[EasySingle] {\n  960 = N 0 0\n  960 = S 2 240\n}\n"
            text = text.replace("[ExpertSingle]\n{", "[ExpertSingle]\n{\n  3120 = S 2 480")
            path.write_text(text, encoding="utf-8")
            package = root / "CustomSongs" / "custom_scan_fixture"
            manifest = package / "manifest.json"
            # Simulate an importer that only stored a shared power list.
            original = SourceChart.compile

            def shared_only(chart, *args, **kwargs):
                result = original(chart, *args, **kwargs)
                chart.power_variants.clear()
                return result

            with patch.object(song_tool, "CHART_READER_VERSION", 9), patch.object(SourceChart, "compile", shared_only):
                self.assertEqual(song_tool.scan(root, None), 0)
            previous = json.loads(manifest.read_bytes())["Songs"][package.name]["Chart"]["ChartHash"]
            self.assertEqual(song_tool.scan(root, None), 0)
            current = json.loads(manifest.read_bytes())
            self.assertEqual(current["InstrumentalChartHash"], previous)
            self.assertEqual(current["PowerByDifficulty"], {"4.Easy": variant([(1_000_000, 250_000)])})
            path.write_text(text.replace("S 2 240", "S 2 360"), encoding="utf-8")
            self.assertEqual(song_tool.scan(root, None), 0)
            changed = json.loads(manifest.read_bytes())
            self.assertEqual(changed["Songs"][package.name]["Chart"]["ChartHash"], previous)
            self.assertNotEqual(changed["InstrumentalChartHash"], previous)

    def test_midi_global_power_does_not_create_overrides(self):
        chart = midi_source({}, midi_track("Tempo", ()), midi_track(
            "PART GUITAR", midi_note(0, 60) + midi_note(0, 96) + midi_note(0, 116, 240)))
        song = chart.compile(2_000_000, {})[0]
        self.assertEqual(chart.power_variants, {})
        self.assertEqual(data(blocks(song)[4])[0], [(0, 250_000)])

    def test_zero_length_power_cannot_capture_a_note(self):
        chart = SourceChart.from_text("[Song] {\nResolution = 480\n}\n[SyncTrack] {\n0 = B 120000\n}\n"
                                      "[ExpertSingle] {\n0 = N 1 0\n0 = S 2 0\n480 = S 2 0\n480 = S 2 240\n}\n")
        song = chart.compile(2_000_000, {})[0]
        self.assertEqual(data(blocks(song)[4])[0], [(500_000, 250_000)])
        self.assertEqual(chart.power_variants, {})

    def test_upgrade_rebuilds_the_chart_once_then_reuses_the_cache(self):
        with TemporaryDirectory() as temp, redirect_stdout(StringIO()):
            root = Path(temp).resolve()
            source = create_fixture(root / "Source")
            folders(root, source)
            path = source / "notes.chart"
            path.write_text(path.read_text().replace("120000", "177777"), encoding="utf-8")
            original = path.read_bytes()
            target = root / "CustomSongs" / "custom_scan_fixture"
            with patch.object(song_tool, "CHART_READER_VERSION", 9):
                self.assertEqual(song_tool.scan(root, None), 0)
            with patch.object(song_tool, "prepare_import", wraps=song_tool.prepare_import) as prepare:
                self.assertEqual(song_tool.scan(root, None), 0)
                prepare.assert_called_once()
            current = (target / "chart.stsg").read_bytes()
            manifest = json.loads((target / "manifest.json").read_bytes())
            self.assertEqual(manifest["Songs"][target.name]["Chart"]["ChartHash"], song_tool.file_hash(current))
            with patch.object(song_tool, "prepare_import", side_effect=AssertionError("unexpected recompile")):
                self.assertEqual(song_tool.scan(root, None), 0)
            self.assertEqual(original, path.read_bytes())


class PowerPlaybackTest(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.probe = build_probe(cls, "Tests/PowerPhrasesProbe.cs", "Runtime/PowerPhrases.cs")
        chart = band_chart()
        cls.song = chart.compile(2_000_000, {})[0]
        cls.variants = {k: variant(v) for k, v in chart.power_variants.items()}

    def run_probe(self, *players, variants=None):
        request = json.dumps(self.variants if variants is None else variants).encode() + b"\n" + b64encode(self.song)
        return subprocess.check_output(["dotnet", self.probe, *players], input=request).decode().splitlines()

    def test_three_parts_can_use_different_tiers_without_changing_any_notes(self):
        result, = self.run_probe("4.0", "5.2", "6.3")
        before = blocks(self.song)
        after = blocks(b64decode(result))
        self.assertEqual(len(self.variants), 6)
        self.assertEqual(after[:4] + after[7:], before[:4] + before[7:])
        self.assertEqual([data(part)[1] for part in after[4:7]], [data(part)[1] for part in before[4:7]])
        self.assertEqual(data(after[4])[0], [])
        self.assertEqual(data(after[5])[0], [(500_000, 250_000), (1_000_000, 500_000)])
        self.assertEqual(data(after[6])[0], [(0, 500_000)])

    def test_shared_track_uses_highest_selected_tier_in_either_join_order(self):
        for first, second in (("6.0", "6.2"), ("6.2", "6.0")):
            song = b64decode(self.run_probe(first, second)[0])
            self.assertEqual(data(blocks(song)[6])[0], [(500_000, 250_000), (1_000_000, 500_000)])
        self.assertEqual(b64decode(self.run_probe("4.3", "4.0")[0]), self.song)
        self.assertEqual(b64decode(self.run_probe()[0]), self.song)

    def test_malformed_lists_cannot_rewrite_following_native_data(self):
        for bad in (b"\x01", pack("<I", 1) + b"\xff" * 6, bytes(5)):
            self.assertIn(self.run_probe("4.0", variants={"4.Easy": b64encode(bad).decode()})[0],
                          ("InvalidDataException", "ArgumentOutOfRangeException"))
        for spans in ([(0, 0)], [(2_000_000, 1)]):
            self.assertEqual(self.run_probe("4.0", variants={"4.Easy": variant(spans)}), ["InvalidDataException"])
