"""Check MIDI lead-vocal percussion in the compiled native track."""

import unittest

from test_chart_accuracy import Block, blocks, chart_duration_us, midi_event, midi_note, midi_source, midi_track
from test_vocal_import import lyric
from chart_import import TempoMap
from vocal_import import compile_vocals


def source(events, *, sync=(), ini=None, other=()):
    return midi_source(ini or {}, midi_track("TEMPO", sync), *other, midi_track("PART VOCALS", events))


def sung():
    return midi_note(0, 105, 360) + midi_note(120, 60, 120) + [lyric(120, "sing")]


def read_vocals(chart):
    block = Block(blocks(chart)[7])

    def phrases(typed=False):
        result = []
        end = 0
        for _ in range(block.integer()):
            start = end + block.varint()
            end = start + block.varint()
            result.append((start, end, block.byte()) if typed else (start, end))
        return result

    def word():
        size = block.varint()
        return (bytes(block.byte() for _ in range(size)).decode(),)

    main = phrases(typed=True)
    assert all(block.integer() == 0 for _ in range(3))
    windows, powers = phrases(), phrases()
    assert block.integer() == 0
    words = block.series(word)
    spline = block.series(lambda: (block.byte(),))
    taps = [time for time, in block.series(lambda: ())]
    assert block.integer() == block.integer() == 0
    assert block.index == len(block.data)
    return main, windows, powers, words, spline, taps


class VocalPercussionTest(unittest.TestCase):
    def test_claps_use_both_native_timelines_with_tempo_and_delay(self):
        ini = {"delay": "25"}
        sync = [(480, midi_event(0x51, (600_000).to_bytes(3, "big")))]
        events = (sung() + midi_note(480, 106, 480) + midi_note(480, 116, 480)
                  + midi_note(480, 96) + midi_note(480, 96) + midi_note(520, 96)
                  + midi_note(720, 97) + midi_note(940, 96) + [lyric(480, "clap")])
        song = source(events, sync=sync, ini=ini)
        self.assertEqual(song.vocals_midi.percussion, (480, 520, 940))
        chart, parts, _, _ = song.compile(2_000_000, ini)
        self.assertEqual(parts, {"Vocals": ("expert",)})
        self.assertEqual(read_vocals(chart), (
            [(25_000, 400_000, 0), (525_000, 1_125_000, 2)], [], [],
            [(150_000, "sing"), (525_000, ""), (575_000, ""), (1_100_000, "")],
            [(150_000, 188), (275_000, 60), (525_000, 129), (574_999, 1),
             (575_000, 129), (655_000, 1), (1_100_000, 129), (1_125_000, 1)],
            [525_000, 575_000, 1_100_000],
        ))

    def test_power_and_talkie_survive_adjacent_clap_phrase(self):
        events = (sung() + midi_note(0, 116, 360) + midi_note(480, 105, 480)
                  + midi_note(936, 96) + midi_note(960, 105, 240)
                  + midi_note(960, 60, 120) + [lyric(960, "talk#")])
        chart, _, _, _ = source(events).compile(2_000_000, {})
        self.assertEqual(read_vocals(chart), (
            [(0, 375_000, 1), (500_000, 1_000_000, 2), (1_000_000, 1_250_000, 0)],
            [(375_000, 500_000)], [(0, 375_000)],
            [(125_000, "sing"), (975_000, ""), (1_000_000, "talk")],
            [(125_000, 188), (250_000, 60), (975_000, 129), (999_999, 1),
             (1_000_000, 128), (1_125_000, 0)], [975_000],
        ))

    def test_mixed_unphrased_sound_only_and_unpaired_events_leave_bytes_intact(self):
        base = sung() + midi_note(480, 105, 240)
        events = (base + midi_note(60, 96) + midi_note(120, 96) + midi_note(370, 96)
                  + midi_note(480, 97) + midi_note(720, 96) + [(500, bytes((0x91, 96, 100)))])
        before = source(base).compile(2_000_000, {})[0]
        self.assertEqual(source(events).compile(2_000_000, {})[0], before)

    def test_last_playable_clap_extends_the_chart_without_phrase_padding(self):
        events = sung() + midi_note(960, 105, 960) + midi_note(1200, 96) + midi_note(1440, 97)
        premature = midi_track("EVENTS", [(840, midi_event(1, b"[end]"))])
        chart, _, _, _ = source(events, other=(premature,)).compile(1_000_000, {})
        self.assertEqual(chart_duration_us(chart), 1_330_000)
        self.assertEqual(read_vocals(chart)[0][-1], (1_000_000, 1_330_000, 2))
        self.assertEqual(read_vocals(chart)[-1], [1_250_000])

    def test_previous_compiler_bytes_and_bounded_tail_recovery(self):
        events = (sung() + midi_note(480, 105, 480) + midi_note(960, 105, 960)
                  + midi_note(960, 62, 480) + midi_note(1200, 62, 120)
                  + [lyric(960, "over"), lyric(1200, "lap")])
        with_taps = source(events + midi_note(936, 96))
        chart, _, _, _ = with_taps.compile(1_000_000, {})
        self.assertEqual(read_vocals(chart)[4][-2:], [(975_000, 129), (1_000_000, 1)])
        before = source(events).compile(1_000_000, {})[0]
        legacy, end = compile_vocals(with_taps.vocals_midi, TempoMap.create(480, 0, {0: 500_000}),
                                     1_000_000, lambda _: None, lambda _: 1_000_000, percussion=False)
        self.assertEqual(legacy, blocks(before)[7])
        self.assertEqual(end, 250_000)

    def test_invalid_sparse_percussion_cannot_discard_singing(self):
        events = sung() + midi_note(2_100_000, 105, 240) + midi_note(2_100_000, 96)
        self.assertEqual(source(events).compile(2_000_000, {})[0], source(sung()).compile(2_000_000, {})[0])
