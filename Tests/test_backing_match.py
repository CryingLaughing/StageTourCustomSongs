"""Exercise the playback detector without FMOD or an installed game."""

import io
import json
import math
import os
from pathlib import Path
from shutil import which
import struct
import subprocess
from tempfile import TemporaryDirectory
import unittest
import wave

from dotnet_probe import ROOT, build_probe
from test_sng import package


def recording(samples, rate=9000):
    data = io.BytesIO()
    with wave.open(data, "wb") as stream:
        stream.setparams((2, 2, rate, 0, "NONE", "not compressed"))
        stream.writeframes(b"".join(struct.pack("<hh", int(l), int(r)) for l, r in samples))
    return data.getvalue()


class BackingMatchTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.probe = build_probe(cls, "Tests/BackingMatchProbe.cs", "Runtime/BackingMatch.cs",
                                "Runtime/OpusAudio.cs", *sorted((ROOT / "Runtime/Scanner").glob("*.cs")))
        cls.samples = [(int(9000 * math.sin(i * .13)), int(2000 * math.sin(i * .39)))
                       for i in range(27000)]
        cls.master = recording(cls.samples)
        cls.left = recording((l, 0) for l, r in cls.samples)
        cls.right = recording((0, r) for l, r in cls.samples)

    def setUp(self):
        temp = TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.root = Path(temp.name)
        self.song = self.root / "song.WAV"
        self.bass = self.root / "bass.wav"
        self.drums = self.root / "drums.wav"
        self.song.write_bytes(self.master)
        self.bass.write_bytes(self.left)
        self.drums.write_bytes(self.right)
        plugin = os.environ.get("STAGE_TOUR_PLUGIN")
        self.process = subprocess.Popen(["dotnet", self.probe] + ([plugin] if plugin else []),
                                        stdin=subprocess.PIPE, stdout=subprocess.PIPE, text=True)
        self.addCleanup(self.process.communicate)

    def check(self, expected, cancel=0, **overrides):
        sources = {"BackingTrack": [self.song], "Bass": [self.bass], "Drums": [self.drums]}
        sources.update(overrides)
        request = json.dumps({"Sources": sources, "CancelAt": cancel}, default=str)
        self.process.stdin.write(request + "\n")
        self.process.stdin.flush()
        result = json.loads(self.process.stdout.readline())
        if cancel:
            self.assertIsNone(result)
        else:
            self.assertEqual(result["match"], expected)
            return result["checks"]

    def test_cached_results_and_same_size_edit(self):
        self.check(None, cancel=7)
        cold = self.check(True)
        self.assertLess(self.check(True), cold)
        self.check(None, cancel=1)
        stamp = self.drums.stat().st_mtime + 10
        self.drums.write_bytes(self.left)
        os.utime(self.drums, (stamp, stamp))
        cold = self.check(False)
        self.assertLess(self.check(False), cold)

    def test_bounded_cache_eviction(self):
        stamp = int(self.song.stat().st_mtime)
        os.utime(self.song, (stamp, stamp))
        cold = self.check(True)
        for index in range(1, 129):
            changed = stamp + index * 2
            os.utime(self.song, (changed, changed))
            self.check(True)
        os.utime(self.song, (stamp, stamp))
        self.assertEqual(self.check(True), cold)
        self.assertLess(self.check(True), cold)

    def test_package_entries_and_container_edit(self):
        path = self.root / "fixture.sng"
        files = [(b"song.WAV", self.master), (b"bass.wav", self.left),
                 (b"drums.wav", self.right), (b"keys.wav", self.left)]
        path.write_bytes(package(files))
        self.song, self.bass, self.drums = (path / p.name for p in (self.song, self.bass, self.drums))
        self.check(True)
        self.check(False, Drums=[path / "keys.wav"])
        stamp = path.stat().st_mtime + 10
        files[2] = (b"drums.wav", self.left)
        path.write_bytes(package(files))
        os.utime(path, (stamp, stamp))
        self.check(False)

    def test_only_matching_at_thirds_and_silent_thirds(self):
        thirds = {3, 6}
        self.bass.write_bytes(recording((l if i // 3000 in thirds else 0, 0)
                                        for i, (l, r) in enumerate(self.samples)))
        self.check(False)
        quiet = [(0, 0) if i // 3000 in thirds else pair for i, pair in enumerate(self.samples)]
        self.song.write_bytes(recording(quiet))
        self.bass.write_bytes(recording((l, 0) for l, r in quiet))
        self.drums.write_bytes(recording((0, r) for l, r in quiet))
        self.check(True)

    def test_wrong_quieter_channel_gain_silence_and_layout(self):
        for name, data in {
            "inverted": recording((0, -r) for l, r in self.samples),
            "gain": recording((0, r * 1.12) for l, r in self.samples),
            "silent": recording([(0, 0)] * len(self.samples)),
            "rate": recording(self.samples, 8000),
            "length": recording(self.samples[:-1]),
            "truncated": self.right[:-4],
        }.items():
            with self.subTest(name=name):
                file = self.root / (name + ".wav")
                file.write_bytes(data)
                self.check(False, Drums=[file])
        self.check(False, CountIn=[self.song])
        self.check(False, Drums=[self.drums, self.bass])
        self.check(False, Drums=[self.root / "missing.wav"])

    @unittest.skipUnless(os.environ.get("STAGE_TOUR_PLUGIN") and which("ffmpeg"),
                         "MP3 fixture requires STAGE_TOUR_PLUGIN and ffmpeg")
    def test_gapless_mp3(self):
        self.song = self.root / "song.mp3"
        for path, data in ((self.bass, self.left), (self.drums, self.right), (self.root / "full.wav", self.master)):
            subprocess.run(["ffmpeg", "-loglevel", "error", "-y", "-i", "-", "-ar", "44100", path],
                           input=data, check=True)
        subprocess.run(["ffmpeg", "-loglevel", "error", "-i", self.root / "full.wav",
                        "-b:a", "320k", self.song], check=True)
        self.check(True)
        self.check(False, Drums=[self.bass])
