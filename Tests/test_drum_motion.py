"""Drummer timelines must follow the source without changing playable drums."""

from struct import pack, unpack
import unittest

from test_chart_accuracy import Block, blocks, midi_event, midi_note, midi_source, midi_track
from chart_codec import without_drum_motion
from chart_import import SourceChart
from drum_motion import FOUR_BACK, IDLE, NO_SNARE, ROLLS, SNARE, TWO_FRONT


def drum_song(events, *, sync=(), length=9_000_000):
    chart = midi_source({}, midi_track("TEMPO", sync), midi_track("PART DRUMS", events))
    return chart.compile(length, {})[0]


def motion(song):
    block = Block(blocks(song)[6])
    for _ in range(8):
        block.series(lambda: (block.varint(),))
    body = block.series(lambda: (block.byte(), unpack("<f", pack("<I", block.integer()))[0]))
    assert block.integer() == 0  # Leave the kick pedal to Stage Tour.
    return body, block.series(lambda: (block.byte(),))


def hits(count, spacing, note, first=480):
    return [event for i in range(count) for event in midi_note(first + i * spacing, note)]


class DrumMotionTest(unittest.TestCase):
    def test_authored_hands_override_notes_but_leave_gems_unchanged(self):
        notes = hits(8, 240, 98) + hits(2, 960, 97, 960)
        plain = drum_song(notes)
        authored = drum_song(notes + hits(8, 240, 42) + midi_note(480, 25, 960))
        self.assertEqual(motion(plain)[0][0], (500_000, FOUR_BACK, 1))
        self.assertEqual(motion(authored), ([(500_000, NO_SNARE + 1, 2), (2_750_000, IDLE, 1)],
                                            [(500_000, 1), (1_500_000, 0)]))
        self.assertEqual(without_drum_motion(plain), without_drum_motion(authored))

    def test_no_hand_actions_for_kick_only(self):
        song = drum_song(hits(8, 240, 96) + hits(8, 240, 24))
        self.assertEqual(motion(song), ([], []))
        self.assertEqual(without_drum_motion(song), song)

    def test_legacy_pad_chart_uses_highest_tier_with_hand_hits(self):
        rows = "".join(f"  {tick} = N 2 0\n" for tick in (480, 960, 1440, 1920))
        song = SourceChart.from_text("""[Song] {
  Resolution = 480
}
[SyncTrack] {
  0 = B 120000
}
[ExpertDrums] {
  0 = N 0 0
}
[HardDrums] {
  480 = N 1 0
  1440 = N 1 0
""" + rows + "}").compile(5_000_000, {})[0]
        self.assertEqual(motion(song)[0][0], (500_000, TWO_FRONT, 1))

    def test_sparse_authored_cues_and_tempo_changes(self):
        hands = hits(8, 120, 27)
        later = hits(4, 480, 98, 3360)
        sync = [(1920, midi_event(0x51, (400_000).to_bytes(3, "big")))]
        body, hats = motion(drum_song(hands + later, sync=sync))
        self.assertEqual(body, [(500_000, ROLLS[SNARE], 1), (1_875_000, IDLE, 1),
                                (3_200_000, NO_SNARE, 1), (4_800_000, IDLE, 1)])
        self.assertFalse(hats)

    def test_discard_late_hands_and_close_hats(self):
        notes = hits(6, 240, 98)
        body, hats = motion(drum_song(notes + midi_note(480, 25, 4500) + midi_note(4800, 26),
                                      length=3_000_000))
        self.assertEqual(body[-1], (2_250_000, IDLE, 1))
        self.assertEqual(hats, [(500_000, 1), (2_250_000, 0)])

    def test_visual_cues_do_not_make_an_instrument_playable(self):
        with self.assertRaises(ValueError):
            drum_song(hits(4, 240, 31))


if __name__ == "__main__":
    unittest.main()
