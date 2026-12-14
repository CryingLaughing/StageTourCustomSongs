"""Check in-memory playback routing after the scanner chooses audio files."""

import subprocess
import unittest

from dotnet_probe import build_probe


class StemRoutingTest(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.probe = build_probe(cls, "Tests/StemRoutingProbe.cs", "Runtime/StemRouting.cs")

    def route(self, *stems, groove=False):
        output = subprocess.check_output(["dotnet", self.probe, str(groove), *stems], text=True)
        return dict(line.split("=") for line in output.splitlines())

    def test_lone_guitar_is_a_full_mix(self):
        self.assertEqual(self.route("Guitar"), {"BackingTrack": "Guitar"})
        self.assertEqual(self.route("Guitar", "CountIn", groove=True),
                         {"BackingTrack": "Guitar", "CountIn": "CountIn"})

    def test_other_music_keeps_guitar_separate(self):
        for stem in ("BackingTrack", "Bass", "Rhythm", "Keys", "Drums", "Vocals"):
            with self.subTest(stem=stem):
                self.assertEqual(self.route("Guitar", stem), {"Guitar": "Guitar", stem: stem})

    def test_groove_uses_rhythm_only_when_bass_is_absent(self):
        self.assertEqual(self.route("Guitar", "Rhythm", groove=True),
                         {"Guitar": "Guitar", "Bass": "Rhythm"})
        self.assertEqual(self.route("Guitar", "Rhythm", "Bass", groove=True),
                         {"Guitar": "Guitar", "Rhythm": "Rhythm", "Bass": "Bass"})
