"""Only isolate entries that independently fail a native catalogue load."""

import json
import subprocess
import unittest

from dotnet_probe import build_probe


class CatalogRecoveryTest(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.probe = build_probe(cls, "Tests/CatalogRecoveryProbe.cs", "Runtime/CatalogRecovery.cs")

    def recover(self, count, bad=(), conflict=()):
        payload = {"count": count, "bad": bad, "conflict": conflict}
        run = subprocess.run(["dotnet", self.probe], input=json.dumps(payload),
                             check=True, capture_output=True, text=True)
        return json.loads(run.stdout)

    def test_single_bad_song_large_library(self):
        for pos in (0, 4494, 8987):
            with self.subTest(pos=pos):
                report = self.recover(8988, [pos])
                self.assertEqual(report["result"], [i for i in range(8988) if i != pos])
                self.assertEqual(report["rejected"], [pos])
                self.assertLessEqual(report["calls"], 29)
                self.assertLessEqual(report["rows"], 3 * 8988 + 14)

    def test_isolates_multiple_entries_in_order(self):
        report = self.recover(13, [1, 2, 9])
        self.assertEqual(report["result"], [0, 3, 4, 5, 6, 7, 8, 10, 11, 12])
        self.assertEqual(report["rejected"], [1, 2, 9])

    def test_no_partial_result_if_combined_survivors_fail(self):
        for bad in ([], [2]):
            report = self.recover(8, bad, [0, 7])
            self.assertIsNone(report["result"])
            self.assertIsNone(report["rejected"])

    def test_no_guess_on_transient_or_systemic_failure(self):
        for size, bad in ((0, []), (1, [0]), (2, [0, 1]), (8, []),
                          (8988, list(range(8988))), (8988, [1, 2300, 5500, 8900])):
            report = self.recover(size, bad)
            self.assertIsNone(report["result"])
            self.assertIsNone(report["rejected"])
            self.assertLessEqual(report["calls"], 64)
