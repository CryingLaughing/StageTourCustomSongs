"""Check folder persistence, incremental rebuilds, and recovery with an original fixture."""

import argparse
import hashlib
import json
from pathlib import Path
import shutil
import subprocess
import tempfile


def scan(exe, game, data, **expected):
    result = subprocess.run(
        [str(exe), "scan", "--game", str(game), "--data", str(data), "--progress-json"],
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
    print("PASS: two roots, unavailable root, warm cache, new song, edited metadata, failed update retention, configured removal, original audio preserved")


if __name__ == "__main__":
    main()
