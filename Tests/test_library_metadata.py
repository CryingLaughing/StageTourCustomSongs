"""Quickplay game labels and upgrades using the existing scanner index."""

import json
from pathlib import Path
import subprocess
from tempfile import TemporaryDirectory
import unittest

from dotnet_probe import build_probe


class LibraryMetadataTest(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.probe = build_probe(cls, "Tests/LibraryMetadataProbe.cs", "Runtime/LibraryMetadata.cs",
                                "Runtime/Scanner/SongIni.cs")

    def setUp(self):
        temp = TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.data = Path(temp.name)
        self.songs = self.data / "songs"
        self.index = self.data / "Song Import Cache.json"
        self.cache = self.data / "Quickplay Library Cache.json"
        (self.data / "Song Folders.json").write_text(json.dumps([str(self.songs)]))

    def seed(self, tags):
        sources = {}
        for key, tag in tags.items():
            folder = self.songs / "Guitar Hero Van Halen" / key
            folder.mkdir(parents=True)
            (folder / "song.ini").write_text(f"[song]\nname = {key}\nicon = {tag}\n")
            sources[str(folder)] = {"id": key, "quick_stamp": "same"}
        self.index.write_text(json.dumps({"sources": sources}))

    def read(self):
        output = subprocess.run(["dotnet", self.probe, self.data], check=True, capture_output=True, text=True)
        return json.loads(output.stdout), set(output.stderr.splitlines())

    def test_exact_tags_and_folder_fallback(self):
        self.seed({"base": " rb4 ", "dlc": "RB4_DLC", "expansion": "rb4_rivals",
                   "alias": "gdrbp", "custom": "ghvh_alt", "folder": "0", "empty": ""})
        rows, _ = self.read()
        self.assertEqual({k: (c["Game"], c["Dlc"]) for k, c in rows.items()}, {
            "base": ("Rock Band 4", False), "dlc": ("Rock Band 4", True),
            "expansion": ("Rock Band Rivals", False), "alias": ("Green Day Rock Band", True),
            "custom": ("Other / Custom", False), "folder": ("Guitar Hero Van Halen", False),
            "empty": ("Guitar Hero Van Halen", False)})

    def test_upgrade_retries_offline_tags_without_rescanning(self):
        self.seed({"old": "rb3", "added": "ghvh", "offline": "ghmdlc"})
        original = self.index.read_bytes()
        self.read()
        cache = json.loads(self.cache.read_bytes())
        cache["Version"] = 1
        for key in ("added", "offline"):
            cache["Rows"][key]["Chart"].update(Game="Other / Custom", Dlc=False)
        self.cache.write_text(json.dumps(cache))
        ini = self.songs / "Guitar Hero Van Halen" / "offline" / "song.ini"
        hidden = ini.rename(ini.with_suffix(".offline"))
        rows, reads = self.read()
        self.assertEqual(reads, {"old", "added"})
        self.assertEqual(rows["added"]["Game"], "Guitar Hero Van Halen")
        self.assertEqual(rows["offline"]["Title"], "offline")
        hidden.rename(ini)
        rows, reads = self.read()
        self.assertEqual(reads, {"offline"})
        self.assertEqual(rows["offline"]["Game"], "Guitar Hero Metallica")
        self.assertTrue(rows["offline"]["Dlc"])
        self.assertEqual(self.read(), (rows, set()))
        self.assertEqual(self.index.read_bytes(), original)

    def test_filter_metadata_uses_the_imported_section(self):
        self.seed({"song": "rb1"})
        ini = self.songs / "Guitar Hero Van Halen" / "song" / "song.ini"
        ini.write_text("[song]\nname: Lead\nicon: gh3\nplaylist = Guitar_Series\n"
                       "[editor]\nname = Other\nicon = rb1\nplaylist = Rock_Series\n")
        song = self.read()[0]["song"]
        self.assertEqual((song["Title"], song["Game"], song["Override"]),
                         ("Lead", "Guitar Hero III", "Guitar Series"))
