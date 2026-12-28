"""Keep Quickplay preview windows playable for new imports and existing scans."""

import json
from pathlib import Path
import subprocess
from tempfile import TemporaryDirectory
import unittest
import wave

from dotnet_probe import ROOT, build_probe
from verify_incremental import create_fixture, update_fixture_metadata


class PreviewRangeTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.probe = build_probe(cls, "Tests/PreviewRangeProbe.cs", *sorted((ROOT / "Runtime/Scanner").glob("*.cs")))

    def test_import_chart_seconds_and_ini_milliseconds(self):
        with TemporaryDirectory() as root:
            folder = create_fixture(Path(root) / "song")
            with wave.open(str(folder / "song.wav"), "wb") as audio:
                audio.setparams((1, 2, 8000, 0, "NONE", ""))
                audio.writeframes(bytes(90 * 8000 * 2))
            chart = folder / "notes.chart"
            text = chart.read_text(encoding="utf-8")
            chart.write_text(text.replace("Resolution", "PreviewStart = 1.25\n  PreviewEnd = 1.75\n  Resolution"),
                             encoding="utf-8")

            def imported_range():
                entry = json.loads(subprocess.check_output(["dotnet", self.probe, folder]))
                self.assertEqual(entry["Song"]["SongLength"], 90_000)
                return entry["Chart"]["PreviewStart"], entry["Chart"]["PreviewEnd"]

            self.assertEqual(imported_range(), (1250, 1750))
            update_fixture_metadata(folder / "song.ini", preview_start_time="30_000", preview_end_time="75_001")
            self.assertEqual(imported_range(), (30_000, 75_000))
            update_fixture_metadata(folder / "song.ini", preview_start_time="89_999", preview_end_time="0")
            self.assertEqual(imported_range(), (70_000, 90_000))

    def test_cached_ranges(self):
        cases = [
            (240_000, 30_000, 75_000, (30_000, 75_000)),
            (240_000, 30_000, 75_001, (30_000, 75_000)),
            (240_000, 60_000, 60_001, (60_000, 80_000)),
            (240_000, 60_000, 60_250, (60_000, 60_250)),
            (240_000, 239_999, 240_000, (220_000, 240_000)),
            (240_000, -1, None, (0, 20_000)),
            (240_000, 240_000, 0, (0, 20_000)),
            (240_000, 30_000, 15_000, (30_000, 50_000)),
            (240_000, "invalid", {}, (0, 20_000)),
            (17_000, 10_000, 90_000, (10_000, 17_000)),
            (150, 90, 100, (0, 150)),
            (2_147_483_647, 2_147_480_000, 0, (2_147_480_000, 2_147_483_647)),
        ]
        entries = [{"Song": {"SongLength": duration},
                    "Chart": {"PreviewStart": start, "PreviewEnd": end, "AudioStart": 100}}
                   for duration, start, end, _ in cases]
        output = subprocess.check_output(["dotnet", self.probe], input="\n".join(map(json.dumps, entries)), text=True)
        for original, result, case in zip(entries, output.splitlines(), cases, strict=True):
            with self.subTest(case=case):
                start, end = case[-1]
                original["Chart"].update(PreviewStart=start, PreviewEnd=end)
                self.assertEqual(json.loads(result), original)
