"""Regression cases for minor legacy export errors in song.ini."""

import configparser
from pathlib import Path
import sys
from tempfile import TemporaryDirectory
import unittest

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "Tools"))

from song_tool import chart_author, read_ini


class SongMetadataTest(unittest.TestCase):
    def parse(self, text):
        with TemporaryDirectory() as folder:
            ini = Path(folder) / "song.ini"
            original = text.encode("utf-8")
            ini.write_bytes(original)
            warnings = []
            values = read_ini(ini, warnings)
            self.assertEqual(ini.read_bytes(), original)
            return values, warnings

    def test_legacy_header_and_unindented_loading_phrase(self):
        for text in ("[Song\nname = Title\ndelay = -25\n",
                     "[song]\nname = Title\ndelay = -25\nloading_phrase = Text\n\nOne more sentence.\n",
                     "[song]\nname = Title\ndelay = -25\nloading_phrase = Text\n\\\n"):
            with self.subTest(text=text):
                values, warnings = self.parse(text)
                self.assertEqual((values["name"], values["delay"]), ("Title", "-25"))
                self.assertEqual(len(warnings), 1)

    def test_other_errors_still_rejected(self):
        for text in ("[other\nname = Title\n", "[song]\nname = Title\ndelay 125\n",
                     "[song]\nloading_phrase = Text\ndelay 125\n", "[song]\nname = Title\nExtra text."):
            with self.subTest(text=text), self.assertRaises(configparser.ParsingError):
                self.parse(text)

    def test_chart_author_keeps_valid_names_and_priority(self):
        chart = {"charter": "<color=#3377cc>Ω</color>HM"}
        for name in ("Alias Unknown", "<3", "Various Charters", "<b><color=red>José</color></b>"):
            with self.subTest(name=name):
                self.assertEqual(chart_author({"charter": name, "frets": "Jo"}, chart, "Band"), name)
        self.assertEqual(chart_author({"charter": "<color", "frets": "Jo"}, chart, "Band"), "Jo")
        self.assertEqual(chart_author({"frets": "Jo"}, chart, "Band"), "Jo")

    def test_chart_author_uses_other_fields_for_incomplete_credits(self):
        chart = {"charter": "<color=red>Alex</color>"}
        for bad in ("<color", "<b><COLOR", "<size=12", "<b></b>", "Unknown Charter",
                    "  UNKNOWN  author ", "<i>RBN Unknown Author</i>"):
            with self.subTest(bad=bad):
                ini = {"charter": bad, "frets": "Unknown"}
                self.assertEqual(chart_author(ini, chart, "Band"), chart["charter"])
                self.assertEqual(chart_author(ini, {"charter": bad}, "Band"), "Band")
        self.assertEqual(chart_author({}, {}, "Band"), "Band")


if __name__ == "__main__":
    unittest.main()
