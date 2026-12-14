"""Ensure the fast chart parsers retain exact timing and original package bytes."""

from bisect import bisect_right
from fractions import Fraction
from hashlib import sha256
import unittest

from test_chart_accuracy import midi_delta, midi_event, midi_note, midi_source, midi_track

from chart_codec import without_drum_motion
from chart_import import SourceChart, TempoMap, build_beat_track
from midi_import import MidiBytes, parse_track


def full_band_source():
    ini = {"delay": "-17.5", "pro_drums": "true"}
    conductor = midi_track("Tempo", [
        (0, midi_event(0x51, (500_001).to_bytes(3, "big"))),
        (401, midi_event(0x51, (399_991).to_bytes(3, "big"))),
        (964, midi_event(0x51, (512_449).to_bytes(3, "big"))),
        (764, midi_event(0x58, bytes((5, 3, 24, 8)))),
    ])
    practice = midi_track("EVENTS", [
        (250, midi_event(1, b"[section High // Low]")),
        (966, midi_event(6, b"[section Closing]")),
        (2100, midi_event(1, b"[end]")),
    ])
    lead = midi_track("PART GUITAR", midi_note(480, 96, 412) + midi_note(480, 98)
                      + midi_note(800, 97) + midi_note(966, 98) + midi_note(1280, 99)
                      + midi_note(800, 101, 1) + midi_note(800, 104, 1) + midi_note(480, 116, 486))
    groove = midi_track("PART BASS", midi_note(483, 72, 490) + midi_note(763, 73)
                        + midi_note(964, 74) + midi_note(1200, 73) + midi_note(480, 103, 450))
    drums = midi_track("PART DRUMS", [
        (0, midi_event(1, b"[ENABLE_CHART_DYNAMICS]")),
        (420, midi_event(1, b"[mix 3 drums0d]")),
        (966, midi_event(1, b"[mix 3 drums0dnoflip]")),
    ] + midi_note(480, 96) + midi_note(480, 97, velocity=127) + midi_note(650, 98, velocity=1)
        + midi_note(480, 60) + midi_note(960, 63) + midi_note(964, 95) + midi_note(964, 99)
        + midi_note(1280, 100) + midi_note(650, 110, 1) + midi_note(964, 109, 1)
        + midi_note(470, 116, 320) + midi_note(970, 120, 180) + midi_note(960, 126, 68))
    keys = midi_track("PART KEYS_ANIM_LH", [(2048, b"\x90\x3c\x7f"), (2051, b"\x80\x3c\xff")])
    return midi_source(ini, conductor, practice, lead, groove, drums, keys), ini


class ChartPerformanceEquivalence(unittest.TestCase):
    def test_tempo_map_matches_exact_fraction_reference(self):
        resolution = 7
        offset = -21
        tempos = {0: 343, 5: 201, 12: 500_003, 24: 200_003, 500: 300_007}
        points = sorted(tempos)
        original_starts = [Fraction(offset)]
        for left, right in zip(points, points[1:]):
            original_starts.append(original_starts[-1] + Fraction((right - left) * tempos[left], resolution))
        clock = TempoMap.create(resolution, offset, tempos)
        for tick in (0, 5, 12, 24, 500, 512, *(Fraction(n, 4) for n in range(2169))):
            index = bisect_right(points, tick) - 1
            exact = original_starts[index] + Fraction((tick - points[index]) * tempos[points[index]], resolution)
            self.assertEqual(clock.exact_time(tick), exact)
            self.assertEqual(clock.time(tick), round(exact))
            self.assertEqual(clock.tick_at(exact), tick)

        ties = TempoMap.create(2, -2, {0: 1})
        self.assertEqual([ties.time(tick) for tick in range(9)], [-2, -2, -1, 0, 0, 0, 1, 2, 2])

    def test_fractional_beat_length_and_quoted_comment(self):
        tempo = TempoMap.create(7, -21, {0: 343, 5: 201, 12: 500_003})
        self.assertEqual(build_beat_track(tempo, [(0, (3, 4)), (6, (5, 3))], 100_001), [
            (65, 1), (150, 1), (231, 0), (253, 0), (353, 1), (71854, 1),
        ])
        source = SourceChart.from_text('''
[Song] { // this is a comment
  Resolution = 192
  Name = "One // Two" // outside quotes
}
[SyncTrack] {
  0 = B 120000
}
''')
        self.assertEqual(source.metadata["name"], "One // Two")

    def test_vlq_limits_and_channel_running_status(self):
        values = (0, 1, 127, 128, 16_383, 16_384, 2_097_151, 2_097_152, 268_435_455)
        reader = MidiBytes(b"".join(midi_delta(value) for value in values))
        self.assertEqual(tuple(reader.variable() for _ in values), values)
        self.assertFalse(reader)
        with self.assertRaisesRegex(ValueError, "truncated MIDI"):
            MidiBytes(b"\x81").variable()
        with self.assertRaisesRegex(ValueError, "invalid MIDI variable-length integer"):
            MidiBytes(b"\x81\x81\x81\x81").variable()

        track = parse_track(b"\0\x90\x60\x7f\x81\x00\x61\x01\0\x60\0\0\x61\0\0\xff\x2f\0")
        self.assertEqual(track.keys, [(0, 0, 96, True), (128, 0, 97, True),
                                      (128, 0, 96, False), (128, 0, 97, False)])
        self.assertEqual(track.drum_velocity, {(0, 0, 96): 127, (128, 0, 97): 1})

    def test_full_band_package_matches_v051(self):
        source, ini = full_band_source()
        compiled, parts, _, skipped = source.compile(3_000_000, ini)
        self.assertEqual(parts, {"LeadGuitar": ("expert",), "RhythmGuitar": ("medium",),
                                 "Drums": ("easy", "expert", "expert_plus"),
                                 "ProDrums": ("easy", "expert", "expert_plus")})
        self.assertEqual(skipped, 0)
        self.assertEqual(source.warnings, [
            "Normalized 1 out-of-range note-off velocities in PART KEYS_ANIM_LH animation.",
        ])
        self.assertEqual(sha256(without_drum_motion(compiled)).hexdigest(), "682491dcf555890eacbabaffb177eb911554183fe15dcff1a1978b54eafb2ff6")


if __name__ == "__main__":
    unittest.main()
