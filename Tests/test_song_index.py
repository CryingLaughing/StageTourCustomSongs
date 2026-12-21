"""Exercise the song metadata index across fresh launches."""

import json
import os
from pathlib import Path
import subprocess
from tempfile import TemporaryDirectory
import unittest

from dotnet_probe import build_probe


class SongIndexTest(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.probe = build_probe(cls, "Tests/SongMetadataProbe.cs", "Runtime/SongMetadataIndex.cs")

    def setUp(self):
        temp = TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.root = Path(temp.name)
        self.cache = self.root / "Song Metadata Cache.gz"
        self.songs = self.root / "CustomSongs"
        for name in ("first", "second"):
            path = self.songs / name
            path.mkdir(parents=True)
            (path / "manifest.json").write_text(name, encoding="utf-8")
            (path / "audio.sources.json").write_text("song.ogg", encoding="utf-8")

    def discover(self):
        output = subprocess.run(["dotnet", self.probe, self.root], capture_output=True, text=True, check=True)
        return json.loads(output.stdout)

    def test_unchanged_metadata_reused_without_rewriting(self):
        original = self.discover()
        self.assertEqual(original["reads"], 4)
        before = self.cache.stat().st_mtime_ns
        self.assertEqual(self.discover(), dict(original, reads=0))
        self.assertEqual(self.cache.stat().st_mtime_ns, before)

    def test_timestamp_and_size_change_independently(self):
        self.discover()
        for key, filename, contents, delta in (("first", "manifest.json", "FIRST", 2_000_000_000),
                                                ("second", "audio.sources.json", "song.opus", 0)):
            target = self.songs / key / filename
            stamp = target.stat().st_mtime_ns + delta
            target.write_text(contents, encoding="utf-8")
            os.utime(target, ns=(stamp, stamp))
            result = self.discover()
            self.assertEqual(result["reads"], 2)
            self.assertEqual(result["items"][key][filename], contents)
        self.assertEqual(self.discover()["reads"], 0)

    def test_missing_audio_map_and_moved_folder(self):
        self.discover()
        (self.songs / "first/audio.sources.json").unlink()
        (self.songs / "second").rename(self.songs / "renamed")
        result = self.discover()
        self.assertEqual(list(result["items"]), ["renamed"])
        self.assertEqual(result["reads"], 2)
        self.assertEqual(self.discover()["reads"], 0)

    def test_damaged_or_truncated_index_recovers(self):
        original = self.discover()
        data = self.cache.read_bytes()
        for damage in (b"invalid", data[:len(data) // 2], data[:-8] + bytes(8)):
            with self.subTest(length=len(damage)):
                self.cache.write_bytes(damage)
                self.assertEqual(self.discover(), dict(original, warnings=1))
                self.assertEqual(self.discover(), dict(original, reads=0))

    def test_unwritable_cache_does_not_block_songs(self):
        self.cache.mkdir()
        result = self.discover()
        self.assertEqual(result["warnings"], 1)
        self.assertEqual(len(result["items"]), 2)
        self.assertEqual(list(self.root.glob("*.tmp")), [])
