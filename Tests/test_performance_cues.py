"""Read the actual playback bytes to check camera direction and both guitarists."""

from base64 import b64decode, b64encode
from struct import pack
import subprocess
import unittest

from dotnet_probe import build_probe
from test_chart_accuracy import Block, blocks, midi_source, midi_track, midi_note
from test_vocal_import import lyric
from chart_codec import delta_series, make_stsg, replace_track, without_animation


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


def lighting(block):
    def preset():
        assert block.integer() == 1
        size = block.varint()
        start = block.index
        block.index += size
        return (block.data[start:block.index].decode("utf8"),)
    return block.series(preset)


def lights(native):
    block = Block(blocks(native)[3])
    block.series(lambda: (block.integer(),))
    return lighting(block)


def venue(native):
    block = Block(blocks(native)[3])
    cuts = block.series(lambda: (block.integer(),))
    lighting(block)
    assert block.integer() == 0
    focus, avoid = [dict(block.series(lambda: (block.byte(),))) for _ in range(2)]
    assert block.integer() == block.integer() == 0
    moods = block.series(lambda: (block.byte(),))
    assert block.index == len(block.data)
    return cuts, focus, avoid, moods


def directions(native):
    cuts, focus, avoid, _ = venue(native)
    assert set(focus) | set(avoid) <= set(dict(cuts))
    priority = excluded = 0
    for t, names in cuts:
        assert names == 0
        priority = focus.get(t, priority)
        excluded = avoid.get(t, excluded)
        assert not (priority & excluded)
        yield t, priority, excluded


class PerformanceProbe(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.probe = build_probe(cls, "Tests/PerformanceProbe.cs", "Runtime/PerformanceCues.cs",
                                "Runtime/PerformanceLighting.cs", "Runtime/PerformanceDirections.cs",
                                "Runtime/PerformanceMood.cs", "Runtime/MoodFit.cs", "Tests/NativeMood.cs",
                                "Runtime/NativePhrases.cs", "Runtime/DrumActivations.cs", "Runtime/PerformanceReader.cs", "Runtime/PerformanceRolls.cs", "Runtime/PerformanceHands.cs",
                                "Runtime/VocalIntensityReader.cs", "Runtime/PerformanceBand.cs")

    def play(self, source, limit=64 * 1024 * 1024, genre=""):
        line = subprocess.check_output(["dotnet", self.probe, str(limit), "play", genre], input=b64encode(source) + b"\n").strip()
        return None if line == b"invalid" else b64decode(line, validate=True)

    def band(self, source):
        output = subprocess.check_output(["dotnet", self.probe, "67108864", "band"], input=b64encode(source) + b"\n")
        return [None if x == b"-" else b64decode(x, validate=True) for x in output.splitlines()]


class PerformanceTest(PerformanceProbe):
    @staticmethod
    def drum_chart(notes, fills=(), charges=((0, 200000), (500000, 200000)),
                   tempos=((0, 500000),), bars=range(0, 18000000, 2000000)):
        from types import SimpleNamespace
        from drum_import import PHRASE_ORDER
        phrases = {label: [] for label in PHRASE_ORDER}
        phrases.update(power=charges, fill=fills)
        drums = SimpleNamespace(phrases=phrases, body=[], hats=[], notes={
            tier: [(time, 2, 0, 0) for time in hits] for tier, hits in notes.items()
        })
        return make_stsg(480, 18000000, tempos, [(0, (4, 2))],
                         [(t, 0) for t in bars], [], {}, [], drums=drums)

    def activate(self, chart, tier=3, limit=64 * 1024 * 1024):
        result = subprocess.check_output(["dotnet", self.probe, str(limit), "drums", str(tier)],
                                         input=b64encode(chart) + b"\n")
        return b64decode(result.strip(), validate=True)

    def native(self, chart, limit=64 * 1024 * 1024):
        result = subprocess.check_output(["dotnet", self.probe, str(limit), "native"],
                                         input=b64encode(chart) + b"\n").strip()
        return None if result == b"invalid" else b64decode(result, validate=True)

    def test_playback_translates_only_instrument_ranges(self):
        # Tune the gap so that it crosses a varint width boundary. The first
        # and last lists are unchanged, and each series has its own baseline.
        from chart_codec import unsigned_varint
        source = song(part(), part())
        ranges = [(10, 200), (220, 50), (270, 1)]
        stored = delta_series(ranges, unsigned_varint)
        expected = pack("<I", 3) + bytes((10, 200 | 128, 1, 10, 50, 0, 1))
        expected_chart = source
        for index, count in ((4, 4), (5, 4), (6, 8)):
            tail = blocks(source)[index][4 * count:] or bytes(32)
            source = replace_track(source, index, stored * count + tail)
            expected_chart = replace_track(expected_chart, index, expected * count + tail)
        self.assertEqual(self.native(source), expected_chart)
        self.assertEqual(self.native(source), expected_chart)
        self.assertEqual(self.native(song(part())), song(part()))

    def test_native_phrases_preserve_overlaps_and_untouched_tracks(self):
        # Two starts 4 us apart, first phrase 5 us long. Native gap = -1.
        notes = {"expert": [2000000, 4000000]}
        source = self.drum_chart(notes, charges=[(0, 5), (4, 3)])
        before = blocks(source)[6]
        expected = replace_track(source, 6, before[:6] + bytes.fromhex("ff ff ff ff 0f") + before[7:])
        self.assertEqual(self.native(source), expected)
        self.assertIsNone(self.native(source, limit=len(source)))
        self.assertEqual(self.native(replace_track(source, 7, b"unchanged vocals")),
                         replace_track(expected, 7, b"unchanged vocals"))
        self.assertIsNone(self.native(replace_track(source, 6, pack("<I", 500001))))


    def test_drum_activations_follow_notes_and_retry_missed_bars(self):
        # Skip the empty first boundary. Take the closest hit around 4s, then wait four bars.
        notes = {"expert": [3800000, 4100000, 6000000, 8000000, 10000000, 11900000],
                 "easy": [2000000, 10100000]}
        source = self.drum_chart(notes)
        expert = self.activate(source)
        self.assertEqual(expert, self.drum_chart(notes, [(3100000, 1000000), (10900000, 1000000)]))
        self.assertEqual(self.activate(source, 0),
                         self.drum_chart(notes, [(1000000, 1000000), (9100000, 1000000)]))
        self.assertEqual(self.activate(expert), expert)
        self.assertEqual(self.activate(source, 2), source)
        self.assertEqual(self.activate(source, limit=len(expert) - 1), source)

    def test_drum_activations_use_tempo_and_selected_tier(self):
        # At 240 BPM, 150 ms is too far. A hit 125 ms from the next bar is valid.
        notes = {"expert": [2150000, 3125000]}
        options = dict(tempos=[(0, 500000), (1920, 250000)], bars=[0, 2000000, 3000000])
        self.assertEqual(self.activate(self.drum_chart(notes, **options)),
                         self.drum_chart(notes, [(2625000, 500000)], **options))

    def test_drum_activations_preserve_charge_times_and_handle_overlap(self):
        notes = {"expert": [2000000, 10000000, 14000000]}
        fills = [(1000000, 1000000), (9000000, 1000000)]
        charges = [(200000, 250000), (800000, 160000), (960000, 50000)]
        self.assertEqual(self.activate(self.drum_chart(notes, charges=charges)),
                         self.drum_chart(notes, fills, charges))
        overlap = [(0, 500000), (400000, 200000)]
        self.assertEqual(self.activate(self.drum_chart(notes, charges=overlap)),
                         self.drum_chart(notes, fills, charges=overlap))

    def test_drum_activations_leave_authored_and_ineligible_charts_alone(self):
        notes = {"expert": [2000000, 4000000]}
        for chart in (self.drum_chart(notes, [(1900000, 100000)]),
                      self.drum_chart(notes, charges=[]), self.drum_chart(notes, charges=[(0, 500000)]),
                      self.drum_chart(notes, bars=[]), song(part())):
            self.assertEqual(self.activate(chart), chart)

    def test_mood_uses_native_values_and_only_writes_changes(self):
        from chart_codec import section_name
        sections = [(0, "Intro"), (4_000_000, "Verse_1"), (12_000_000, "Chorus 1"),
                    (20_000_000, "Breakdown"), (24_000_000, "Post-Chorus 2")]
        lead = part(end=12_000_000)
        lead["expert"].extend((t, "strum", [(1, 0), (4, 0)]) for t in range(12_000_000, 20_000_000, 125_000))
        chart = replace_track(song(lead, part(start=12_000_000)), 2, delta_series(sections, section_name))
        metal = self.play(chart, genre="Nu Metal")
        moods = venue(metal)[3]
        self.assertGreater(len(moods), 1)
        self.assertEqual(moods[0][0], 0)
        self.assertTrue(all(0 <= t < 32_000_000 and v in {9, 12, 17, 21, 25, 32} for t, v in moods))
        self.assertTrue(all(t < u and a != b for (t, a), (u, b) in zip(moods, moods[1:])))
        self.assertEqual(metal, self.play(chart, genre="NU-METAL"))
        self.assertEqual(metal, self.play(metal, genre="Pop"))
        self.assertEqual(chart, replace_track(without_animation(metal), 3, b""))

        pop = self.play(chart, genre="Pop")
        self.assertNotEqual(moods, venue(pop)[3])
        self.assertEqual(list(directions(metal)), list(directions(pop)))
        self.assertEqual(lights(metal), lights(pop))

    def test_mood_optional_metadata_and_missing_beats(self):
        chart = replace_track(song(part()), 2, b"")
        result = self.play(chart)
        self.assertEqual(result, self.play(chart, genre="Unrecognised"))
        self.assertTrue(venue(result)[3])
        for grid in (b"", delta_series([(0, 0)], lambda _: bytes(1))):
            without_grid = self.play(replace_track(chart, 1, grid))
            self.assertEqual(venue(without_grid)[3], [])
            self.assertTrue(lights(without_grid))
            self.assertTrue(list(directions(without_grid)))

    def test_lighting_repeated_chorus_and_fast_beats(self):
        from chart_codec import section_name
        sections = [(0, "Intro"), (2_000_000, "Pre-Chorus"), (4_000_000, "Chorus 1"),
                    (12_000_000, "Verse 2"), (16_000_000, "chorus_2"), (24_000_000, "Outro")]
        source = replace_track(song(part()), 2, delta_series(sections, section_name))
        grid = [(t, (t // 200_000) % 4 != 0) for t in range(0, 32_000_000, 200_000)]
        source = replace_track(source, 1, delta_series(grid, lambda k: bytes([k])))
        result = self.play(source)
        self.assertEqual(result, self.play(source))
        events = lights(result)
        self.assertEqual(dict(events)[2_000_000], "warm_blend")
        self.assertTrue(dict(events)[4_000_000].endswith("_chorus"))
        self.assertEqual(dict(events)[4_000_000], dict(events)[16_000_000])
        # This chart selects the neutral palette. Venue keys are case-sensitive.
        self.assertEqual(dict(events)[12_000_000], "neutral_Verse")
        self.assertTrue(any(name.endswith("_2") for _, name in events))
        self.assertTrue(all(b - a >= 400_000 for (a, _), (b, _) in zip(events, events[1:])))
        self.assertTrue(all(t % 200_000 == 0 and t < 32_000_000 for t, _ in events))
        self.assertFalse(any(name.startswith("strobe") or name in ("crazy", "bright", "off")
                             for _, name in events))
        self.assertEqual(source, replace_track(without_animation(result), 3, b""))

    def test_lighting_separates_count_in_from_marked_intro(self):
        from chart_codec import section_name
        chart = song(part())
        for start in (0, 250_000, 400_000, 4_000_000):
            with self.subTest(start=start):
                markers = [(start, "Intro"), (12_000_000, "Verse 1")]
                events = lights(self.play(replace_track(chart, 2, delta_series(markers, section_name))))
                before_verse = [(t, v) for t, v in events if t < 12_000_000]
                expected = [(0, "cool_blend")] if start < 400_000 else [(0, "neutral"), (start, "cool_blend")]
                self.assertEqual(before_verse, expected)
                self.assertEqual(dict(events)[12_000_000], "neutral_Verse")

    def test_lighting_repeated_verse_responds_to_the_arrangement(self):
        from chart_codec import section_name
        sections = [(0, "Verse 1A"), (8_000_000, "Verse 1B"), (16_000_000, "Verse 1C")]
        markers = delta_series(sections, section_name)
        stable = lights(self.play(replace_track(song(part()), 2, markers)))
        self.assertEqual(stable, [(0, "neutral_Verse")])
        with_bass = song(part(), part(start=8_000_000, end=16_000_000))
        changed = lights(self.play(replace_track(with_bass, 2, markers)))
        self.assertEqual(changed, [(0, "neutral_Verse"), (8_000_000, "warm_blend"),
                                   (16_000_000, "neutral_Verse")])

    def test_lighting_tempo_change_alone_keeps_the_verse(self):
        from chart_codec import section_name
        times = list(range(0, 8_000_000, 500_000)) + list(range(8_000_000, 32_000_000, 250_000))
        chart = song({"expert": [(t, "strum", [(2, 0)]) for t in times]})
        chart = replace_track(chart, 1, delta_series([(t, 0) for t in times], lambda _: bytes(1)))
        markers = delta_series([(0, "Verse 1A"), (8_000_000, "Verse 1B")], section_name)
        self.assertEqual(len(lights(self.play(replace_track(chart, 2, markers)))), 1)

    def test_lighting_no_sections(self):
        source = replace_track(song(part()), 2, b"")
        events = lights(self.play(source))
        self.assertEqual([t for t, _ in events], [0, 16_000_000])
        self.assertTrue(all(name.endswith("_blend") for _, name in events))
        self.assertEqual(len(lights(self.play(replace_track(source, 1, b"")))), 1)

    def test_lighting_uses_chart_activity_and_holds_through_subdivisions(self):
        from chart_codec import section_name
        sections = [(0, "Verse"), (8_000_000, "Chorus 1A"), (16_000_000, "Chorus 1B"),
                    (24_000_000, "Verse 2")]
        markers = delta_series(sections, section_name)
        quiet = lights(self.play(replace_track(song(part(end=8_000_000)), 2, markers)))
        self.assertEqual([t for t, _ in quiet], [0, 8_000_000, 24_000_000])
        busy = lights(self.play(replace_track(song(part(start=8_000_000, end=24_000_000)), 2, markers)))
        self.assertTrue(any(name.endswith("_2") for t, name in busy if 8_000_000 < t < 16_000_000))
        self.assertFalse(any(16_000_000 <= t < 24_000_000 for t, _ in busy))
        self.assertEqual(dict(busy)[0], dict(busy)[24_000_000])

    def test_private_performer_tracks_respect_every_part_and_rest(self):
        lead = part(2_000_000, 6_000_000)
        lead["expert"] += part(16_000_000, 30_000_000)["expert"]
        source = song(lead)
        guitar, bass, drums = self.band(source)
        self.assertIsNone(guitar)
        self.assertEqual(blocks(self.play(source))[5:7], [b"", b""])
        block = Block(bass)
        self.assertEqual([block.integer() for _ in range(4)], [0]*4)
        grips = block.series(lambda: (block.byte(),))
        self.assertGreater(len(set(p for _, p in grips)), 1)
        self.assertEqual([block.integer() for _ in range(4)], [0]*4)
        moves = block.series(lambda: (block.byte(), block.varint()))
        self.assertEqual(moves, [(t, 2, 0) for t, _, _ in lead["expert"]])
        self.assertEqual(block.index, len(bass))
        block = Block(drums)
        self.assertEqual([block.integer() for _ in range(8)], [0]*8)
        body = block.series(lambda: (block.byte(), block.integer()))
        self.assertEqual([(t, k) for t, k, _ in body],
                         [(2_000_000, 3), (6_000_000, 200), (16_000_000, 3),
                          (30_000_000, 200)])
        self.assertEqual([block.integer() for _ in range(5)], [0]*5)
        self.assertEqual(block.series(lambda: (block.byte(), block.byte())),
                         [(t, 1, 0) for t, _, _ in moves[::2]])
        self.assertEqual(block.integer(), 0)
        self.assertEqual(block.index, len(drums))
        self.assertEqual(self.band(song(lead, part()))[:2], [None, None])

    def test_missing_drums_follow_activity_and_sections(self):
        from chart_codec import section_name
        lead = part(end=4_000_000)
        lead["expert"] += [(t, "strum", [(2, 0)]) for t in range(4_000_000, 12_000_000, 250_000)]
        lead["expert"] += part(12_000_000, 16_000_000)["expert"]
        source = replace_track(song(lead, lead), 2, delta_series([(8_000_000, "Chorus")], section_name))
        block = Block(self.band(source)[2])
        block.index = 32
        body = block.series(lambda: (block.byte(), block.integer()))
        self.assertEqual([(t, k) for t, k, _ in body], [
            (0, 3), (4_000_000, 11), (8_000_000, 12), (12_000_000, 4), (16_000_000, 200)])
        self.assertEqual(blocks(self.play(source))[6], b"")

    def test_missing_parts_with_tempo_changes_and_empty_grids(self):
        source = song(None, part())
        beats = [0, 500_000, 1_000_000, 1_300_000, 1_600_000, 1_700_000, 1_800_000]
        grid = delta_series([(t, 0) for t in beats], lambda _: bytes(1))
        guitar, bass, drums = self.band(replace_track(source, 1, grid))
        self.assertIsNone(bass)
        self.assertIsNotNone(drums)
        block = Block(guitar)
        block.index = 16
        block.series(lambda: (block.byte(),))
        block.index += 16
        self.assertEqual([t for t, *_ in block.series(lambda: (block.byte(), block.varint()))],
                         beats[:5] + beats[-1:])
        self.assertEqual(self.band(replace_track(source, 1, b"")), [None]*3)
        self.assertEqual(self.band(replace_track(source, 3, bytes(32))), [None]*3)
        self.assertEqual(self.band(song(part(0, 500_000))), [None]*3)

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
        self.assertIsNone(self.band(source)[2])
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
        # The bass attack at 1,000s keeps the pedal deltas in range.
        self.assertIsNotNone(self.band(long_song)[2])
        # Without a beat near that attack the pedal gap exceeds Int32.
        sparse = delta_series([(0, 0), (1_500_000_000, 0), (3_100_000_000, 0)], lambda _: bytes(1))
        no_bridge = replace_track(long_song, 1, sparse)
        self.assertEqual(self.band(no_bridge), [None]*3)
        self.assertTrue(list(directions(self.play(no_bridge))))
