"""Exercise local band and solo records without the game or a scan."""

import subprocess
from tempfile import TemporaryDirectory
import unittest

from dotnet_probe import build_probe


class PersonalBestTest(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.probe = build_probe(cls, "Tests/PersonalBestProbe.cs", "Runtime/PersonalBestStore.cs")

    def test_band_records_survive_reload_and_stay_separate(self):
        with TemporaryDirectory() as directory:
            subprocess.run(["dotnet", self.probe, directory], check=True)
