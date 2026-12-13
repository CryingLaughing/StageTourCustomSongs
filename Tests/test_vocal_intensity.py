"""Exercise the Quickplay vocal estimator against synthetic charts from the MIDI scanner."""

from base64 import b64encode
import json
from struct import pack_into, unpack_from
import subprocess
import unittest

from dotnet_probe import build_probe
from test_chart_accuracy import blocks, midi_note, midi_source, midi_track
from test_vocal_import import lyric
from chart_codec import without_vocals


def compile_song(notes, phrases, seconds):
    events = []
    for start, length in phrases:
        events.extend(midi_note(start, 105, length))
    for start, length, pitch, text in notes:
        events.extend(midi_note(start, pitch, length))
        events.append(lyric(start, text))
    source = midi_source({}, midi_track("TEMPO", ()), midi_track("PART GUITAR", midi_note(120, 96)),
                         midi_track("PART VOCALS", events))
    return source.compile(seconds * 1_000_000, {})[0]


def melody(*, spoken=False, slides=True):
    # Two eight-second phrases with a one-second breathing gap and identical timing.
    phrases = [(0, 7680), (8640, 7680)]
    notes = []
    for base, _ in phrases:
        for i in range(32):
            text = "go#" if spoken or i % 6 == 5 else "+" if slides and i % 6 == 1 else "go"
            notes.append((base + i * 240, 180, 58 + i % 8, text))
    return compile_song(notes, phrases, 18)


def chart(song):
    offset, length = unpack_from("<qq", song, 24)
    return song[offset:offset + length]


class VocalIntensityTest(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.probe = build_probe(cls, "Tests/VocalIntensityProbe.cs", "Runtime/VocalIntensity.cs",
                                "Runtime/VocalIntensityReader.cs")

    def rate(self, *charts, song_length_ms=0):
        data = b"".join(b64encode(c) + b"\n" for c in charts)
        output = subprocess.check_output(["dotnet", self.probe, str(song_length_ms)], input=data)
        results = [json.loads(line) for line in output.splitlines()]
        self.assertEqual(len(results), len(charts))
        return results

    def test_slides_and_talkies_match_reference_ratings(self):
        # Frozen outputs from the reference model in native radar order.
        mixed, plain, spoken = self.rate(chart(melody()), chart(melody(slides=False)),
                                         chart(melody(spoken=True)))
        self.assertEqual(mixed, [8.2, 10.5, 10.5, 7.5, 6, 6.5])
        self.assertEqual(plain, [7, 9.5, 9.5, 5.5, 5.5, 5])
        self.assertEqual(spoken, [5.2, 9.5, 9.5, 1, 3, 3])

    def test_recording_duration_can_extend_past_chart_end(self):
        data = chart(melody())
        self.assertEqual(self.rate(data, song_length_ms=30_000), [[7.4, 9.5, 9.5, 6.5, 5, 6.5]])
        self.assertEqual(self.rate(data, song_length_ms=18_000), self.rate(data))

    def test_extreme_rates_are_clipped_before_half_point_rounding(self):
        # Forty notes per second across all 49 supported pitches, then a single note.
        dense = compile_song([(i * 24, 18, 36 + i % 49, "go") for i in range(400)], [(0, 9600)], 11)
        sparse = compile_song([(0, 120, 60, "me")], [(0, 960)], 5)
        results = self.rate(chart(dense), chart(sparse))
        self.assertEqual(results, [[11.6, 12, 12.5, 12.5, 8.5, 12.5], [4.3, 6, 6, 2.5, 3.5, 3.5]])
        for rating, density, peak, pitch, breath, talkie in results:
            axes = [density, pitch, breath, talkie]
            self.assertTrue(all(1 <= value <= 15 and value * 2 % 1 == 0 for value in axes))
            self.assertEqual(peak, max(axes))
            self.assertEqual(rating, (sum(axes) + peak) / 5)

    def test_instrumental_and_corrupt_tracks_never_reuse_the_previous_rating(self):
        song = compile_song([(0, 240, 60, "me"), (1200, 480, 64, "you")], [(0, 960), (960, 960)], 2)
        valid = chart(song)
        vocals = blocks(song)[7]
        start = valid.index(vocals)
        count = bytearray(valid)
        pack_into("<I", count, start, 0xffffffff)
        bad_duration = bytearray(valid)
        pack_into("<q", bad_duration, 12, 1)
        # Mutate the onset and release flags in the two-note pitch spline.
        invalid_pitch = bytearray(valid)
        invalid_pitch[start + vocals.rindex(128 | 64)] = 128 | 85
        cross_phrase = bytearray(valid)
        cross_phrase[start + vocals.rindex(60)] |= 128
        orphan_slide = bytearray(valid)
        orphan_slide[start + vocals.rindex(64)] |= 128
        bad = [chart(without_vocals(song)), valid[:start + 1], count, bad_duration,
               invalid_pitch, cross_phrase, orphan_slide]
        first, *missing, last = self.rate(valid, *bad, valid)
        self.assertEqual(first, [3.3, 3, 4, 3, 2.5, 4])
        self.assertEqual(missing, [None] * len(bad))
        self.assertEqual(last, first)


if __name__ == "__main__":
    unittest.main()
