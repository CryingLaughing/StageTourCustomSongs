"""The scanner can hide whole, verified copies, never merely similar charts."""

from contextlib import redirect_stderr, redirect_stdout
from hashlib import sha256
from io import StringIO
import json
import os
from pathlib import Path
import shutil
import sys
from tempfile import TemporaryDirectory
import unittest
from unittest.mock import Mock, patch

from verify_incremental import create_fixture, folders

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
            self.assertEqual(index["version"], 1)
            return index["groups"]
        return []

    def test_verified_group_is_stable_and_does_not_remove_packages(self):
        shutil.copytree(self.first, self.first.parent / "Third copy")
        os.utime(self.second / "song.wav", (123456, 123456))
        group, = self.scan()
        ids = sorted(item.name for item in self.packages.iterdir())
        self.assertEqual(len(ids), 3)
        self.assertEqual([item["id"] for item in group], ids)
        for item in group:
            for field, name in zip(("manifest", "chart", "audio"), song_tool.PACKAGE_FILES):
                self.assertEqual(item[field], sha256((self.packages / item["id"] / name).read_bytes()).hexdigest())
        self.assertEqual(self.scan(), [group])
        shutil.rmtree(self.first)
        self.assertEqual(len(self.scan()[0]), 2)

    def test_chart_and_charter_differences_do_not_read_audio_for_matching(self):
        chart = self.second / "notes.chart"
        original = chart.read_bytes()
        with patch.object(song_tool, "duplicate_content", side_effect=AssertionError("unexpected content pass")):
            chart.write_bytes(original.replace(b"960 = N 0", b"960 = N 1"))
            self.assertEqual(self.scan(), [])
            chart.write_bytes(original)
            ini = self.second / "song.ini"
            ini.write_bytes(ini.read_bytes().replace(b"Alex", b"Jo"))
            self.assertEqual(self.scan(), [])

    def test_identical_playable_notes_do_not_hide_other_source_differences(self):
        for name in ("album.png", "video.mp4", "notes.mid"):
            (self.first / name).write_bytes(b"abc")
            (self.second / name).write_bytes(b"abc")
        for name in ("album.png", "video.mp4", "notes.mid", "song.ini", "notes.chart", "song.wav"):
            with self.subTest(file=name):
                self.assertEqual(len(self.scan()), 1)
                path = self.second / name
                raw = path.read_bytes()
                before = path.stat()
                changed = raw[:-1] + bytes([raw[-1] ^ 1])
                if name in ("song.ini", "notes.chart"):
                    changed = raw + b"\n"
                path.write_bytes(changed)
                os.utime(path, ns=(before.st_atime_ns, before.st_mtime_ns))
                self.assertEqual(self.scan(), [])
                path.write_bytes(raw)

    def test_changed_backing_choice_separates_otherwise_identical_folders(self):
        for folder in (self.first, self.second):
            shutil.copyfile(folder / "song.wav", folder / "song.aif")
        self.assertEqual(len(self.scan()), 1)
        self.assertEqual(self.scan(retry_folder=self.first, backing_choice="song.aif"), [])
        self.assertEqual(self.scan(), [])

    def test_retry_preserves_unrelated_verified_groups(self):
        other = shutil.copytree(self.first, self.first.parent / "Other song")
        ini = other / "song.ini"
        ini.write_bytes(ini.read_bytes().replace(b"Alex", b"Jo"))
        shutil.copytree(other, self.first.parent / "Other song copy")
        groups = self.scan()
        self.assertEqual(len(groups), 2)
        unaffected, = self.scan(retry_folder=self.first)
        self.assertIn(unaffected, groups)
        self.assertEqual(self.scan(), groups)

    def test_cancel_during_content_check_discarded_index(self):
        self.assertEqual(len(self.scan()), 1)
        marker = self.data / "cancel"
        with patch.object(song_tool, "duplicate_content", side_effect=lambda *_: marker.touch()):
            self.assertEqual(self.scan(2, cancel_file=marker), [])
        self.assertFalse(self.index.exists())

    def test_failed_changed_and_cancelled_scans_leave_copies_visible(self):
        self.assertEqual(len(self.scan()), 1)
        with patch.object(song_tool, "duplicate_content", side_effect=PermissionError()):
            self.assertEqual(self.scan(), [])
        self.assertEqual(len(self.scan()), 1)
        marker = self.data / "cancel"
        marker.touch()
        self.assertEqual(self.scan(2, cancel_file=marker), [])
        self.assertFalse(self.index.exists())
        self.assertEqual(len(self.scan()), 1)
        (self.first / "notes.chart").write_bytes(b"bad")
        self.assertEqual(self.scan(1), [])
        self.assertEqual(len(list(self.packages.iterdir())), 2)

    def test_tampered_cache_does_not_hide_any_copy(self):
        group, = self.scan()
        chart = self.packages / group[0]["id"] / "chart.stsg"
        chart.write_bytes(b"x" * chart.stat().st_size)
        self.assertEqual(self.scan(), [])


if __name__ == "__main__":
    unittest.main()
