"""Verify the two Windows layouts without downloading BepInEx or running the game."""

from hashlib import sha256
from pathlib import Path
from shutil import copytree
import sys
from tempfile import TemporaryDirectory
import unittest
from unittest.mock import patch
from zipfile import ZipFile


ROOT = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(ROOT))
import package_windows as packages


def write_fixture(path, files):
    with ZipFile(path, "w") as archive:
        for name, data in files.items():
            archive.writestr(name, data)


class WindowsPackagesTest(unittest.TestCase):
    def setUp(self):
        temp = TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.work = Path(temp.name)
        self.build = self.work / "release"
        self.source = self.work / "mod.zip"
        self.loader = self.work / "loader.zip"
        self.stock = {"BepInEx/patchers/": b"", "winhttp.dll": b"doorstop",
                      "BepInEx/core/BepInEx.Core.dll": b"core", "dotnet/coreclr.dll": b"runtime"}
        write_fixture(self.loader, self.stock)
        self.entries = {name: (ROOT / name).read_bytes() for name in (*packages.ZIP_METADATA, "icon.png")}
        self.plugin = "BepInEx/plugins/StageTourCustomSongs/"
        self.mod = {self.plugin + file: file.encode() for file in packages.MOD_FILES}
        self.entries.update(self.mod)
        self.mod[self.plugin + "LICENSE.txt"] = self.entries["LICENSE"]
        write_fixture(self.source, self.entries)

    def build_all(self, notices=None):
        with patch.object(packages, "BEPINEX_SHA256", sha256(self.loader.read_bytes()).hexdigest()):
            return packages.package(self.source, self.build, self.loader, notices)

    def check_zip(self, path, expected):
        with ZipFile(path) as archive:
            self.assertEqual(sorted(archive.namelist()), sorted(expected))
            for name, data in expected.items():
                self.assertEqual(archive.read(name), data, name)

    def test_full_adds_only_original_loader_notices_and_first_install_instructions(self):
        inputs = self.source.read_bytes(), self.loader.read_bytes()
        update, full = self.build_all()
        self.assertTrue(update.name.endswith("-MOD-ONLY-Update-win-x64.zip"))
        self.assertTrue(full.name.endswith("-FULL-First-Install-Includes-BepInEx-win-x64.zip"))
        self.assertEqual(len(self.mod), 9)
        self.check_zip(update, self.mod)
        notices = {"BepInEx/Notices/StageTourLoader/" + name: (ROOT / "LoaderNotices" / name).read_bytes()
                   for name in packages.LOADER_NOTICES}
        instructions = {"READ FIRST - Stage Tour Custom Songs.txt": (ROOT / "docs/FirstInstall.txt").read_bytes()}
        self.check_zip(full, {**self.stock, **self.mod, **notices, **instructions})
        self.assertEqual(inputs, (self.source.read_bytes(), self.loader.read_bytes()))

    def test_update_build_needs_no_loader(self):
        update, = packages.package(self.source, self.build)
        self.check_zip(update, self.mod)
        self.assertEqual(list(self.build.iterdir()), [update])

    def test_unverified_loader_or_edited_notice_prevents_output(self):
        with self.assertRaisesRegex(ValueError, "BepInEx"):
            packages.package(self.source, self.build, self.loader)
        notices = copytree(ROOT / "LoaderNotices", self.work / "notices")
        (notices / "dotnet-runtime-Windows-LICENSE-MSFT.txt").write_bytes(b"incorrect")
        with self.assertRaisesRegex(ValueError, "notice"):
            self.build_all(notices)
        self.assertFalse(list(self.build.glob("*.zip")))

    def test_rejects_mismatched_or_unexpected_mod_files(self):
        for name, value in [("LICENSE", b"wrong"), ("manifest.json", b"{}"), ("extra.dll", b"extra"),
                            (self.plugin + "CMUdict-LICENSE.txt", b"")]:
            with self.subTest(file=name), self.assertRaises(ValueError):
                write_fixture(self.source, {**self.entries, name: value})
                packages.package(self.source, self.build)
