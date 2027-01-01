import subprocess
import unittest

from dotnet_probe import build_probe


class MenuMusicTests(unittest.TestCase):
    def test_shuffle_cycles_rejection_and_library_replacement(self):
        probe = build_probe(type(self), "Tests/MenuShuffleProbe.cs", "Runtime/MenuShuffle.cs")
        subprocess.run(["dotnet", probe], check=True)
