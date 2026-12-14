"""Exercise the Tour library preference and per-run opt-ins across restarts."""

import json
from pathlib import Path
import subprocess
from tempfile import TemporaryDirectory
import unittest

from dotnet_probe import build_probe


class TourLibraryTest(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.probe = build_probe(cls, "Tests/TourLibraryProbe.cs", "Runtime/TourLibraryStore.cs")

    def setUp(self):
        temp = TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.data = Path(temp.name) / "Mod data"

    def tour(self, action="resume", slot=1, campaign=0, seed=4294967295, difficulty=3, size=12):
        identity = map(str, (slot, campaign, seed, difficulty, size))
        output = subprocess.run(["dotnet", self.probe, self.data, action, *identity],
                                capture_output=True, check=True, text=True)
        return json.loads(output.stdout)

    def test_only_the_saved_run_resumes_with_custom_songs(self):
        self.assertEqual(self.tour(), {"LastChoice": False, "Included": False})
        self.tour("all")
        self.tour("unload")
        self.assertEqual(self.tour(), {"LastChoice": True, "Included": True})
        for changed in ({"slot": 2}, {"campaign": 1}, {"seed": 42}, {"difficulty": 2}, {"size": 8}):
            with self.subTest(**changed):
                self.assertEqual(self.tour(**changed), {"LastChoice": True, "Included": False})

    def test_base_game_replaces_the_same_seed_without_changing_another_slot(self):
        self.tour("all")
        self.tour("all", slot=2)
        self.tour("base")
        self.assertEqual(self.tour(), {"LastChoice": False, "Included": False})
        self.assertEqual(self.tour(slot=2), {"LastChoice": False, "Included": True})

    def test_completing_a_tour_keeps_only_the_menu_preference(self):
        self.tour("all")
        self.tour("complete")
        self.assertEqual(self.tour(), {"LastChoice": True, "Included": False})

    def test_unwritable_preferences_do_not_enable_custom_songs(self):
        self.data.write_text("A file blocks the mod directory")
        self.assertEqual(self.tour("all"), {"LastChoice": False, "Included": False})
