"""Standard v1 packages should behave like the equivalent loose charts."""

import json
from pathlib import Path
from struct import pack
import subprocess
from tempfile import TemporaryDirectory
import unittest

from dotnet_probe import ROOT, build_probe
from verify_incremental import create_fixture


def package(files):
    tags = [(b"name", b"Scanner Fixture"), (b"artist", b"Test Artist")]
    metadata = pack("<Q", len(tags)) + b"".join(
        pack("<I", len(value)) + value for pair in tags for value in pair)
    seed = bytes(range(16))
    header = b"SNGPKG" + pack("<I", 1) + seed + pack("<Q", len(metadata)) + metadata
    size = 8 + sum(17 + len(name) for name, _ in files)
    start = len(header) + 16 + size
    index = bytearray(pack("<Q", len(files)))
    data = bytearray()
    for name, content in files:
        index += bytes([len(name)]) + name + pack("<QQ", len(content), start + len(data))
        data.extend(value ^ seed[i % 16] ^ (i % 256) for i, value in enumerate(content))
    return header + pack("<Q", size) + index + pack("<Q", len(data)) + data


def mp3_frame(code=9, pad=0, *, mono=False, version=3):
    """Layer III structural test frame with silent side information."""
    rate = {3: 44100, 2: 22050, 0: 11025}[version]
    bitrate = {9: 128000, 10: 160000}[code] if version == 3 else 80000
    size = (144 if version == 3 else 72) * bitrate // rate + pad
    header = bytes([255, 0xe3 | version << 3, code << 4 | pad << 1, 0xc0 if mono else 0])
    return header + bytes(size - 4)


def indexed_mp3(tag=b"Info", encoder=b"LAME", delay=576, padding=853, *, mono=False, flags=15, frames=10):
    data = bytearray(mp3_frame(mono=mono) * 11)
    index = tag + pack(">II", flags, frames)
    if flags & 2:
        index += pack(">I", len(data))
    index += bytes((100 if flags & 4 else 0) + (4 if flags & 8 else 0))
    index += encoder + bytes(17) + ((delay << 12) | padding).to_bytes(3, "big")
    start = 21 if mono else 36
    data[start:start + len(index)] = index
    return bytes(data)


class SngTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.probe = build_probe(cls, "Tests/SngProbe.cs", *sorted((ROOT / "Runtime/Scanner").glob("*.cs")))

    def setUp(self):
        temp = TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.root = Path(temp.name)
        self.loose = create_fixture(self.root / "loose")
        songs = self.root / "songs"
        songs.mkdir()
        (self.root / "Song Folders.json").write_text(json.dumps([str(songs)]), encoding="utf-8")
        self.path = songs / "test.SNG"
        self.files = [(b"NOTES.chart", (self.loose / "notes.chart").read_bytes()),
                      (b"song.wav", (self.loose / "song.wav").read_bytes()),
                      (b"album.png", b"following bytes")]
        self.path.write_bytes(package(self.files))

    def scan(self, *args):
        output = subprocess.check_output(["dotnet", self.probe, "scan", self.root, *args], encoding="utf-8")
        return json.loads(output.splitlines()[-1])

    def test_streams(self):
        subprocess.run(["dotnet", self.probe, "read", self.path, self.loose / "song.wav"], check=True)

    def check_mp3(self, cases):
        paths, expected = [], []
        for i, (audio, timing) in enumerate(cases):
            loose = self.root / f"{i}.mp3"
            archive = self.root / f"{i}.sng"
            loose.write_bytes(audio)
            archive.write_bytes(package([(b"song.mp3", audio), (b"album.png", b"extra payload")]))
            paths.extend([loose, archive / "song.mp3"])
            expected.extend([timing] * 2)
        output = subprocess.check_output(["dotnet", self.probe, "mp3", *paths], encoding="utf-8")
        self.assertEqual(output.splitlines(), expected)

    def test_mp3_gapless_tags_and_fallback(self):
        def timing(samples):
            return f"{round(11520e6 / 44100)},{round(samples * 1e6 / 44100)}"

        corrected = timing(11520 - 576 - 853)
        self.check_mp3([
            (indexed_mp3(), corrected),
            (indexed_mp3(b"Xing", b"Lavc", mono=True, flags=1), corrected),
            (indexed_mp3(encoder=b"Lavf", flags=3), corrected),
            (indexed_mp3(b"Xing", b"none"), timing(11520)),
            (indexed_mp3(padding=528), timing(12672)),
            (indexed_mp3(delay=4095), timing(12672)),
            (indexed_mp3(delay=0), timing(12672)),
        ])

    def test_mp3_frame_count_vbr_padding_and_metadata(self):
        cbr = mp3_frame() * 409
        padded = (mp3_frame() + mp3_frame(pad=1)) * 220
        vbr = (mp3_frame() + mp3_frame(10)) * 199
        vbri = bytearray(vbr)
        vbri[36:54] = b"VBRI" + bytes(6) + pack(">II", len(vbr), 398)
        id3 = b"ID3" + bytes([4, 0, 0, 0, 0, 0, 4]) + b"data"
        tail = b"TAG" + bytes(125)
        ape = b"APETAGEX" + pack("<II", 2000, 32) + bytes(16)
        self.check_mp3([
            (id3 + cbr + tail, f"{round(len(cbr) * 1e6 / 16000)},{round(409 * 1152e6 / 44100)}"),
            (cbr + ape + tail, f"{round((len(cbr) + 32) * 1e6 / 16000)},{round(409 * 1152e6 / 44100)}"),
            (padded, f"{round(len(padded) * 1e6 / 16000)},{round(440 * 1152e6 / 44100)}"),
            (vbr, f"0,{round(398 * 1152e6 / 44100)}"),
            (vbri, ",".join([str(round(398 * 1152e6 / 44100))] * 2)),
            (mp3_frame(version=2) * 12, f"313200,{round(12 * 576e6 / 22050)}"),
            (mp3_frame(version=0) * 12, f"626400,{round(12 * 576e6 / 11025)}"),
        ])

    def test_mp3_rejects_truncated_or_inconsistent_audio(self):
        frame = mp3_frame()
        self.check_mp3([(audio, "damaged") for audio in (
            b"ID3" + bytes(12), frame, frame + frame[:4], (frame * 200)[:-5],
            frame * 6 + b"bad frame" + frame * 2, frame * 4 + mp3_frame(version=2),
            indexed_mp3()[:-1], indexed_mp3(flags=1)[:-len(frame)],
            indexed_mp3(frames=1), indexed_mp3(frames=9), indexed_mp3(frames=2**32 - 1),
        )])

    def test_mp3_import_uses_validated_frames(self):
        audio = mp3_frame() * 440
        self.path.write_bytes(package([self.files[0], (b"song.mp3", audio)]))
        self.assertEqual(self.scan()["imported"], 1)
        manifest = next((self.root / "CustomSongs").glob("*/manifest.json"))
        songs = json.loads(manifest.read_bytes())["Songs"]
        entry = next(iter(songs.values()))
        self.assertEqual(entry["Song"]["SongLength"], round(440 * 1152000 / 44100))
        self.path.write_bytes(package([self.files[0], (b"song.mp3", audio[:-2])]))
        self.assertEqual(self.scan(self.path)["failed"], 1)

    def test_scoped_file_checks_and_independent_callbacks(self):
        second = self.root / "other.sng"
        second.write_bytes(package([(b"drums.wav", b"drums")]))
        loose = self.root / "folder.sng"
        loose.mkdir()
        song = loose / "song.wav"
        song.write_bytes(b"loose")
        bad = self.root / "bad.sng"
        bad.write_bytes(b"invalid")
        subprocess.run(["dotnet", self.probe, "checks", self.path, second, song, bad], check=True)

    def test_incremental_and_retry(self):
        self.assertEqual(self.scan()["imported"], 1)
        self.assertEqual(self.scan()["unchanged"], 1)
        self.assertEqual(self.scan(self.path)["failed"], 0)
        self.assertEqual(list(self.path.parent.iterdir()), [self.path])
        self.assertFalse(list(self.root.glob("CustomSongs/**/*.wav")))
        self.path.unlink()
        self.assertEqual(self.scan()["removed"], 1)

    def test_bad_packages_isolated(self):
        valid = self.path.read_bytes()
        bad = [valid[:-1], valid[:6] + pack("<I", 2) + valid[10:],
               package(self.files + [(b"../escape", b"x")]),
               package(self.files + [(b"Song.WAV", b"duplicate")]),
               valid[:26] + pack("<Q", 2**63) + valid[34:]]
        for i, content in enumerate(bad):
            (self.path.parent / f"bad{i}.sng").write_bytes(content)
        summary = self.scan()
        self.assertEqual(summary["imported"], 1)
        self.assertEqual(summary["failed"], len(bad))

