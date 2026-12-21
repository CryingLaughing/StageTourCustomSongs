"""Clone Hero duplicate matching uses only the raw chart that was imported."""

from contextlib import redirect_stderr, redirect_stdout
from hashlib import md5, sha256
from io import StringIO
import json
import os
from pathlib import Path
import shutil
import sys
from tempfile import TemporaryDirectory
import unittest
from unittest.mock import Mock, patch

from verify_incremental import create_fixture, folders, simple_midi

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "Tools"))
import song_tool


class IdenticalSongsTest(unittest.TestCase):
    def setUp(self):
        temp = TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.data = Path(temp.name).resolve()
        self.index = self.data / song_tool.IDENTICAL_FILE
        self.packages = self.data / "CustomSongs"
        library = self.data / "Songs"
        library.mkdir()
        folders(self.data, library)
        self.first = create_fixture(library / "First copy")
        (self.first / "song.ini").write_text("[song]\nname = Song\nartist = Band\ncharter = Alex\n", encoding="utf-8")
        self.second = shutil.copytree(self.first, library / "Another copy")

    def scan(self, expected=0, **options):
        inspector = Mock()
        inspector.duration_us.return_value = 8_000_000
        with redirect_stdout(StringIO()), redirect_stderr(StringIO()) as errors:
            self.assertEqual(song_tool.scan(self.data, inspector, **options), expected, errors.getvalue())
        if self.index.exists():
            index = json.loads(self.index.read_bytes())
            self.assertEqual(index["version"], 2)
            return index["groups"]
        return []

    def records(self):
        return song_tool.read_cache(self.data)

    def test_verified_group_follows_scan_order_and_keeps_every_package(self):
        third = shutil.copytree(self.first, self.first.parent / "Third copy")
        folders(self.data, third, self.second, self.first)
        group, = self.scan()
        records = self.records()
        ids = [records[song_tool.path_key(path)]["id"] for path in (third, self.second, self.first)]
        self.assertEqual(set(ids), {item.name for item in self.packages.iterdir()})
        self.assertEqual([item["id"] for item in group], ids)
        for item in group:
            for field, name in zip(("manifest", "chart", "audio"), song_tool.PACKAGE_FILES):
                self.assertEqual(item[field], sha256((self.packages / item["id"] / name).read_bytes()).hexdigest())
        self.assertEqual(self.scan(), [group])
        folders(self.data, self.first, self.second, third)
        self.assertEqual(self.scan(), [group[::-1]])
        folders(self.data, self.first.parent)
        shutil.rmtree(third)
        self.assertEqual(len(self.scan()[0]), 2)

    def test_audio_metadata_art_and_unplayable_midi_do_not_affect_matching(self):
        (self.second / "song.ini").write_text(
            "[song]\nname = Different\nartist = Group\ncharter = Jo\ndelay = 20\n", encoding="utf-8")
        (self.second / "album.png").write_bytes(b"abc")
        (self.second / "video.mp4").write_bytes(b"abc")
        (self.second / "notes.mid").write_bytes(simple_midi().replace(b"PART GUITAR", b"PART UNUSED"))
        audio = self.second / "song.wav"
        audio.write_bytes(audio.read_bytes()[:-1] + b"\x01")
        group, = self.scan()
        self.assertNotEqual(group[0]["chart"], group[1]["chart"])
        checksum = md5((self.first / "notes.chart").read_bytes(), usedforsecurity=False).hexdigest()
        for record in self.records().values():
            self.assertEqual(record["chart_file"], "notes.chart")
            self.assertEqual(record["chart_md5"], checksum)
        self.assertEqual(self.scan(), [group])

    def test_raw_byte_changes_keep_both_even_when_compiled_charts_match(self):
        chart = self.second / "notes.chart"
        raw = chart.read_bytes()
        chart.write_bytes(raw + b"\n")
        self.assertEqual(self.scan(), [])
        self.assertEqual(len({row["hashes"]["chart.stsg"] for row in self.records().values()}), 1)
        with patch.object(song_tool, "raw_chart_md5", side_effect=AssertionError("extra read of unique chart")):
            self.assertEqual(self.scan(), [])
            chart.write_bytes(raw.replace(b"960 = N 0", b"960 = N 1"))
            self.assertEqual(self.scan(), [])

    def test_matching_uses_preferred_midi_regardless_of_text_chart(self):
        midi = simple_midi()
        for folder in (self.first, self.second):
            (folder / "notes.mid").write_bytes(midi)
        (self.first / "notes.chart").write_bytes(b"broken")
        chart = self.second / "notes.chart"
        raw = chart.read_bytes()
        chart.write_bytes(raw.replace(b"4320 = N", b"999999 = N"))
        group, = self.scan()
        for record in self.records().values():
            self.assertEqual(record["chart_file"], "notes.mid")
            self.assertEqual(record["chart_md5"], md5(midi, usedforsecurity=False).hexdigest())
        self.assertEqual(self.scan(), [group])
        chart.write_bytes(raw)
        self.assertEqual(len(self.scan()), 1)
        chart.unlink()
        self.assertEqual(len(self.scan()), 1)
        (self.second / "notes.mid").write_bytes(midi + b"padding")
        self.assertEqual(self.scan(), [])

    def test_valid_midi_distinguishes_identical_text_charts_until_fallback(self):
        midi = self.second / "notes.mid"
        midi.write_bytes(simple_midi())
        self.assertEqual(self.scan(), [])
        self.assertEqual(self.records()[song_tool.path_key(self.second)]["chart_file"], "notes.mid")
        midi.write_bytes(b"broken")
        self.assertEqual(len(self.scan()), 1)
        self.assertEqual(self.records()[song_tool.path_key(self.second)]["chart_file"], "notes.chart")
        midi.write_bytes(simple_midi())
        self.assertEqual(self.scan(), [])

    def test_old_cache_upgrades_without_recompiling_unique_format(self):
        group, = self.scan()
        records = self.records()
        for record in records.values():
            for field in ("chart_file", "chart_md5"):
                record.pop(field)
        song_tool.write_json(self.data / song_tool.CACHE_FILE,
                             {"version": song_tool.CACHE_VERSION, "sources": records})
        song_tool.write_json(self.index, {"version": 1, "groups": []})
        with patch.object(song_tool, "prepare_import", side_effect=AssertionError("recompiled warm cache")):
            self.assertEqual(self.scan(), [group])

    def test_retry_rechecks_changed_chart_and_preserves_unrelated_groups(self):
        other = shutil.copytree(self.first, self.first.parent / "Other song")
        chart = other / "notes.chart"
        chart.write_bytes(chart.read_bytes() + b"\n")
        shutil.copytree(other, self.first.parent / "Other song copy")
        for folder in (self.first, self.second):
            shutil.copyfile(folder / "song.wav", folder / "song.aif")
        groups = self.scan()
        self.assertEqual(len(groups), 2)
        switched = self.scan(retry_folder=self.first, backing_choice="song.aif")
        self.assertEqual([[item["id"] for item in group] for group in switched],
                         [[item["id"] for item in group] for group in groups])
        self.assertEqual(self.scan(), switched)
        chart = self.first / "notes.chart"
        raw = chart.read_bytes()
        chart.write_bytes(raw.replace(b"960 = N 0", b"960 = N 1"))
        unaffected, = self.scan(retry_folder=self.first)
        self.assertIn(unaffected, switched)
        chart.write_bytes(raw)
        self.assertEqual(self.scan(retry_folder=self.first), switched)

    def test_failed_stale_and_cancelled_scans_leave_copies_visible(self):
        self.assertEqual(len(self.scan()), 1)
        with patch.object(song_tool, "raw_chart_md5", side_effect=PermissionError()):
            self.assertEqual(self.scan(), [])
        self.assertEqual(len(self.scan()), 1)
        marker = self.data / "cancel"
        with patch.object(song_tool, "raw_chart_md5", side_effect=lambda *_: marker.touch()):
            self.assertEqual(self.scan(2, cancel_file=marker), [])
        self.assertFalse(self.index.exists())
        self.assertEqual(len(self.scan()), 1)
        chart = self.first / "notes.chart"
        stamp = chart.stat()
        chart.write_bytes(chart.read_bytes().replace(b"960 = N 0", b"960 = N 1"))
        os.utime(chart, ns=(stamp.st_atime_ns, stamp.st_mtime_ns))
        self.assertEqual(self.scan(), [])
        chart.write_bytes(b"bad")
        self.assertEqual(self.scan(1), [])
        self.assertEqual(len(list(self.packages.iterdir())), 2)

    def test_tampered_cache_does_not_hide_any_copy(self):
        group, = self.scan()
        chart = self.packages / group[0]["id"] / "chart.stsg"
        chart.write_bytes(b"x" * chart.stat().st_size)
        self.assertEqual(self.scan(), [])


if __name__ == "__main__":
    unittest.main()
