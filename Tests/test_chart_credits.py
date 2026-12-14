"""Exercise the same credit cleaner and visible-song index used in Quickplay."""

import json
import subprocess
import unittest

from dotnet_probe import build_probe


class ChartCreditsTest(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.probe = build_probe(cls, "Tests/ChartCreditsProbe.cs", "Runtime/CustomSongText.cs",
                                "Runtime/ChartCredits.cs")

    def credits(self, songs):
        result = subprocess.run(["dotnet", self.probe], input=json.dumps(songs),
                                text=True, capture_output=True, check=True)
        return json.loads(result.stdout)

    def test_only_matching_title_and_artist_share_a_row_credit(self):
        songs = [["a", "<b>Title</b>", "Band", "<color=#11AA11>Zoë</color>"],
                 ["b", "title", " BAND ", "ΩHM & Jo"],
                 ["c", "Title", "Other band", "Kim"],
                 ["d", "Another song", "Band", "Sam"],
                 ["e", "Title", "Band", "ZOË"]]
        self.assertEqual(self.credits(songs)["rows"], {"a": "Zoë", "b": "ΩHM & Jo", "e": "ZOË"})
        self.assertEqual(self.credits(songs[:1])["rows"], {})

    def test_missing_author_still_counts_as_a_version(self):
        songs = [["a", "Test", "Band", "Band"], ["b", "Test", "Band", "Jo"]]
        self.assertEqual(self.credits(songs)["rows"], {"b": "Jo"})

    def test_placeholder_and_malformed_names(self):
        bad = [None, "", "band", "Unknown Charter", "RBN Unknown Author", "<b><color", "<SIZE=20"]
        good = ["Alias Unknown", "<3", "Noël", "A\u0301", "Ω", "A" + "\u0301" * 30 + "B",
                "<b>A</b><br> & <i>B</i>", "A\u200bB", "Kim</noparse><sprite=4>"]
        songs = [[str(i), "Song", "Band", name] for i, name in enumerate(bad + good)]
        self.assertEqual(self.credits(songs)["authors"], [None] * len(bad) + good[:5] +
                         ["AB", "A & B", "AB", "Kim"])
