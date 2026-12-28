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
from unittest.mock import Mock, patch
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


def scan(exe, game, data, *, retry=None, backing=None, cancel_file=None, clean_stderr=False, **expected):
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
    if clean_stderr:
        assert not result.stderr.strip(), result.stderr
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
    assert "Using notes.chart after notes.mid failed" in warning
    if scanner.suffix.casefold() != ".py":
        fallback = next(event for event in initial if event.get("status") == "imported")
        assert fallback["bothCharts"] and fallback["chartFile"] == "notes.chart"
    package = data / "CustomSongs" / fixture_id
    packed_chart = package / "chart.stsg"
    primary_hash = digest(packed_chart)
    assert set(json.loads((package / "audio.sources.json").read_text(encoding="utf-8"))) == {"song"}
    original_audio = digest(source / "song.wav")

    # Both charts work and have different notes. Select the whole MIDI, keeping the song ID.
    midi.write_bytes(simple_midi() + b"garbage")
    preferred = scan(scanner, game, data, imported=1, unchanged=0, failed=0)
    warning = next(event.get("warning", "") for event in preferred if event.get("status") == "imported")
    assert "non-track bytes after all declared MIDI tracks" in warning
    assert "empty Hard Lead chart" not in warning and "Using notes.chart" not in warning
    if scanner.suffix.casefold() != ".py":
        chosen = next(event for event in preferred if event.get("status") == "imported")
        assert chosen["bothCharts"] and chosen["chartFile"] == "notes.mid"
    midi_hash = digest(packed_chart)
    assert midi_hash != primary_hash

    # Neither an unreadable text chart nor removing it should affect a playable MIDI.
    chart.write_text("broken chart", encoding="utf-8")
    scan(scanner, game, data, imported=0, unchanged=1, failed=0)
    chart.unlink()
    cached = scan(scanner, game, data, imported=0, unchanged=1, failed=0)
    if scanner.suffix.casefold() != ".py":
        kept = next(event for event in cached if event.get("status") == "unchanged")
        assert not kept.get("bothCharts") and kept["chartFile"] == "notes.mid"
    assert digest(packed_chart) == midi_hash

    # A valid MIDI container with no playable instrument fails at compilation.
    chart.write_text(primary, encoding="utf-8")
    midi.write_bytes(simple_midi().replace(b"PART GUITAR", b"PART UNUSED"))
    fallback = scan(scanner, game, data, imported=1, unchanged=0, failed=0)
    assert any("Using notes.chart after notes.mid failed" in event.get("warning", "") for event in fallback)
    assert digest(packed_chart) == primary_hash

    midi.write_bytes(simple_midi() + b"MTrk\0\0")
    chart.write_text("broken chart", encoding="utf-8")
    rejected = scan(scanner, game, data, imported=0, unchanged=0, failed=1)
    assert any("notes.chart also failed" in event.get("error", "") and "truncated MIDI" in event["error"]
               for event in rejected)
    assert digest(packed_chart) == primary_hash

    chart.write_text(primary, encoding="utf-8")
    midi.write_bytes(simple_midi())
    recovered = scan(scanner, game, data, imported=1, unchanged=0, failed=0)
    assert all("Using notes.chart" not in event.get("warning", "") for event in recovered)
    assert digest(packed_chart) == midi_hash and digest(source / "song.wav") == original_audio


def alternate_backing(path):
    frames = 8 * 8000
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

    for _ in range(2):
        automatic = scan(scanner, game, data, imported=0, unchanged=2, failed=0)
        issue = next(event for event in automatic if event.get("id") == fixture_id)
        assert issue["retryable"] and "Using song.wav" in issue["warning"]
        assert issue["backingChoices"] == ["song.wav", "song.aif"]
        assert not (data / "Song Stem Choices.json").exists()

    folders(data, source.parent)
    selected = scan(scanner, game, data, retry=source, backing="song.aif", imported=1, removed=0, failed=0)
    event = next(item for item in selected if item.get("status") == "imported")
    assert "premature chart end marker" in event["warning"] and event["total"] == 1
    assert "Using song.aif" in event["warning"] and event["backingChoices"] == ["song.aif", "song.wav"]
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
    assert issue["issueCode"] == "backing_retry_failed" and issue["backingChoices"] == ["song.wav", "song.aif", "song.ogg"]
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

    original_end = original.replace('[Events]\n{\n', '[Events]\n{\n  7440 = E "[end]"\n')
    chart.write_text(original_end, encoding="utf-8")
    valid = scan(scanner, game, data, retry=source, imported=1, removed=0, failed=0)
    assert all("premature chart end marker" not in item.get("warning", "") for item in valid)
    packed_chart = packed / "chart.stsg"
    chart_data = packed_chart.read_bytes()
    chart_offset = unpack_from("<q", chart_data, 24)[0]
    assert unpack_from("<q", chart_data, chart_offset + 12)[0] == 7_750_000
    manifest = json.loads((packed / "manifest.json").read_bytes())
    assert manifest["GameplayEndMs"] == 7750
    assert manifest["Songs"][fixture_id]["Song"]["SongLength"] == 8000
    packed_hash = digest(packed_chart)

    chart.write_text(premature_end.replace("4320 = N 1 0", "2880000 = N 1 0"), encoding="utf-8")
    outside = scan(scanner, game, data, retry=source, imported=0, removed=0, failed=1)
    assert any("signed 32-bit delta range" in item.get("error", "") for item in outside)
    assert digest(packed_chart) == packed_hash and digest(control) == control_hash


def check_chart_reader_upgrade(scanner, game, fixture, fixture_id, workspace):
    data = workspace / "Open Note Index"
    source = workspace / "Open Note Library" / "Song"
    data.mkdir()
    shutil.copytree(fixture, source)
    folders(data, source.parent)
    chart = source / "notes.chart"
    original = chart.read_text(encoding="utf-8")
    package = data / "CustomSongs" / fixture_id
    original_audio = digest(source / "song.wav")

    def check_upgrade(version, old_files, skipped):
        # Restore a legacy package without changing the current source fingerprint or quick stamp.
        cache_path = data / "Song Import Cache.json"
        cache = json.loads(cache_path.read_text(encoding="utf-8"))
        record, = cache["sources"].values()
        for name, content in old_files.items():
            (package / name).write_bytes(content)
        record.update(chart_reader_version=version, skipped_open_notes=skipped,
                      hashes={name: hashlib.sha256(content).hexdigest() for name, content in old_files.items()},
                      sizes={name: len(content) for name, content in old_files.items()})
        cache_path.write_text(json.dumps(cache), encoding="utf-8")
        scan(scanner, game, data, imported=1, unchanged=0, failed=0, skippedOpenNotes=0)
        assert digest(source / "song.wav") == original_audio
        scan(scanner, game, data, imported=0, unchanged=1, failed=0, skippedOpenNotes=0)

    # Reader 1 omitted open notes.
    open_row = "  3120 = N 7 0\n"
    assert open_row in original
    chart.write_text(original.replace(open_row, ""), encoding="utf-8")
    scan(scanner, game, data, imported=1, failed=0, skippedOpenNotes=0)
    old_files = {path.name: path.read_bytes() for path in package.iterdir()}

    chart.write_text(original, encoding="utf-8")
    scan(scanner, game, data, imported=1, failed=0, skippedOpenNotes=0)
    current_chart = digest(package / "chart.stsg")
    assert current_chart != hashlib.sha256(old_files["chart.stsg"]).hexdigest()

    check_upgrade(1, old_files, skipped=1)
    assert digest(package / "chart.stsg") == current_chart

    # Reader 3 kept Expert but dropped the open-only Hard tier.
    chart.write_text(original + "\n[HardSingle]\n{\n  1440 = N 7 0\n}\n", encoding="utf-8")
    expert_files = {path.name: path.read_bytes() for path in package.iterdir()}
    scan(scanner, game, data, imported=1, failed=0, skippedOpenNotes=0)
    both_tiers = digest(package / "chart.stsg")
    assert both_tiers != current_chart
    check_upgrade(3, expert_files, skipped=1)
    assert digest(package / "chart.stsg") == both_tiers

    # Reader 5 silently clipped this 7–9 second sustain to the 8 second recording.
    chart.write_text(original.replace("6720 = N 2 0", "6720 = N 2 960"), encoding="utf-8")
    scan(scanner, game, data, imported=1, failed=0)
    clipped = {path.name: path.read_bytes() for path in package.iterdir()}
    assert "GameplayEndMs" not in json.loads(clipped["manifest.json"])
    chart.write_text(original.replace("6720 = N 2 0", "6720 = N 2 1920"), encoding="utf-8")
    source_hash = digest(chart)
    scan(scanner, game, data, imported=1, failed=0)
    check_upgrade(5, clipped, skipped=0)
    manifest = json.loads((package / "manifest.json").read_bytes())
    assert manifest["GameplayEndMs"] == 9000
    assert manifest["Songs"][fixture_id]["Song"]["SongLength"] == 8000
    assert digest(chart) == source_hash and (package / "chart.stsg").read_bytes() != clipped["chart.stsg"]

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


def without_explicit_id(source):
    path = source / "song.ini"
    metadata = fixture_metadata(path)
    metadata["song"].pop("id")
    with path.open("w", encoding="utf-8") as stream:
        metadata.write(stream)


def check_relocated_song(scanner, game, fixture, workspace):
    original = workspace / "Original Library" / "Song"
    relocated = workspace / "Relocated Library" / "Renamed Song"
    data = workspace / "Relocation Index"
    data.mkdir()
    shutil.copytree(fixture, original)
    without_explicit_id(original)
    chart = original / "notes.chart"
    chart.write_text(chart.read_text(encoding="utf-8").replace('  MusicStream = "song.wav"\n', ""), encoding="utf-8")
    alternate_backing(original / "song.aif")
    original_audio = digest(original / "song.aif")
    folders(data, original.parent)
    chosen = scan(scanner, game, data, retry=original, backing="song.aif", imported=1, removed=0, failed=0)
    identifier = next(event["id"] for event in chosen if event.get("status") == "imported")
    package = data / "CustomSongs" / identifier
    revision = json.loads((package / "manifest.json").read_text(encoding="utf-8"))["Songs"][identifier]["Chart"]["ChartHash"]
    chart_hash = digest(package / "chart.stsg")

    # Emulate an existing v0.5.0 index; its reader version differs after an upgrade.
    cache_path = data / "Song Import Cache.json"
    choices_path = data / "Song Stem Choices.json"
    old_key = os.path.normcase(str(original.resolve()))
    new_key = os.path.normcase(str(relocated.resolve()))
    old_cache = json.loads(cache_path.read_text(encoding="utf-8"))
    old_cache["version"] = 5
    old_cache["sources"][old_key]["chart_reader_version"] = 2
    cache_path.write_text(json.dumps(old_cache), encoding="utf-8")
    old_choices = choices_path.read_bytes()
    user_files = {
        data / "Local Playlists.json": {"Version": 1, "Playlists": [{"Name": "Live", "Songs": [identifier]}]},
        data / "Local Personal Bests.json": {"Version": 1, "Records": [{"SongId": identifier,
            "ChartRevision": revision, "Instrument": "FiveFretGuitar", "Difficulty": "Expert",
            "Best": {"Score": 100, "Stars": 1, "FullCombo": False}}]},
    }
    for path, payload in user_files.items():
        path.write_text(json.dumps(payload), encoding="utf-8")
    saved_user_files = {path: path.read_bytes() for path in user_files}

    relocated.parent.mkdir()
    original.rename(relocated)
    folders(data, relocated.parent)
    cancel = workspace / "Pause Before Relocation"
    cancel.touch()
    scan(scanner, game, data, cancel_file=cancel, cancelled=True, imported=0, failed=0, removed=0)
    assert old_key in json.loads(cache_path.read_text(encoding="utf-8"))["sources"]
    assert choices_path.read_bytes() == old_choices

    # A plausible destination can pass the quick stamp check before its chart can be read.
    moved_chart = relocated / "notes.chart"
    original_chart = moved_chart.read_bytes()
    chart_stat = moved_chart.stat()
    moved_chart.write_bytes(b"!" * len(original_chart))
    os.utime(moved_chart, ns=(chart_stat.st_atime_ns, chart_stat.st_mtime_ns))
    failed = scan(scanner, game, data, imported=0, failed=1, removed=0)
    assert any(event.get("cachedId") == identifier for event in failed if event.get("status") == "failed")
    assert set(json.loads(cache_path.read_text(encoding="utf-8"))["sources"]) == {old_key}
    assert choices_path.read_bytes() == old_choices and digest(package / "chart.stsg") == chart_hash
    moved_chart.write_bytes(original_chart)
    os.utime(moved_chart, ns=(chart_stat.st_atime_ns, chart_stat.st_mtime_ns))

    moved = scan(scanner, game, data, imported=1, unchanged=0, failed=0, removed=0)
    event = next(event for event in moved if event.get("status") == "imported")
    assert event["id"] == identifier and event["movedFrom"] == old_key
    moved_cache = json.loads(cache_path.read_text(encoding="utf-8"))
    assert set(moved_cache["sources"]) == {new_key}
    manifest = json.loads((package / "manifest.json").read_text(encoding="utf-8"))["Songs"][identifier]
    assert manifest["Chart"]["ChartHash"] == revision and digest(package / "chart.stsg") == chart_hash
    assert Path(json.loads((package / "audio.sources.json").read_text(encoding="utf-8"))["song"]) == relocated / "song.aif"
    assert json.loads(choices_path.read_text(encoding="utf-8")) == {new_key: "song.aif"}
    assert digest(relocated / "song.aif") == original_audio
    assert {path: path.read_bytes() for path in user_files} == saved_user_files

    # Recover a package committed before its source record and selected backing were saved.
    journal = data / "Song Import Journal.jsonl"
    record = moved_cache["sources"][new_key]
    journal.write_text(json.dumps({"key": new_key, "record": record, "backing": "song.aif", "moved_from": old_key})
                       + "\n", encoding="utf-8")
    cache_path.write_text(json.dumps(old_cache), encoding="utf-8")
    choices_path.write_bytes(old_choices)
    scan(scanner, game, data, imported=0, unchanged=1, failed=0, removed=0)
    assert json.loads(cache_path.read_text(encoding="utf-8")) == moved_cache and not journal.exists()
    assert json.loads(choices_path.read_text(encoding="utf-8")) == {new_key: "song.aif"}


def check_ambiguous_relocation(scanner, game, fixture, workspace):
    library = workspace / "Copy Library"
    original, first, second, third = (library / name for name in ("Original", "First Copy", "Second Copy", "Third Copy"))
    data = workspace / "Copy Index"
    data.mkdir()
    shutil.copytree(fixture, original)
    without_explicit_id(original)
    folders(data, library)
    initial = scan(scanner, game, data, imported=1, removed=0, failed=0)
    identifier = next(event["id"] for event in initial if event.get("status") == "imported")
    shutil.copytree(original, first)
    single_copy = scan(scanner, game, data, imported=1, unchanged=1, removed=0, failed=0)
    imported_copy = next(event for event in single_copy if event.get("status") == "imported")
    assert imported_copy["id"] != identifier and "movedFrom" not in imported_copy
    shutil.copytree(original, second)
    shutil.copytree(original, third)
    original.rename(workspace / "Outside Scan")
    copies = scan(scanner, game, data, imported=2, unchanged=1, removed=1, failed=0)
    imported = [event for event in copies if event.get("status") == "imported"]
    assert len({event["id"] for event in imported}) == 2
    assert all(event["id"] != identifier and "movedFrom" not in event for event in imported)


def check_interrupted_package_swap(scanner, game, fixture, fixture_id, workspace):
    source = workspace / "Interrupted Library" / "Song"
    data = workspace / "Interrupted Index"
    data.mkdir()
    shutil.copytree(fixture, source)
    folders(data, source.parent)
    scan(scanner, game, data, imported=1, failed=0)
    root = data / "CustomSongs"
    package = root / fixture_id
    exact = {path.name: path.read_bytes() for path in package.iterdir()}
    interrupted = root / ".import-interrupted"
    interrupted.mkdir()
    pending = interrupted / "new"
    near_match = root / ".import-unverified" / "old"
    shutil.copytree(package, near_match)
    (near_match / "chart.stsg").write_bytes(b"Invalid backup")

    # Capture an actual replacement intent, then reproduce the swap interruption.
    metadata = source / "song.ini"
    update_fixture_metadata(metadata, name="New Scanner Fixture")
    cache_path = data / "Song Import Cache.json"
    previous_cache = cache_path.read_bytes()
    scan(scanner, game, data, imported=1, failed=0)
    key, next_record = next(iter(json.loads(cache_path.read_text(encoding="utf-8"))["sources"].items()))
    package.rename(pending)
    previous = interrupted / "old"
    previous.mkdir()
    for name, contents in exact.items():
        (previous / name).write_bytes(contents)
    journal = data / "Song Import Journal.jsonl"
    journal.write_text(json.dumps({"key": key, "record": next_record}) + "\n", encoding="utf-8")
    cache_path.write_bytes(previous_cache)

    # Fail parsing so the restored package can be inspected before a later successful build.
    valid_chart = (source / "notes.chart").read_bytes()
    (source / "notes.chart").write_bytes(b"Broken source chart")
    recovered = scan(scanner, game, data, imported=0, failed=1, removed=0)
    assert any(event.get("cachedId") == fixture_id for event in recovered if event.get("status") == "failed")
    assert {path.name: path.read_bytes() for path in package.iterdir()} == exact
    assert (near_match / "chart.stsg").read_bytes() == b"Invalid backup"
    assert pending.is_dir() and not previous.exists() and not journal.exists()

    # A later recovery candidate must never replace a live target.
    shutil.copytree(package, previous)
    (package / "chart.stsg").write_bytes(b"Live owner changed file")
    scan(scanner, game, data, imported=0, failed=1, removed=0)
    assert (package / "chart.stsg").read_bytes() == b"Live owner changed file"
    assert {path.name: path.read_bytes() for path in previous.iterdir()} == exact
    (source / "notes.chart").write_bytes(valid_chart)


def check_partially_applied_batch(scanner, game, workspace):
    library, data = workspace / "Journal Library", workspace / "Journal Index"
    library.mkdir()
    data.mkdir()
    installed = create_fixture(library / "A Installed")
    pending = create_fixture(library / "B Pending")
    pending_id = "custom_batch_pending"
    update_fixture_metadata(pending / "song.ini", id=pending_id)
    folders(data, library)
    scan(scanner, game, data, imported=2, failed=0)

    cache_path = data / "Song Import Cache.json"
    cache = json.loads(cache_path.read_text(encoding="utf-8"))
    installed_key = os.path.normcase(str(installed.resolve()))
    pending_key = os.path.normcase(str(pending.resolve()))
    installed_record = cache["sources"][installed_key]
    pending_record = cache["sources"][pending_key]
    pending_package = data / "CustomSongs" / pending_id
    staged_package = workspace / "Uncommitted Batch Package"
    pending_package.rename(staged_package)
    cache_path.write_text(json.dumps({**cache, "sources": {}}), encoding="utf-8")
    journal = data / "Song Import Journal.jsonl"
    journal.write_text(
        json.dumps({"key": installed_key, "record": installed_record}) + "\n"
        + json.dumps({"key": pending_key, "record": pending_record, "backing": "song.wav"}) + "\n",
        encoding="utf-8",
    )

    # A failed focused retry can report a retained package only if replay adopted it.
    (installed / "notes.chart").write_bytes(b"Broken source chart")
    events = scan(scanner, game, data, retry=installed, imported=0, failed=1, removed=0)
    assert any(event.get("cachedId") == installed_record["id"] for event in events)
    assert json.loads(cache_path.read_text(encoding="utf-8"))["sources"] == {installed_key: installed_record}
    assert not (data / "Song Stem Choices.json").exists()
    assert staged_package.is_dir() and not pending_package.exists() and not journal.exists()


def check_parallel_job_bound(scanner, game, sources):
    if scanner.suffix.casefold() != ".py":
        return
    with patch.object(sys, "path", [str(scanner.resolve().parent), *sys.path]):
        import song_tool

    entries = [(source, os.path.normcase(str(source))) for source in sources]
    executor = Mock()
    executor.submit.side_effect = lambda worker, game_root, folder, backing, record: folder
    with patch.object(song_tool.os, "cpu_count", return_value=8), \
            patch.object(song_tool, "ProcessPoolExecutor", return_value=executor) as make_executor:
        pending_peak = 0
        for index, (source, key, task) in enumerate(song_tool.scan_jobs(entries, {}, {}, {}, game, lambda: False)):
            assert (source, key) == entries[index] and task == source
            pending_peak = max(pending_peak, executor.submit.call_count - index)
        assert make_executor.call_args.kwargs["max_workers"] == 4
        assert executor.submit.call_count == len(entries) and pending_peak == 8
        executor.shutdown.assert_called_once_with(wait=True, cancel_futures=True)

        current = {key: {"chart_reader_version": song_tool.CHART_READER_VERSION} for _, key in entries}
        assert list(song_tool.scan_jobs(entries, current, {}, {}, game, lambda: False)) == [
            (source, key, None) for source, key in entries
        ]
        assert make_executor.call_count == 1


def check_parallel_scan(scanner, game, workspace):
    library, data = workspace / "Parallel Library", workspace / "Parallel Index"
    library.mkdir()
    data.mkdir()
    sources = [library / f"Song {index:02}" for index in range(30)]
    identifiers = [f"custom_parallel_{index:02}" for index in range(len(sources))]
    for index in reversed(range(len(sources))):
        source = create_fixture(sources[index])
        update_fixture_metadata(source / "song.ini", id=identifiers[index], name=f"Parallel Fixture {index:02}")
    folders(data, library)

    malformed, ambiguous, owner, duplicate = 7, 16, 4, 20
    malformed_chart = sources[malformed] / "notes.chart"
    valid_chart = malformed_chart.read_bytes()
    malformed_chart.write_bytes(b"Invalid chart")
    backing_chart = sources[ambiguous] / "notes.chart"
    backing_chart.write_text(backing_chart.read_text(encoding="utf-8").replace('  MusicStream = "song.wav"\n', ""), encoding="utf-8")
    alternate_backing(sources[ambiguous] / "song.aif")
    update_fixture_metadata(sources[duplicate] / "song.ini", id=identifiers[owner])
    duplicate_chart = sources[duplicate] / "notes.chart"
    duplicate_chart.write_text(duplicate_chart.read_text(encoding="utf-8").replace("4320 = N 1 0", "4560 = N 1 0"), encoding="utf-8")

    def ordered_songs(events):
        start, = (event for event in events if event["event"] == "start")
        assert start["total"] == len(sources)
        reported = [event for event in events if event["event"] == "song"]
        assert [Path(event["path"]) for event in reported] == sources
        assert [event["index"] for event in reported] == list(range(1, len(sources) + 1))
        assert all(event["total"] == len(sources) for event in reported)
        return reported

    root = data / "CustomSongs"
    owner_chart = root / identifiers[owner] / "chart.stsg"
    initial = ordered_songs(scan(scanner, game, data, clean_stderr=True, imported=28, unchanged=0, failed=2, removed=0))
    assert {index for index, event in enumerate(initial) if event["status"] == "failed"} == {malformed, duplicate}
    assert all(initial[index]["retryable"] for index in (malformed, ambiguous, duplicate))
    assert "Using song.wav" in initial[ambiguous]["warning"]
    assert initial[ambiguous]["backingChoices"] == ["song.wav", "song.aif"]
    assert "A different package exists" in initial[duplicate]["error"]
    assert initial[owner]["id"] == identifiers[owner]
    original_owner = digest(owner_chart), owner_chart.stat().st_mtime_ns
    assert Path(json.loads(owner_chart.with_name("audio.sources.json").read_text(encoding="utf-8"))["song"]).parent == sources[owner]

    malformed_chart.write_bytes(valid_chart)
    scan(scanner, game, data, retry=sources[malformed], imported=1, failed=0, removed=0)
    scan(scanner, game, data, retry=sources[ambiguous], backing="song.aif", imported=1, failed=0, removed=0)
    repeat = scan(scanner, game, data, retry=sources[duplicate], imported=0, failed=1, removed=0)
    assert any("A different package exists" in event.get("error", "") for event in repeat)
    update_fixture_metadata(sources[duplicate] / "song.ini", id=identifiers[duplicate])
    scan(scanner, game, data, retry=sources[duplicate], imported=1, failed=0, removed=0)
    assert digest(root / identifiers[duplicate] / "chart.stsg") != original_owner[0]
    assert (digest(owner_chart), owner_chart.stat().st_mtime_ns) == original_owner
    choices = json.loads((data / "Song Stem Choices.json").read_text(encoding="utf-8"))
    assert choices == {os.path.normcase(str(sources[ambiguous])): "song.aif"}

    cache_path = data / "Song Import Cache.json"
    saved_cache = json.loads(cache_path.read_text(encoding="utf-8"))
    saved_packages = {path: (digest(path), path.stat().st_mtime_ns) for path in root.glob("*/*")}
    warm = ordered_songs(scan(scanner, game, data, imported=0, unchanged=30, failed=0, removed=0))
    assert [event["id"] for event in warm] == identifiers
    ordered_cache = json.loads(cache_path.read_text(encoding="utf-8"))
    assert ordered_cache == saved_cache
    # Retries inserted repaired songs at the end. The next full scan must restore
    # discovery order for duplicate selection even when all packages match.
    assert list(ordered_cache["sources"]) == [os.path.normcase(str(source)) for source in sources]
    os.utime(cache_path, (946684800, 946684800))
    stamp = cache_path.stat().st_mtime_ns
    repeat = scan(scanner, game, data, cancel_file=workspace / "Absent marker",
                  imported=0, unchanged=30, failed=0, removed=0, cancelled=False)
    assert ordered_songs(repeat) == warm
    assert cache_path.stat().st_mtime_ns == stamp
    assert {path: (digest(path), path.stat().st_mtime_ns) for path in root.glob("*/*")} == saved_packages
    check_parallel_job_bound(scanner, game, sources)


def check_scoring_and_replacement(scanner, game, workspace):
    """Keep score revisions stable only when the compiled scoring inputs agree."""
    data = workspace / "Revision checks"
    data.mkdir()
    src = create_fixture(data / "Songs")
    folders(data, src)
    chart = src / "notes.chart"
    ini = src / "song.ini"
    notes = chart.read_text(encoding="utf-8").replace(
        "960 = N 0 0", "960 = N 0 0\n  1080 = N 1 0\n  3120 = S 2 480")
    notes += "\n[EasySingle]\n{\n  960 = N 0 0\n  960 = S 2 240\n}\n"
    chart.write_text(notes, encoding="utf-8")
    root = data / "CustomSongs"
    target = root / "custom_scan_fixture"

    def revisions():
        scan(scanner, game, data, imported=1, failed=0)
        manifest = json.loads((target / "manifest.json").read_bytes())
        base = manifest["Songs"][target.name]["Chart"]["ChartHash"]
        return (manifest.get("BandChartHash", base), manifest.get("InstrumentalChartHash", base),
                digest(target / "chart.stsg"))

    initial = revisions()
    update_fixture_metadata(ini, name="Corrected title")
    assert revisions() == initial
    chart.write_text(notes.replace("960 = S 2 240", "960 = S 2 360"), encoding="utf-8")
    power = revisions()
    assert initial[2] == power[2] and all(a != b for a, b in zip(initial[:2], power[:2]))
    chart.write_text(notes, encoding="utf-8")
    assert revisions() == initial
    update_fixture_metadata(ini, hopo_frequency="50")
    hopo = revisions()
    assert all(a != b for a, b in zip(initial, hopo))
    update_fixture_metadata(ini, delay="150")
    shifted = revisions()
    assert all(a != b for a, b in zip(hopo, shifted))
    index = json.loads((data / "Song Import Cache.json").read_bytes())
    assert next(iter(index["sources"].values()))["offset_us"] == 150_000

    # Explicit ID edits must retire only the verified, scanner-owned predecessor.
    for identifier in ("custom_renamed", "custom_scan_fixture"):
        update_fixture_metadata(ini, id=identifier)
        scan(scanner, game, data, imported=1, removed=1, failed=0)
        assert {p.name for p in root.glob("custom_*")} == {identifier}
    (target / "manifest.json").write_bytes(b"edited by owner")
    update_fixture_metadata(ini, id="custom_replacement")
    scan(scanner, game, data, imported=1, removed=0, failed=0)
    assert (target / "manifest.json").read_bytes() == b"edited by owner"
    assert (root / "custom_replacement" / "chart.stsg").is_file()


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
        check_chart_reader_upgrade(args.scanner, args.game, fixture, fixture_id, work)
        check_relocated_song(args.scanner, args.game, fixture, work)
        check_ambiguous_relocation(args.scanner, args.game, fixture, work)
        check_interrupted_package_swap(args.scanner, args.game, fixture, fixture_id, work)
        check_partially_applied_batch(args.scanner, args.game, work)
        if args.scanner.suffix.casefold() != ".py":
            check_scoring_and_replacement(args.scanner, args.game, work)
        check_parallel_scan(args.scanner, args.game, work)
    print("PASS: incremental cache, chart recovery, focused retry, backing choices, end markers, chart reader upgrades, library moves, interrupted swaps, and ordered parallel scans")


if __name__ == "__main__":
    main()
