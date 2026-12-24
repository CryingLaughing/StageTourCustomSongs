"""Camera flags follow the same matched timed lyrics used for mouth cues."""
from base64 import b64decode, b64encode
import hashlib
import json
from pathlib import Path
from struct import pack
import subprocess
from tempfile import TemporaryDirectory
import unittest

from test_chart_accuracy import Block, blocks, midi_event, midi_note, midi_track
from test_mouth_cues import compile_song
from test_performance_cues import directions, lighting, lights, part, song
from test_timed_lyrics import build_lyrics_probe
from test_vocal_import import lyric
from chart_codec import replace_track, without_animation


class LyricCameraTest(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.probe = build_lyrics_probe(cls)

    def setUp(self):
        temp = TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.root = Path(temp.name)
        self.folder = self.root / "songs" / "test"
        self.folder.mkdir(parents=True)
        (self.root / "Song Folders.json").write_text(json.dumps([str(self.folder.parent)]))
        (self.folder / "song.ini").write_text("[song]\ndelay = 0\n")
        self.chart = song(part())
        self.words = [(tick, "me") for tick in range(8 * 960, 24 * 960, 480)]

    def play(self, midi=False, stale=False, venue=None, mode="default", track="VENUE", tempos=()):
        if midi:
            name = "notes.mid"
            raw = (pack(">4sIHHH", b"MThd", 6, 1, 2 + (venue is not None), 480) + midi_track("TEMPO", tempos) +
                   midi_track("PART VOCALS", [lyric(t, word) for t, word in self.words]))
            if venue is not None:
                raw += midi_track(track, venue)
        else:
            name = "notes.chart"
            lyrics = "".join(f'  {tick} = E "lyric {word}"\n' for tick, word in self.words)
            raw = ("[Song]\n{\n  Resolution = 480\n}\n[SyncTrack]\n{\n  0 = B 120000\n}\n"
                   "[Events]\n{\n" + lyrics + "}\n").encode()
        (self.folder / name).write_bytes(raw)
        checksum = "0" * 64 if stale else hashlib.sha256(self.chart).hexdigest()
        entry = dict(id="sample", chart_file=name, chart_md5=hashlib.md5(raw).hexdigest(),
                     hashes={"chart.stsg": checksum})
        (self.root / "Song Import Cache.json").write_text(json.dumps({"sources": {str(self.folder): entry}}))
        output = subprocess.check_output(["dotnet", self.probe, self.root, "32000", mode],
                                         input=b64encode(self.chart) + b"\n")
        return b64decode(output.strip(), validate=True)

    def test_singer_only_during_lyrics_and_without_new_vocal_track(self):
        plain = self.play(stale=True)
        self.assertTrue(all(avoid & 8 for _, _, avoid in directions(plain)))
        result = self.play()
        self.assertEqual(result, self.play(midi=True))
        self.assertEqual(lights(result), lights(plain))
        self.assertEqual(replace_track(without_animation(result), 3, b""), self.chart)
        cuts = list(directions(result))
        self.assertTrue(any(focus == 8 for _, focus, _ in cuts))
        for time, focus, avoid in cuts:
            if time < 7_000_000 or time > 24_500_000:
                self.assertTrue(avoid & 8)
            if 8_000_000 <= time < 23_500_000:
                self.assertFalse(avoid & 8)

    def test_existing_vocals_and_venue_take_precedence(self):
        original = self.chart
        self.chart = replace_track(original, 7, blocks(compile_song((120, 240, "me")))[7])
        self.assertEqual(self.play(), self.play(stale=True))
        self.chart = replace_track(original, 3, blocks(self.play())[3])
        self.assertEqual(self.play(), self.chart)

    def test_non_singing_markers_never_activate_the_singer(self):
        self.words = [(tick, "[play]") for tick, _ in self.words]
        self.assertEqual(self.play(), self.play(stale=True))

    def test_bursts_use_the_selected_source_without_replacing_vocals(self):
        self.chart = replace_track(self.chart, 7, blocks(compile_song((120, 240, "me")))[7])
        events = [(960 * t, midi_event(1, name)) for t, name in [
            (1, b"[FogOn]"), (2, b"[bonusfx]"), (3, b"[bonusfx_optional]"),
            (10, b"[bonusfx_optional]"), (10, b"[bonusfx]"), (20, b"[bonusfx]]"),
            (25, b"[FogOff]"), (33, b"[bonusfx]")]]
        result = self.play(True, venue=events, mode="stage")
        block = Block(blocks(result)[3])
        block.series(lambda: (block.integer(),))
        lighting(block)
        self.assertEqual(lighting(block), [(t * 1000000, "play_special_effect") for t in (2, 10, 20)])
        self.assertEqual(blocks(result)[7], blocks(self.chart)[7])
        original = self.play(True, stale=True, venue=events, mode="stage")
        for track in ("MV VENUE", "EVENTS", "PART GUITAR"):
            self.assertEqual(self.play(True, venue=events, mode="stage", track=track), original)
        self.assertEqual(self.play(True, venue=events, mode="practice"), original)
        self.chart = replace_track(self.chart, 3, blocks(result)[3])
        self.assertEqual(self.play(True, venue=events, mode="stage"), self.chart)

    def test_hammer_blast_needs_matching_authored_hands_and_generic_loop(self):
        from chart_codec import delta_series
        def drum_view(clip, pitch, length=1_000_000, alternate=False):
            body = delta_series([(0, clip), (length, 200)], lambda k: pack("<Bf", k, 1.0))
            hats = delta_series([(0, 1), (750_000, 0)], lambda v: bytes([v]))
            drums = bytes(32) + body + bytes(4) + hats + bytes(20)
            self.chart = replace_track(song(part()), 6, drums)
            events = []
            for t in range(0, 960, 240):
                events += midi_note(t, 26) + midi_note(t + (120 if alternate else 0), pitch)
            result = self.play(True, venue=events, track="PART DRUMS", mode="drums")
            if result:
                self.assertEqual(result[:37] + result[38:], drums[:37] + drums[38:])
                return result[37]
        self.assertEqual(drum_view(15, 30), 29)
        self.assertEqual(drum_view(16, 42), 30)
        self.assertIsNone(drum_view(111, 30))
        self.assertIsNone(drum_view(16, 30))
        self.assertIsNone(drum_view(15, 30, 500_000))
        self.assertIsNone(drum_view(15, 30, 4_000_000))
        self.assertIsNone(drum_view(15, 30, alternate=True))

    def roll_view(self, events, body, notes=(), midi=True, tempos=(), speeds=False):
        from chart_codec import delta_series
        hits = delta_series(notes, lambda mask: bytes([mask, 0]))
        hat = delta_series([(120_000, 1), (220_000, 0)], lambda b: bytes([b]))
        rest = bytes(4) + hat + bytes(12) + hits + bytes(4)
        motion = delta_series(body, lambda k: pack("<Bf", k, 1.0))
        drums = bytes(32) + motion + rest
        self.chart = replace_track(song(part()), 6, drums)
        result = self.play(midi, venue=events, track="PART DRUMS", mode="drums", tempos=tempos)
        if not result:
            return None
        block = Block(result)
        self.assertEqual(result[:32], drums[:32])
        block.index = 32
        cues = block.series(lambda: (block.byte(), block.integer()))
        self.assertEqual(result[block.index:], rest)
        if speeds:
            from struct import unpack
            return [(t, k, unpack("<f", pack("<I", speed))[0]) for t, k, speed in cues]
        return [(t, k) for t, k, speed in cues]

    def test_cached_crash_choke_stops_without_restriking(self):
        body = [(0, 102), (500_000, 102), (1_000_000, 105), (2_000_000, 200)]
        events = midi_note(0, 36) + midi_note(480, 40) + midi_note(960, 41) + midi_note(960, 27)
        self.assertEqual(self.roll_view(events, body),
                         [(0, 102), (500_000, 200), (1_000_000, 100), (2_000_000, 200)])

    def test_two_crash_identities_use_both_arms(self):
        body = [(0, 102), (500_000, 102), (1_000_000, 102), (2_000_000, 200)]
        events = (midi_note(0, 34) + midi_note(0, 38) + midi_note(480, 34) + midi_note(480, 36)
                  + midi_note(960, 40) + midi_note(960, 39))
        self.assertEqual(self.roll_view(events, body),
                         [(0, 101), (500_000, 102), (1_000_000, 102), (2_000_000, 200)])

    def test_native_fills_follow_ordered_toms(self):
        for pitches, clip in [((26, 46, 51, 50), 112), ((27, 47, 50, 46), 113)]:
            events = [e for i, p in enumerate(pitches) for e in midi_note(120 * i, p)]
            self.assertEqual(self.roll_view(events, [(0, 111), (1_000_000, 200)]),
                             [(0, clip), (1_000_000, 200)])
        self.assertIsNone(self.roll_view([], [(0, 111), (1_000_000, 200)],
                                         [(i * 125_000, k) for i, k in enumerate((2, 4, 16, 16))], midi=False))

    def test_roll_speed_follows_stroke_spacing(self):
        for ticks in (90, 120):
            events = [e for i in range(8) for e in midi_note(i * ticks, 27 - i % 2)]
            cues = self.roll_view(events, [(0, 17), (2_000_000, 200)], speeds=True)
            self.assertEqual(cues[0][:2], (0, 33))
            self.assertAlmostEqual(cues[0][2], 130_500 / (ticks * 1_000_000 / 960), places=4)

    def test_choke_with_snare_cannot_resume_the_crash_loop(self):
        events = (midi_note(0, 38) + midi_note(0, 34) + midi_note(480, 26)
                  + midi_note(480, 40) + midi_note(960, 38))
        cues = self.roll_view(events, [(0, 9), (2_000_000, 200)])
        self.assertIn((500_000, 100), cues)
        self.assertNotIn((500_000, 9), cues)

    def test_paired_snares_separate_short_cymbal_swells(self):
        pitches = [27, 26, 27, 26, 38, 34, 27, 26, 38, 34, 27, 26, 27, 26]
        events = [e for i, p in enumerate(pitches) for e in midi_note(i * 100, p)]
        cues = self.roll_view(events, [(0, 17), (2_000_000, 200)])
        self.assertEqual([clip for t, clip in cues], [33, 39, 33, 39, 33, 200])

    def test_short_fast_roll_needs_its_scaled_blend(self):
        events = [e for t, p in [(0, 27), (71, 26), (142, 36), (284, 26), (426, 37)]
                  for e in midi_note(t, p)]
        cues = self.roll_view(events, [(0, 17), (1_500_000, 200)], speeds=True)
        self.assertEqual(cues[0][:2], (0, 33))
        self.assertGreater(cues[0][2], 1.75)
        self.assertEqual(cues[1][1], 102)
        self.assertGreater(cues[2][0], 200_000 * cues[0][2])

    def test_repeated_pairs_respect_queued_blends(self):
        pitches = [27, 26, 27, 26] + [38, 34, 27, 26, 27, 26] * 4
        events = [e for i, p in enumerate(pitches) for e in midi_note(i * 85, p)]
        cues = self.roll_view(events, [(0, 17), (3_000_000, 200)])
        self.assertEqual(cues[-1], (3_000_000, 200))
        self.assertGreater(sum(clip == 102 for _, clip in cues), 4)
        ready = -200_000
        for t, clip in cues:
            self.assertGreater(t, ready)
            ready = max(ready + 200_000, t)

    def test_snare_roll_precedes_both_crashes_in_old_scan(self):
        events = [e for i in range(7) for e in midi_note(i * 100, 27 - i % 2)]
        events += midi_note(960, 38) + midi_note(1200, 34) + midi_note(1680, 31)
        cues = self.roll_view(events, [(0, 17), (1_750_000, 7), (3_000_000, 200)])
        self.assertEqual(cues, [(0, 33), (1_000_000, 102), (1_250_000, 102),
                                (1_750_000, 7), (3_000_000, 200)])

    def test_tom_fill_moves_across_three_drums_and_returns_to_groove(self):
        events = [e for i in range(12) for e in midi_note(i * 120, (46, 48, 50)[i // 4])]
        events += midi_note(1440, 31)
        cues = self.roll_view(events, [(0, 111), (1_500_000, 11), (4_000_000, 200)])
        self.assertEqual(cues, [(0, 34), (500_000, 35), (1_000_000, 36),
                                (1_500_000, 11), (4_000_000, 200)])

    def test_playable_snare_fallback_ignores_kicks_and_preserves_authored_hands(self):
        notes = [(i * 62_500, 1 if i % 2 else 3) for i in range(8)] + [(500_000, 128)]
        body = [(0, 13), (1_000_000, 200)]
        self.assertEqual(self.roll_view([], body, notes, midi=False), [(0, 33), (500_000, 102), (1_000_000, 200)])
        events = [e for i in range(4) for e in midi_note(i * 120, 31)]
        self.assertIsNone(self.roll_view(events, body, notes))
        for lane in (1, 4, 32, 34, 64, 128):
            self.assertIsNone(self.roll_view([], body, [(i * 125_000, lane) for i in range(6)], midi=False))

    def test_tempo_change_inside_roll_does_not_move_crash(self):
        events = [e for i in range(6) for e in midi_note(i * 120, 26)]
        events += midi_note(720, 38) + midi_note(960, 30)
        tempos = [(480, midi_event(81, (400_000).to_bytes(3, "big")))]
        body = [(0, 17), (900_000, 11), (2_000_000, 200)]
        self.assertEqual(self.roll_view(events, body, tempos=tempos),
                         [(0, 33), (700_000, 102), (900_000, 11), (2_000_000, 200)])

    def test_spaced_crash_pair_after_roll(self):
        events = [e for i in range(4) for e in midi_note(i * 120, 26)]
        events += midi_note(480, 38) + midi_note(1080, 34) + midi_note(1440, 30)
        self.assertEqual(self.roll_view(events, [(0, 17), (1_500_000, 11), (3_000_000, 200)]),
                         [(0, 33), (500_000, 102), (1_125_000, 102), (1_500_000, 11), (3_000_000, 200)])

    def test_fast_crash_pair_needs_room_before_the_next_transition(self):
        body = [(0, 17), (2_000_000, 200)]
        for gap, span in [(104_600, 209_200), (144_928, 736_060)]:
            notes = [(i * 125_000, 2) for i in range(4)]
            notes += [(500_000, 128), (500_000 + gap, 128), (500_000 + span, 32)]
            self.assertEqual(self.roll_view([], body, notes, midi=False),
                             [(0, 33), (500_000, 102), (500_000 + gap, 102),
                              (500_000 + span, 17), (2_000_000, 200)])

    def test_tight_crash_pair_does_not_interrupt_the_next_roll(self):
        body = [(0, 17), (2_000_000, 200)]
        for gap, span in [(88_482, 176_963), (100_000, 200_000)]:
            notes = [(i * 125_000, 2) for i in range(4)]
            notes += [(500_000, 128), (500_000 + gap, 128)]
            notes += [(500_000 + span + i * 100_000, 2) for i in range(4)]
            self.assertEqual(self.roll_view([], body, notes, midi=False),
                             [(0, 33), (500_000, 102), (500_000 + span, 33), (2_000_000, 200)])

    def test_short_groove_between_crash_and_cached_cue_is_omitted(self):
        notes = [(i * 125_000, 2) for i in range(4)] + [(500_000, 128), (590_000, 32)]
        body = [(0, 15), (690_000, 11), (2_000_000, 200)]
        self.assertEqual(self.roll_view([], body, notes, midi=False),
                         [(0, 33), (500_000, 102), (690_000, 11), (2_000_000, 200)])

    def test_short_cached_groove_between_rolls_preserves_the_rolls(self):
        notes = [(i * 110_000, 2) for i in range(4)] + [(500_000, 128)]
        notes += [(680_000 + i * 110_000, 8) for i in range(4)]
        body = [(0, 17), (590_000, 13), (2_000_000, 200)]
        self.assertEqual(self.roll_view([], body, notes, midi=False),
                         [(0, 33), (500_000, 102), (680_000, 35), (2_000_000, 200)])

    def test_cached_groove_at_roll_boundary_does_not_break_fast_transition(self):
        notes = [(i * 35_000, 2) for i in range(4)] + [(115_000, 32)]
        notes += [(195_000 + i * 100_000, 8) for i in range(4)]
        body = [(0, 17), (115_000, 13), (2_000_000, 200)]
        self.assertEqual(self.roll_view([], body, notes, midi=False),
                         [(0, 33), (195_000, 35), (2_000_000, 200)])

    def test_second_crash_does_not_displace_a_close_rest(self):
        notes = [(i * 125_000, 2) for i in range(4)] + [(500_000, 128), (800_000, 128)]
        body = [(0, 17), (860_000, 200), (1_500_000, 11)]
        self.assertEqual(self.roll_view([], body, notes, midi=False),
                         [(0, 33), (500_000, 102), (860_000, 200), (1_500_000, 11)])

    def test_short_lead_in_can_move_a_groove_but_never_a_single_strike(self):
        events = [e for i in range(6) for e in midi_note(60 + i * 120, 26)]
        self.assertEqual(self.roll_view(events, [(0, 13), (2_000_000, 200)]),
                         [(62_500, 33), (2_000_000, 200)])
        self.assertIsNone(self.roll_view(events, [(0, 102), (2_000_000, 200)]))

    def test_short_or_irregular_snare_run_keeps_original(self):
        for ticks in ([0, 120, 240], [0, 120, 190, 300], [0, 480, 960, 1440]):
            events = [e for t in ticks for e in midi_note(t, 26)]
            self.assertIsNone(self.roll_view(events, [(0, 17), (3_000_000, 200)]))

    def test_camera_alternatives_and_legacy_focus(self):
        self.chart = song(part(), part())
        events = [(4800, midi_event(1, b"[coop_g_near]")),
                  (4800, midi_event(1, b"[coop_v_near]")),
                  (5000, midi_event(1, b"[coop_d_near]")),
                  *midi_note(9600, 60), *midi_note(9600, 61)]
        cuts = list(directions(self.play(True, venue=events, mode="stage")))
        timeline = {t: focus for t, focus, _ in cuts}
        self.assertEqual(timeline[5000000], 1)
        self.assertEqual(timeline[10000000], 2)
        self.assertTrue(all(b[0] - a[0] >= 1000000 for a, b in zip(cuts, cuts[1:])))

    def test_authored_looks_with_offset_and_unsafe_calls(self):
        (self.folder / "song.ini").write_text("[song]\ndelay = 125\n")
        names = [b"[lighting (manual_warm)]", b"[lighting (manual_cool)]",
                 b"[lighting (strobe_fast)]", b"[lighting (blackout_fast)]", b"[verse]"]
        events = [(t * 960, midi_event(1, name)) for t, name in zip((4, 8, 9, 10, 16), names)]
        result = self.play(True, venue=events, mode="stage")
        cues = lights(result)
        self.assertIn((8125000, "cool_blend"), cues)
        self.assertIn((16125000, "neutral_Verse"), cues)
        self.assertNotIn((12000000, "neutral_Verse"), cues)
        self.assertTrue(all(b[0] - a[0] >= 400000 and b[1] != a[1] for a, b in zip(cues, cues[1:])))
        self.assertFalse(any("strobe" in label or "blackout" in label for _, label in cues))
