"""Genre registration when different chart labels share a native Quickplay key."""

import json
import subprocess
import unittest

from dotnet_probe import build_probe


class CatalogGenresTest(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.probe = build_probe(cls, "Tests/CatalogGenresProbe.cs", "Runtime/CatalogGenres.cs")

    def merge(self, songs, stock=None, maps=()):
        payload = {
            "manifest": {"Genres": stock} if stock is not None else {},
            "songs": [{"Genre": name} for name in songs],
            "maps": maps,
            "keys": {"N\u00fc Metal": "nu metal", "Nu  Metal": "nu metal", "\u0301": ""},
        }
        result = subprocess.run(["dotnet", self.probe], input=json.dumps(payload),
                                check=True, capture_output=True, text=True)
        merged = json.loads(result.stdout)
        self.assertEqual(merged["maps"], list(maps))
        return merged["manifest"]["Genres"], [s["Genre"] for s in merged["songs"]]

    def test_aliases_within_and_between_charts(self):
        genres, songs = self.merge(["Nu Metal", "N\u00fc Metal", "Nu Metal",
                                    [" NU METAL ", "Nu  Metal", "N\u00fc Metal", "Nu-Metal"]])
        self.assertEqual(genres, {"Nu Metal": [], "Nu-Metal": []})
        self.assertEqual(songs, [["Nu Metal"]] * 3 + [["Nu Metal", "Nu-Metal"]])

    def test_stock_subgenre_keeps_its_parent_and_display_name(self):
        stock = {"Metal": ["N\u00fc Metal"]}
        genres, songs = self.merge(["Nu Metal", "Nu  Metal"], stock, [{"Nu Metal": []}])
        self.assertEqual(genres, stock)
        self.assertEqual(songs, [["N\u00fc Metal"], ["N\u00fc Metal"]])

    def test_explicit_genre_maps_reuse_roots_and_merge_children(self):
        maps = [{"Nu Metal": ["Alternative"]}, {"N\u00fc Metal": ["ALTERNATIVE", "Rap Metal"]}]
        genres, songs = self.merge([["N\u00fc Metal", "rap metal"]], {"Nu  Metal": []}, maps)
        self.assertEqual(genres, {"Nu  Metal": ["Alternative", "Rap Metal"]})
        self.assertEqual(songs, [["Nu  Metal", "Rap Metal"]])

    def test_empty_keys_use_existing_fallback_only_when_needed(self):
        genres, songs = self.merge([None, [], ["", " ", "\u0301"], ["\u0301", "Metal"]], {"OTHER": []})
        self.assertEqual(genres, {"OTHER": [], "Metal": []})
        self.assertEqual(songs, [["OTHER"], ["OTHER"], ["OTHER"], ["Metal"]])
