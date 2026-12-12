"""Check folder persistence, incremental rebuilds, and recovery with a test fixture."""

import argparse
import configparser
import hashlib
import json
import os
from pathlib import Path
import shutil
from struct import pack, unpack_from
import subprocess
import sys
import tempfile
import wave


def create_fixture(folder):
    folder.mkdir()
    (folder / "song.ini").write_text(
        "[song]\nid = custom_scan_fixture\nname = Scanner Fixture\nartist = Test Artist\n",
        encoding="utf-8",
    )
    (folder / "notes.chart").write_text("""[Song]
{
  Resolution = 480
  MusicStream = "song.wav"
}
[SyncTrack]
{
  0 = B 120000
}
[Events]
{
  0 = E "section Opening"
}
[ExpertSingle]
{
  960 = N 0 0
  3120 = N 7 0
  4320 = N 1 0
  6720 = N 2 0
}
""", encoding="utf-8")
    rate = 8000
    with wave.open(str(folder / "song.wav"), "wb") as audio:
        audio.setnchannels(1)
        audio.setsampwidth(2)
        audio.setframerate(rate)
        audio.writeframes(bytes(8 * rate * 2))
    return folder


def fixture_metadata(path):
    metadata = configparser.ConfigParser(interpolation=None)
    with path.open(encoding="utf-8") as stream:
        metadata.read_file(stream)
    return metadata


def update_fixture_metadata(path, **values):
    metadata = fixture_metadata(path)
    metadata["song"].update(values)
    with path.open("w", encoding="utf-8") as stream:
        metadata.write(stream)


def scan(exe, game, data, *, retry=None, backing=None, cancel_file=None, **expected):
    command = [sys.executable, str(exe)] if exe.suffix.casefold() == ".py" else [str(exe)]
    action = ["scan"] if retry is None else ["retry", str(retry)]
    if backing is not None:
        action.extend(("--backing", backing))
    if cancel_file is not None:
        action.extend(("--cancel-file", str(cancel_file)))
    result = subprocess.run(
        [*command, *action, "--game", str(game), "--data", str(data), "--progress-json"],
        check=False, stdout=subprocess.PIPE, stderr=subprocess.PIPE, text=True, encoding="utf-8",
    )
    events = [json.loads(line) for line in result.stdout.splitlines()]
    final = events[-1]
    assert final.get("event") == "complete", (events, result.stderr)
    expected_exit = 2 if final["cancelled"] else int(final["failed"] > 0)
    assert result.returncode == expected_exit, (result.returncode, final)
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


def check_chart_compatibility(scanner, game, data, fixture, fixture_id, library):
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
    package = data / "CustomSongs" / fixture_id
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


def alternate_backing(path):
    frames = 12 * 8000
    rate = bytes.fromhex("400b fa00000000000000")
    common = b"COMM" + pack(">Ihih", 18, 1, frames, 16) + rate
    sound = b"SSND" + pack(">III", 8 + frames * 2, 0, 0) + bytes(frames * 2)
    contents = b"AIFF" + common + sound
    path.write_bytes(b"FORM" + pack(">I", len(contents)) + contents)


def check_focused_retry(scanner, game, fixture, fixture_id, workspace):
    source, other = workspace / "One/Song", workspace / "Two/Song"
    data = workspace / "Retry Index"
    data.mkdir()
    shutil.copytree(fixture, source)
    shutil.copytree(fixture, other)
    other_metadata = other / "song.ini"
    update_fixture_metadata(other_metadata, id="custom_retry_control")
    folders(data, source.parent, other.parent)
    scan(scanner, game, data, imported=2, unchanged=0, failed=0)

    packed = data / "CustomSongs" / fixture_id
    control = data / "CustomSongs/custom_retry_control/manifest.json"
    control_hash = digest(control)
    original_audio = digest(source / "song.wav")
    chart = source / "notes.chart"
    original = chart.read_text(encoding="utf-8").replace('  MusicStream = "song.wav"\n', "")
    premature_end = original.replace('[Events]\n{\n', '[Events]\n{\n  960 = E "[end]"\n')
    chart.write_text(premature_end, encoding="utf-8")
    alternate = source / "song.aif"
    alternate_backing(alternate)
    alternate_hash = digest(alternate)

    ambiguous = scan(scanner, game, data, imported=0, unchanged=1, failed=1)
    issue = next(event for event in ambiguous if event.get("status") == "failed")
    assert issue["retryable"] and issue["issueCode"] == "ambiguous_backing"
    assert issue["backingChoices"] == ["song.aif", "song.wav"] and issue["cachedId"] == fixture_id

    folders(data, source.parent)
    selected = scan(scanner, game, data, retry=source, backing="song.aif", imported=1, removed=0, failed=0)
    event = next(item for item in selected if item.get("status") == "imported")
    assert "premature chart end marker" in event["warning"] and event["total"] == 1
    assert digest(control) == control_hash
    choices = data / "Song Stem Choices.json"
    key = os.path.normcase(str(source.resolve()))
    remembered = {key: "song.aif"}
    assert json.loads(choices.read_text(encoding="utf-8")) == remembered
    sound_map = packed / "audio.sources.json"
    assert Path(json.loads(sound_map.read_text(encoding="utf-8"))["song"]) == alternate
    assert digest(alternate) == alternate_hash and digest(source / "song.wav") == original_audio

    folders(data, other.parent)
    scan(scanner, game, data, retry=source, imported=0, unchanged=1, removed=0, failed=0)
    assert json.loads((data / "Song Folders.json").read_text(encoding="utf-8")) == [str(other.parent)]
    assert digest(control) == control_hash

    folders(data, source.parent, other.parent)
    scan(scanner, game, data, imported=0, unchanged=2, failed=0)
    corrupt = source / "song.ogg"
    corrupt.write_bytes(b"Invalid Ogg backing")
    failure = scan(scanner, game, data, retry=source, backing="song.ogg", imported=0, removed=0, failed=1)
    issue = next(event for event in failure if event.get("status") == "failed")
    assert issue["issueCode"] == "backing_retry_failed" and issue["backingChoices"] == ["song.aif", "song.ogg", "song.wav"]
    assert "Cannot read original song audio" in issue["error"] and issue["cachedId"] == fixture_id
    assert json.loads(choices.read_text(encoding="utf-8")) == remembered
    assert Path(json.loads(sound_map.read_text(encoding="utf-8"))["song"]) == alternate
    corrupt.unlink()

    cancel = workspace / "Cancel Retry"
    cancel.touch()
    scan(scanner, game, data, retry=source, backing="song.wav", cancel_file=cancel,
         imported=0, unchanged=0, failed=0, cancelled=True)
    assert json.loads(choices.read_text(encoding="utf-8")) == remembered

    # A crash after package installation but before saving the choice is replayable.
    saved = json.loads((data / "Song Import Cache.json").read_text(encoding="utf-8"))["sources"][key]
    choices.write_text(json.dumps({key: "song.wav"}), encoding="utf-8")
    journal = data / "Song Import Journal.jsonl"
    uncommitted = {**saved, "hashes": {**saved["hashes"], "chart.stsg": "0" * 64}}
    intents = ({"key": key, "record": saved, "backing": "song.aif"},
               {"key": key, "record": uncommitted, "backing": "song.wav"})
    journal.write_text("".join(json.dumps(entry) + "\n" for entry in intents), encoding="utf-8")
    scan(scanner, game, data, retry=source, imported=0, unchanged=1, failed=0)
    assert json.loads(choices.read_text(encoding="utf-8")) == remembered and not journal.exists()

    invalid = scan(scanner, game, data, retry=source, backing="../song.wav", imported=0, removed=0, failed=1)
    assert any("audio filename" in item.get("error", "") for item in invalid)
    assert json.loads(choices.read_text(encoding="utf-8")) == remembered

    alternate.unlink()
    missing = scan(scanner, game, data, retry=source, imported=0, removed=0, failed=1)
    issue = next(event for event in missing if event.get("status") == "failed")
    assert issue["issueCode"] == "unavailable_backing_choice" and issue["backingChoices"] == ["song.wav"]
    assert issue["cachedId"] == fixture_id
    scan(scanner, game, data, retry=source, backing="song.wav", imported=1, removed=0, failed=0)

    original_end = original.replace('[Events]\n{\n', '[Events]\n{\n  6900 = E "[end]"\n')
    chart.write_text(original_end, encoding="utf-8")
    valid = scan(scanner, game, data, retry=source, imported=1, removed=0, failed=0)
    assert all("premature chart end marker" not in item.get("warning", "") for item in valid)
    packed_chart = packed / "chart.stsg"
    chart_data = packed_chart.read_bytes()
    chart_offset = unpack_from("<q", chart_data, 24)[0]
    assert unpack_from("<q", chart_data, chart_offset + 12)[0] == 7_187_500
    packed_hash = digest(packed_chart)

    chart.write_text(premature_end.replace("4320 = N 1 0", "999999 = N 1 0"), encoding="utf-8")
    outside = scan(scanner, game, data, retry=source, imported=0, removed=0, failed=1)
    assert any("falls outside the song" in item.get("error", "") for item in outside)
    assert digest(packed_chart) == packed_hash and digest(control) == control_hash


def check_open_note_upgrade(scanner, game, fixture, fixture_id, workspace):
    data = workspace / "Open Note Index"
    source = workspace / "Open Note Library" / "Song"
    data.mkdir()
    shutil.copytree(fixture, source)
    folders(data, source.parent)
    chart = source / "notes.chart"
    original = chart.read_text(encoding="utf-8")
    open_row = "  3120 = N 7 0\n"
    assert open_row in original
    chart.write_text(original.replace(open_row, ""), encoding="utf-8")
    scan(scanner, game, data, imported=1, failed=0, skippedOpenNotes=0)
    package = data / "CustomSongs" / fixture_id
    old_files = {path.name: path.read_bytes() for path in package.iterdir()}

    chart.write_text(original, encoding="utf-8")
    scan(scanner, game, data, imported=1, failed=0, skippedOpenNotes=0)
    current_chart = digest(package / "chart.stsg")
    assert current_chart != hashlib.sha256(old_files["chart.stsg"]).hexdigest()

    # Recreate a reader-1 index of the same source with the open note omitted.
    cache_path = data / "Song Import Cache.json"
    cache = json.loads(cache_path.read_text(encoding="utf-8"))
    record, = cache["sources"].values()
    for name, bytes_ in old_files.items():
        (package / name).write_bytes(bytes_)
    record.update(chart_reader_version=1, skipped_open_notes=1,
                  hashes={name: hashlib.sha256(content).hexdigest() for name, content in old_files.items()},
                  sizes={name: len(content) for name, content in old_files.items()})
    cache_path.write_text(json.dumps(cache), encoding="utf-8")

    original_audio = digest(source / "song.wav")
    scan(scanner, game, data, imported=1, unchanged=0, failed=0, skippedOpenNotes=0)
    assert digest(package / "chart.stsg") == current_chart
    assert digest(source / "song.wav") == original_audio
    scan(scanner, game, data, imported=0, unchanged=1, failed=0, skippedOpenNotes=0)
    chart.write_text("""[Song]
{
  Resolution = 1000000
}
[SyncTrack]
{
  0 = B 120000
}
[ExpertSingle]
{
  0 = N 0 0
  1 = N 7 0
  20 = N 1 0
}
""", encoding="utf-8")
    scan(scanner, game, data, imported=1, unchanged=0, failed=0, skippedOpenNotes=1)
    chart.write_text("""[Song]
{
  Resolution = 192
}
[SyncTrack]
{
  0 = B 120000
}
[Events]
{
  480 = E "end"
}
[ExpertDoubleBass]
{
  96 = N 1 0
}
[ExpertDoubleRhythm]
{
  96 = N 0 0
  600 = N 7 0
}
""", encoding="utf-8")
    scan(scanner, game, data, imported=1, unchanged=0, failed=0, skippedOpenNotes=0)
    chart_data = (package / "chart.stsg").read_bytes()
    chart_offset = unpack_from("<q", chart_data, 24)[0]
    assert unpack_from("<q", chart_data, chart_offset + 12)[0] == 1_250_000


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("scanner", type=Path)
    parser.add_argument("game", type=Path)
    parser.add_argument("scratch", type=Path)
    parser.add_argument("--fixture", type=Path, help="Use an existing compatible test song instead of generating one")
    args = parser.parse_args()
    args.scratch.mkdir(parents=True, exist_ok=True)
    with tempfile.TemporaryDirectory(dir=args.scratch.resolve()) as directory:
        work = Path(directory)
        fixture = args.fixture if args.fixture is not None else create_fixture(work / "Fixture")
        identity = fixture_metadata(fixture / "song.ini")["song"]
        fixture_id, fixture_name = identity["id"], identity["name"]
        left, right, data = work / "Library A", work / "Library B", work / "Index"
        first, second = left / "Song One", right / "Song Two"
        data.mkdir()
        shutil.copytree(fixture, first)
        folders(data, left, right)
        audio = first / "song.wav"
        original = digest(audio)

        initial = scan(args.scanner, args.game, data, imported=1, unchanged=0, failed=1)
        assert any(event.get("error") and str(right) in event["error"] for event in initial)
        first_chart = data / "CustomSongs" / fixture_id / "chart.stsg"
        first_stamp = first_chart.stat().st_mtime_ns
        right.mkdir()
        scan(args.scanner, args.game, data, imported=0, unchanged=1, failed=0)
        assert first_chart.stat().st_mtime_ns == first_stamp

        shutil.copytree(fixture, second)
        update_fixture_metadata(second / "song.ini", id="custom_scan_control", name="Second Scanner Fixture")
        scan(args.scanner, args.game, data, imported=1, unchanged=1, failed=0)

        metadata = first / "song.ini"
        revised_name = f"{fixture_name} Reprise"
        update_fixture_metadata(metadata, name=revised_name)
        scan(args.scanner, args.game, data, imported=1, unchanged=1, failed=0)
        manifest = first_chart.with_name("manifest.json")
        assert json.loads(manifest.read_text())["Songs"][fixture_id]["Song"]["Name"] == revised_name
        manifest_hash = digest(manifest)
        metadata.write_text("broken metadata\n", encoding="utf-8")
        scan(args.scanner, args.game, data, imported=0, unchanged=1, failed=1)
        assert digest(manifest) == manifest_hash

        folders(data, right)
        scan(args.scanner, args.game, data, imported=0, unchanged=1, failed=0, removed=1)
        assert not first_chart.exists() and digest(audio) == original
        assert (second / "song.wav").is_file()
        check_chart_compatibility(args.scanner, args.game, data, fixture, fixture_id, work / "Compatibility Library")
        check_focused_retry(args.scanner, args.game, fixture, fixture_id, work)
        check_open_note_upgrade(args.scanner, args.game, fixture, fixture_id, work)
    print("PASS: incremental cache, chart recovery, focused retry, backing choices, end markers, and open-note upgrade")


if __name__ == "__main__":
    main()
