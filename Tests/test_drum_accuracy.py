"""Check native drum lanes, phrase markers and sparse Expert flags."""

import unittest

from test_chart_accuracy import Block, blocks, midi_event, midi_note, midi_source, midi_track
from chart_codec import DIFFICULTIES, without_drum_motion
from chart_import import SourceChart
from drum_import import FLAM, PHRASE_ORDER, PLUS_KICK


def compiled_drums(source, ini, duration=4_000_000):
    song, parts, _, _ = source.compile(duration, ini)
    block = Block(blocks(without_drum_motion(song))[6])
    phrases = {key: block.series(lambda: (block.varint(),)) for key in PHRASE_ORDER}
    assert [block.integer() for _ in range(3)] == [0, 0, 0]
    notes = {tier: block.series(lambda: (block.byte(), block.byte())) for tier in DIFFICULTIES}
    flags = block.series(lambda: (block.byte(),))
    assert block.index == len(block.data)
    return parts, phrases, notes, flags


def text_drums(rows):
    return SourceChart.from_text("""[Song] {
  Resolution = 480
}
[SyncTrack] {
  0 = B 120000
}
""" + rows)


class DrumAccuracyTest(unittest.TestCase):
    def test_double_kick_marker_on_regular_expert_kick_is_preserved(self):
        # Same lane and tick, in both event orders. A simultaneous pad stays
        # playable on standard Expert even when the kick requires Expert+.
        events = (midi_note(480, 96) + midi_note(480, 95) + midi_note(480, 97)
                  + midi_note(960, 96) + midi_note(1440, 95, 60) + midi_note(1440, 96, 120))
        midi = midi_source({}, midi_track("TEMPO", ()), midi_track("PART DRUMS", events))
        chart = text_drums("""[ExpertDrums] {
  480 = N 0 0
  480 = N 32 0
  480 = N 1 0
  960 = N 0 0
  1440 = N 32 0
  1440 = N 0 0
}""")
        for name, source in (("MIDI", midi), (".chart", chart)):
            with self.subTest(format=name):
                parts, _, notes, flags = compiled_drums(source, {})
                self.assertEqual(flags, [(500_000, PLUS_KICK), (1_500_000, PLUS_KICK)])
                self.assertEqual(notes["expert"], [(500_000, 3, 0), (1_000_000, 1, 0), (1_500_000, 1, 0)])
                self.assertEqual(parts["Drums"], ("expert", "expert_plus"))

    def test_fifth_pad_in_pro_midi_keeps_tom_dynamics_and_other_cymbals(self):
        ini = {"pro_drums": "true"}
        events = [(0, midi_event(1, b"[ENABLE_CHART_DYNAMICS]"))]
        events += midi_note(480, 74) + midi_note(480, 77, velocity=127)
        events += midi_note(960, 77, velocity=1) + midi_note(1440, 76)
        source = midi_source(ini, midi_track("TEMPO", ()), midi_track("PART DRUMS", events))
        _, _, notes, _ = compiled_drums(source, ini)
        self.assertEqual(notes["medium"], [(500_000, 32 | 16, 8), (1_000_000, 16, 128), (1_500_000, 128, 0)])

    def test_pro_text_chart_preserves_green_tom_and_standard_hard_skips_extra_kicks(self):
        source = text_drums("""[HardDrums] {
  480 = N 32 0
  960 = N 32 0
  960 = N 5 0
  1440 = N 4 0
  1440 = N 68 0
  1440 = N 5 0
}""")
        parts, _, notes, flags = compiled_drums(source, {"pro_drums": "true"})
        self.assertEqual(notes["hard"], [(1_000_000, 16, 0), (1_500_000, 128 | 8, 0)])
        self.assertEqual(parts["ProDrums"], ("hard",))
        self.assertFalse(flags)

    def test_explicit_five_lane_takes_priority_over_pro(self):
        ini = {"pro_drums": "true", "five_lane_drums": "true"}
        source = text_drums("""[EasyDrums] {
  480 = N 4 0
  960 = N 2 0
  1440 = N 4 0
  1440 = N 5 0
}""")
        _, _, notes, _ = compiled_drums(source, ini)
        self.assertEqual(notes["easy"], [(500_000, 128, 0), (1_000_000, 32, 0), (1_500_000, 128 | 8, 0)])

    def test_guitar_power_override_leaves_drum_solos_and_power_separate(self):
        ini = {"multiplier_note": "103"}
        events = midi_note(480, 103, 240) + midi_note(960, 116, 240)
        events += midi_note(480, 97) + midi_note(960, 98)
        source = midi_source(ini, midi_track("TEMPO", ()), midi_track("PART DRUMS", events))
        _, phrases, _, _ = compiled_drums(source, ini)
        self.assertEqual(phrases["solo"], [(500_000, 250_000)])
        self.assertEqual(phrases["power"], [(1_000_000, 250_000)])

    def test_long_gaps_use_neutral_flags_only_on_existing_expert_notes(self):
        # Space the hits by 20 minutes, with 40 or 60 minutes between flags.
        hits = [1, 0, 32, 1, 2, 1, 0, 1]
        rows = "".join(f"  {n * 1_152_000} = N {pad} 0\n" for n, pad in enumerate(hits))
        source = text_drums("[ExpertDrums] {\n" + rows + "  5760000 = N 109 0\n}")
        parts, _, notes, flags = compiled_drums(source, {}, 8_401_000_000)
        self.assertIn("expert_plus", parts["Drums"])
        self.assertEqual(notes["expert"], [(n * 1_200_000_000, lane, 0)
                                           for n, lane in enumerate((2, 1, 1, 2, 4, 2, 1, 2))])
        self.assertEqual(flags, [(1_200_000_000, 0), (2_400_000_000, PLUS_KICK),
                                 (3_600_000_000, 0), (4_800_000_000, 0), (6_000_000_000, FLAM)])

    def test_unrepresentable_hit_gap_still_fails(self):
        source = text_drums("""[ExpertDrums] {
  0 = N 1 0
  2304000 = N 32 0
}""")
        with self.assertRaisesRegex(ValueError, "drum-note time gap"):
            source.compile(2_401_000_000, {})


if __name__ == "__main__":
    unittest.main()
