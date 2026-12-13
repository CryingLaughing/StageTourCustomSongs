"""Check the runtime's duplicate reader against the scanner's actual output."""

from contextlib import redirect_stderr, redirect_stdout
from io import StringIO
import json
from pathlib import Path
import shutil
import subprocess
import sys
from tempfile import TemporaryDirectory
import unittest
from unittest.mock import Mock

from verify_incremental import create_fixture, folders

ROOT = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(ROOT / "Tools"))
import song_tool


@unittest.skipUnless(shutil.which("dotnet"), "Duplicate reader tests require a .NET SDK")
class IdenticalSongsReaderTest(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        temp = TemporaryDirectory()
        cls.addClassCleanup(temp.cleanup)
        directory = Path(temp.name)
        version = subprocess.run(["dotnet", "--version"], cwd=directory, capture_output=True, text=True)
        major = version.stdout.partition(".")[0].strip()
        if version.returncode or not major.isdigit() or int(major) < 7:
            raise unittest.SkipTest("Duplicate reader tests require a .NET SDK with C# 11")
        for source in ("Tests/IdenticalSongsProbe.cs", "Runtime/IdenticalSongs.cs"):
            shutil.copyfile(ROOT / source, directory / Path(source).name)
        target = f"net{major}.0"
        (directory / "Probe.csproj").write_text(f"""<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>{target}</TargetFramework>
    <LangVersion>11</LangVersion>
    <NuGetAudit>false</NuGetAudit>
  </PropertyGroup>
</Project>""", encoding="utf-8")
        subprocess.run(["dotnet", "build", "--nologo", "--verbosity", "quiet"], cwd=directory, check=True)
        cls.probe = directory / "bin" / "Debug" / target / "Probe.dll"

    def setUp(self):
        temp = TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.data = Path(temp.name).resolve()
        self.index = self.data / song_tool.IDENTICAL_FILE
        self.packages = self.data / "CustomSongs"
        self.ids = ["custom_z", "custom_b", "custom_a"]  # Scan in descending ID order.
        with TemporaryDirectory() as library:
            folders(self.data, library)
            for position, identifier in enumerate(self.ids):
                folder = create_fixture(Path(library) / str(position))
                ini = f"[song]\nid = {identifier}\nname = Song\nartist = Band\n"
                if position == 2:
                    # Same raw notes.chart, different audio, author and compiled note times.
                    ini += "charter = Alex\ndelay = 100\n"
                    audio = folder / "song.wav"
                    audio.write_bytes(audio.read_bytes()[:-1] + b"\x01")
                (folder / "song.ini").write_text(ini, encoding="utf-8")
            inspector = Mock()
            inspector.duration_us.return_value = 8_000_000
            with redirect_stdout(StringIO()), redirect_stderr(StringIO()) as errors:
                self.assertEqual(song_tool.scan(self.data, inspector), 0, errors.getvalue())
        # The reader must work even with the original library disconnected.
        self.assertCountEqual((folder.name for folder in self.packages.iterdir()), self.ids)

    def read(self):
        result = subprocess.run(["dotnet", self.probe, self.data], check=True, capture_output=True)
        return json.loads(result.stdout)

    def test_scan_order_and_missing_or_stale_packages(self):
        index = json.loads(self.index.read_bytes())
        self.assertEqual(index["version"], 2)
        self.assertEqual(len({item["chart"] for item in index["groups"][0]}), 2)
        self.assertEqual(self.read(), [self.ids])
        shutil.rmtree(self.packages / self.ids[0])
        self.assertEqual(self.read(), [self.ids[1:]])
        for name in song_tool.PACKAGE_FILES:
            with self.subTest(file=name):
                path = self.packages / self.ids[1] / name
                original = path.read_bytes()
                path.write_bytes(original + b" ")
                self.assertEqual(self.read(), [])
                path.write_bytes(original)

    def test_v1_requires_matching_compiled_charts_and_displays_lowest_id(self):
        index = json.loads(self.index.read_bytes())
        self.index.write_text(json.dumps(dict(index, version=1)), encoding="utf-8")
        self.assertEqual(self.read(), [sorted(self.ids[:2])])

    def test_invalid_or_missing_index_keeps_all_copies_visible(self):
        index = json.loads(self.index.read_bytes())
        for invalid in ("{", json.dumps(dict(index, version=3)),
                        json.dumps(dict(index, groups=index["groups"] * 2))):
            self.index.write_text(invalid, encoding="utf-8")
            self.assertEqual(self.read(), [])
        self.index.unlink()
        self.assertEqual(self.read(), [])


if __name__ == "__main__":
    unittest.main()
