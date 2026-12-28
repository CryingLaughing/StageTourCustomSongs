"""Exercise actual playlist edits made against stale menu snapshots."""
import subprocess
from tempfile import TemporaryDirectory
import unittest

from dotnet_probe import build_probe


class PlaylistStoreTest(unittest.TestCase):
    def test_concurrent_edits_and_conflicts(self):
        probe = build_probe(self, "Tests/PlaylistStoreProbe.cs", "Runtime/PlaylistStore.cs")
        with TemporaryDirectory() as root:
            subprocess.run(["dotnet", probe, root], check=True)
