"""Exercise solo MIDI vocals through the Stage Tour chart compiler."""

import json
from pathlib import Path
from tempfile import TemporaryDirectory
import unittest

from test_audio_duration import make_wave
from test_chart_accuracy import Block, blocks, chart_duration_us, midi_event, midi_note, midi_source, midi_track
from chart_codec import without_vocals
from song_tool import (CHART_READER_VERSION, audio_file_identity, compile_package, current_chart_reader,
                       preserve_score_revisions)


def lyric(tick, word, *, meta=5):
    return tick, midi_event(meta, word.encode("cp1252"))


def vocal_data(chart):
    block = Block(blocks(chart)[7])

    def phrases(typed=False):
        output = []
        end = 0
        for _ in range(block.integer()):
            start = end + block.varint()
            end = start + block.varint()
            output.append((start, end, block.byte()) if typed else (start, end))
        return output

    def word():
        size = block.varint()
        start = block.index
        block.index += size
        return (block.data[start:block.index].decode("utf-8"),)

    main = phrases(typed=True)
    assert all(block.integer() == 0 for _ in range(3))
    windows = phrases()
    powers = phrases()
    assert block.integer() == 0
    words = block.series(word)
    spline = block.series(lambda: (block.byte(),))
    assert all(block.integer() == 0 for _ in range(3))
    assert block.index == len(block.data)
    return main, windows, powers, words, spline


class VocalImportTest(unittest.TestCase):
    def test_stacked_lyric_controls_slide_and_join_without_changing_pitch_times(self):
        notes = midi_note(0, 105, 1800)
        for i, word in enumerate(("hel", "+", "+-", "lo#%", "yes^/", "F#-F=", "+ay")):
            tick = 120 + i * 240
            notes += midi_note(tick, 60 + i, 120) + [lyric(tick, word)]
        song = midi_source({}, midi_track("TEMPO", ()), midi_track("PART VOCALS", notes))
        words, points = vocal_data(song.compile(2_000_000, {})[0])[3:]
        self.assertEqual([s for _, s in words], ["hel-", "", "", "lo", "yes", "F#-F-", "+ay"])
        self.assertEqual([v for _, v in points], [188, 188, 189, 189, 190, 62, 128, 0, 128, 0, 193, 65, 194, 66])
        self.assertEqual([t for t, _ in points], list(range(125_000, 1_875_000, 125_000)))

    def test_word_wins_over_directive_or_continuation_in_either_order(self):
        for marker in ("[play]", "[idle_realtime]", "+", "+-"):
            for pair in (("re", marker), (marker, "re")):
                with self.subTest(pair=pair):
                    notes = (midi_note(0, 105, 960) + midi_note(120, 60, 120) + midi_note(480, 62, 120)
                             + [lyric(120, w) for w in pair] + [lyric(480, "+"), lyric(480, "+-")])
                    song = midi_source({}, midi_track("TEMPO", ()), midi_track("PART VOCALS", notes))
                    self.assertEqual(vocal_data(song.compile(2_000_000, {})[0])[3], [(125_000, "re-"), (500_000, "")])

    def test_conflicting_words_still_skip_the_vocal_track(self):
        notes = midi_note(0, 105, 960) + midi_note(120, 60) + [lyric(120, "one"), lyric(120, "two")]
        source = midi_source({}, midi_track("TEMPO", ()), midi_track("PART GUITAR", midi_note(120, 96)),
                             midi_track("PART VOCALS", notes))
        self.assertNotIn("Vocals", source.compile(2_000_000, {})[1])
        self.assertTrue(any("conflicting lyrics" in warning for warning in source.warnings))

    def test_power_covers_all_singing_even_if_phrase_has_silent_padding(self):
        for duration, expected in ((600, 1), (599, 0)):
            with self.subTest(duration=duration):
                notes = (midi_note(0, 105, 960) + midi_note(120, 116, duration)
                         + midi_note(120, 60, 120) + midi_note(600, 64, 120)
                         + [lyric(120, "one"), lyric(600, "two")])
                song = midi_source({}, midi_track("TEMPO", ()), midi_track("PART VOCALS", notes))
                self.assertEqual(vocal_data(song.compile(2_000_000, {})[0])[0], [(0, 1_000_000, expected)])

    def test_solo_vocals_preserve_tempo_delay_lyrics_slides_talkies_and_power(self):
        sync = midi_track("TEMPO", [(960, midi_event(0x51, (600_000).to_bytes(3, "big")))])
        vocals = midi_track("PART VOCALS",
                            midi_note(420, 105, 480) + midi_note(420, 106, 480)
                            + midi_note(1020, 106, 480) + midi_note(420, 116, 480)
                            + midi_note(480, 60, 120) + midi_note(660, 64, 120)
                            + midi_note(1080, 62, 120) + midi_note(1200, 64, 120)
                            + [lyric(480, "crème-"), lyric(480, "[play]", meta=1),
                               lyric(660, "+"), lyric(1080, "hola#"), lyric(1200, "sí^", meta=1)])
        ini = {"delay": "25"}
        source = midi_source(ini, sync, vocals)
        chart, parts, _, _ = source.compile(2_000_000, ini)
        self.assertEqual(parts, {"Vocals": ("expert",)})
        self.assertEqual(vocal_data(chart), (
            [(462_500, 962_500, 1), (1_100_000, 1_700_000, 0)],
            [(962_500, 1_100_000)],
            [(462_500, 962_500)],
            [(525_000, "crème-"), (712_500, ""), (1_175_000, "hola"), (1_325_000, "sí")],
            [(525_000, 188), (650_000, 188), (712_500, 192), (837_500, 64),
             (1_175_000, 128), (1_324_999, 0), (1_325_000, 128), (1_475_000, 0)],
        ))

    def test_late_vocals_keep_last_syllable_without_empty_phrase_padding(self):
        vocals = midi_track("PART VOCALS",
                            midi_note(0, 105, 1800) + midi_note(720, 60, 180) + midi_note(960, 62, 240)
                            + [lyric(720, "start"), lyric(960, "last")])
        early_end = midi_track("EVENTS", [(480, midi_event(1, b"[end]"))])
        source = midi_source({}, midi_track("TEMPO", ()), early_end, vocals)
        chart, parts, _, _ = source.compile(1_000_000, {})
        self.assertEqual(parts, {"Vocals": ("expert",)})
        self.assertEqual(vocal_data(chart), (
            [(0, 1_250_000, 0)], [], [], [(750_000, "start"), (1_000_000, "last")],
            [(750_000, 188), (937_500, 60), (1_000_000, 190), (1_250_000, 62)],
        ))
        self.assertEqual(chart_duration_us(chart), 1_250_000)
        self.assertEqual(source.gameplay_end_us, 1_250_000)
        self.assertTrue(any("premature chart end marker" in warning for warning in source.warnings))

    def test_notes_beyond_authored_vocal_phrases_do_not_extend_song(self):
        notes = midi_note(720, 60, 720) + midi_note(1500, 62, 120) + [lyric(720, "start"), lyric(1500, "outside")]
        conductor = midi_track("TEMPO", ())
        source = midi_source({}, conductor, midi_track("PART VOCALS", midi_note(0, 105, 1200) + notes))
        chart, _, _, _ = source.compile(1_000_000, {})
        self.assertEqual(chart_duration_us(chart), 1_250_000)
        self.assertEqual(vocal_data(chart)[3:], ([(750_000, "start")], [(750_000, 188), (1_250_000, 60)]))
        self.assertTrue(any("Ignored 1 vocal note" in warning for warning in source.warnings))
        self.assertTrue(any("Trimmed 1 vocal note" in warning for warning in source.warnings))
        outside = midi_track("PART VOCALS", midi_note(0, 105, 480) + notes)
        with self.assertRaisesRegex(ValueError, "no vocal notes with timed lyrics"):
            midi_source({}, conductor, outside).compile(1_000_000, {})

    def test_malformed_overlapping_tail_keeps_playable_vocals_before_audio_end(self):
        vocals = midi_track("PART VOCALS",
                            midi_note(0, 105, 1800) + midi_note(720, 60, 480) + midi_note(960, 62, 20)
                            + [lyric(720, "start"), lyric(960, "overlap")])
        source = midi_source({}, midi_track("TEMPO", ()), vocals)
        chart, _, _, _ = source.compile(1_000_000, {})
        self.assertEqual(vocal_data(chart), (
            [(0, 1_000_000, 0)], [], [], [(750_000, "start")], [(750_000, 188), (1_000_000, 60)],
        ))
        self.assertEqual(source.gameplay_end_us, 1_000_000)

    def test_explicit_end_after_the_last_note_trims_unused_phrase_padding(self):
        end = midi_track("EVENTS", [(1440, midi_event(1, b"[end]"))])
        vocals = midi_track("PART VOCALS", midi_note(360, 105, 1200) + midi_note(480, 60, 480)
                            + [lyric(480, "word")])
        source = midi_source({}, midi_track("TEMPO", ()), end, vocals)
        chart, parts, _, _ = source.compile(2_000_000, {})
        self.assertEqual(parts, {"Vocals": ("expert",)})
        self.assertEqual(vocal_data(chart)[0], [(375_000, 1_500_000, 0)])
        self.assertEqual(chart_duration_us(chart), 1_500_000)
        self.assertEqual(source.gameplay_end_us, 1_500_000)
        self.assertFalse(source.warnings)

    def test_vocals_share_the_chart_with_existing_guitar_and_drums(self):
        conductor = midi_track("TEMPO", ())
        guitar = midi_track("PART GUITAR", midi_note(480, 96))
        drums = midi_track("PART DRUMS", midi_note(480, 96))
        vocals = midi_track("PART VOCALS", midi_note(360, 105, 480) + midi_note(480, 60, 240)
                            + [lyric(480, "word")])
        baseline, _, _, _ = midi_source({}, conductor, guitar, drums).compile(2_000_000, {})
        mixed, parts, _, _ = midi_source({}, conductor, guitar, drums, vocals).compile(2_000_000, {})
        self.assertEqual(parts, {"LeadGuitar": ("expert",), "Drums": ("expert",), "Vocals": ("expert",)})
        self.assertTrue(blocks(mixed)[7])
        self.assertEqual(without_vocals(mixed), baseline)
        self.assertEqual(without_vocals(baseline), baseline)

    def test_package_preserves_original_instrumental_hash_when_adding_vocals(self):
        conductor = midi_track("TEMPO", ())
        guitar = midi_track("PART GUITAR", midi_note(480, 96))
        vocals = midi_track("PART VOCALS", midi_note(360, 105, 480) + midi_note(480, 60, 240)
                            + [lyric(480, "word")])
        ini = {"id": "custom_vocal_test", "name": "Vocal Test", "artist": "Test"}
        manifests = []
        with TemporaryDirectory() as directory:
            folder = Path(directory)
            backing = folder / "song.wav"
            make_wave(backing, 2)
            audio = {"song": backing}
            identity = audio_file_identity(audio)
            for parts in ((guitar,), (guitar, vocals), (vocals,)):
                chart = midi_source(ini, conductor, *parts)
                identifier, files, _ = compile_package(
                    chart, ini, folder / "notes.mid", audio, identity, None, None)
                self.assertEqual(identifier, ini["id"])
                manifests.append(json.loads(files["manifest.json"]))

        instrumental, mixed, vocal_only = manifests
        original_chart_hash = instrumental["Songs"][ini["id"]]["Chart"]["ChartHash"]
        mixed_song = mixed["Songs"][ini["id"]]
        vocal_song = vocal_only["Songs"][ini["id"]]
        self.assertEqual(mixed_song["Difficulty"], {
            "Band": 0, "LeadGuitar": {"Expert": {"Rating": 1}}, "Vocals": {"Rating": 0.0},
        })
        self.assertEqual(vocal_song["Difficulty"], {"Band": 0, "Vocals": {"Rating": 0.0}})
        self.assertEqual(mixed["InstrumentalChartHash"], original_chart_hash)
        self.assertNotEqual(mixed_song["Chart"]["ChartHash"], original_chart_hash)
        self.assertNotIn("InstrumentalChartHash", instrumental)
        self.assertNotIn("InstrumentalChartHash", vocal_only)

    def test_manifest_uses_trailing_expert_plus_kick_for_the_whole_band(self):
        ini = {"id": "custom_tail_test", "name": "Tail", "artist": "Test", "pro_drums": "true"}
        vocals = midi_track("PART VOCALS", midi_note(0, 105, 3600) + midi_note(1440, 60, 960)
                            + [lyric(1440, "word")])
        drums = midi_track("PART DRUMS", midi_note(480, 96) + midi_note(2880, 95))
        source = midi_source(ini, midi_track("TEMPO", ()), vocals, drums)
        with TemporaryDirectory() as directory:
            folder = Path(directory)
            audio = {"song": folder / "song.wav"}
            make_wave(audio["song"], 2)
            identifier, files, _ = compile_package(
                source, ini, folder / "notes.mid", audio, audio_file_identity(audio), None, None)
        manifest = json.loads(files["manifest.json"])
        self.assertEqual(manifest["GameplayEndMs"], 3001)
        song = manifest["Songs"][identifier]
        self.assertIn("ExpertPlus", song["Difficulty"]["ProDrums"])
        self.assertIn("ExpertPlus", song["Difficulty"]["Drums"])
        self.assertEqual(song["Song"]["SongLength"], 2000)
        self.assertEqual(song["Chart"]["PreviewEnd"], 2000)
        self.assertEqual(chart_duration_us(files["chart.stsg"]), 3_000_001)
        self.assertEqual(vocal_data(files["chart.stsg"])[0], [(0, 3_000_001, 0)])

    def test_midi_solos_only_change_the_lead_score_revision(self):
        conductor = midi_track("TEMPO", ())
        drums = midi_track("PART DRUMS", midi_note(480, 96))
        vocals = midi_track("PART VOCALS", midi_note(360, 105, 480) + midi_note(480, 60, 240)
                            + [lyric(480, "word")])
        ini = {"id": "custom_solo_test", "name": "Solo test", "artist": "Test"}
        with TemporaryDirectory() as directory:
            folder = Path(directory)
            backing = folder / "song.wav"
            make_wave(backing, 2)
            audio = {"song": backing}
            identity = audio_file_identity(audio)

            def package(markers, *other):
                lead = midi_track("PART GUITAR", midi_note(480, 96) + markers)
                source = midi_source(ini, conductor, lead, *other)
                _, files, _ = compile_package(source, ini, folder / "notes.mid", audio, identity, None, None)
                return json.loads(files["manifest.json"])

            solo = midi_note(420, 103, 240)
            before = package([], drums, vocals)
            after = package(solo, drums, vocals)
            self.assertNotEqual(after["InstrumentalChartHash"], before["InstrumentalChartHash"])
            self.assertEqual(after["NonLeadInstrumentalChartHash"], before["InstrumentalChartHash"])
            self.assertEqual(after["VocalChartHash"], before["Songs"][ini["id"]]["Chart"]["ChartHash"])
            self.assertEqual(package(solo, drums)["NonLeadInstrumentalChartHash"], before["InstrumentalChartHash"])
            self.assertNotIn("NonLeadInstrumentalChartHash", package(solo))
            self.assertNotIn("VocalChartHash", before)

    def test_reader_refreshes_both_formats_after_timing_and_midi_changes(self):
        for name in ("notes.mid", "notes.chart"):
            for version in (6, 7, 8, 9, CHART_READER_VERSION):
                record = {"chart_reader_version": version, "chart_file": name}
                self.assertEqual(current_chart_reader(record, Path(".")), version == CHART_READER_VERSION)

    def test_vocal_update_only_refreshes_midi(self):
        for name in ("notes.mid", "notes.chart"):
            record = {"chart_reader_version": 10, "chart_file": name}
            self.assertEqual(current_chart_reader(record, Path(".")), name == "notes.chart")

    def test_same_source_keeps_scores_across_solo_and_label_updates(self):
        with TemporaryDirectory() as directory:
            folder = Path(directory)
            backing = folder / "song.wav"
            make_wave(backing, 2)
            audio = {"song": backing}
            ini = {"id": "custom_midi", "name": "Solo test", "artist": "Test"}

            def package(label, *, solo=False, kick=480):
                markers = midi_note(420, 103, 240) if solo else []
                source = midi_source(ini, midi_track("TEMPO", ()),
                                     midi_track("EVENTS", [(240, midi_event(1, label))]),
                                     midi_track("PART GUITAR", midi_note(480, 96) + markers),
                                     midi_track("PART DRUMS", midi_note(kick, 96)),
                                     midi_track("PART VOCALS", midi_note(360, 105, 480)
                                                + midi_note(480, 60, 240) + [lyric(480, "word")]))
                return compile_package(source, ini, folder / "notes.mid", audio,
                                       audio_file_identity(audio), None, None)[1]

            old = package(b"[section old]")
            for name, data in old.items():
                (folder / name).write_bytes(data)
            previous = json.loads(old["manifest.json"])
            for changed in (False, True):
                updated = package(b"[section new]", solo=changed)
                preserve_score_revisions(folder, ini["id"], updated, same_source=True)
                manifest = json.loads(updated["manifest.json"])
                self.assertEqual(manifest["VocalChartHash"], previous["Songs"][ini["id"]]["Chart"]["ChartHash"])
                key = "NonLeadInstrumentalChartHash" if changed else "InstrumentalChartHash"
                self.assertEqual(manifest[key], previous["InstrumentalChartHash"])
                self.assertEqual(manifest["InstrumentalChartHash"], previous["InstrumentalChartHash"])
            edited = package(b"[section new]", solo=True, kick=640)
            original = edited["manifest.json"]
            preserve_score_revisions(folder, ini["id"], edited, same_source=False)
            self.assertEqual(edited["manifest.json"], original)
            for name, data in updated.items():
                (folder / name).write_bytes(data)
            retry = package(b"[section new]", solo=True)
            preserve_score_revisions(folder, ini["id"], retry, same_source=True)
            self.assertEqual(retry, updated)

    def test_chart_reader_revisits_old_text_and_midi_with_possible_clipped_sustains(self):
        for names in (("notes.chart",), ("notes.mid",), ("notes.chart", "notes.mid")):
            with self.subTest(files=names), TemporaryDirectory() as directory:
                folder = Path(directory)
                for name in names:
                    (folder / name).touch()
                self.assertFalse(current_chart_reader(None, folder))
                for version in (2, 3, 4, 5):
                    self.assertFalse(current_chart_reader({"chart_reader_version": version}, folder))
                self.assertTrue(current_chart_reader({"chart_reader_version": CHART_READER_VERSION}, folder))

    def test_broken_vocal_tracks_do_not_change_the_other_parts(self):
        conductor = midi_track("TEMPO", ())
        guitar = midi_track("PART GUITAR", midi_note(480, 96))
        baseline, parts, _, _ = midi_source({}, conductor, guitar).compile(2_000_000, {})
        overlap = midi_note(360, 105, 480) + midi_note(480, 60, 240) + midi_note(600, 64, 120)
        for events in (overlap + [lyric(480, "one"), lyric(600, "two")],
                       [(360, bytes((0x90, 60, 0xff)))]):
            with self.subTest(events=events):
                source = midi_source({}, conductor, guitar, midi_track("PART VOCALS", events))
                chart, valid_parts, _, _ = source.compile(2_000_000, {})
                self.assertEqual((chart, valid_parts), (baseline, parts))
                self.assertTrue(any(warning.startswith("Vocals chart skipped:") for warning in source.warnings))

    def test_lyrics_or_harmony_without_solo_vocals_remain_unplayable(self):
        phrase = midi_note(360, 105, 480) + [lyric(480, "line")]
        for name, events in (("PART VOCALS", phrase), ("HARM1", phrase + midi_note(480, 60, 240))):
            with self.subTest(track=name), self.assertRaisesRegex(ValueError, "PART VOCALS"):
                midi_source({}, midi_track("TEMPO", ()), midi_track(name, events))


if __name__ == "__main__":
    unittest.main()
