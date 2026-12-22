import subprocess
import unittest

from dotnet_probe import build_probe


class SongQueryTest(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.probe = build_probe(cls, "Tests/SongQueryProbe.cs", "Runtime/SongQuery.cs")

    def search(self, *queries):
        result = subprocess.run(["dotnet", self.probe, *queries], capture_output=True,
                                text=True, check=True)
        return result.stdout.splitlines()

    def test_source_alone_has_no_title_constraint(self):
        self.assertEqual(self.search("custom", "official"), ["True|", "False|"])

    def test_field_matches_only_the_requested_metadata(self):
        self.assertEqual(self.search("--fields", "Song", "official", "Artist", "official",
                                     "Artist", "CAFE", "Album", "umm", "Charter", "sky",
                                     "Genre", "rock", "Source", "official", "Source", "custom"),
                         ["True", "False", "True", "True", "True", "True", "False", "True"])

    def test_source_and_artist(self):
        self.assertEqual(self.search("custom bruno mars", "official  blink-182"),
                         ["True|bruno mars", "False|blink-182"])

    def test_whole_words_and_literal_titles(self):
        self.assertEqual(self.search("customers", "the official", '"custom song"', "officially"),
                         ["All|customers", "All|the official", "All|custom song", "All|officially"])
