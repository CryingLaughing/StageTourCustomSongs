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

    def test_inspect_only_the_selected_custom_song_of_this_run(self):
        self.tour("all")
        save = self.data / "tour.json"
        backup = self.data / "tour.json.bak"
        chosen = dict(StartingSeed=4294967295, CurrentSong="custom_test", CurrentInstrument="FiveFretGuitar")
        expected = {"Id": "custom_test", "Instrument": "FiveFretGuitar"}
        empty = {"Id": None, "Instrument": None}
        self.assertEqual(self.tour("song"), empty)
        backup.write_text(json.dumps(chosen))
        self.assertEqual(self.tour("song"), expected)
        save.write_text("{")
        self.assertEqual(self.tour("song"), expected)
        self.assertEqual(save.read_text(), "{")
        for values in ({"StartingSeed": 7}, {"CurrentSong": "official_track"},
                       {"CurrentSong": None, "OfferedSongsId": ["custom_test"]}):
            with self.subTest(values=values):
                save.write_text(json.dumps({**chosen, **values}))
                self.assertEqual(self.tour("song"), empty)
        save.write_text(json.dumps(chosen))
        self.assertEqual(self.tour("song"), expected)
        self.assertEqual(self.tour("song", slot=2), empty)
        self.assertEqual(self.tour("song", campaign=1), empty)
        self.tour("base")
        self.assertEqual(self.tour("song"), empty)
        self.assertEqual(json.loads(save.read_text()), chosen)

    def test_unresolved_custom_selection_cannot_be_replaced_on_continue(self):
        self.tour("all")
        save = self.data / "tour.json"
        choices = self.data / "Tour Libraries.json"
        chosen = dict(StartingSeed=4294967295, CurrentSong="custom_test", CurrentInstrument="FiveFretGuitar",
                      CampaignType="Shred", Difficulty="Hard", Stats={"TourSize": 12})
        save.write_text(json.dumps(chosen))
        self.assertFalse(self.tour("blocked"))
        for values in (dict(StartingSeed=7), dict(Difficulty="Easy"), dict(Stats={"TourSize": 15}),
                       dict(CampaignType="Beats")):
            with self.subTest(values=values):
                save.write_text(json.dumps({**chosen, **values}))
                self.assertTrue(self.tour("blocked"))
        save.write_text(json.dumps(chosen))
        before = save.read_bytes()
        choices.unlink()
        self.assertTrue(self.tour("blocked"))
        choices.write_text("{")
        self.assertTrue(self.tour("blocked"))
        self.assertEqual(save.read_bytes(), before)
        backup = save.with_name("tour.json.bak")
        save.rename(backup)
        self.assertTrue(self.tour("blocked"))
        self.assertEqual(backup.read_bytes(), before)
        save.write_text(json.dumps({**chosen, "CurrentSong": "official_track"}))
        self.assertFalse(self.tour("blocked"))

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
