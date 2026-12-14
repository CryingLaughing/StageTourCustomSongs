"""Read the actual playback bytes to check camera direction and both guitarists."""

from base64 import b64decode, b64encode
from struct import pack
import subprocess
import unittest

from dotnet_probe import build_probe
from test_chart_accuracy import Block, blocks, midi_source, midi_track, midi_note
from test_vocal_import import lyric
from chart_codec import make_stsg, replace_track, without_animation


def song(lead, bass=None, length=32_000_000, solos=(), positions=()):
    beats = [(t, 0) for t in range(0, length, 500_000)]
    return make_stsg(480, length, [(0, 500_000)], [(0, (4, 2))], beats,
                     [(0, "Start"), (12_000_000, "Verse")], lead, [], solos,
                     groove=(bass, [], []) if bass else None, lead_positions=positions)


def part(start=0, end=32_000_000, lane=2):
    return {"expert": [(t, "strum", [(lane, 0)]) for t in range(start, end, 500_000)]}


def hands(track):
    block = Block(track)
    for _ in range(4):
        block.series(lambda: (block.varint(),))
    return block.series(lambda: (block.byte(),))


def directions(native):
    block = Block(blocks(native)[3])
    cuts = block.series(lambda: (block.integer(),))
    assert block.integer() == block.integer() == 0
    focus, avoid = [dict(block.series(lambda: (block.byte(),))) for _ in range(2)]
    assert block.integer() == block.integer() == block.integer() == 0
    assert block.index == len(block.data)
    assert set(focus) | set(avoid) <= set(dict(cuts))
    priority = excluded = 0
    for t, names in cuts:
        assert names == 0
        priority = focus.get(t, priority)
        excluded = avoid.get(t, excluded)
        assert not (priority & excluded)
        yield t, priority, excluded


class PerformanceTest(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.probe = build_probe(cls, "Tests/PerformanceProbe.cs", "Runtime/PerformanceCues.cs",
                                "Runtime/PerformanceReader.cs", "Runtime/PerformanceHands.cs",
                                "Runtime/VocalIntensityReader.cs")

    def play(self, source, limit=64 * 1024 * 1024):
        line = subprocess.check_output(["dotnet", self.probe, str(limit)], input=b64encode(source) + b"\n").strip()
        return None if line == b"invalid" else b64decode(line, validate=True)

    def test_single_part_grid_and_score(self):
        source = song(part())
        result = self.play(source)
        self.assertEqual(result, self.play(result))
        self.assertEqual(source, replace_track(without_animation(result), 3, b""))
        self.assertEqual(hands(blocks(result)[4]), [(0, 1)])
        shots = list(directions(result))
        self.assertGreater(len(shots), 8)
        self.assertEqual({focus for _, focus, _ in shots}, {0, 1})
        last = 0
        for t, _, avoid in shots:
            self.assertEqual(avoid, 14)
            self.assertEqual(t % 250_000, 0)
            self.assertTrue(1_250_000 <= t - last <= 4_000_000)
            last = t

    def test_long_hold_rest_and_instrument_change(self):
        lead = {"hard": [(0, "tap", [(8, 10_000_000)])]}
        result = self.play(song(lead, part(18_000_000, lane=32)))
        self.assertEqual(hands(blocks(result)[4]), [(0, 5)])
        self.assertEqual(hands(blocks(result)[5]), [(18_000_000, 9)])
        shots = list(directions(result))
        self.assertEqual({a for t, _, a in shots if t < 10_000_000}, {14})
        self.assertEqual({a for t, _, a in shots if 11_000_000 < t < 17_000_000}, {15})
        self.assertEqual({a for t, _, a in shots if t >= 18_000_000}, {13})

    def test_original_positions_and_solo_focus(self):
        source = song(part(), part(), solos=[(0, 32_000_000)], positions=[(100, 11)])
        result = self.play(source)
        self.assertEqual(blocks(result)[4], blocks(source)[4])
        self.assertEqual({focus for _, focus, _ in directions(result)}, {0, 1})

    def test_drums_and_timed_vocals(self):
        drums = [e for t in range(0, 30_720, 480) for e in midi_note(t, 97)]
        vocal = midi_note(0, 105, 15_360) + midi_note(0, 60, 15_300) + [lyric(0, "Hey")]
        source = midi_source({}, midi_track("TEMPO", ()), midi_track("PART DRUMS", drums),
                             midi_track("PART VOCALS", vocal)).compile(32_000_000, {})[0]
        result = self.play(source)
        self.assertEqual(replace_track(result, 3, b""), source)
        shots = list(directions(result))
        self.assertEqual({a for t, _, a in shots if t < 15_000_000}, {3})
        self.assertEqual({a for t, _, a in shots if t > 17_000_000}, {11})

    def test_missing_cues_open_chords_and_short_charts(self):
        lead = {"expert": [(0, "strum", [(1, 0)]), (500_000, "strum", [(2, 700_000), (32, 0)]),
                           (900_000, "hopo", [(8, 0)]), (1_500_000, "tap", [(16, 0)])]}
        source = song(lead, part(lane=1))
        result = self.play(source)
        self.assertEqual(hands(blocks(result)[4]), [(500_000, 5), (1_500_000, 7)])
        self.assertEqual(hands(blocks(result)[5]), [])
        self.assertEqual(replace_track(without_animation(result), 3, b""), source)
        short = replace_track(song(part(end=1_000_000), length=1_000_000), 2, pack("<I", 0))
        self.assertEqual(blocks(self.play(short))[3], b"")

    def test_safe_fallbacks_and_long_gap(self):
        source = song(part())
        self.assertEqual(self.play(source, len(source)), source)
        authored = replace_track(source, 3, bytes(32))
        self.assertEqual(self.play(authored), authored)
        self.assertIsNone(self.play(replace_track(source, 4, pack("<I", 0xffffffff))))
        # The camera masks can remain unchanged for over 35 minutes, even
        # though each instrument's own note deltas still fit a signed int.
        bass = part(3_100_000_000, 3_140_000_000)
        bass["expert"].insert(0, (1_000_000_000, "strum", [(2, 0)]))
        long_song = song(part(end=1_000_000), bass, length=3_140_000_000)
        self.assertEqual(list(directions(self.play(long_song)))[-1][2], 13)
