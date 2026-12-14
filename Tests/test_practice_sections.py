"""Check Practice playback copies against the scanner's native song format."""

from base64 import b64decode, b64encode
from struct import pack
import subprocess
import unittest

from dotnet_probe import build_probe
from test_chart_accuracy import PPQ, blocks, midi_event, midi_note, midi_source, midi_track, time_us
from test_vocal_intensity import compile_song
from chart_codec import SONG_HEADER_SIZE, delta_series, make_stsg, section_name
from chart_import import SourceChart


def authored(markers):
    lead = {"expert": [(4_500_000, "strum", [(2, 0)])]}
    return make_stsg(PPQ, 10_000_000, [(0, 500_000)], [(0, (4, 4))], [(0, 1)], markers, lead, [])


def percentages(last_tick, to_time=time_us):
    return [(to_time((last_tick + PPQ) * i // 10), f"{i * 10}% - {i * 10 + 10}%") for i in range(10)]


class PracticeSectionsTest(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.probe = build_probe(cls, "Tests/PracticeSectionsProbe.cs", "Runtime/PracticeSections.cs",
                                "Runtime/CustomSongText.cs", "Runtime/VocalIntensityReader.cs")

    def playback(self, song):
        output = subprocess.check_output(["dotnet", self.probe], input=b64encode(song) + b"\n")
        return b64decode(output)

    def check_sections(self, song, expected):
        result = self.playback(song)
        # Only the chart length and the third track may change, including on a resize.
        self.assertEqual(result[:32], song[:32])
        self.assertEqual(result[32:40], pack("<q", len(result) - SONG_HEADER_SIZE))
        self.assertEqual(result[40:SONG_HEADER_SIZE + 20], song[40:SONG_HEADER_SIZE + 20])
        tracks = blocks(song)
        tracks[2] = delta_series(expected, section_name)
        self.assertEqual(blocks(result), tracks)

    def test_format_known_markers_and_preserve_custom_detail(self):
        names = [(250_000, "verse_1a"), (500_000, "prechorus_1"), (900_000, "ugc_section_10_20"),
                 (1_000_000, "ugc_section_5_95"), (1_250_000, "ugc_section_20_60"),
                 (2_000_000, "Quiet_riff_é [1/3]"), (2_500_000, "main_riff_1"),
                 (3_000_000, "gtr_solo_1a"), (3_500_000, "my_RIFF_III!")]
        sentinels = [(3_900_000, "ENDOFSONG"), (4_000_000, "_ENDOFSONG"), (4_100_000, "ENDOFSONG_CAREER")]
        self.check_sections(authored(names + sentinels), [
            (250_000, "Verse 1a"), (500_000, "Pre-chorus 1"), (900_000, "20% - 30%"),
            (1_000_000, "95% - 100%"), (1_250_000, "60% - 80%"), (2_000_000, "Quiet riff é [1/3]"),
            (2_500_000, "Main riff 1"), (3_000_000, "Gtr solo 1a"), (3_500_000, "my RIFF III!"),
        ])

    def test_last_marker_at_a_tick_wins(self):
        song = authored([(700_000, "Zed"), (700_000, "Aye")])
        self.check_sections(song, [(700_000, "Aye")])

    def test_instrument_codes_and_arbitrary_labels(self):
        song = authored([(0, "keyb_enters"), (500_000, "gtr_mel_2"), (900_000, "lo_melody_1"),
                         (2_000_000, "ending_with_a_Twist!"), (3_000_000, "preverse_2a")])
        self.check_sections(song, [(0, "Keyboard enters"), (500_000, "Melody 2"), (900_000, "Low melody 1"),
                                   (2_000_000, "ending with a Twist!"), (3_000_000, "Pre-verse 2a")])

    def test_chart_and_midi_preserve_brackets_and_source_order(self):
        # Repeating the first name after a different one must still supersede it.
        markers = [(240, "section Opening [1/3]"), (480, "prc verse_1a"), (720, "section_Bridge [2/3]"),
                   (960, "section Aye"), (960, "section Zed"), (960, "section Aye")]
        rows = "\n".join(f'  {tick} = E "{name}"' for tick, name in markers)
        chart = SourceChart.from_text(f"""
[Song] {{
  Resolution = 480
}}
[SyncTrack] {{
  0 = B 120000
}}
[Events] {{
{rows}
}}
[ExpertSingle] {{
  1440 = N 0 0
}}
""")
        events = [(tick, midi_event(1, f"[{name}]".encode("ascii"))) for tick, name in markers]
        midi = midi_source({}, midi_track("TEMPO", ()), midi_track("EVENTS", events),
                           midi_track("PART GUITAR", midi_note(1440, 96)))
        for kind, source in ((".chart", chart), ("MIDI", midi)):
            with self.subTest(kind=kind):
                song = source.compile(4_000_000, {})[0]
                self.check_sections(song, [(250_000, "Opening [1/3]"), (500_000, "Verse 1a"),
                                           (750_000, "Bridge [2/3]"), (1_000_000, "Aye")])

    def test_midi_rescan_preserves_existing_section_names_with_a_stray_delimiter(self):
        events = [(240, midi_event(1, b"[section chorus_2c]]")),
                  (480, midi_event(1, b"[section Intro [1/3]]"))]
        source = midi_source({}, midi_track("TEMPO", ()), midi_track("EVENTS", events),
                             midi_track("PART GUITAR", midi_note(1440, 96)))
        self.check_sections(source.compile(4_000_000, {})[0], [(250_000, "Chorus 2c"), (500_000, "Intro [1/3]")])

    def test_one_late_marker_needs_no_start_or_fallback(self):
        song = authored([(2_000_000, "My own bridge")])
        self.assertEqual(self.playback(song), song)

    def test_quoted_midi_names_override_aliases_on_new_and_existing_imports(self):
        events = [(240, midi_event(1, b'[prc_intro] "Intro"')),
                  (480, midi_event(1, b'[prc_verse_1] "First verse!"'))]
        midi = midi_source({}, midi_track("TEMPO", ()), midi_track("EVENTS", events),
                           midi_track("PART GUITAR", midi_note(1440, 96)))
        expected = [(250_000, "Intro"), (500_000, "First verse!")]
        self.check_sections(midi.compile(4_000_000, {})[0], expected)
        # Older scans already stripped the opening bracket and prc_ prefix.
        legacy = authored([(250_000, 'intro] "Intro"'), (500_000, 'verse_1] "First verse!"')])
        self.check_sections(legacy, expected)

    def test_missing_markers_follow_ticks_and_sustains_across_tempo_changes(self):
        # The Easy Groove sustain ends at tick 4325, after the final Expert attack.
        # A later end marker and still longer recording must not shift the boundaries.
        source = SourceChart.from_text("""
[Song] {
  Resolution = 480
}
[SyncTrack] {
  0 = B 125000
  1920 = B 62500
}
[Events] {
  6000 = E "[end]"
}
[ExpertSingle] {
  4320 = N 0 0
}
[EasyDoubleBass] {
  1440 = N 2 2885
}
""")
        song = source.compile(15_000_000, {})[0]
        self.assertEqual(blocks(song)[2], delta_series([(0, "Start")], section_name))

        def to_time(tick):
            return tick * 1000 + max(0, tick - 1920) * 1000

        self.check_sections(song, percentages(4325, to_time))

    def test_fallback_counts_drum_hits_and_vocal_releases(self):
        drums = midi_source({}, midi_track("TEMPO", ()), midi_track("PART DRUMS", midi_note(4320, 97) + midi_note(4320, 31) + midi_note(4320, 25)))
        self.check_sections(drums.compile(10_000_000, {})[0], percentages(4320))
        vocals = compile_song([(3840, 480, 62, "go")], [(3600, 1680)], 10)
        self.check_sections(vocals, percentages(4320))

    def test_keep_original_splits_when_only_the_extra_beat_exceeds_duration(self):
        # The 90% marker is at 9 s. All ten starts fit even though the beat
        # after the 9.5 s hit ends beyond the 9.7 s recording.
        last_hit = 19 * PPQ
        drums = midi_source({}, midi_track("TEMPO", ()), midi_track("PART DRUMS", midi_note(last_hit, 96)))
        self.check_sections(drums.compile(9_700_000, {})[0], percentages(last_hit))

    def test_short_clip_keeps_all_ten_sections_playable(self):
        # A final hit plus a quarter would reach tick 480, but this clip ends
        # between ticks 355 and 356. Divide only its 355 complete ticks.
        lead = {"expert": [(750_000, "strum", [(2, 0)])]}
        song = make_stsg(192, 925_420, [(0, 500_000)], [(0, (4, 4))], [(0, 1)], [(0, "Start")], lead, [])
        expected = [(round((355 * i // 10) * 500_000 / 192), f"{i * 10}% - {i * 10 + 10}%") for i in range(10)]
        self.check_sections(song, expected)


if __name__ == "__main__":
    unittest.main()
