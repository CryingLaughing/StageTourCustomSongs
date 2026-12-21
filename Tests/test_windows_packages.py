"""Verify the release layouts without downloading BepInEx or running the game."""

from hashlib import sha256
import json
from pathlib import Path
from shutil import copytree
import struct
import sys
from tempfile import TemporaryDirectory
from types import SimpleNamespace
import unittest
from unittest.mock import patch
from zipfile import ZipFile


ROOT = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(ROOT))
import package_source as source
import package_thunderstore as thunderstore
import package_windows as packages


def write_fixture(path, files):
    with ZipFile(path, "w") as archive:
        for name, data in files.items():
            archive.writestr(name, data)


def dll_header(machine):
    header = bytearray(88)
    header[:2] = b"MZ"
    struct.pack_into("<I4sH", header, 60, 64, b"PE\0\0", machine)
    struct.pack_into("<H", header, 86, 0x2000)
    return bytes(header)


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
        self.args = SimpleNamespace(plugin=self.work / "CustomSongs.dll", icon=ROOT / "icon.png",
                                    opus_decoder=self.work / "StageTourOpusDecoder.dll", output=self.source)
        self.args.plugin.write_bytes(dll_header(0x14C))  # AnyCPU managed DLL
        self.args.opus_decoder.write_bytes(dll_header(0x8664))
        thunderstore.package(self.args)
        with ZipFile(self.source) as archive:
            self.entries = {name: archive.read(name) for name in archive.namelist()}
        self.plugin = "BepInEx/plugins/StageTourCustomSongs/"
        self.mod = {
            self.plugin + "CustomSongs.dll": self.args.plugin.read_bytes(),
            self.plugin + "Native/StageTourOpusDecoder.dll": self.args.opus_decoder.read_bytes(),
            self.plugin + "CMUdict-LICENSE.txt": (ROOT / "dict/CMUdict-LICENSE.txt").read_bytes(),
            self.plugin + "LICENSE.txt": (ROOT / "LICENSE").read_bytes(),
        }
        for name in thunderstore.OPUS_NOTICES:
            self.mod[self.plugin + "Native/Notices/" + name] = (ROOT / "Native/Notices" / name).read_bytes()

    def build_all(self, notices=None):
        with patch.object(packages, "BEPINEX_SHA256", sha256(self.loader.read_bytes()).hexdigest()):
            return packages.package(self.source, self.build, self.loader, notices)

    def check_zip(self, path, expected):
        with ZipFile(path) as archive:
            self.assertEqual(sorted(archive.namelist()), sorted(expected))
            for name, data in expected.items():
                self.assertEqual(archive.read(name), data, name)

    def test_thunderstore_has_manager_instructions_and_only_the_two_dlls(self):
        self.assertEqual(set(self.entries), (set(self.mod) - {self.plugin + "LICENSE.txt"}) |
                         {"README.md", "LICENSE", "icon.png", "manifest.json", "SongAuthoring.md"})
        manifest = json.loads(self.entries["manifest.json"])
        self.assertEqual(manifest["dependencies"], ["BepInEx-BepInExPack_IL2CPP-6.0.788"])
        readme = self.entries["README.md"].decode("utf-8")
        self.assertEqual(readme.count("![STAGE TOUR Rebinding on Thunderstore]"), 1)
        self.assertIn("](https://thunderstore.io/c/stage-tour/p/CryingLaughing/StageTourRebinding/)", readme)
        for label in (manifest["version_number"], "r2modman", "BepInExPack IL2CPP", "Start modded", "Required Notice"):
            self.assertIn(label, readme)
        for label in ("<!-- manual-install -->", "-MOD-ONLY-", "-FULL-", "6.0.0-be.793"):
            self.assertNotIn(label, readme)

    def test_rejects_unmarked_readme_and_wrong_decoder_architecture(self):
        with self.assertRaisesRegex(ValueError, "manual installation"):
            thunderstore.manager_readme("## Install on Windows")
        self.args.opus_decoder.write_bytes(dll_header(0x14C))
        with self.assertRaisesRegex(ValueError, "Windows x64"):
            thunderstore.package(self.args)

    def test_source_includes_scanner_and_test_host_without_build_outputs(self):
        path = source.package(SimpleNamespace(icon=self.args.icon, output=self.work / "source.zip"))
        with ZipFile(path) as archive:
            self.assertEqual(archive.read("README.md"), (ROOT / "README.md").read_bytes())
            self.assertIn("Tests/ManagedScanner/ManagedScanner.csproj", archive.namelist())
            self.assertIn("Tests/ManagedScanner/Program.cs", archive.namelist())
            for directory in ("Runtime", "Runtime/Scanner"):
                for file in (ROOT / directory).glob("*.cs"):
                    self.assertEqual(archive.read(file.relative_to(ROOT).as_posix()), file.read_bytes())
            for entry in archive.namelist():
                self.assertFalse(entry.endswith((".exe", ".dll")) or "/obj/" in entry or "/bin/" in entry, entry)

    def test_menu_and_guide_punctuation_is_utf8(self):
        # A Windows-1252 round trip can leave damaged punctuation in valid UTF-8.
        damaged = [char.encode("utf-8").decode("cp1252") for char in "\u2026\u00b7\u2192\u00d7\u2014"]
        for path in [*(ROOT / "Runtime").glob("*.cs"), *ROOT.glob("*.md"), *(ROOT / "docs").glob("*.md")]:
            text = path.read_text(encoding="utf-8-sig")
            for token in damaged:
                if token in text:
                    self.fail(f"Misencoded punctuation in {path.relative_to(ROOT)}: {token!r}")

    def test_full_adds_only_original_loader_notices_and_first_install_instructions(self):
        inputs = self.source.read_bytes(), self.loader.read_bytes()
        update, full = self.build_all()
        self.assertTrue(update.name.endswith("-MOD-ONLY-Update-win-x64.zip"))
        self.assertTrue(full.name.endswith("-FULL-First-Install-Includes-BepInEx-win-x64.zip"))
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
                            (self.plugin + "Scanner/StageTourSongTool.exe", b"obsolete"),
                            (self.plugin + "Scanner/Python-LICENSE.txt", b"obsolete"),
                            (self.plugin + "CMUdict-LICENSE.txt", b"")]:
            with self.subTest(file=name), self.assertRaises(ValueError):
                write_fixture(self.source, {**self.entries, name: value})
                packages.package(self.source, self.build)
