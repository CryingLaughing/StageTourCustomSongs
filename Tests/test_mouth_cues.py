"""Compile synthetic MIDI, run the C# playback generator and decode its mouth events."""

from base64 import b64decode, b64encode
from pathlib import Path
from shutil import copyfile, which
from struct import pack_into, unpack_from
import subprocess
from tempfile import TemporaryDirectory
import unittest

from test_chart_accuracy import Block, blocks, midi_note, midi_source, midi_track
from test_vocal_import import lyric


ROOT = Path(__file__).resolve().parents[1]
REST = 255


def compile_song(*notes, phrases=((0, 1920),)):
    tracks = [midi_track("TEMPO", ()), midi_track("PART GUITAR", midi_note(120, 96))]
    if notes:
        events = []
        for start, length in phrases:
            events.extend(midi_note(start, 105, length))
        for start, length, text in notes:
            events.extend(midi_note(start, 60, length))
            if text is not None:
                events.append(lyric(start, text))
        tracks.append(midi_track("PART VOCALS", events))
    return midi_source({}, *tracks).compile(2_000_000, {})[0]


@unittest.skipUnless(which("dotnet"), "Mouth cue tests require a .NET SDK with C# 11")
class MouthCueTest(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        temp = TemporaryDirectory()
        cls.addClassCleanup(temp.cleanup)
        directory = Path(temp.name)
        version = subprocess.run(["dotnet", "--version"], cwd=directory, capture_output=True, text=True)
        major = version.stdout.partition(".")[0].strip()
        if version.returncode or not major.isdigit() or int(major) < 7:
            raise unittest.SkipTest("Mouth cue tests require a .NET SDK with C# 11")
        # Target the installed SDK without downloading a targeting pack or game files.
        target = f"net{major}.0"
        for source in ("Tests/MouthCueProbe.cs", "Runtime/VocalMouthCues.cs",
                       "dict/LipDictionary.cs", "dict/Pronunciation.bin"):
            copyfile(ROOT / source, directory / Path(source).name)
        (directory / "Probe.csproj").write_text(f"""<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>{target}</TargetFramework>
    <LangVersion>11</LangVersion>
    <NuGetAudit>false</NuGetAudit>
  </PropertyGroup>
  <ItemGroup>
    <EmbeddedResource Include="Pronunciation.bin" LogicalName="StageTourCustomSongs.Pronunciation" />
  </ItemGroup>
</Project>""", encoding="utf-8")
        subprocess.run(["dotnet", "build", "--nologo", "--verbosity", "quiet"], cwd=directory, check=True)
        cls.probe = directory / "bin" / "Debug" / target / "Probe.dll"

    def generate(self, *songs, max_bytes=16_000_000):
        # Use a shared process for song changes and repeats.
        data = b"".join(b64encode(song) + b"\n" for song in songs)
        lines = subprocess.check_output(["dotnet", self.probe, str(max_bytes)], input=data).splitlines()
        self.assertEqual(len(lines), len(songs))
        return lines

    def cues(self, song):
        line, = self.generate(song)
        self.assertNotIn(line, (b"skipped", b"rejected"))
        raw = b64decode(line, validate=True)
        self.assertEqual(unpack_from("<4sI", raw), (b"STlp", 26071401))
        block = Block(raw[8:])
        events = block.series(lambda: (block.byte(), block.byte()))
        self.assertEqual(block.index, len(block.data))
        self.assertEqual(events[-1][1:], (REST, 0))
        last = -1
        for time, pose, weight in events:
            self.assertGreater(time, last)
            self.assertTrue(pose == REST or 0 <= pose <= 15)
            self.assertEqual(weight, 0 if pose == REST else 255)
            last = time
        return [(time, pose) for time, pose, _ in events]

    def test_held_vowel_across_slide_and_spoken_unknown_word(self):
        song = compile_song((120, 240, "ME!"), (480, 120, "+"), (600, 120, "+"), (960, 240, "ézxq#"))
        self.assertEqual(self.cues(song), [
            (125_000, 11), (183_000, 5), (750_000, REST), (1_000_000, 13), (1_250_000, REST)])

    def test_slide_on_unlabelled_note_cannot_extend_an_earlier_word(self):
        song = compile_song((120, 240, "me"), (960, 120, None), (1200, 120, "+"))
        self.assertEqual(self.cues(song)[-1], (375_000, REST))

    def test_rapid_syllables_share_a_pose_but_rest_at_a_breath_or_phrase_break(self):
        notes = ((120, 60, "me"), (192, 60, "me"), (300, 60, "me"))
        self.assertEqual(self.cues(compile_song(*notes)), [
            (125_000, 5), (262_500, REST), (312_500, 5), (375_000, REST)])
        split = compile_song(*notes[:2], phrases=((0, 180), (192, 200)))
        self.assertEqual(self.cues(split), [
            (125_000, 5), (187_500, REST), (200_000, 5), (262_500, REST)])

    def test_split_lyrics_use_word_pronunciation_and_long_vowel_glide(self):
        for join in ("-", "="):
            with self.subTest(join=join):
                song = compile_song((0, 480, "ba" + join), (480, 240, "by"))
                self.assertEqual(self.cues(song), [
                    (0, 11), (58_000, 1), (434_999, 5), (500_000, 11), (558_000, 5), (750_000, REST)])

    def test_song_changes_skip_instrumentals_unusable_text_and_authored_cues(self):
        song = compile_song((120, 240, "me"))
        authored = bytearray(song)
        pack_into("<qq", authored, 40, len(song), 1)
        authored.append(0)
        first, *others, replay = self.generate(song, compile_song(), compile_song((120, 240, "...")),
                                               authored, song)
        self.assertEqual(others, [b"skipped"] * 3)
        cues = b64decode(first, validate=True)
        self.assertTrue(cues.startswith(b"STlp"))
        self.assertEqual(replay, first)
        total = len(song) + len(cues)
        self.assertEqual(self.generate(song, max_bytes=total - 1), [b"skipped"])
        self.assertEqual(self.generate(song, max_bytes=total), [first])

    def test_malformed_track_falls_back_without_partial_output(self):
        song = compile_song((120, 240, "me"))
        invalid_text = bytearray(song)
        vocals = blocks(song)[7]
        vocal_start = song.index(vocals)
        invalid_text[song.index(b"me", vocal_start)] = 0xff
        invalid_count = bytearray(song)
        pack_into("<I", invalid_count, vocal_start, 0xffffffff)
        invalid_time = bytearray(song)
        chart_start, = unpack_from("<q", song, 24)
        pack_into("<q", invalid_time, chart_start + 12, 1)
        truncated = bytearray(song)
        pack_into("<I", truncated, vocal_start - 4, len(vocals) - 1)
        self.assertEqual(self.generate(invalid_text, invalid_count, invalid_time, truncated), [b"rejected"] * 4)


if __name__ == "__main__":
    unittest.main()
