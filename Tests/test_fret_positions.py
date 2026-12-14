"""Authored hand placement is independent of playable five-fret notes and scores."""

from contextlib import redirect_stdout
from io import StringIO
import json
from pathlib import Path
from tempfile import TemporaryDirectory
import unittest
from unittest.mock import patch

from test_audio_duration import make_wave
from test_chart_accuracy import (Block, GREEN, OPEN, STRUM, blocks, guitar_notes, midi_event,
                                 midi_note, midi_source, midi_track, time_us)
from chart_import import SourceChart
from verify_incremental import create_fixture, folders
import chart_codec
import song_tool


def positions(chart, track=4):
    data = Block(blocks(chart)[track])
    for _ in range(4):  # Power, solo and two face-off lists precede fret positions.
        data.series(lambda: (data.varint(),))
    return data.series(lambda: (data.byte(),))


class FretPositionTest(unittest.TestCase):
    def test_v8_hand_positions_migrate_once_without_changing_score(self):
        with TemporaryDirectory() as temp, redirect_stdout(StringIO()):
            root = Path(temp).resolve()
            library = root / "Songs"
            library.mkdir()
            folders(root, library)
            song = create_fixture(library / "Song")
            source = song / "notes.chart"
            text = source.read_text(encoding="utf-8").replace("[Events]\n{", "[Events]\n{\n  960 = H 19 480")
            source.write_text(text, encoding="utf-8")
            package = root / "CustomSongs" / "custom_scan_fixture"
            with patch.object(song_tool, "CHART_READER_VERSION", 8), \
                    patch("chart_import.compile_hand_positions", return_value=[]):
                self.assertEqual(song_tool.scan(root, None), 0)
            before = (package / "chart.stsg").read_bytes()
            with patch.object(song_tool, "prepare_import", wraps=song_tool.prepare_import) as prepare:
                self.assertEqual(song_tool.scan(root, None), 0)
                self.assertEqual(song_tool.scan(root, None), 0)
                prepare.assert_called_once()
            after = (package / "chart.stsg").read_bytes()
            self.assertEqual(positions(after), [(1_000_000, 11)])
            self.assertEqual(chart_codec.without_animation(after), before)
            manifest = json.loads((package / "manifest.json").read_bytes())
            self.assertEqual(manifest["InstrumentalChartHash"], song_tool.file_hash(before))
            self.assertEqual(source.read_text(encoding="utf-8"), text)

    def test_midi_maps_twenty_positions_to_twelve_and_coalesces_repeats(self):
        notes = midi_note(480, 96) + midi_note(1440, 97)
        cues = [e for n in range(20) for e in midi_note(120 * n, 40 + n)]
        cues += midi_note(2400, 59) + midi_note(2520, 40)
        conductor = midi_track("TEMPO", ())
        chart, parts, _, _ = midi_source({}, conductor, midi_track("PART GUITAR", notes + cues)).compile(3_000_000, {})
        self.assertEqual(parts, {"LeadGuitar": ("expert",)})
        first_at = [0, 1, 3, 5, 7, 8, 10, 12, 13, 15, 17, 19]
        expected = [(time_us(n * 120), fret) for fret, n in enumerate(first_at)]
        self.assertEqual(positions(chart), expected + [(time_us(2520), 0)])
        baseline = midi_source({}, conductor, midi_track("PART GUITAR", notes)).compile(3_000_000, {})[0]
        self.assertEqual(chart_codec.without_animation(chart), baseline)
        self.assertEqual(chart_codec.without_animation(baseline), baseline)

    def test_enhanced_opens_reserve_pitch_59_for_easy(self):
        marker = [(0, midi_event(1, b"[ENHANCED_OPENS]"))]
        events = marker + midi_note(240, 40) + midi_note(480, 59) + midi_note(960, 60)
        source = midi_source({}, midi_track("TEMPO", ()), midi_track("PART GUITAR", events))
        chart, parts, _, _ = source.compile(2_000_000, {})
        self.assertEqual(parts, {"LeadGuitar": ("easy",)})
        self.assertEqual(positions(chart), [(250_000, 0)])
        self.assertEqual(guitar_notes(chart_codec.without_animation(chart))[0],
                         [(500_000, STRUM, OPEN, 0), (1_000_000, STRUM, GREEN, 0)])

    def test_legacy_anim_is_a_fallback_for_t1_gems_only(self):
        tempo = midi_track("TEMPO", ())
        anim = midi_track("ANIM", midi_note(480, 59))
        for name, cues, expected in (("T1 GEMS", [], [(500_000, 11)]),
                                     ("T1 GEMS", midi_note(240, 40), [(250_000, 0)]),
                                     ("PART GUITAR", [], [])):
            with self.subTest(track=name, inline=bool(cues)):
                lead = midi_track(name, midi_note(480, 96) + cues)
                chart = midi_source({}, tempo, lead, anim).compile(2_000_000, {})[0]
                self.assertEqual(positions(chart), expected)

    def test_groove_positions_follow_the_selected_playable_track(self):
        conductor = midi_track("TEMPO", ())
        rhythm = midi_track("PART RHYTHM", midi_note(480, 59) + midi_note(480, 97))
        for bass_notes, expected in ((midi_note(960, 96), [(1_000_000, 0)]), ([], [(500_000, 11)])):
            with self.subTest(playable_bass=bool(bass_notes)):
                bass = midi_track("PART BASS", midi_note(960, 40) + bass_notes)
                source = midi_source({}, conductor, rhythm, bass)
                chart, parts, _, _ = source.compile(2_000_000, {})
                self.assertEqual(parts, {"RhythmGuitar": ("expert",)})
                self.assertEqual(positions(chart, 5), expected)
                self.assertFalse(blocks(chart)[4])

    def test_text_hand_events_use_lead_only_and_follow_tempo_and_delay(self):
        chart = """
[Song] {
  Resolution = 480
}
[SyncTrack] {
  0 = B 120000
  480 = B 100000
}
[Events] {
  240 = H 0 120
  480 = H 0 0
  600 = H -1 0
  720 = H 20 0
  840 = H invalid 0
  960 = H 19 0
  1200 = H 10 60
  1440 = H 6 0
  1440 = H 8 0
  2400 = H 2 0
}
[ExpertSingle] {
  480 = N 0 0
  1440 = N 1 0
}
[ExpertDoubleBass] {
  480 = N 1 0
}
"""
        native, _, _, _ = SourceChart.from_text(chart).compile(2_000_000, {"delay": "25"})
        self.assertEqual(positions(native), [(275_000, 0), (1_125_000, 11), (1_425_000, 6)])
        self.assertEqual(positions(native, 5), [])

    def test_cues_leave_solo_power_notes_and_score_keys_intact(self):
        ini = {"id": "custom_neck", "name": "Position", "artist": "Test", "delay": "10"}
        conductor = midi_track("TEMPO", [(480, midi_event(0x51, (600_000).to_bytes(3, "big")))])
        lead = midi_note(480, 96) + midi_note(480, 103, 480) + midi_note(480, 116, 480)

        def package(cues, band=True):
            others = [] if not band else [
                midi_track("PART BASS", midi_note(960, 97) + cues),
                midi_track("PART DRUMS", midi_note(480, 97) + midi_note(960, 98)),
                midi_track("PART VOCALS", midi_note(0, 105, 720) + midi_note(480, 60)
                           + [(480, midi_event(5, b"word"))]),
            ]
            source = midi_source(ini, conductor, midi_track("PART GUITAR", lead + cues), *others)
            _, files, _ = song_tool.compile_package(source, ini, folder / "notes.mid", audio, identity, None, None)
            return files["chart.stsg"], json.loads(files["manifest.json"])

        with TemporaryDirectory() as directory:
            folder = Path(directory)
            audio = {"song": folder / "song.wav"}
            make_wave(audio["song"], 2)
            identity = song_tool.audio_file_identity(audio)
            before, old = package([])
            after, new = package(midi_note(960, 59))
            solo_before, _ = package([], band=False)
            solo_after, solo = package(midi_note(960, 59), band=False)

        self.assertNotEqual(solo_before, solo_after)
        self.assertEqual(solo["InstrumentalChartHash"], song_tool.file_hash(solo_before))
        for track in (4, 5):
            self.assertEqual(positions(after, track), [(1_110_000, 11)])
        self.assertNotEqual(before, after)
        self.assertEqual(chart_codec.without_animation(before), chart_codec.without_animation(after))
        for key in ("InstrumentalChartHash", "NonLeadInstrumentalChartHash", "VocalChartHash"):
            self.assertEqual(old[key], new[key])
        self.assertEqual(new["Songs"][ini["id"]]["Chart"]["ChartHash"], song_tool.file_hash(after))
