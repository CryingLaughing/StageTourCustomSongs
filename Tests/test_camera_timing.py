"""Read generated venue directions without overriding native shot selection."""

import unittest

from test_performance_cues import PerformanceProbe, directions, part, song
from chart_codec import delta_series, guitar_track, replace_track, section_name


class CameraTimingTest(PerformanceProbe):
    def shots(self, source, markers=()):
        track = delta_series([(t, "Verse") for t in markers], section_name)
        return list(directions(self.play(replace_track(source, 2, track))))

    def test_section_moves_existing_cut_without_adding_one(self):
        source = song(part())
        original = [t for t, _, _ in self.shots(source)]
        # Outside the initial 400 ms beat-grid snap, but within reach of
        # the nearest cut with enough room before the following shot.
        target = original[2] + 800_000
        moved = [t for t, _, _ in self.shots(source, [target])]
        self.assertEqual(moved, original[:2] + [target] + original[3:])

    def test_solo_wins_over_nearby_section_and_recent_closeup(self):
        source = song(part(), part())
        original = self.shots(source)
        self.assertNotEqual(original[1][1], 0)
        target = original[2][0] + 1_100_000
        for index, flag in ((4, 1), (5, 2)):
            with self.subTest(track=index):
                solo = guitar_track(part(), [], [(target, 2_000_000)])
                shots = self.shots(replace_track(source, index, solo), [target + 100_000])
                self.assertEqual(len(shots), len(original))
                self.assertIn((target, flag, 12), shots)

    def test_silent_solo_is_never_featured(self):
        source = song(part(end=2_000_000), part(), solos=[(8_100_000, 4_000_000)])
        shots = self.shots(source)
        self.assertIn((8_100_000, 0, 13), shots)
        self.assertFalse(any(focus & 1 for t, focus, _ in shots if t > 3_000_000))

    def test_overlapping_solos_keep_both_entrances(self):
        source = song(part(), part(), solos=[(4_500_000, 5_000_000), (7_000_000, 1_000_000)])
        shots = self.shots(source)
        self.assertIn((4_500_000, 1, 12), shots)
        self.assertIn((7_000_000, 1, 12), shots)

    def test_dense_markers_keep_spacing_at_both_edges_and_between_cuts(self):
        source = song(part(), part(), solos=[(750_000, 1_000_000), (31_750_000, 100_000)])
        markers = list(range(0, 32_000_000, 125_000))
        shots = self.shots(source, markers)
        self.assertEqual(shots, self.shots(source, markers))
        self.assertGreater(len(shots), 8)
        edges = [0] + [t for t, _, _ in shots] + [32_000_000]
        self.assertTrue(all(b - a >= 1_000_000 for a, b in zip(edges, edges[1:])))


if __name__ == "__main__":
    unittest.main()
