"""Check split-drum levels without loading game assemblies or audio assets."""

import subprocess
import unittest

from dotnet_probe import build_probe


class DrumMixLevelTest(unittest.TestCase):
    def test_preview_gameplay_and_streaming_gain(self):
        probe = build_probe(type(self), "Tests/DrumMixLevelProbe.cs", "Runtime/DrumMixLevel.cs")
        subprocess.run(["dotnet", probe], check=True)
