"""Check folder persistence, incremental rebuilds, and recovery with an original fixture."""

import argparse
import hashlib
import json
from pathlib import Path
import shutil
from struct import pack
import subprocess
import sys
import tempfile


def scan(exe, game, data, **expected):
    command = [sys.executable, str(exe)] if exe.suffix.casefold() == ".py" else [str(exe)]
    result = subprocess.run(
        [*command, "scan", "--game", str(game), "--data", str(data), "--progress-json"],
        check=False, stdout=subprocess.PIPE, stderr=subprocess.PIPE, text=True, encoding="utf-8",
    )
    events = [json.loads(line) for line in result.stdout.splitlines()]
    final = events[-1]
    assert final.get("event") == "complete", (events, result.stderr)
    assert result.returncode == int(final["failed"] > 0), (result.returncode, final)
    for key, value in expected.items():
        assert final[key] == value, (key, value, final)
    return events


def folders(data, *paths):
    (data / "Song Folders.json").write_text(json.dumps([str(path) for path in paths]), encoding="utf-8")


def digest(path):
    return hashlib.sha256(path.read_bytes()).hexdigest()


def simple_midi():
    events = bytes.fromhex("00 ff 03 0b") + b"PART GUITAR"
    events += bytes.fromhex("00 90 60 64 78 80 60 00 00 ff 2f 00")
    return b"MThd" + pack(">IHHH", 6, 0, 1, 480) + b"MTrk" + pack(">I", len(events)) + events


def check_chart_compatibility(scanner, game, data, fixture, library):
    source = library / "Compatibility"
    shutil.copytree(fixture, source)
    folders(data, library)
    metadata, chart, midi = (source / name for name in ("song.ini", "notes.chart", "notes.mid"))
    metadata.write_text("// Legacy converter header\n" + metadata.read_text(encoding="utf-8") + "\ndelay =\n",
                        encoding="utf-8")
    primary = chart.read_text(encoding="utf-8") + "\n[HardSingle]\n{\n  960 = S 2 480\n}\n"
    chart.write_text(primary, encoding="utf-8")
    midi.write_bytes(b"Invalid MIDI")
    crowd = source / "crowd.ogg"
    crowd.write_bytes(b"Invalid optional audio")

    initial = scan(scanner, game, data, imported=1, unchanged=0, failed=0, removed=1)
    warning = next(event.get("warning", "") for event in initial if event.get("status") == "imported")
    assert "empty Hard Lead chart" in warning and "unreadable optional crowd" in warning
    assert "Using notes.mid" not in warning
    package = data / "CustomSongs/custom_first_light"
    packed_chart = package / "chart.stsg"
    primary_hash = digest(packed_chart)
    assert set(json.loads((package / "audio.sources.json").read_text(encoding="utf-8"))) == {"song"}
    original_audio = digest(source / "song.wav")

    midi.write_bytes(simple_midi() + b"garbage")
    chart.write_text("broken chart", encoding="utf-8")
    fallback = scan(scanner, game, data, imported=1, unchanged=0, failed=0)
    warning = next(event.get("warning", "") for event in fallback if event.get("status") == "imported")
    assert "Using notes.mid" in warning and "non-track bytes after all declared MIDI tracks" in warning
    fallback_hash = digest(packed_chart)
    assert fallback_hash != primary_hash

    chart.write_text(primary.replace("4320 = N 1 0", "999999 = N 1 0"), encoding="utf-8")
    rechecked = scan(scanner, game, data, imported=0, unchanged=1, failed=0)
    assert any("Using notes.mid" in event.get("warning", "") for event in rechecked)
    assert digest(packed_chart) == fallback_hash

    midi.write_bytes(simple_midi() + b"MTrk\0\0")
    rejected = scan(scanner, game, data, imported=0, unchanged=0, failed=1)
    assert any("notes.mid also failed" in event.get("error", "") and "truncated MIDI" in event["error"]
               for event in rejected)
    assert digest(packed_chart) == fallback_hash

    chart.write_text(primary, encoding="utf-8")
    recovered = scan(scanner, game, data, imported=1, unchanged=0, failed=0)
    assert all("Using notes.mid" not in event.get("warning", "") for event in recovered)
    assert digest(packed_chart) == primary_hash and digest(source / "song.wav") == original_audio


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("scanner", type=Path)
    parser.add_argument("game", type=Path)
    parser.add_argument("scratch", type=Path)
    args = parser.parse_args()
    fixture = Path(__file__).resolve().parents[1] / "Examples" / "First Light"
    args.scratch.mkdir(parents=True, exist_ok=True)
    with tempfile.TemporaryDirectory(dir=args.scratch.resolve()) as directory:
        work = Path(directory)
        left, right, data = work / "Library A", work / "Library B", work / "Index"
        first, second = left / "Song One", right / "Song Two"
        data.mkdir()
        shutil.copytree(fixture, first)
        folders(data, left, right)
        wave = first / "song.wav"
        original = digest(wave)

        initial = scan(args.scanner, args.game, data, imported=1, unchanged=0, failed=1)
        assert any(event.get("error") and str(right) in event["error"] for event in initial)
        first_chart = data / "CustomSongs/custom_first_light/chart.stsg"
        first_stamp = first_chart.stat().st_mtime_ns
        right.mkdir()
        scan(args.scanner, args.game, data, imported=0, unchanged=1, failed=0)
        assert first_chart.stat().st_mtime_ns == first_stamp

        shutil.copytree(fixture, second)
        metadata = second / "song.ini"
        metadata.write_text(metadata.read_text().replace("custom_first_light", "custom_second_light")
                            .replace("name = First Light", "name = Second Light"), encoding="utf-8")
        scan(args.scanner, args.game, data, imported=1, unchanged=1, failed=0)

        metadata = first / "song.ini"
        prior = metadata.read_text()
        metadata.write_text(prior.replace("name = First Light", "name = First Light Reprise"), encoding="utf-8")
        scan(args.scanner, args.game, data, imported=1, unchanged=1, failed=0)
        manifest = first_chart.with_name("manifest.json")
        assert json.loads(manifest.read_text())["Songs"]["custom_first_light"]["Song"]["Name"] == "First Light Reprise"
        manifest_hash = digest(manifest)
        metadata.write_text("broken metadata\n", encoding="utf-8")
        scan(args.scanner, args.game, data, imported=0, unchanged=1, failed=1)
        assert digest(manifest) == manifest_hash

        folders(data, right)
        scan(args.scanner, args.game, data, imported=0, unchanged=1, failed=0, removed=1)
        assert not first_chart.exists() and digest(wave) == original
        assert (second / "song.wav").is_file()
        check_chart_compatibility(args.scanner, args.game, data, fixture, work / "Compatibility Library")
    print("PASS: incremental cache, original audio, chart recovery, and malformed MIDI boundaries")


if __name__ == "__main__":
    main()
