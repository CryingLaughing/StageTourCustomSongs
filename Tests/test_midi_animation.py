"""Verify the narrow Rock Band keyboard animation note-off compatibility rule."""

from pathlib import Path
from struct import pack
import sys
from tempfile import TemporaryDirectory
import unittest

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "Tools"))

from midi_import import parse_track, read_midi


def track_data(name, events):
    encoded_name = name.encode("ascii")
    return b"\x00\xff\x03" + bytes([len(encoded_name)]) + encoded_name + events + b"\x00\xff\x2f\x00"


def midi_data(tracks):
    body = b"".join(pack(">4sI", b"MTrk", len(track)) + track for track in tracks)
    return pack(">4sIHHH", b"MThd", 6, 1, len(tracks), 480) + body


class KeyboardAnimationMidiTests(unittest.TestCase):
    def test_both_named_animation_tracks_preserve_note_offs_and_following_events(self):
        events = b"\x00\x90\x3c\x64\x78\x80\x3c\xff\x00\x90\x40\x64\x78\x80\x40\xff"
        for name in ("PART KEYS_ANIM_LH", "PART KEYS_ANIM_RH"):
            with self.subTest(track=name):
                warnings = []
                track = parse_track(track_data(name, events), warnings)
                self.assertEqual(track.keys, [(0, 0, 60, True), (120, 0, 60, False),
                                              (120, 0, 64, True), (240, 0, 64, False)])
                self.assertEqual(warnings, [f"Normalized 2 out-of-range note-off velocities in {name} animation."])

    def test_normalization_does_not_change_the_compiled_playable_chart(self):
        lead = track_data("PART GUITAR", b"\x00\x90\x60\x64\x78\x80\x60\x00")
        events = b"\x00\x90\x3c\x64\x78\x80\x3c\xff"
        with TemporaryDirectory() as workspace:
            original, repaired = Path(workspace) / "original.mid", Path(workspace) / "repaired.mid"
            original.write_bytes(midi_data([lead, track_data("PART KEYS_ANIM_RH", events)]))
            repaired.write_bytes(midi_data([lead, track_data("PART KEYS_ANIM_RH", events[:-1] + b"\x7f")]))
            source = read_midi(original)
            baseline = read_midi(repaired)
            self.assertEqual(source.compile(2_000_000, {}), baseline.compile(2_000_000, {}))
            self.assertTrue(any("PART KEYS_ANIM_RH" in warning for warning in source.warnings))
            self.assertFalse(any("PART KEYS_ANIM_RH" in warning for warning in baseline.warnings))

    def test_other_invalid_channel_bytes_still_fail(self):
        cases = (
            ("playable guitar track", "PART GUITAR", b"\x00\x80\x3c\xff"),
            ("similar track name", "PART KEYS_ANIM_X", b"\x00\x80\x3c\xff"),
            ("note on", "PART KEYS_ANIM_RH", b"\x00\x90\x3c\xff"),
            ("different channel", "PART KEYS_ANIM_LH", b"\x00\x81\x3c\xff"),
            ("different velocity", "PART KEYS_ANIM_RH", b"\x00\x80\x3c\xfe"),
            ("invalid pitch", "PART KEYS_ANIM_RH", b"\x00\x80\x80\xff"),
            ("running status", "PART KEYS_ANIM_RH", b"\x00\x80\x3c\x00\x00\x3c\xff"),
        )
        for case, track, events in cases:
            with self.subTest(case=case), self.assertRaisesRegex(ValueError, "invalid MIDI channel data byte"):
                parse_track(track_data(track, events), [])


if __name__ == "__main__":
    unittest.main()
