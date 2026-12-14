"""Check .chart tempo precision through native output."""

from fractions import Fraction
import unittest

from test_chart_accuracy import Block, EXPERT, GREEN, STRUM, blocks, chart_duration_us, guitar_notes
from chart_import import SourceChart, TempoMap, parse_sync


LONG_CHART = """
[Song] {
  Resolution = 480
}
[SyncTrack] {
  0 = B 180000
}
[Events] {
  2400000 = E "section Outro"
  2402400 = E "end"
}
[ExpertSingle] {
  2400000 = N 0 720
}
"""


class ChartTimingTest(unittest.TestCase):
    def test_long_chart_shares_clock_for_notes_beats_sections_and_end(self):
        # At beat 5,000 a rounded 333,333 us quarter would be 1.667 ms early.
        native, _, bpm, _ = SourceChart.from_text(LONG_CHART).compile(1_700_000_000, {"delay": "-18.25"})
        start = round(Fraction(5_000_000_000, 3)) - 18_250
        self.assertEqual(bpm, 180.0)
        self.assertEqual(guitar_notes(native)[EXPERT], [(start, STRUM, GREEN, 500_000)])
        sync, beats, sections = map(Block, blocks(native)[:3])
        self.assertEqual(sync.series(lambda: (sync.integer(),)), [(0, 333_333)])
        self.assertIn((start, 0), beats.series(lambda: (beats.byte(),)))
        self.assertEqual(sections.integer(), 1)
        self.assertEqual(sections.varint(), start)
        self.assertEqual(chart_duration_us(native), round(Fraction(5_005_000_000, 3)) - 18_250)

    def test_integral_bpm_period_matches_an_explicit_microsecond_period(self):
        bpm = SourceChart.from_text(LONG_CHART.replace("B 180000", "B 150000"))
        period = SourceChart.from_text(LONG_CHART.replace("B 180000", "U 400000"))
        self.assertEqual(bpm.compile(2_100_000_000, {}), period.compile(2_100_000_000, {}))

    def test_fractional_periods_stay_continuous_across_changes(self):
        rows = [(1, "0", "B 137123"), (2, "713", "U 500013"), (3, "991", "B 222222")]
        tempos, _ = parse_sync(rows)
        first = Fraction(60_000_000_000, 137123)
        last = Fraction(60_000_000_000, 222222)
        for offset in (-750_000, 0, 250_000):
            clock = TempoMap.create(192, offset, tempos)
            self.assertEqual(clock.exact_time(clock.tick_at(0)), 0)
            for tick in (0, 712, 713, Fraction(1427, 2), 990, 991, 992, 1_234_567):
                elapsed = (min(tick, 713) * first + max(0, min(tick, 991) - 713) * 500013
                           + max(0, tick - 991) * last)
                expected = offset + elapsed / 192
                self.assertEqual(clock.exact_time(tick), expected)
                self.assertEqual(clock.tick_at(expected), tick)
                self.assertEqual(clock.time(tick), round(expected))

    def test_dense_tempo_map_avoids_unbounded_denominators(self):
        bpms = range(132001, 134001, 2)
        rows = [(i + 1, str(i * 96), f"B {bpm}") for i, bpm in enumerate(bpms)]
        tempos, _ = parse_sync(rows)
        clock = TempoMap.create(480, 0, tempos)
        self.assertLessEqual(clock.units_per_us, 480 * 2**48)
        expected = sum(Fraction(60_000_000_000, 5 * bpm) for bpm in bpms)
        end = len(rows) * 96
        self.assertEqual(clock.time(end), round(expected))
        self.assertEqual(clock.tick_at(clock.exact_time(end)), end)


if __name__ == "__main__":
    unittest.main()
