"""Regression cases for minor legacy export errors in song.ini."""

import configparser
from pathlib import Path
import sys
from tempfile import TemporaryDirectory
import unittest

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "Tools"))

from song_tool import read_ini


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


if __name__ == "__main__":
    unittest.main()
