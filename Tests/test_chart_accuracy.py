"""Check end-to-end chart compilation without a game install or external fixtures."""

from fractions import Fraction
from pathlib import Path
from struct import pack, unpack_from
import sys
from tempfile import TemporaryDirectory
import unittest


sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "Tools"))
from chart_import import SourceChart
from midi_import import read_midi


PPQ = 480
EXPERT = 3
STRUM, HOPO, TAP = 0, 1, 2
OPEN, GREEN, RED, YELLOW = 1, 2, 4, 8


def midi_delta(value):
    encoded = [value & 0x7f]
    while value >= 128:
        value >>= 7
        encoded.append(0x80 | (value & 0x7f))
    return bytes(reversed(encoded))


def midi_event(kind, data):
    return bytes((0xff, kind, len(data))) + data


def midi_track(name, events):
    data = bytearray(b"\0" + midi_event(3, name.encode("ascii")))
    previous = 0
    for tick, event in sorted(events, key=lambda entry: entry[0]):
        data += midi_delta(tick - previous) + event
        previous = tick
    data += b"\0\xff\x2f\0"
    return pack(">4sI", b"MTrk", len(data)) + data


def midi_note(tick, pitch, duration=20, velocity=100):
    return [(tick, bytes((0x90, pitch, velocity))), (tick + duration, bytes((0x80, pitch, 0)))]


def midi_source(ini, *tracks):
    with TemporaryDirectory() as directory:
        path = Path(directory) / "notes.mid"
        path.write_bytes(pack(">4sIHHH", b"MThd", 6, 1, len(tracks), PPQ) + b"".join(tracks))
        return read_midi(path, ini)


def open_only_source(format_name, track, notes):
    if format_name == "MIDI":
        events = [(0, midi_event(1, b"[ENHANCED_OPENS]"))]
        for tick, duration in notes:
            events.extend(midi_note(tick, 95, duration))
        return midi_source({}, midi_track("Tempo", ()),
                           midi_track("EVENTS", [(480, midi_event(1, b"[end]"))]),
                           midi_track(track, events))
    rows = "\n".join(f"  {tick} = N 7 {duration}" for tick, duration in notes)
    return SourceChart.from_text(f"""
[Song] {{
  Resolution = 480
}}
[SyncTrack] {{
  0 = B 120000
}}
[Events] {{
  480 = E "[end]"
}}
[{track}] {{
{rows}
}}
""")


def time_us(tick):
    return round(Fraction(tick * 500_000, PPQ))


def chart_duration_us(native):
    offset, = unpack_from("<q", native, 24)
    return unpack_from("<q", native, offset + 12)[0]


def blocks(native):
    offset, length = unpack_from("<qq", native, 24)
    end = offset + length
    offset += 20
    result = []
    while offset < end:
        magic, size = unpack_from("<4sI", native, offset)
        assert magic == b"STtk"
        offset += 8
        result.append(native[offset:offset + size])
        offset += size
    assert offset == end
    return result


class Block:
    def __init__(self, data):
        self.data = data
        self.index = 0

    def integer(self):
        value, = unpack_from("<I", self.data, self.index)
        self.index += 4
        return value

    def byte(self):
        value = self.data[self.index]
        self.index += 1
        return value

    def varint(self):
        value = 0
        for shift in range(0, 35, 7):
            byte = self.byte()
            value |= (byte & 0x7f) << shift
            if byte < 0x80:
                return value
        raise AssertionError("Invalid chart varint")

    def series(self, decode):
        result = []
        position = 0
        for _ in range(self.integer()):
            position += self.varint()
            result.append((position, *decode()))
        return result


def guitar_notes(native, track=4):
    block = Block(blocks(native)[track])
    for _ in range(2):
        block.series(lambda: (block.varint(),))
    assert all(block.integer() == 0 for _ in range(4))

    def note():
        flags = block.byte()
        return flags >> 6, flags & 0x3f, block.varint()

    return [block.series(note) for _ in range(4)]


def guitar_phrases(native, track=4):
    block = Block(blocks(native)[track])
    return tuple(block.series(lambda: (block.varint(),)) for _ in range(2))


class ChartAccuracyTest(unittest.TestCase):
    def test_unplayable_reports_distinguish_unsupported_parts(self):
        chart = """
[Song] {
  Resolution = 480
}
[SyncTrack] {
  0 = B 120000
}
[ExpertKeyboard] {
  480 = N 0 0
}
"""
        with self.assertRaisesRegex(ValueError, "keyboard parts are unsupported"):
            SourceChart.from_text(chart).compile(2_000_000, {})
        for name, expected in (("PART VOCALS", "PART VOCALS requires paired notes, timed lyrics and authored phrases"),
                               ("PART REAL_KEYS_X", "keyboard parts are unsupported")):
            with self.subTest(track=name), self.assertRaisesRegex(ValueError, expected):
                midi_source({}, midi_track("Tempo", ()), midi_track(name, midi_note(0, 60)))

    def test_open_only_lead_and_groove_keep_playable_notes_past_a_premature_end(self):
        for chart_name, midi_name, part, block_index in (
            ("ExpertSingle", "PART GUITAR", "LeadGuitar", 4),
            ("ExpertDoubleBass", "PART BASS", "RhythmGuitar", 5),
        ):
            for format_name, name in (("chart", chart_name), ("MIDI", midi_name)):
                with self.subTest(format=format_name, track=name):
                    source = open_only_source(format_name, name, [(960, 192), (1920, 192), (2160, 192)])
                    native, parts, _, skipped = source.compile(2_000_000, {})
                    self.assertEqual(parts, {part: ("expert",)})
                    self.assertEqual(guitar_notes(native, block_index)[EXPERT],
                                     [(time, STRUM, OPEN, 200_000) for time in (1_000_000, 2_000_000, 2_250_000)])
                    self.assertEqual(skipped, 0)
                    self.assertEqual(chart_duration_us(native), 2_450_000)
                    self.assertEqual(source.gameplay_end_us, 2_450_000)
                    self.assertTrue(any("Ignored a premature chart end marker" in warning
                                        for warning in source.warnings))

    def test_open_only_notes_can_start_after_audio_ends(self):
        for format_name, track in (("chart", "ExpertSingle"), ("MIDI", "PART BASS")):
            with self.subTest(format=format_name):
                source = open_only_source(format_name, track, [(2160, 192)])
                native, _, _, skipped = source.compile(2_000_000, {})
                self.assertEqual(skipped, 0)
                self.assertEqual(chart_duration_us(native), 2_450_000)

    def test_end_marker_cannot_trim_an_active_sustain(self):
        source = open_only_source("chart", "ExpertSingle", [(0, 2400)])
        native, _, _, _ = source.compile(2_000_000, {})
        self.assertEqual(guitar_notes(native)[EXPERT], [(0, STRUM, OPEN, 2_500_000)])
        self.assertEqual(chart_duration_us(native), 2_500_000)
        # With the hold removed by the chart's cutoff, the same 500 ms marker is valid.
        short, _, _, _ = source.compile(2_000_000, {"sustain_cutoff_threshold": "2400"})
        self.assertEqual(chart_duration_us(short), 500_000)
        self.assertEqual(source.gameplay_end_us, 500_000)

    def test_only_first_end_marker_counts_and_must_leave_a_beat_after_the_last_playable_tick(self):
        # A beat at the final tempo is 300 ms. The preceding tempo was 500 ms.
        conductor = midi_track("TEMPO", [(960, midi_event(0x51, (300_000).to_bytes(3, "big")))])
        for start, duration in ((960, 20), (480, 480)):
            lead = midi_track("PART GUITAR", midi_note(start, 96, duration))
            for markers, expected in (((1439,), 2_000_000), ((1440,), 1_300_000), ((1439, 1440), 2_000_000)):
                with self.subTest(start=start, markers=markers):
                    events = midi_track("EVENTS", [(tick, midi_event(1, b"[end]")) for tick in markers])
                    source = midi_source({}, conductor, events, lead)
                    native, _, _, _ = source.compile(2_000_000, {})
                    self.assertEqual(chart_duration_us(native), expected)
                    self.assertEqual(source.gameplay_end_us, expected)

    def test_open_and_phrase_markers_without_completed_notes_are_unplayable(self):
        chart = """
[Song] {
  Resolution = 480
}
[SyncTrack] {
  0 = B 120000
}
[ExpertSingle] {
  480 = S 2 240
  960 = E "solo"
}
"""
        with self.assertRaisesRegex(ValueError, "No playable"):
            SourceChart.from_text(chart).compile(2_000_000, {})
        marker = midi_event(1, b"[ENHANCED_OPENS]")
        incomplete_open = bytes((0x90, 95, 100))
        for events in (midi_note(360, 101) + midi_note(480, 116), [(960, incomplete_open)]):
            with self.subTest(events=events), self.assertRaisesRegex(ValueError, "No playable"):
                midi_source({}, midi_track("Tempo", ()), midi_track("PART GUITAR", [(0, marker), *events]))

    def test_all_difficulties_share_one_end_including_notes_on_the_audio_boundary(self):
        chart = """
[Song] {
  Resolution = 480
}
[SyncTrack] {
  0 = B 120000
}
[Events] {
  1200 = E "end"
}
[HardSingle] {
  480 = N 1 0
  1440 = N 7 0
}
[ExpertSingle] {
  480 = N 2 0
  480 = S 2 240
  1920 = N 1 0
}
"""
        source = SourceChart.from_text(chart)
        native, parts, _, _ = source.compile(2_000_000, {})
        self.assertEqual(parts, {"LeadGuitar": ("hard", "expert")})
        self.assertEqual(guitar_notes(native)[2], [(500_000, STRUM, RED, 0), (1_500_000, STRUM, OPEN, 0)])
        self.assertEqual(guitar_notes(native)[EXPERT], [(500_000, STRUM, YELLOW, 0), (2_000_000, STRUM, RED, 0)])
        self.assertEqual(guitar_phrases(native), ([(500_000, 250_000)], []))
        self.assertEqual(chart_duration_us(native), 2_000_001)
        self.assertEqual(source.gameplay_end_us, 2_000_001)
        longer_hard = SourceChart.from_text(chart.replace("1440 = N 7 0", "1440 = N 7 1440"))
        native, _, _, _ = longer_hard.compile(2_000_000, {})
        self.assertEqual(chart_duration_us(native), 3_000_000)
        self.assertEqual(longer_hard.gameplay_end_us, 3_000_000)
        with self.assertRaisesRegex(ValueError, "outside the song"):
            SourceChart.from_text(chart).compile(2_000_000, {}, allow_partial_lead=False)
        with self.assertRaisesRegex(ValueError, "outside the song"):
            SourceChart.from_text(chart.replace("480 = N 2 0", "0 = N 2 0")).compile(2_000_000, {"delay": "-50"})

    def test_midi_band_ends_at_last_release_or_drum_hit_ignoring_empty_end_marker(self):
        conductor = midi_track("TEMPO", ())
        end = midi_track("EVENTS", [(4800, midi_event(1, b"[end]"))])
        lead = midi_track("PART GUITAR", midi_note(1440, 96, 1440) + midi_note(2160, 97))
        groove = midi_track("PART BASS", midi_note(1920, 96, 480))
        drums = midi_track("PART DRUMS", midi_note(2400, 96) + midi_note(2400, 98))
        source = midi_source({}, conductor, lead, groove, drums)
        native, _, _, _ = source.compile(2_000_000, {})
        self.assertEqual(chart_duration_us(native), 3_000_000)
        self.assertEqual(source.gameplay_end_us, 3_000_000)
        self.assertEqual(guitar_notes(native)[EXPERT], [(1_500_000, STRUM, GREEN, 1_500_000),
                                                       (2_250_000, STRUM, RED, 0)])
        self.assertEqual(guitar_notes(native, 5)[EXPERT], [(2_000_000, STRUM, GREEN, 500_000)])
        drum_only, _, _, _ = midi_source({}, conductor, end, drums).compile(2_000_000, {})
        self.assertEqual(chart_duration_us(drum_only), 2_500_001)
        drum = Block(blocks(drum_only)[6])
        self.assertTrue(all(drum.integer() == 0 for _ in range(8)))
        cues = drum.series(lambda: (drum.byte(), drum.integer()))
        self.assertEqual([row[0] for row in cues], [2_500_000])
        self.assertTrue(all(drum.integer() == 0 for _ in range(5)))
        self.assertEqual(drum.series(lambda: (drum.byte(), drum.byte())), [(2_500_000, 5, 0)])
        longer_audio, _, _, _ = source.compile(4_000_000, {})
        self.assertEqual(chart_duration_us(longer_audio), 4_000_000)
        self.assertEqual(source.gameplay_end_us, 4_000_000)

    def test_midi_chord_to_member_is_strummed_unless_authored_otherwise(self):
        notes = [(480, 96), (480, 97), (520, 97), (560, 98), (600, 98),
                 (640, 96), (640, 97), (680, 96), (720, 96), (720, 97), (760, 97)]
        keys = [event for tick, pitch in notes for event in midi_note(tick, pitch)]
        keys += midi_note(680, 101) + midi_note(760, 101) + midi_note(760, 104)
        source = midi_source({}, midi_track("Tempo", ()), midi_track("PART GUITAR", keys))
        native, parts, _, _ = source.compile(2_000_000, {})
        self.assertEqual(parts, {"LeadGuitar": ("expert",)})
        self.assertEqual(guitar_notes(native)[EXPERT], [
            (time_us(480), STRUM, GREEN | RED, 0), (time_us(520), STRUM, RED, 0),
            (time_us(560), HOPO, YELLOW, 0), (time_us(600), STRUM, YELLOW, 0),
            (time_us(640), STRUM, GREEN | RED, 0), (time_us(680), HOPO, GREEN, 0),
            (time_us(720), STRUM, GREEN | RED, 0), (time_us(760), TAP, RED, 0),
        ])

    def test_midi_phase_shift_open_replaces_the_entire_chord_in_scope(self):
        def opens(start, end, difficulty):
            return [(tick, b"\xf0\x08PS\x00\x00" + bytes((difficulty, 1, value, 0xf7)))
                    for tick, value in ((start, 1), (end, 0))]

        keys = opens(480, 600, EXPERT) + opens(960, 1000, 0xff)
        keys += midi_note(480, 96, 180) + midi_note(480, 98, 300) + midi_note(480, 85)
        keys += midi_note(600, 97) + midi_note(960, 100) + midi_note(960, 86) + midi_note(960, 104)
        for name, track in (("PART GUITAR", 4), ("PART BASS", 5), ("PART RHYTHM", 5)):
            with self.subTest(track=name):
                source = midi_source({}, midi_track("Tempo", ()), midi_track(name, keys))
                native, _, _, skipped = source.compile(2_000_000, {})
                self.assertEqual(skipped, 0)
                tiers = guitar_notes(native, track)
                self.assertEqual(tiers[EXPERT], [(time_us(480), STRUM, OPEN, time_us(300)),
                                                 (time_us(600), HOPO, RED, 0),
                                                 (time_us(960), TAP, OPEN, 0)])
                self.assertEqual(tiers[2], [(time_us(480), STRUM, RED, 0), (time_us(960), TAP, OPEN, 0)])

    def test_midi_unclosed_markers_do_not_steal_later_releases(self):
        # The early strum and fret starts lack matching releases. The later
        # complete pairs still apply, including the forced strum at tick 600.
        keys = [(120, bytes((0x90, 102, 100))), (240, bytes((0x90, 96, 100)))]
        keys += midi_note(480, 96, 240) + midi_note(600, 97) + midi_note(600, 102)
        keys += midi_note(720, 98)
        source = midi_source({}, midi_track("Tempo", ()), midi_track("PART GUITAR", keys))
        native, _, _, _ = source.compile(2_000_000, {})
        self.assertEqual(guitar_notes(native)[EXPERT], [(time_us(480), STRUM, GREEN, time_us(240)),
                                                       (time_us(600), STRUM, RED, 0),
                                                       (time_us(720), HOPO, YELLOW, 0)])

    def test_nested_midi_retrigger_preserves_outer_sustain_after_cutoff(self):
        # The short inner note is below the cutoff, but the outer note still
        # holds the same fret through the second attack.
        keys = midi_note(480, 96, 480) + midi_note(540, 96, 20)
        source = midi_source({}, midi_track("Tempo", ()), midi_track("PART GUITAR", keys))
        native, _, _, _ = source.compile(2_000_000, {})
        self.assertEqual(guitar_notes(native)[EXPERT], [(time_us(480), STRUM, GREEN, time_us(60)),
                                                       (time_us(540), STRUM, GREEN, time_us(420))])

    def test_midi_explicit_hopo_and_eighth_note_threshold_survive_compilation(self):
        keys = midi_note(480, 96) + midi_note(721, 98) + midi_note(963, 97)
        keys += midi_note(480, 101, 1)
        tracks = midi_track("Tempo", ()), midi_track("PART BASS", keys)
        for ini, expected in (({"eighthnote_hopo": "true"}, [HOPO, HOPO, STRUM]),
                              ({"eighthnote_hopo": "true", "hopo_frequency": "240"}, [HOPO, STRUM, STRUM])):
            with self.subTest(ini=ini):
                native, parts, _, _ = midi_source(ini, *tracks).compile(2_000_000, ini)
                self.assertEqual(parts, {"RhythmGuitar": ("expert",)})
                self.assertEqual([style for _, style, _, _ in guitar_notes(native, track=5)[EXPERT]], expected)

    def test_text_chart_retains_chord_to_member_hopo_and_trims_only_short_sustains(self):
        chart = """
[Song] {
  Resolution = 480
}
[SyncTrack] {
  0 = B 120000
}
[ExpertSingle] {
  480 = N 0 40
  480 = N 1 41
  520 = N 1 0
  719 = N 2 0
}
"""
        source = SourceChart.from_text(chart)
        ini = {"hopo_frequency": "200", "sustain_cutoff_threshold": "40"}
        native, _, _, _ = source.compile(2_000_000, ini)
        self.assertEqual(guitar_notes(native)[EXPERT], [
            (time_us(480), STRUM, GREEN, 0), (time_us(480), STRUM, RED, time_us(520) - time_us(480)),
            (time_us(520), HOPO, RED, time_us(521) - time_us(520)), (time_us(719), HOPO, YELLOW, 0),
        ])
        default, _, _, _ = source.compile(2_000_000, {})
        notes = guitar_notes(default)[EXPERT]
        self.assertGreater(notes[0][3], 0)
        self.assertEqual(notes[-1][1], STRUM)
        malformed, _, _, _ = source.compile(2_000_000, {"sustain_cutoff_threshold": "invalid"})
        self.assertEqual(malformed, default)
        self.assertTrue(any("invalid text-chart sustain cutoff" in warning for warning in source.warnings))

    def test_same_fret_retriggers_share_the_latest_release_across_tempo_changes(self):
        source = SourceChart.from_text("""
[Song] {
  Resolution = 480
}
[SyncTrack] {
  0 = B 120000
  720 = B 60000
}
[ExpertSingle] {
  480 = N 0 480
  480 = N 1 480
  600 = N 1 0
  720 = N 1 480
  840 = N 1 0
}
""")
        native, _, _, _ = source.compile(1_000_000, {})
        self.assertEqual(guitar_notes(native)[EXPERT], [
            (500_000, STRUM, RED, 125_000), (500_000, STRUM, GREEN, 750_000),
            (625_000, HOPO, RED, 125_000), (750_000, STRUM, RED, 250_000),
            (1_000_000, STRUM, RED, 750_000),
        ])
        self.assertEqual(chart_duration_us(native), 1_750_000)

    def test_midi_last_conductor_event_at_same_tick_sets_tempo_and_meter(self):
        conductor = midi_track("Tempo", [
            (480, midi_event(0x51, (600_000).to_bytes(3, "big"))),
            (480, midi_event(0x51, (400_000).to_bytes(3, "big"))),
            (480, midi_event(0x58, bytes((3, 2, 24, 8)))),
            (480, midi_event(0x58, bytes((5, 2, 24, 8)))),
        ])
        keys = midi_note(480, 96) + midi_note(960, 97)
        drums = midi_note(960, 96) + midi_note(960, 98)
        source = midi_source({}, conductor, midi_track("PART GUITAR", keys), midi_track("PART DRUMS", drums))
        native, parts, _, _ = source.compile(2_000_000, {})
        self.assertEqual(parts, {"LeadGuitar": ("expert",), "Drums": ("expert",)})
        self.assertEqual([time for time, *_ in guitar_notes(native)[EXPERT]], [500_000, 900_000])
        sync = Block(blocks(native)[0])
        self.assertEqual(sync.series(lambda: (sync.integer(),)), [(0, 500_000), (480, 400_000)])
        self.assertEqual(sync.series(lambda: (sync.byte(), sync.byte())), [(0, 4, 2), (480, 5, 2)])
        self.assertEqual(len(source.warnings), 1)
        self.assertIn("last MIDI conductor event", source.warnings[0])
        drum = Block(blocks(native)[6])
        self.assertTrue(all(drum.integer() == 0 for _ in range(8)))
        cues = drum.series(lambda: (drum.byte(), drum.integer()))
        self.assertEqual([row[0] for row in cues], [900_000, 1_300_000])
        self.assertTrue(all(drum.integer() == 0 for _ in range(5)))
        self.assertEqual(drum.series(lambda: (drum.byte(), drum.byte())), [(900_000, 5, 0)])

    def test_midi_lead_solos_keep_notes_power_and_groove_intact(self):
        conductor = midi_track("Tempo", [(960, midi_event(0x51, (400_000).to_bytes(3, "big")))])
        lead = (midi_note(480, 60) + midi_note(480, 96, 240) + midi_note(960, 98)
                + midi_note(1440, 97) + midi_note(480, 116, 240))
        groove = midi_track("PART BASS", midi_note(960, 96) + midi_note(960, 103, 240))
        markers = midi_note(480, 103, 720) + midi_note(1440, 103, 240)

        def compile_lead(events):
            source = midi_source({}, conductor, midi_track("PART GUITAR", events), groove)
            return source.compile(2_000_000, {})[0]

        baseline = compile_lead(lead)
        native = compile_lead(lead + markers)
        self.assertEqual(guitar_phrases(native), ([(500_000, 250_000)],
                                                  [(500_000, 700_000), (1_400_000, 200_000)]))
        self.assertEqual(guitar_notes(native), guitar_notes(baseline))
        self.assertEqual(guitar_phrases(native, track=5), ([], [(1_000_000, 200_000)]))
        self.assertEqual(blocks(native)[5], blocks(baseline)[5])

    def test_midi_lead_note_103_can_still_be_star_power(self):
        for name, ini in (("PART GUITAR", {"star_power_note": "103"}),
                          ("PART GUITAR", {"multiplier_note": "103"}), ("T1 GEMS", {})):
            with self.subTest(track=name, ini=ini):
                lead = midi_track(name, midi_note(480, 96) + midi_note(480, 103, 240))
                source = midi_source(ini, midi_track("Tempo", ()), lead)
                native, _, _, _ = source.compile(2_000_000, ini)
                self.assertEqual(guitar_phrases(native), ([(500_000, 250_000)], []))
                self.assertEqual(guitar_notes(native)[EXPERT], [(500_000, STRUM, GREEN, 0)])

    def test_unrepresentable_guitar_phrases_preserve_notes_and_supported_phrases(self):
        chart = """
[Song] {
  Resolution = 480
}
[SyncTrack] {
  0 = B 120000
}
[ExpertSingle] {
  0 = N 0 0
  960000 = N 1 20
  1920000 = N 2 0
  2880000 = N 0 0
  0 = S 2 2400000
  4800 = S 2 48
  4800 = E "solo"
  4896 = E "soloend"
  2880000 = E "solo"
  2880096 = E "soloend"
}
[ExpertDoubleBass] {
  0 = N 0 0
  48 = N 1 20
  0 = S 2 48
  0 = E "solo"
  72 = E "soloend"
}
"""
        source = SourceChart.from_text(chart)
        native, parts, _, _ = source.compile(3_300_000_000, {})
        self.assertEqual(parts, {"LeadGuitar": ("expert",), "RhythmGuitar": ("expert",)})
        self.assertEqual(guitar_phrases(native), ([(5_000_000, 50_000)], [(5_000_000, 100_000)]))
        self.assertEqual(guitar_phrases(native, track=5), ([(0, 50_000)], [(0, 75_000)]))
        self.assertEqual(guitar_notes(native)[EXPERT], [
            (0, STRUM, GREEN, 0), (1_000_000_000, STRUM, RED, time_us(20)),
            (2_000_000_000, STRUM, YELLOW, 0), (3_000_000_000, STRUM, GREEN, 0),
        ])
        self.assertEqual(source.warnings, [
            "Omitted 1 Lead power phrase because the timing exceeds the native chart range.",
            "Omitted 1 Lead solo phrase because the timing exceeds the native chart range.",
        ])
        unrepresentable = SourceChart.from_text(chart.replace("  960000 = N 1 20\n  1920000 = N 2 0\n", ""))
        with self.assertRaisesRegex(ValueError, "signed 32-bit delta range"):
            unrepresentable.compile(3_300_000_000, {})
        with self.assertRaisesRegex(ValueError, "signed 32-bit length range"):
            open_only_source("chart", "ExpertSingle", [(960, 2880000)]).compile(2_000_000, {})


if __name__ == "__main__":
    unittest.main()
