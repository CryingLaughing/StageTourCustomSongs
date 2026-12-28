"""Test the selection worker and playback priority with unchanged scanner packages."""
from base64 import b64decode, b64encode
import hashlib
import json
from pathlib import Path
from struct import pack, pack_into
import subprocess
from tempfile import TemporaryDirectory
import unittest

from dotnet_probe import build_probe, ROOT
from test_chart_accuracy import Block, midi_track, midi_note
from test_vocal_import import lyric
from test_mouth_cues import compile_song
from test_sng import package

TEXT = """[Song]
{
  Resolution = 480
  Offset = 0.1
}
[SyncTrack]
{
  0 = B 120000
  480 = B 60000
}
[Events]
{
  0 = E "section Intro"
  480 = E "lyric <i>Me</i>"
  480 = E "lyric duplicate"
  720 = E "phrase_end"
  960 = E "lyric [play]"
}
"""


def build_lyrics_probe(cls):
    scanner = sorted((ROOT / "Runtime/Scanner").glob("*.cs"))
    return build_probe(cls, "Tests/TimedLyricsProbe.cs", "Runtime/TimedLyrics.cs",
                       "Runtime/LibraryMetadata.cs", "Runtime/LyricPlayback.cs",
                       "Runtime/VocalMouthCues.cs", "Runtime/VocalIntensityReader.cs",
                       "Runtime/PerformanceCues.cs", "Runtime/PerformanceReader.cs", "Runtime/PerformanceRolls.cs",
                       "Runtime/PerformanceLighting.cs", "Runtime/PerformanceDirections.cs", "Runtime/SourceDirections.cs",
                       "Runtime/PerformanceMood.cs", "Runtime/MoodFit.cs", "Tests/NativeMood.cs", "Runtime/PerformanceHands.cs",
                       "Runtime/PerformanceBand.cs", *scanner, pronunciation=True)


class TimedLyricsTest(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.probe = build_lyrics_probe(cls)

    def setUp(self):
        tmp = TemporaryDirectory()
        self.addCleanup(tmp.cleanup)
        self.root = Path(tmp.name)
        self.folder = self.root / "songs" / "test"
        self.folder.mkdir(parents=True)
        (self.root / "Song Folders.json").write_text(json.dumps([str(self.folder.parent)]))
        (self.folder / "song.ini").write_text("[song]\ndelay = -50\n")
        (self.folder / "notes.chart").write_bytes(TEXT.encode("utf-16"))
        self.song = compile_song()

    def play(self, name="notes.chart", stale=False, changed=False, packed=False, **tags):
        raw = (self.folder / name).read_bytes()
        source = self.folder
        if packed:
            source = self.folder.with_suffix(".sng")
            archive = package([(name.encode(), raw), (b"song.ogg", b"")])
            source.write_bytes(archive)
        entry = dict(id="sample", chart_file=name, chart_md5=hashlib.md5(raw).hexdigest(),
                     hashes={"chart.stsg": hashlib.sha256(self.song).hexdigest()}, **tags)
        if stale:
            entry["chart_md5"] = "0" * 32
        if changed:
            entry["hashes"]["chart.stsg"] = "0" * 64
        index = self.root / "Song Import Cache.json"
        index.write_text(json.dumps({"sources": {str(source): entry}}))
        before = index.read_bytes()
        output = subprocess.check_output(["dotnet", self.probe, self.root], input=b64encode(self.song) + b"\n").strip()
        self.assertEqual(index.read_bytes(), before)
        self.assertEqual((self.folder / name).read_bytes(), raw)
        if packed:
            self.assertEqual(source.read_bytes(), archive)
        if output == b"skipped":
            return []
        data = b64decode(output)
        self.assertEqual(data[:4], b"STlp")
        block = Block(data[8:])
        return block.series(lambda: (block.byte(), block.byte()))

    def test_text_offset_tempo_markup_and_phrase(self):
        events = self.play()
        self.assertEqual(events[0][:2], (550000, 11))
        self.assertEqual(events[-1], (1050000, 255, 0))
        self.assertTrue(all(b[0] > a[0] for a, b in zip(events, events[1:])))

    def test_combined_offset_stays_with_compiled_notes(self):
        (self.folder / "song.ini").write_text("[song]\ndelay = 500\n")
        for packed in (False, True):
            self.assertEqual(self.play(offset_us=50000, packed=packed)[0][0], 550000)
            self.assertEqual(self.play(offset_us=-75000, packed=packed)[0][0], 425000)
        self.assertFalse(self.play(quick_stamp="stale"))
        (self.folder / "notes.mid").write_bytes(pack(">4sIHHH", b"MThd", 6, 1, 2, 480) +
            midi_track("PART KEYS_ANIM_RH", [(0, b"\xff\x51\x03\x07\xa1\x20"), *midi_note(0, 50, 200)]) +
            midi_track("PART VOCALS", [lyric(480, "me"), *midi_note(480, 105, 240)]))
        for packed in (False, True):
            self.assertEqual(self.play("notes.mid", offset_us=-75000, packed=packed)[0][0], 425000)

    def test_legacy_mixed_format_stamp_keeps_selected_text_lyrics(self):
        (self.folder / "notes.mid").write_bytes(b"unselected")
        entries = [[f.name, f.stat().st_size, f.stat().st_mtime_ns // 100 * 100]
                   for f in sorted(self.folder.iterdir())]
        payload = (json.dumps(entries, indent=2) + "\n").encode()
        for marker in (b"", b"midi-first-1"):
            stamp = hashlib.sha256(payload + marker).hexdigest()
            self.assertEqual(self.play(quick_stamp=stamp)[0][0], 550000)
        (self.folder / "song.ini").write_text("[song]\ndelay = 1500\n")
        self.assertFalse(self.play(quick_stamp=hashlib.sha256(payload).hexdigest()))

    def test_selected_midi_only(self):
        def track(name):
            (self.folder / "notes.mid").write_bytes(pack(">4sIHHH", b"MThd", 6, 1, 2, 480) +
                midi_track("TEMPO", ()) + midi_track(name, [lyric(480, "me"), *midi_note(480, 105, 240)]))
        track("PART VOCALS")
        events = self.play("notes.mid")
        self.assertEqual(events[0][0], 450000)
        self.assertEqual(events[-1], (700000, 255, 0))
        track("HARM1")
        self.assertFalse(self.play("notes.mid"))

    def test_missing_or_stale_source(self):
        self.assertFalse(self.play(stale=True))
        self.assertFalse(self.play(changed=True))
        (self.folder / "song.ini").unlink()
        self.assertFalse(self.play())

    def test_authored_priority(self):
        self.song = compile_song((120, 240, "me"))
        self.assertEqual(self.play(), self.play(stale=True))
        self.song = bytearray(compile_song())
        pack_into("<qq", self.song, 40, len(self.song), 4)
        self.song.extend(b"STlp")
        self.assertFalse(self.play())
