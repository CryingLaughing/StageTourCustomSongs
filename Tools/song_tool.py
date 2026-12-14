"""Index conventional chart folders for Stage Tour using their original audio."""

import argparse
import base64
from collections import deque
from concurrent.futures import ProcessPoolExecutor
from concurrent.futures.process import BrokenProcessPool
import configparser
from contextlib import contextmanager
from dataclasses import dataclass
from decimal import Decimal, InvalidOperation
from functools import lru_cache
import hashlib
import json
import os
from pathlib import Path
import re
import stat
import sys
import tempfile
import time
import unicodedata

from audio_duration import duration_us as audio_duration_us
from chart_codec import delta_series, unsigned_varint, without_animation, without_vocals
from chart_import import SourceChart, positive_or_zero
from fmod_audio import AudioInspector


BACKING_ORDER = (".flac", ".wav", ".aiff", ".aif", ".opus", ".ogg", ".mp3")
SUPPORTED_EXTENSIONS = frozenset(BACKING_ORDER)
BACKING_POLICY = 1
STEM_POLICY = 2
NUMBERED_DRUM = re.compile(r"drums_?([0-9]+)\Z", re.ASCII)
NUMBERED_VOCALS = re.compile(r"vocals_?([0-9]+)\Z", re.ASCII)
VOCAL_PARTS = {1: "vocals", 2: "backing-vocals"}
MAX_DRUM_STEMS = 8
STEM_FILES = {
    "song": "musicstream", "guitar": "guitarstream", "bass": "bassstream", "rhythm": "rhythmstream",
    "keys": "keysstream", "drums": "drumstream", "vocals": "vocalstream", "crowd": "crowdstream",
    "count-in": "countinstream",
}
EXPLICIT_ID = re.compile(r"custom_[a-z0-9][a-z0-9_]{0,55}")
AUTHOR_TAG = r"</?(?:color|size|font|cspace|mark|b|i|u|s)(?:[=\s][^<>]*)?"
UNKNOWN_AUTHORS = {"unknown", "unknown charter", "unknown author", "rbn unknown author"}
FOLDERS_FILE = "Song Folders.json"
CACHE_FILE = "Song Import Cache.json"
IDENTICAL_FILE = "Identical Songs.json"
IDENTICAL_VERSION = 2
CHART_FILES = ("notes.chart", "notes.mid")
JOURNAL_FILE = "Song Import Journal.jsonl"
STEM_CHOICES_FILE = "Song Stem Choices.json"
PACKAGE_FILES = ("manifest.json", "chart.stsg", "audio.sources.json")
MIDI_TIMING_OPTIONS = {"hopo_frequency", "hopofreq", "eighthnote_hopo"}
CACHE_VERSION = 5
CHART_READER_VERSION = 11
DRUM_READER_VERSION = 4


def read_legacy_text(path):
    content = path.read_bytes()
    if content.startswith((b"\xff\xfe", b"\xfe\xff")):
        return content.decode("utf-16")
    if content.startswith(b"\xef\xbb\xbf"):
        return content.decode("utf-8-sig")
    try:
        return content.decode("utf-8")
    except UnicodeDecodeError:
        try:
            return content.decode("cp1252")
        except UnicodeDecodeError as error:
            raise ValueError(f"{path.name} could not be decoded as UTF-8 or Windows-1252") from error


def game_path(explicit):
    if explicit:
        candidates = [explicit]
    else:
        executable = Path(sys.executable) if getattr(sys, "frozen", False) else Path(__file__)
        candidates = list(executable.resolve().parents[:3])
    for candidate in candidates:
        if (candidate / "StageTour.exe").is_file() and (candidate / "StageTour_Data").is_dir():
            return candidate.resolve()
    raise ValueError("Choose the Stage Tour installation containing StageTour.exe with --game PATH, or run the tool installed under its Tools folder")


def read_ini(path, warnings=None):
    if not path.is_file():
        raise ValueError(f"Missing {path.name} in the song folder")

    def parse(text):
        parser = configparser.ConfigParser(interpolation=None, strict=False, comment_prefixes=("#", ";", "//"))
        parser.read_string(text, source=str(path))
        return parser

    text = read_legacy_text(path)
    try:
        parser = parse(text)
    except configparser.ParsingError:
        # Some legacy exports left off the closing bracket or wrote the end
        # of a loading phrase on a separate line. Keep all other errors visible.
        lines = text.rstrip().splitlines()
        if lines and lines[0].strip().casefold() == "[song":
            lines[0] = "[song]"
            message = "Read an incomplete [song] header in song.ini."
        else:
            previous = next((line for line in reversed(lines[:-1]) if line.strip()), "")
            if (not re.match(r"^\s*loading_phrase\s*=", previous, re.I)
                    or not re.fullmatch(r"\\|[^\[\]=:]+[.!?]", lines[-1].strip())):
                raise
            lines.pop()
            message = "Ignored a trailing line of loading_phrase text in song.ini."
        parser = parse("\n".join(lines))
        if warnings is not None:
            warnings.append(message)
    matching = [section for section in parser.sections() if section.casefold() == "song"]
    if len(matching) != 1:
        raise ValueError("song.ini must contain one [song] section")
    return {key: value.strip().strip('"') for key, value in parser[matching[0]].items()}


def backing_rank(name):
    return BACKING_ORDER.index(Path(name).suffix.casefold()), name.casefold(), name


class BackingChoiceError(ValueError):
    def __init__(self, message, code, candidates):
        super().__init__(message)
        self.code = code
        self.candidates = sorted((path.name for path in candidates), key=backing_rank)

    def __reduce__(self):
        return type(self), (str(self), self.code, [Path(name) for name in self.candidates])


def valid_backing_choice(value):
    return (isinstance(value, str) and bool(value) and value == Path(value).name
            and Path(value).stem.casefold() == "song" and Path(value).suffix.casefold() in SUPPORTED_EXTENSIONS)


def read_stem_choices(data_root):
    path = data_root / STEM_CHOICES_FILE
    if not path.is_file():
        return {}
    choices = json.loads(path.read_text(encoding="utf-8-sig"))
    if not isinstance(choices, dict) or any(not Path(key).is_absolute() or not valid_backing_choice(value)
                                           for key, value in choices.items()):
        raise ValueError(f"{STEM_CHOICES_FILE} must map absolute song folders to backing audio filenames")
    return choices


def choose_backing(folder, matches, inspector, declared=None):
    """Rank only alternative song.* encodes. Never mix the alternatives together."""
    playable = []
    for path in matches:
        try:
            if path.resolve(strict=True).parent != folder:
                continue
            duration = inspector.duration_us(path) if inspector is not None else audio_duration_us(path)
            if not duration or duration <= 0:
                continue
            if declared and path.name.casefold() == declared.casefold():
                return path
            playable.append((duration, path))
        except (ValueError, OSError, RuntimeError):
            continue
    if not playable:
        raise BackingChoiceError("None of the song backing files could be read.",
                                 "unreadable_backing", matches)
    # Allow small encoder padding differences, but skip short preview copies.
    minimum = max(duration for duration, _ in playable) - 1_000_000
    return min((path for duration, path in playable if duration >= minimum), key=lambda path: backing_rank(path.name))


def numbered_stems(available, pattern, declared):
    """Select one encode per part, including aliases like drums1 and drums_1."""
    options = {}
    for path in available:
        match = pattern.fullmatch(path.stem.casefold())
        if match:
            options.setdefault(int(match[1]), []).append(path)
    explicit = Path(declared or "")
    declared = explicit.name.casefold() if explicit.parent == Path(".") else ""

    def rank(path):
        return path.name.casefold() != declared, backing_rank(path.name)

    return {number: min(paths, key=rank) for number, paths in options.items()}


def stem_slot(path):
    name = path.stem.casefold()
    if match := NUMBERED_DRUM.fullmatch(name):
        return "drums", int(match[1])
    if match := NUMBERED_VOCALS.fullmatch(name):
        return "vocals", int(match[1])
    return name, None


def select_audio_sources(folder, source, backing=None, *, inspector=None, rejected=()):
    folder = folder.resolve()
    slots = {}
    for path in folder.iterdir():
        if (path.suffix.casefold() in SUPPORTED_EXTENSIONS and path.is_file()
                and (not rejected or path.resolve() not in rejected)):
            slots.setdefault(stem_slot(path), []).append(path)

    # Reserve a declaration's encodes before assigning automatic instruments.
    # A combined stream overlaps every part, but parts 1 and 2 can coexist.
    owners = {}
    explicit = {}

    def available(slot, role):
        name, number = slot
        for (family, part), owner in owners.items():
            if owner != role and family == name and (part is None or number is None or part == number):
                return False
        return True

    def split_files(role):
        return [p for slot, paths in slots.items() if slot[0] == role and slot[1] is not None
                and available(slot, role) for p in paths]

    for role, field in STEM_FILES.items():
        name = backing if role == "song" and backing is not None else source.metadata.get(field)
        if not name:
            continue
        request = Path(name)
        if request.parent != Path(".") or request.suffix.casefold() not in SUPPORTED_EXTENSIONS:
            continue
        slot = stem_slot(request)
        if slot not in slots or not available(slot, role):
            continue
        owners[slot] = role
        explicit[role] = min(slots[slot], key=lambda p: (p.name.casefold() != request.name.casefold(),
                                                        backing_rank(p.name)))

    selected = {}
    used = set()

    def add(stem, candidate):
        path = candidate.resolve()
        if path.parent != folder:
            raise ValueError(f"Audio file resolves outside its song folder: {path}")
        identifier = path_key(path)
        if identifier not in used:
            selected[stem] = path
            used.add(identifier)

    for stem, metadata_name in STEM_FILES.items():
        declared = source.metadata.get(metadata_name)
        candidate = explicit.get(stem)
        family, part = stem_slot(candidate) if candidate else (None, None)
        slot = (stem, None)
        matches = slots.get(slot, []) if available(slot, stem) else []
        if stem == "song" and backing is not None:
            candidate = next((path for path in matches if path.name.casefold() == backing.casefold()), None)
            if not candidate:
                raise BackingChoiceError(f"The selected backing file {backing!r} is unavailable.",
                                         "unavailable_backing_choice", matches)
        elif stem == "song" and family in (None, "song") and len(matches) > 1:
            candidate = choose_backing(folder, matches, inspector, declared)
        elif not candidate or (stem == family == "drums" and part is not None):
            candidate = min(matches, key=lambda path: backing_rank(path.name), default=None)
        if stem == "vocals":
            # Declaring part 2 alone must not promote another file to lead,
            # even if the declared encode is missing or unreadable.
            backing_only = (declared and Path(declared).parent == Path(".")
                            and stem_slot(Path(declared)) == ("vocals", 2))
            if not candidate or backing_only or (family == "vocals" and part in VOCAL_PARTS):
                parts = numbered_stems(split_files("vocals"), NUMBERED_VOCALS, declared)
                for number, role in VOCAL_PARTS.items():
                    if number not in parts or (backing_only and number == 1):
                        continue
                    try:
                        add(role, parts[number])
                    except (OSError, ValueError, RuntimeError) as error:
                        source.warn(f"Ignored optional {role} audio: {error}")
                continue
        if candidate:
            add(stem, candidate)
    if "drums" not in selected:
        try:
            drums = split_drum_sources(folder, split_files("drums"), used, source.metadata.get("drumstream"))
            if drums:
                selected["drums"] = drums
        except ValueError as error:
            if not rejected and not selected.keys() - {"crowd", "count-in"}:
                raise
            source.warn(f"Ignored split drum audio: {error}")
    if not rejected and not selected.keys() - {"crowd", "count-in"}:
        raise ValueError("No original song or instrument audio was found. Supported formats are WAV, Ogg Vorbis, Ogg Opus, FLAC, MP3 and AIFF")
    return selected


def split_drum_sources(folder, available, used, declared=None):
    by_number = {}
    for number, candidate in numbered_stems(available, NUMBERED_DRUM, declared).items():
        path = candidate.resolve()
        if path.parent != folder:
            raise ValueError(f"{candidate.name!r} resolves outside its song folder")
        if path_key(path) in used or path in by_number.values():
            raise ValueError(f"{candidate.name!r} already supplies another audio stem")
        by_number[number] = path
    if len(by_number) > MAX_DRUM_STEMS:
        raise ValueError(f"Found {len(by_number)} numbered drum files. The limit is {MAX_DRUM_STEMS}")
    return tuple(path for _, path in sorted(by_number.items()))


def select_audio(folder, source):
    """Return the primary stream for read-only diagnostic tools."""
    sources = select_audio_sources(folder, source)
    primary = sources.get("song") or next(iter(sources.values()))
    return primary[0] if isinstance(primary, tuple) else primary


def song_id(ini, artist, title, source_folder, previous_id):
    explicit = ini.get("id", "")
    if explicit:
        if not EXPLICIT_ID.fullmatch(explicit):
            raise ValueError("song.ini id must start with custom_ and use lowercase ASCII letters, numbers or underscores")
        return explicit
    if previous_id:
        return previous_id
    key = unicodedata.normalize("NFKC", f"{artist.casefold()}\0{title.casefold()}")
    slug_source = unicodedata.normalize("NFKD", key).encode("ascii", "ignore").decode("ascii")
    slug = re.sub(r"[^a-z0-9]+", "_", slug_source).strip("_")[:40].rstrip("_") or "song"
    identity = f"{key}\0{path_key(source_folder)}"
    return f"custom_{slug}_{hashlib.sha256(identity.encode()).hexdigest()[:10]}"


def file_hash(binary):
    return base64.b64encode(hashlib.md5(binary, usedforsecurity=False).digest()).decode("ascii")


def preview_time(ini, chart, ini_key, chart_key, default):
    value = ini.get(ini_key) or chart.get(chart_key)
    if value:
        try:
            timing = Decimal(value) * (1 if ini.get(ini_key) else 1000)
            if timing.is_finite() and 0 <= timing <= 2**31 - 1 and (timing or chart_key != "previewend"):
                return round(timing)
        except InvalidOperation:
            pass
    return default


def chart_author(ini, chart, artist):
    for value in (ini.get("charter"), ini.get("frets"), chart.get("charter")):
        if not value:
            continue
        # Some exports truncate a coloured name at the '=' in '<color=...>'.
        # Check the visible name, but preserve the original credit and formatting.
        if "<" in value:
            if re.search(AUTHOR_TAG + r"$", value, re.IGNORECASE):
                continue
            name = re.sub(AUTHOR_TAG + ">", "", value, flags=re.IGNORECASE)
        else:
            name = value
        name = " ".join(name.split()).casefold()
        if name and name not in UNKNOWN_AUTHORS:
            return value
    return artist


def manifest_entry(ini, chart, chart_data, audio_identity, audio_size, duration_ms, bpm, parts,
                   source_folder, previous_id):
    title = ini.get("name") or chart.get("name")
    artist = ini.get("artist") or chart.get("artist")
    if not title or not artist:
        raise ValueError("Set a name and artist in song.ini or in the chart's [Song] section")
    year_text = ini.get("year") or chart.get("year", "")
    year = re.search(r"\b\d{4}\b", year_text)
    genre = ini.get("genre") or chart.get("genre") or "Other"
    preview = preview_time(ini, chart, "preview_start_time", "previewstart", 0)
    if not 0 <= preview < duration_ms:
        preview = 0
    preview_end = preview_time(ini, chart, "preview_end_time", "previewend", min(preview + 20_000, duration_ms))
    if not preview < preview_end <= duration_ms:
        preview_end = min(preview + 20_000, duration_ms)
    identifier = song_id(ini, artist, title, source_folder, previous_id)
    entry = {
        "Song": {"Name": title, "Artist": artist, "Album": ini.get("album") or chart.get("album") or title,
                 "Genre": genre, "Year": int(year[0]) if year else 0, "SongLength": duration_ms, "BPM": bpm},
        "Chart": {"Author": chart_author(ini, chart, artist),
                  "PreviewStart": preview, "PreviewEnd": preview_end, "AudioStart": 0,
                  "FileSize": len(chart_data) + audio_size, "ChartHash": file_hash(chart_data),
                  "AudioHash": file_hash(audio_identity)},
        "Difficulty": {"Band": 0, **{
            part: {"Rating": 0.0} if part == "Vocals" else {("ExpertPlus" if name == "expert_plus" else name.title()): {
                "Rating": 0 if part in {"Drums", "ProDrums"} else 1
            } for name in difficulties} for part, difficulties in parts.items()
        }},
        "Credits": {},
    }
    track_number = ini.get("album_track") or ini.get("track") or ""
    if track_number.isdecimal() and int(track_number) <= 2**31 - 1:
        entry["Song"]["AlbumTrack"] = int(track_number)
    return identifier, entry


def install_package(custom_root, identifier, files, replace):
    target = custom_root / identifier
    if target.exists():
        if target.is_symlink() or not target.is_dir() or target.resolve().parent != custom_root.resolve():
            raise ValueError(f"The package destination is not a normal folder inside CustomSongs: {target}")
        if all((target / name).is_file() and (target / name).read_bytes() == content for name, content in files.items()):
            return target, "Already up to date"
        if not replace:
            raise ValueError(f"A different package exists at {target}. Use --replace to replace it or change song.ini id")
    custom_root.mkdir(exist_ok=True)
    with tempfile.TemporaryDirectory(prefix=".import-", dir=custom_root) as staging:
        pending = Path(staging) / "new"
        previous = Path(staging) / "old"
        pending.mkdir()
        for name, content in files.items():
            (pending / name).write_bytes(content)
        if target.exists():
            if not replace:
                raise ValueError(f"A package appeared at {target} during import. Run again with --replace if intended")
            target.rename(previous)
        try:
            pending.rename(target)
        except OSError:
            if previous.exists():
                previous.rename(target)
            raise
    return target, "Imported"


def read_song_chart(chart_file, ini):
    if chart_file.suffix.casefold() == ".chart":
        return SourceChart.from_text(read_legacy_text(chart_file))
    from midi_import import read_midi
    return read_midi(chart_file, ini)


def try_midi_chart(chart_file, ini, chart_error):
    alternative = chart_file.with_name("notes.mid")
    if chart_file.suffix.casefold() != ".chart" or not alternative.is_file():
        raise chart_error
    try:
        source = read_song_chart(alternative, ini)
    except (ValueError, OSError, InvalidOperation, EOFError) as midi_error:
        raise ValueError(f"notes.chart failed ({chart_error}); notes.mid also failed ({midi_error})") from midi_error
    source.warn(f"Using notes.mid after notes.chart failed: {chart_error}")
    return source, alternative


def open_song(folder, *, backing=None, inspector=None):
    folder = folder.resolve(strict=True)
    if not folder.is_dir():
        raise ValueError("Pass the song folder containing song.ini and notes.chart or notes.mid")
    ini_file = folder / "song.ini"
    warnings = []
    ini = read_ini(ini_file, warnings)
    chart_file = folder / "notes.chart"
    if not chart_file.is_file():
        chart_file = folder / "notes.mid"
        if not chart_file.is_file():
            raise ValueError("Missing notes.chart or notes.mid in the song folder")
    try:
        source = read_song_chart(chart_file, ini)
    except (ValueError, OSError, InvalidOperation, EOFError) as error:
        source, chart_file = try_midi_chart(chart_file, ini, error)
    for warning in warnings:
        source.warn(warning)
    audio_sources = select_audio_sources(folder, source, backing, inspector=inspector)
    return source, ini, ini_file, chart_file, audio_sources


def json_content(value):
    return (json.dumps(value, ensure_ascii=False, indent=2) + "\n").encode("utf-8")


def audio_file_identity(sources):
    def identity(path):
        details = path.stat()
        return str(path), details.st_size, details.st_mtime_ns

    return {stem: tuple(map(identity, value)) if isinstance(value, tuple) else identity(value)
            for stem, value in sources.items()}


class ChartCompileError(ValueError):
    pass


def build_package(source, ini, chart_file, audio_sources, audio_identity, inspector, previous_id=None, *, backing=None):
    try:
        package = compile_package(source, ini, chart_file, audio_sources, audio_identity, inspector, previous_id,
                                  backing=backing)
        return package, chart_file
    except ChartCompileError as chart_error:
        fallback, alternative = try_midi_chart(chart_file, ini, chart_error)
        try:
            fallback_audio = select_audio_sources(alternative.parent, fallback, backing, inspector=inspector)
            result = compile_package(fallback, ini, alternative, fallback_audio,
                                     audio_file_identity(fallback_audio), inspector, previous_id, backing=backing)
        except BackingChoiceError:
            raise
        except (ValueError, OSError, InvalidOperation, EOFError) as midi_error:
            raise ValueError(f"notes.chart failed ({chart_error}); notes.mid also failed ({midi_error})") from midi_error
        for warning in fallback.warnings:
            source.warn(warning)
        return result, alternative


def readable_stems(source, folder, audio_sources, inspector, backing):
    """Try another encode only if the selected one fails its normal duration check."""
    lengths = {}
    rejected = set()
    split_error = None
    while True:
        try:
            for stem, paths in audio_sources.items():
                for path in paths if isinstance(paths, tuple) else (paths,):
                    if path in lengths:
                        continue
                    length = audio_duration_us(path)
                    if length is None:
                        length = inspector.duration_us(path)
                    if not length or length <= 0:
                        raise ValueError("Empty audio stream")
                    lengths[path] = length
            break
        except (OSError, ValueError) as error:
            failure = f"Cannot read original {stem} audio {path.name!r}: {error}"
            if stem == "song" and backing is not None:
                raise ValueError(failure) from error  # A saved choice requires an explicit change.
            rejected.add(path)
            # Do not repeat the full-length backing comparison for an unrelated failure.
            song = audio_sources.get("song")
            pinned = song.name if song in lengths and valid_backing_choice(song.name) else None
            alternatives = select_audio_sources(folder, source, pinned, inspector=inspector, rejected=rejected)
            drums = alternatives.get("drums")
            if isinstance(paths, tuple) and (not isinstance(drums, tuple) or len(drums) != len(paths)):
                split_error = f"Cannot read original split drums audio {path.name!r}: {error}"
                source.warn(f"Ignored split drum audio: {split_error}")
            if split_error:
                alternatives.pop("drums", None)
            if stem in alternatives:
                source.warn(f"Skipped unreadable {stem} audio {path.name!r}.")
            elif not isinstance(paths, tuple):
                if (stem in {"crowd", "count-in", "backing-vocals"}
                        or (stem == "vocals" and ("backing-vocals" in alternatives
                                                  or NUMBERED_VOCALS.fullmatch(path.stem.casefold())))):
                    source.warn(f"Ignored unreadable optional {stem} audio {path.name!r}: {error}")
                else:
                    raise ValueError(failure) from error
            audio_sources = alternatives
    durations = {stem: max(lengths[path] for path in paths) if isinstance(paths, tuple) else lengths[paths]
                 for stem, paths in audio_sources.items()}
    return audio_sources, durations, split_error


def compile_package(source, ini, chart_file, audio_sources, audio_identity, inspector, previous_id, *, backing=None):
    playable, durations, split_error = readable_stems(source, chart_file.parent, audio_sources, inspector, backing)
    if playable != audio_sources:
        audio_sources = playable
        audio_identity = audio_file_identity(playable)
    duration_us = max((value for stem, value in durations.items()
                       if stem not in {"crowd", "count-in", "backing-vocals"}),
                      default=durations.get("backing-vocals", 0))
    if not duration_us and split_error:
        raise ValueError(split_error)
    duration_ms = round(duration_us / 1000)
    if not 0 < duration_ms <= 2**31 - 1:
        raise ValueError("Original song duration is outside the game's signed 32-bit millisecond range")
    compile_options = ini if chart_file.suffix.casefold() != ".mid" else {
        key: value for key, value in ini.items() if key not in MIDI_TIMING_OPTIONS
    }
    try:
        # Preserve the existing full MIDI fallback when both formats are supplied.
        has_fallback = chart_file.suffix.casefold() == ".chart" and chart_file.with_name("notes.mid").is_file()
        chart_data, parts, bpm, skipped_opens = source.compile(
            duration_us, compile_options, allow_partial_lead=not has_fallback)
    except (ValueError, InvalidOperation) as error:
        raise ChartCompileError(str(error)) from error
    audio_size = sum(sum(identity[1] for identity in audio_identity[stem]) if isinstance(value, tuple)
                     else audio_identity[stem][1] for stem, value in audio_sources.items())
    identifier, entry = manifest_entry(ini, source.metadata, chart_data, json_content(audio_identity),
                                       audio_size, duration_ms, bpm, parts, chart_file.parent, previous_id)
    manifest = {"Source": "Base", "Songs": {identifier: entry}, "Genres": {}}
    if source.power_variants:
        # Keep complete, native delta lists. A four-byte zero count clears
        # inherited power when a difficulty was authored without any.
        variants = {key: base64.b64encode(delta_series(phrases, unsigned_varint)).decode("ascii")
                    for key, phrases in source.power_variants.items()}
        if len(json_content(variants)) <= 768 * 1024:
            manifest["PowerByDifficulty"] = variants
        else:
            source.warn("Using shared power phrases because the difficulty lists exceed the manifest limit.")
    # The menu and preview still use the original audio duration.
    if source.gameplay_end_us != duration_us:
        manifest["GameplayEndMs"] = (source.gameplay_end_us + 999) // 1000
        extra = source.gameplay_end_us - duration_us
        if extra > 3_000_000:
            source.warn(f"Chart extends {extra / 1_000_000:.2f} seconds past the audio. Check the recording if unexpected.")
    # ChartHash identifies the actual file. Scores exclude cosmetic movement.
    scoring = without_animation(chart_data)
    if "Vocals" in parts and len(parts) > 1:
        # Vocal percussion can change the end marker and beat track. Use the
        # original timeline for instruments, and the new one for singing.
        instrumental = source.pre_percussion_chart or scoring
        manifest["InstrumentalChartHash"] = file_hash(without_vocals(instrumental))
        vocals = source.pre_solo_chart or scoring
        if vocals != chart_data:
            manifest["VocalChartHash"] = file_hash(vocals)
    elif scoring != chart_data:
        manifest["InstrumentalChartHash"] = file_hash(scoring)
    prior = source.pre_percussion_solo_chart if source.pre_percussion_chart is not None else source.pre_solo_chart
    if prior is not None and parts.keys() - {"LeadGuitar", "Vocals"}:
        manifest["NonLeadInstrumentalChartHash"] = file_hash(without_vocals(prior) if "Vocals" in parts else prior)
    if "PowerByDifficulty" in manifest:
        # An edit to a lower tier can leave the shared STSG list unchanged.
        manifest["InstrumentalChartHash"] = file_hash(scoring + json_content(manifest["PowerByDifficulty"]))
    files = {"manifest.json": json_content(manifest), "chart.stsg": chart_data,
             "audio.sources.json": json_content({stem: [str(path) for path in value] if isinstance(value, tuple) else str(value)
                                                 for stem, value in audio_sources.items()})}
    return identifier, files, skipped_opens


def write_json(path, data):
    if path.name == CACHE_FILE:
        # Use the compact encoder for the large generated index. Compare exact
        # bytes because a change in source order affects duplicate priority.
        payload = (json.dumps(data, ensure_ascii=False, separators=(",", ":")) + "\n").encode("utf-8")
        if path.is_file() and path.read_bytes() == payload:
            return
    else:
        payload = json_content(data)
    descriptor, name = tempfile.mkstemp(prefix=".song-import-", suffix=".tmp", dir=path.parent)
    temporary = Path(name)
    try:
        with os.fdopen(descriptor, "wb") as stream:
            stream.write(payload)
            stream.flush()
            os.fsync(stream.fileno())
        temporary.replace(path)
    finally:
        temporary.unlink(missing_ok=True)


@contextmanager
def game_lock(game):
    with (game / ".Song Import.lock").open("a+b") as lock:
        lock.seek(0)
        if os.name == "nt":
            import msvcrt
            try:
                msvcrt.locking(lock.fileno(), msvcrt.LK_NBLCK, 1)
            except OSError as error:
                raise ValueError("Another song import or scan is running for this game folder") from error
        else:
            import fcntl
            try:
                fcntl.flock(lock, fcntl.LOCK_EX | fcntl.LOCK_NB)
            except BlockingIOError as error:
                raise ValueError("Another song import or scan is running for this game folder") from error
        yield


def configured_folders(game):
    path = game / FOLDERS_FILE
    if not path.is_file():
        return []
    data = json.loads(path.read_text(encoding="utf-8-sig"))
    if not isinstance(data, list) or not all(isinstance(folder, str) and Path(folder).is_absolute() for folder in data):
        raise ValueError(f"{FOLDERS_FILE} must be a JSON array of absolute folder paths")
    return [Path(folder) for folder in data]


def path_key(path):
    return os.path.normcase(str(path.resolve()))


def ignored_open_note_message(count):
    noun = "note" if count == 1 else "notes"
    return f"Ignored {count} open {noun}."


def edit_folders(game, add, remove):
    folders = configured_folders(game)
    if add:
        folder = add.resolve(strict=True)
        if not folder.is_dir():
            raise ValueError(f"Choose a directory to scan: {folder}")
        if path_key(folder) not in {path_key(existing) for existing in folders}:
            folders.append(folder)
        write_json(game / FOLDERS_FILE, list(map(str, folders)))
    elif remove:
        folders = [folder for folder in folders if path_key(folder) != path_key(remove)]
        write_json(game / FOLDERS_FILE, list(map(str, folders)))
    print("\n".join(map(str, folders)) if folders else "No source folders configured.")


def scan_sources(game, folders, cancelled, stamps):
    visited = set()
    cache_path = (game / "CustomSongs").resolve()
    for root in folders:
        if cancelled():
            return
        root = root.resolve()
        if not root.is_dir():
            yield root, f"Source folder is unavailable: {root}"
            continue
        if root.is_relative_to(cache_path):
            yield root, f"Choose a source folder outside the compiled CustomSongs cache: {root}"
            continue
        # The root has been resolved. Never descend into links or junctions, so
        # each directory name and its file metadata come from the same listing.
        pending = [root]
        while pending:
            if cancelled():
                return
            folder = pending.pop()
            key = os.path.normcase(str(folder))
            if key in visited:
                continue
            visited.add(key)
            if folder == cache_path:
                continue
            children, files = [], []
            try:
                with os.scandir(folder) as entries:
                    for entry in entries:
                        if entry.is_dir(follow_symlinks=False):
                            if not getattr(entry, "is_junction", lambda: False)():
                                children.append(entry.name)
                        elif not entry.is_symlink() or entry.is_file():
                            files.append(entry)
            except OSError as error:
                yield folder, str(error)
                continue
            pending.extend(folder / name for name in sorted(children, reverse=True))
            names = {entry.name.casefold() for entry in files}
            if "song.ini" in names and {"notes.chart", "notes.mid"}.intersection(names):
                try:
                    stamps[key] = entry_stamp(files)
                except OSError:
                    pass  # Retry during import so the failure is attributed to this song.
                yield folder, None


def read_cache(game):
    cache_file = game / CACHE_FILE
    if not cache_file.is_file():
        return {}
    try:
        data = json.loads(cache_file.read_text(encoding="utf-8"))
        records = data.get("sources")
        version = data.get("version")
        if version in (4, CACHE_VERSION) and isinstance(records, dict):
            return records
        if version in (1, 2, 3) and isinstance(records, dict):
            # Keep ownership for older packages while rechecking their charts with the current parser.
            return {key: {field: value for field, value in record.items()
                          if field not in ("quick_stamp", "fingerprint")}
                    for key, record in records.items() if isinstance(record, dict)}
    except (ValueError, AttributeError):
        pass
    return {}


def source_fingerprint(paths, audio_identity, chart_checksums=None):
    digest = hashlib.sha256()
    for path in paths:
        digest.update(path.name.encode("utf-8") + b"\0")
        with path.open("rb") as stream:
            if chart_checksums is not None and path.name in CHART_FILES:
                # Clone Hero identifies charts by raw MD5. Keep the existing
                # cache fingerprint intact and read each dependency only once.
                checksum = hashlib.md5(usedforsecurity=False)
                content = hashlib.sha256()
                while block := stream.read(256 * 1024):
                    checksum.update(block)
                    content.update(block)
                chart_checksums[path.name] = checksum.hexdigest()
            else:
                content = hashlib.file_digest(stream, "sha256")
            digest.update(content.digest())
    digest.update(json_content(audio_identity))
    return digest.hexdigest()


def directory_stamp(folder):
    with os.scandir(folder) as entries:
        return entry_stamp(entries)


def entry_stamp(entries):
    stamps = []
    numbered = 0
    backings = 0
    roles = set()
    check_stems = False
    has_instrument = False
    for entry in entries:
        filename = entry.name.casefold()
        stem, extension = os.path.splitext(filename)
        if filename not in ("song.ini", "notes.chart", "notes.mid") and extension not in SUPPORTED_EXTENSIONS:
            continue
        if entry.is_file():
            details = entry.stat()
            stamps.append((entry.name, details.st_size, details.st_mtime_ns))
            if extension not in SUPPORTED_EXTENSIONS:
                continue
            if stem == "song":
                backings += 1
            elif match := NUMBERED_VOCALS.fullmatch(stem):
                has_instrument = True
                if int(match[1]) in VOCAL_PARTS:
                    check_stems = True
                else:
                    numbered += 1
            elif stem in STEM_FILES or (match := NUMBERED_DRUM.fullmatch(stem)):
                has_instrument = True
                role = stem if stem in STEM_FILES else int(match[1])
                check_stems |= role in roles
                roles.add(role)
    stamp = hashlib.sha256(json_content(sorted(stamps)))
    if check_stems:
        # Revisit only folders affected by the new numbered vocals and
        # same-role selection rules. All other warm cache stamps stay valid.
        stamp.update(b"stem-priority-1")
    return stamp.hexdigest(), numbered, backings > 1, has_instrument


def stamp_with_backing(stamp, backing):
    return hashlib.sha256(json_content([stamp, backing])).hexdigest() if backing is not None else stamp


def record_identifier(record):
    if not isinstance(record, dict):
        return None
    identifier = record.get("id")
    return identifier if isinstance(identifier, str) and EXPLICIT_ID.fullmatch(identifier) else None


def cached_package_exists(record, custom_root):
    identifier = record_identifier(record)
    if not identifier:
        return False
    sizes = record.get("sizes")
    if not isinstance(sizes, dict):
        return False
    try:
        with os.scandir(os.path.join(custom_root, identifier)) as entries:
            found = {item.name for item in entries if item.name in PACKAGE_FILES and item.is_file()
                     and item.stat().st_size == sizes.get(item.name)}
        return len(found) == len(PACKAGE_FILES)
    except (FileNotFoundError, NotADirectoryError):
        return False


def package_matches_record(record, custom_root):
    identifier = record_identifier(record)
    if not identifier:
        return False
    package = custom_root / identifier
    if not package.is_dir() or package.is_symlink() or package.resolve() != custom_root.resolve() / identifier:
        return False
    return package_files_match(record, package)


def package_files_match(record, package):
    files = tuple(package.iterdir())
    hashes = record.get("hashes")
    sizes = record.get("sizes")
    if set(file.name for file in files) != set(PACKAGE_FILES) or not isinstance(hashes, dict) or not isinstance(sizes, dict):
        return False
    return all(file.is_file() and not file.is_symlink() and file.stat().st_size == sizes.get(file.name)
               and hashlib.sha256(file.read_bytes()).hexdigest() == hashes.get(file.name) for file in files)


def package_is_owned(record, custom_root):
    return isinstance(record, dict) and record.get("managed") is True and package_matches_record(record, custom_root)


def plain_path(path, kind):
    attrs = path.lstat()
    return kind(attrs.st_mode) and not (getattr(attrs, "st_file_attributes", 0) & stat.FILE_ATTRIBUTE_REPARSE_POINT)


def invalidate_identical(data_root, identifier=None):
    """A partial or interrupted scan must never leave stale hidden copies."""
    path = data_root / IDENTICAL_FILE
    if identifier and path.is_file():
        try:
            index = json.loads(path.read_bytes())
            if index["version"] == IDENTICAL_VERSION:
                groups = [group for group in index["groups"] if all(item["id"] != identifier for item in group)]
                if len(groups) != len(index["groups"]):
                    write_json(path, {"version": IDENTICAL_VERSION, "groups": groups})
                return
        except (OSError, ValueError, KeyError, TypeError):
            pass
    path.unlink(missing_ok=True)


def raw_chart_md5(path):
    with path.open("rb") as stream:
        return hashlib.file_digest(stream, lambda: hashlib.md5(usedforsecurity=False)).hexdigest()


def cached_chart_identity(folder, record):
    name, checksum = record.get("chart_file"), record.get("chart_md5")
    if name in CHART_FILES and isinstance(checksum, str) and re.fullmatch(r"[a-f0-9]{32}", checksum):
        return name, checksum
    # Upgrade a pre-checksum cache without recompiling single-chart folders.
    # With both formats present, re-run selection to resolve MIDI fallback.
    charts = [folder / name for name in CHART_FILES if (folder / name).is_file()]
    if len(charts) == 1:
        return charts[0].name, raw_chart_md5(charts[0])
    return None


def identical_groups(cache, custom_root, cancelled):
    buckets = {}
    for key, record in cache.items():
        if not isinstance(record, dict):
            continue
        checksum = record.get("chart_md5")
        if isinstance(checksum, str) and record.get("chart_file") in CHART_FILES:
            buckets.setdefault(checksum, []).append((key, record))
    groups = []
    for checksum, candidates in buckets.items():
        if len(candidates) < 2:
            continue
        items = []
        for key, record in candidates:
            if cancelled():
                return []
            try:
                # Verify only potential matches. A stale stamp or changed
                # package must never hide a different chart on a warm scan.
                chart = Path(key) / record["chart_file"]
                if (not plain_path(chart.parent, stat.S_ISDIR) or not plain_path(chart, stat.S_ISREG)
                        or raw_chart_md5(chart) != checksum or not package_is_owned(record, custom_root)):
                    continue
                hashes = record["hashes"]
                items.append({"id": record["id"], "manifest": hashes["manifest.json"],
                              "chart": hashes["chart.stsg"], "audio": hashes["audio.sources.json"]})
            except (OSError, ValueError, TypeError, KeyError, RuntimeError):
                continue  # Unavailable or unverifiable copies stay visible.
        if len(items) > 1 and len({item["id"] for item in items}) == len(items):
            groups.append(items)
    return groups


def recover_interrupted_packages(cache, custom_root):
    """Restore a verified previous package if a crash interrupted its directory swap."""
    try:
        if not plain_path(custom_root, stat.S_ISDIR):
            return
        staged = [entry for entry in custom_root.iterdir() if entry.name.startswith(".import-")]
    except OSError:
        return
    if not staged:
        return

    missing = {}
    for record in cache.values():
        identifier = record_identifier(record)
        if identifier is None or record.get("managed") is not True or os.path.lexists(custom_root / identifier):
            continue
        hashes, sizes = record.get("hashes"), record.get("sizes")
        if isinstance(hashes, dict) and isinstance(sizes, dict):
            digest, size = hashes.get("manifest.json"), sizes.get("manifest.json")
            if isinstance(digest, str) and type(size) is int:
                missing.setdefault((size, digest), []).append(record)
    if not missing:
        return

    manifest_sizes = {size for size, _ in missing}
    recoverable = {}
    for staging in staged:
        previous = staging / "old"
        manifest = previous / "manifest.json"
        try:
            if not plain_path(staging, stat.S_ISDIR) or not plain_path(previous, stat.S_ISDIR):
                continue
            if not plain_path(manifest, stat.S_ISREG):
                continue
            size = manifest.stat().st_size
            if size not in manifest_sizes:
                continue
            with manifest.open("rb") as stream:
                key = size, hashlib.file_digest(stream, "sha256").hexdigest()
            records = missing.get(key, ())
            if not records or not all(plain_path(previous / name, stat.S_ISREG) for name in PACKAGE_FILES):
                continue
            for record in records:
                if package_files_match(record, previous):
                    recoverable.setdefault(record["id"], set()).add(previous)
        except OSError:
            continue

    for identifier, candidates in recoverable.items():
        target = custom_root / identifier
        if len(candidates) != 1 or os.path.lexists(target):
            continue
        previous, = candidates
        try:
            previous.rename(target)
        except OSError:
            # Leave the staging directory in place if verification cannot lead to a safe rename.
            continue


def replay_journal(file, cache, custom_root, choices):
    choices_changed = False
    if not file.is_file():
        return choices_changed
    with file.open(encoding="utf-8") as stream:
        for line in stream:
            try:
                entry = json.loads(line)
                key, record = entry["key"], entry["record"]
                if Path(key).is_absolute() and package_matches_record(record, custom_root):
                    choices_changed |= apply_install(cache, choices, key, record,
                                                     entry.get("backing"), entry.get("moved_from"))
            except (KeyError, TypeError, ValueError):
                continue
    return choices_changed


def apply_install(cache, choices, key, record, backing, moved_from):
    cache[key] = record
    choices_changed = False
    if isinstance(moved_from, str) and moved_from != key and Path(moved_from).is_absolute():
        previous = cache.get(moved_from)
        if previous is None or record_identifier(previous) == record_identifier(record):
            cache.pop(moved_from, None)
            choices_changed = choices.pop(moved_from, None) is not None
    if valid_backing_choice(backing) and choices.get(key) != backing:
        choices[key] = backing
        choices_changed = True
    return choices_changed


@dataclass
class PendingInstall:
    key: str
    record: dict
    files: dict
    owned: bool
    backing: str | None
    moved_from: str | None
    progress: dict
    cached_id: str | None


def journal_installs(file, batch):
    # Persist every intent before swapping any directory. Recovery verifies each
    # package independently, including when only part of a batch was installed.
    entries = [{"key": item.key, "record": item.record, "backing": item.backing, "moved_from": item.moved_from}
               for item in batch if item.record["managed"] or item.backing is not None]
    if not entries:
        return
    with file.open("a", encoding="utf-8", newline="\n") as stream:
        stream.write("\n")
        for entry in entries:
            stream.write(json.dumps(entry, ensure_ascii=True, separators=(",", ":")) + "\n")
        stream.flush()
        os.fsync(stream.fileno())


def scan_record_is_stale(key, folders, protected, discovered):
    if key in discovered:
        return False
    origin = Path(key)
    if not origin.is_absolute():
        return False
    if not any(origin.is_relative_to(folder) for folder in folders):
        return True
    if any(origin.is_relative_to(folder) for folder in protected):
        return False
    if origin.is_dir():
        try:
            if any((origin / name).exists() for name in ("song.ini", "notes.chart", "notes.mid")):
                return False
        except OSError:
            return False
    return True


def source_is_missing(origin):
    try:
        origin.stat()
    except FileNotFoundError:
        try:
            return Path(origin.anchor).is_dir()
        except OSError:
            pass
    except OSError:
        pass
    return False


def relocation_candidates(stamps, cache, stale, stale_owners, choices, protected, cancelled):
    old_by_stamp = {}
    saved_backings = set()
    for key, record in stale.items():
        if cancelled():
            return {}
        identifier = record_identifier(record)
        if stale_owners.get(identifier) is not record:
            continue
        origin = Path(key)
        # An unreadable location or an original still present in an unselected
        # library cannot establish that a copy belongs to the previous record.
        if any(origin.is_relative_to(folder) for folder in protected) or not source_is_missing(origin):
            continue
        stamp = record.get("quick_stamp")
        if not isinstance(stamp, str) or not isinstance(record.get("fingerprint"), str):
            continue
        backing = choices.get(key)
        saved_backings.add(backing)
        old_by_stamp.setdefault((stamp, backing), []).append(key)
    if not old_by_stamp:
        return {}

    matches = {}
    destinations = {}
    for key, (raw_stamp, _, _, _) in stamps.items():
        if cancelled():
            return {}
        if key in cache:
            continue
        chosen = choices.get(key)
        backings = (chosen,) if chosen is not None else saved_backings
        candidates = [origin for backing in backings
                      for origin in old_by_stamp.get((stamp_with_backing(raw_stamp, backing), backing), ())]
        if candidates:
            matches[key] = candidates
            for origin in candidates:
                destinations[origin] = destinations.get(origin, 0) + 1
    moves = {key: candidates[0] for key, candidates in matches.items()
             if len(candidates) == 1 and destinations[candidates[0]] == 1}
    return moves


def matches_relocated_source(record, origin, custom_root, dependencies, audio_identity):
    if not source_is_missing(Path(origin)):
        return False
    package = custom_root / record["id"]
    try:
        remembered = json.loads((package / "audio.sources.json").read_text(encoding="utf-8"))
        first = next(iter(remembered.values()))
        folder = Path(first[0] if isinstance(first, list) else first).parent
        if not folder.is_absolute() or path_key(folder) != origin:
            return False
    except (AttributeError, IndexError, OSError, StopIteration, TypeError, ValueError):
        return False

    def rebase(identity):
        path, size, modified = identity
        return str(folder / Path(path).name), size, modified

    rebased = {stem: tuple(map(rebase, entry)) if isinstance(entry[0], tuple) else rebase(entry)
               for stem, entry in audio_identity.items()}
    return source_fingerprint(dependencies, rebased) == record["fingerprint"]


def remove_owned_package(record, custom_root):
    if not package_is_owned(record, custom_root):
        return False
    target = custom_root / record["id"]
    holding = Path(tempfile.mkdtemp(prefix=".retired-", dir=custom_root))
    retired = holding / "package"
    try:
        target.rename(retired)
        for name in PACKAGE_FILES:
            (retired / name).unlink()
        retired.rmdir()
    finally:
        if not retired.exists():
            holding.rmdir()
    return True


def emit_progress(progress_json, event, **details):
    if progress_json:
        print(json.dumps({"event": event, **details}, ensure_ascii=True), flush=True)


def report_chart_warnings(current, warnings, progress_json):
    if not isinstance(warnings, list) or not warnings:
        return
    details = "\n".join(warning for warning in warnings if isinstance(warning, str))
    if not details:
        return
    if "warning" in current:
        current["warning"] += "\n" + details
    else:
        current["warning"] = details
    if not progress_json:
        print(f"{current['path']}: {details}", file=sys.stderr, flush=True)


def backing_options(folder):
    try:
        names = (path.name for path in folder.iterdir()
                 if valid_backing_choice(path.name) and path.is_file() and path.resolve().parent == folder)
        return sorted(names, key=backing_rank)
    except (OSError, RuntimeError):
        return []


def ignored_audio(record):
    return any(str(message).startswith(("Ignored split drum audio:", "Ignored unreadable optional ",
                                        "Skipped unreadable ")) for message in record.get("chart_warnings") or ())


def needs_stem_refresh(folder, record, has_instrument):
    if record.get("stem_policy") == STEM_POLICY:
        return False
    if ignored_audio(record):
        return True
    if not has_instrument or record.get("chart_file") != "notes.chart":
        return False
    # Older caches do not record which conventional stems were claimed by
    # another role. Check only ASCII stream names, including UTF-16 headers.
    with (folder / "notes.chart").open("rb") as stream:
        header = stream.read(16384).replace(b"\0", b"").decode("latin-1").casefold()
    song = header.partition("[song]")[2].partition("}")
    if not song[1]:
        return True  # The header is incomplete. Let the regular parser decide.
    for line in song[0].splitlines():
        key, _, value = line.partition("=")
        if key.strip() in STEM_FILES.values():
            path = Path(value.strip().strip('"'))
            role, slot = stem_slot(path)
            if role in STEM_FILES and (key.strip() != STEM_FILES[role]
                                       or (role == "vocals" and slot in VOCAL_PARTS
                                           and path.parent == Path(".") and not (folder / path).is_file())):
                return True
    return False


def prepare_import(folder, backing, record, inspector, *, reuse=False, move=None):
    """Read and compile one song. Only the scan coordinator may write the index."""
    source, ini, ini_file, chart_file, audio_sources = open_song(folder, backing=backing, inspector=inspector)
    audio_identity = audio_file_identity(audio_sources)
    alternative = chart_file.with_name("notes.mid" if chart_file.suffix.casefold() == ".chart" else "notes.chart")
    has_two_charts = alternative.is_file()
    dependencies = (ini_file, chart_file, alternative) if has_two_charts else (ini_file, chart_file)
    if move and not matches_relocated_source(record, *move, dependencies, audio_identity):
        return None
    checksums = {}
    fingerprint = source_fingerprint(dependencies, audio_identity, checksums)
    if (reuse and not has_two_charts and record.get("fingerprint") == fingerprint
            and (record.get("drum_reader_version") == DRUM_READER_VERSION or not source.has_drums)
            and not ignored_audio(record)
            and all(warning in (record.get("chart_warnings") or ()) for warning in source.warnings
                    if warning.startswith("Ignored split drum audio:"))):
        return fingerprint, None, (), (chart_file.name, checksums[chart_file.name])
    package, selected = build_package(source, ini, chart_file, audio_sources, audio_identity,
                                      inspector, record_identifier(record), backing=backing)
    return fingerprint, package, source.warnings, (selected.name, checksums[selected.name])


def prepare_in_worker(game_root, folder, backing, record):
    # Native audio handles must never cross process boundaries.
    try:
        with AudioInspector(game_root) as inspector:
            return prepare_import(folder, backing, record, inspector)
    except (configparser.Error, InvalidOperation, EOFError) as error:
        # Some parser exceptions cannot be reconstructed by multiprocessing.
        raise ValueError(str(error)) from None


def preserve_score_revisions(target, identifier, files, *, same_source):
    """A scanner update does not invalidate scores for the same source chart."""
    previous = json.loads((target / "manifest.json").read_bytes())
    manifest = json.loads(files["manifest.json"])
    if not same_source:
        # A chart edit that only changes hand or drum motion is cosmetic.
        if (previous.get("PowerByDifficulty") != manifest.get("PowerByDifficulty")
                or without_animation((target / "chart.stsg").read_bytes()) != without_animation(files["chart.stsg"])):
            return
    # Resolve the same fallback keys as Package.RevisionFor. ChartHash always
    # describes the current file, even if the score keys came from an older scan.
    def revisions(data):
        chart = data["Songs"][identifier]["Chart"]["ChartHash"]
        lead = data.get("InstrumentalChartHash", chart)
        return (data.get("VocalChartHash", chart), lead, data.get("NonLeadInstrumentalChartHash", lead))

    if revisions(previous) != revisions(manifest):
        vocals, lead, other = revisions(previous)
        manifest["InstrumentalChartHash"] = lead
        if "Vocals" in manifest["Songs"][identifier]["Difficulty"]:
            manifest["VocalChartHash"] = vocals
        if other != lead or "NonLeadInstrumentalChartHash" in manifest:
            manifest["NonLeadInstrumentalChartHash"] = other
        files["manifest.json"] = json_content(manifest)


def current_chart_reader(record, folder):
    # Only MIDI carries playable vocals. A previous text import is still current.
    if not isinstance(record, dict):
        return False
    version = record.get("chart_reader_version")
    return version == CHART_READER_VERSION or (version == 10 and record.get("chart_file") == "notes.chart")


def needs_drum_refresh(record, custom_root):
    version = record.get("drum_reader_version")
    if version == DRUM_READER_VERSION:
        return False
    # Only drum charts need to refresh their kick flags. Other parts can
    # reuse the previous reader's verified packages.
    identifier = record_identifier(record)
    if version != DRUM_READER_VERSION - 1 or not identifier:
        return True
    try:
        data = (custom_root / identifier / "manifest.json").read_bytes()
        if hashlib.sha256(data).hexdigest() != record["hashes"]["manifest.json"]:
            return True
        parts = json.loads(data)["Songs"][identifier]["Difficulty"]
        return not isinstance(parts, dict) or "Drums" in parts or "ProDrums" in parts
    except (KeyError, TypeError, ValueError, OSError):
        return True


def scan_jobs(sources, cache, choices, moves, game_root, cancelled, *, drum_refresh=None):
    """Bound both the number of compilers and the amount of queued chart data."""
    workers = min(4, (os.cpu_count() or 1) // 2)
    if not game_root or workers < 2 or len(sources) < 16:
        for folder, key in sources:
            yield folder, key, None
        return

    from multiprocessing import get_context

    # Moves and small edits retain the coordinator's ownership and fingerprint checks.
    def needs_compile(folder, key, *, estimate=False):
        if key in moves:
            return False
        record = cache.get(key)
        if estimate and (not record or record.get("chart_reader_version") != CHART_READER_VERSION):
            return True
        if not current_chart_reader(record, folder):
            return True
        # Defer one-time manifest reads until the job enters the bounded queue.
        if drum_refresh is None or record.get("drum_reader_version") == DRUM_READER_VERSION:
            return False
        return estimate or drum_refresh(key)

    if sum(needs_compile(folder, key, estimate=True) for folder, key in sources) < 16:
        for folder, key in sources:
            yield folder, key, None
        return

    pool = None
    pending = deque()
    serial = False
    try:
        for folder, key in sources:
            if cancelled():
                return
            task = None
            if not serial and needs_compile(folder, key):
                try:
                    if pool is None:
                        pool = ProcessPoolExecutor(max_workers=workers, mp_context=get_context("spawn"))
                    task = pool.submit(prepare_in_worker, game_root, folder, choices.get(key), cache.get(key))
                except (OSError, RuntimeError):
                    serial = True
            pending.append((folder, key, task))
            if len(pending) >= workers * 2:
                yield pending.popleft()
        yield from pending
    finally:
        if pool is not None:
            pool.shutdown(wait=True, cancel_futures=True)


def scan(data_root, inspector, progress_json=False, cancel_file=None, *, retry_folder=None, backing_choice=None,
         game_root=None):
    def cancelled():
        return cancel_file is not None and cancel_file.exists()

    # Avoid a filesystem lookup for every folder and every cache hit. Writes,
    # removals and finalisation still check the cancellation marker directly.
    next_poll = 0

    def poll_cancel():
        nonlocal next_poll
        if cancel_file is None or (now := time.monotonic()) < next_poll:
            return False
        if cancelled():
            return True
        next_poll = now + 0.025
        return False

    if retry_folder is None:
        invalidate_identical(data_root)
    folders = configured_folders(data_root) if retry_folder is None else []
    choices = read_stem_choices(data_root)
    cache = read_cache(data_root)
    custom_root = data_root / "CustomSongs"
    journal = data_root / JOURNAL_FILE
    recover_interrupted_packages(cache, custom_root)
    choices_changed = replay_journal(journal, cache, custom_root, choices)
    sources = [(retry_folder.resolve(), path_key(retry_folder))] if retry_folder is not None else []
    if retry_folder is not None and (old_id := record_identifier(cache.get(sources[0][1]))):
        invalidate_identical(data_root, old_id)
    completed = {}
    stamps = {}
    warnings = []
    for folder, error in scan_sources(data_root, folders, poll_cancel, stamps):
        if error:
            warnings.append((folder, error))
        else:
            sources.append((folder, os.path.normcase(str(folder))))
            if len(sources) % 128 == 0:
                emit_progress(progress_json, "discovery", found=len(sources))
    root_paths = [Path(path_key(folder)) for folder in folders]
    protected = [Path(path_key(folder)) for folder, _ in warnings]
    discovered = {key for _, key in sources}
    stale = {} if retry_folder is not None or cancelled() else {
        key: value for key, value in cache.items() if scan_record_is_stale(key, root_paths, protected, discovered)
    }
    stale_owners = {record_identifier(value): value for value in stale.values()
                    if package_is_owned(value, custom_root)}
    moves = relocation_candidates(stamps, cache, stale, stale_owners, choices, protected, cancelled)
    pending_moves = set(moves.values())
    imported = unchanged = failed = removed = skipped_opens = numbered_folders = unsupported_stems = 0
    batch = []
    batch_bytes = 0
    batch_started = 0

    def report_failure(current, error, cached_id, backing):
        nonlocal failed
        if not progress_json:
            print(f"{current['path']}: {error}", file=sys.stderr, flush=True)
        if isinstance(error, BackingChoiceError):
            current.update(issueCode=error.code, backingChoices=error.candidates)
        elif valid_backing_choice(backing) and len(options := backing_options(Path(current["path"]))) > 1:
            current.update(issueCode="backing_retry_failed", backingChoices=options)
        if cached_id:
            current["cachedId"] = cached_id
        emit_progress(progress_json, "song", **current, status="failed", error=str(error))
        failed += 1

    def flush_batch():
        nonlocal imported, unchanged, skipped_opens, choices_changed, batch_bytes
        if not batch:
            return
        batch_bytes = 0
        try:
            journal_installs(journal, batch)
        except OSError as error:
            for item in batch:
                report_failure(item.progress, error, item.cached_id, item.backing or choices.get(item.key))
            batch.clear()
            return
        for item in batch:
            if cancelled():
                break
            identifier = item.record["id"]
            try:
                target, status = install_package(custom_root, identifier, item.files, item.owned)
            except (OSError, ValueError) as error:
                report_failure(item.progress, error, item.cached_id, item.backing or choices.get(item.key))
                continue
            choices_changed |= apply_install(cache, choices, item.key, item.record, item.backing, item.moved_from)
            completed[item.key] = item.record
            stale_owners.pop(identifier, None)
            if item.moved_from is not None:
                stale.pop(item.moved_from)
                item.progress["movedFrom"] = item.moved_from
            skipped = item.record["skipped_open_notes"]
            skipped_opens += skipped
            report_chart_warnings(item.progress, item.record.get("chart_warnings"), progress_json)
            if status == "Imported":
                imported += 1
                if not progress_json:
                    print(f"Imported: {target}", flush=True)
            else:
                unchanged += 1
            emit_progress(progress_json, "song", **item.progress, id=identifier, skippedOpenNotes=skipped,
                          status="imported" if status == "Imported" else "unchanged")
        batch.clear()

    emit_progress(progress_json, "start", total=len(sources), folders=1 if retry_folder is not None else len(folders))
    for folder, error in warnings:
        if not progress_json:
            print(error, file=sys.stderr, flush=True)
        emit_progress(progress_json, "song", total=len(sources), path=str(folder), status="failed", error=error)
        failed += 1

    # Share each upgrade decision between the worker queue and the install loop.
    @lru_cache
    def drum_refresh(key):
        return needs_drum_refresh(cache[key], custom_root)

    jobs = scan_jobs(sources, cache, choices, moves, game_root, poll_cancel, drum_refresh=drum_refresh)
    for index, (folder, key, task) in enumerate(jobs, 1):
        if poll_cancel():
            break
        current = {"index": index, "total": len(sources), "path": str(folder)}
        record = None
        cached = False
        backing = None
        try:
            current["retryable"] = retry_folder is None or (
                (folder / "song.ini").is_file()
                and any((folder / name).is_file() for name in ("notes.chart", "notes.mid"))
            )
            record = cache.get(key)
            cached = cached_package_exists(record, custom_root)
            backing = backing_choice if backing_choice is not None else choices.get(key)
            if backing_choice is not None and not valid_backing_choice(backing_choice):
                raise ValueError("Choose a supported song audio filename from this folder.")
            raw_stamp, numbered, multiple_backings, has_instrument = (
                stamps[key] if key in stamps else directory_stamp(folder))
            quick_stamp = stamp_with_backing(raw_stamp, backing)
            if numbered:
                numbered_folders += 1
                unsupported_stems += numbered
                current["unsupportedNumberedStems"] = numbered
                current["warning"] = "Only numbered vocal stems 1 and 2 are selected automatically."
            checked_chart = cached and current_chart_reader(record, folder)
            checked_drums = checked_chart and not drum_refresh(key)
            moved_from = moves.get(key)
            original_backing = backing
            if moved_from is not None:
                backing = choices.get(moved_from)
                record = stale[moved_from]
                cached = True
            prepared = None
            # Only recheck automatic multi-file choices made by the older picker.
            automatic = multiple_backings and backing is None
            if (retry_folder is None and checked_chart and checked_drums and record.get("quick_stamp") == quick_stamp
                    and (not automatic or record.get("backing_policy") == BACKING_POLICY)
                    and not needs_stem_refresh(folder, record, has_instrument or multiple_backings)):
                identity = cached_chart_identity(folder, record)
                if identity:
                    prepared = record.get("fingerprint"), None, (), identity
            elif task is not None:
                try:
                    prepared = task.result()
                except BrokenProcessPool:
                    pass  # The serial path below can finish if a worker could not start.
            if prepared is None:
                prepared = prepare_import(folder, backing, record, inspector,
                                          reuse=retry_folder is None and checked_chart,
                                          move=(moved_from, custom_root) if moved_from else None)
            if prepared is None:
                pending_moves.discard(moved_from)
                moved_from = None
                record = None
                cached = False
                backing = original_backing
                prepared = prepare_import(folder, backing, record, inspector)
            quick_stamp = stamp_with_backing(raw_stamp, backing)
            fingerprint, package, chart_warnings, (chart_name, checksum) = prepared
            if multiple_backings:
                # Keep the manual override in Scan Issues, including on a cached scan.
                audio_map = (package[1]["audio.sources.json"] if package is not None else
                             (custom_root / record["id"] / "audio.sources.json").read_bytes())
                selected = Path(json.loads(audio_map).get("song", "")).name
                options = backing_options(folder)
                if selected in options and len(options) > 1:
                    current["backingChoices"] = [selected, *(name for name in options if name != selected)]
                    current["warning"] = f"Using {selected} for backing audio. Choose another file to switch." + (
                        "\n" + current["warning"] if "warning" in current else "")
            if package is None:
                flush_batch()
                record["quick_stamp"] = quick_stamp
                record["chart_file"], record["chart_md5"] = chart_name, checksum
                # Each legacy record is marked separately so a cancelled scan leaves unvisited charts eligible.
                record["chart_reader_version"] = CHART_READER_VERSION
                record["drum_reader_version"] = DRUM_READER_VERSION
                record["stem_policy"] = STEM_POLICY
                if multiple_backings and backing is None:
                    record["backing_policy"] = BACKING_POLICY
                unchanged += 1
                skipped = record.get("skipped_open_notes", 0)
                if type(skipped) is int and skipped >= 0:
                    skipped_opens += skipped
                report_chart_warnings(current, record.get("chart_warnings"), progress_json)
                completed[key] = record
                emit_progress(progress_json, "song", **current, status="unchanged", id=record["id"], skippedOpenNotes=skipped)
                continue
            identifier, files, skipped = package
            if cancelled():
                break
            # Resolve duplicate IDs in folder order before evaluating ownership.
            if any(item.record["id"] == identifier for item in batch):
                flush_batch()
            verified = record_identifier(record) == identifier and package_is_owned(record, custom_root)
            owned = verified or identifier in stale_owners
            target = custom_root / identifier
            if verified and record.get("chart_file") == chart_name:
                preserve_score_revisions(target, identifier, files, same_source=record.get("chart_md5") == checksum)
            next_record = {"id": identifier, "fingerprint": fingerprint, "quick_stamp": quick_stamp,
                           "stem_policy": STEM_POLICY,
                           "chart_file": chart_name, "chart_md5": checksum,
                           "chart_reader_version": CHART_READER_VERSION, "drum_reader_version": DRUM_READER_VERSION,
                           "skipped_open_notes": skipped, "managed": owned or not target.exists(),
                           "hashes": {name: hashlib.sha256(content).hexdigest() for name, content in files.items()},
                           "sizes": {name: len(content) for name, content in files.items()}}
            if chart_warnings:
                next_record["chart_warnings"] = chart_warnings
            if multiple_backings and backing is None:
                next_record["backing_policy"] = BACKING_POLICY
            new_backing = backing_choice if backing_choice != choices.get(key) else None
            if moved_from is not None:
                new_backing = backing
            if (verified and moved_from is None and new_backing is None
                    and next_record["hashes"] == record["hashes"]):
                # An unchanged, verified package needs no swap or recovery intent.
                flush_batch()
                cache[key] = next_record
                skipped_opens += skipped
                unchanged += 1
                report_chart_warnings(current, chart_warnings, progress_json)
                completed[key] = next_record
                emit_progress(progress_json, "song", **current, status="unchanged", id=identifier, skippedOpenNotes=skipped)
                continue
            if not batch:
                batch_started = time.monotonic()
            batch.append(PendingInstall(key, next_record, files, owned, new_backing, moved_from, current,
                                        record_identifier(record) if cached else None))
            batch_bytes += sum(next_record["sizes"].values())
            if len(batch) >= 8 or batch_bytes >= 8 * 1024 * 1024 or time.monotonic() - batch_started >= 0.4:
                flush_batch()
        except (ValueError, OSError, configparser.Error, InvalidOperation, EOFError) as error:
            flush_batch()
            report_failure(current, error, record_identifier(record) if cached else None, backing)
    flush_batch()
    retained_ids = {record_identifier(value) for key, value in cache.items() if key not in stale}
    for key, record in stale.items():
        if cancelled():
            break
        if key in pending_moves:
            continue
        identifier = record_identifier(record)
        try:
            if identifier not in retained_ids and remove_owned_package(record, custom_root):
                removed += 1
                if not progress_json:
                    print(f"Removed cached song: {identifier}", flush=True)
                emit_progress(progress_json, "song", total=len(sources), path=key, status="removed", id=identifier)
            cache.pop(key, None)
        except OSError as error:
            if not progress_json:
                print(f"Could not remove the cached song for {key}: {error}", file=sys.stderr, flush=True)
            emit_progress(progress_json, "song", total=len(sources), path=key, status="failed", error=str(error))
            failed += 1
    # Persist successful discovery order for focused retries. Retain failed
    # packages for recovery, but keep them out of any rebuilt duplicate index.
    if retry_folder is None and not cancelled():
        cache = {**completed, **cache}
        for key, record in cache.items():
            if key not in completed and isinstance(record, dict):
                record.pop("chart_md5", None)
    write_json(data_root / CACHE_FILE, {"version": CACHE_VERSION, "sources": cache})
    if choices_changed:
        write_json(data_root / STEM_CHOICES_FILE, choices)
    journal.unlink(missing_ok=True)
    if (retry_folder is None or completed) and not cancelled():
        groups = identical_groups(cache, custom_root, cancelled)
        if not cancelled():
            try:
                write_json(data_root / IDENTICAL_FILE, {"version": IDENTICAL_VERSION, "groups": groups})
            except OSError:
                pass  # Optional index. Leave all packages visible if it cannot be saved.
    was_cancelled = cancelled()
    if retry_folder is None and was_cancelled:
        invalidate_identical(data_root)
    if not progress_json:
        counts = f"Imported {imported}, unchanged {unchanged}, removed {removed}, failed {failed}."
        status = "cancelled" if was_cancelled else "complete"
        print(f"Scan {status}. {counts} {ignored_open_note_message(skipped_opens)}", flush=True)
        if numbered_folders:
            print(f"Found {unsupported_stems} unsupported numbered vocal stems across {numbered_folders} source folders.", flush=True)
    emit_progress(progress_json, "complete", imported=imported, unchanged=unchanged, failed=failed,
                  removed=removed, skippedOpenNotes=skipped_opens, cancelled=was_cancelled,
                  foldersWithUnsupportedNumberedStems=numbered_folders, unsupportedNumberedStems=unsupported_stems)
    return 2 if was_cancelled else int(failed > 0)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    commands = parser.add_subparsers(dest="command", required=True)
    importer = commands.add_parser("import", help="Import one song folder (also the default when dragging a folder)")
    importer.add_argument("song_folder", type=Path, help="Folder containing song.ini, notes.chart or notes.mid, and audio")
    importer.add_argument("--replace", action="store_true", help="Replace an existing package with the same custom ID")
    scanner = commands.add_parser("scan", help="Recursively scan configured source folders and update changed songs")
    retry = commands.add_parser("retry", help="Recheck one song folder and preserve other indexed songs")
    retry.add_argument("song_folder", type=Path, help="Folder containing song.ini, notes.chart or notes.mid, and audio")
    retry.add_argument("--backing", help="Persist a backing filename from this song folder and recheck it")
    for command in (scanner, retry):
        command.add_argument("--progress-json", action="store_true", help="Output one JSON progress event per line")
        command.add_argument("--cancel-file", type=Path, help="Stop safely once this externally managed marker exists")
    folders = commands.add_parser("folders", help="List or update directories to scan")
    changes = folders.add_mutually_exclusive_group()
    changes.add_argument("--add", type=Path, help="Add a source directory")
    changes.add_argument("--remove", type=Path, help="Remove a source directory from the configuration")
    changes.add_argument("--list", action="store_true", help="List source directories")
    for command in (importer, scanner, retry, folders):
        command.add_argument("--game", type=Path, help="Stage Tour installation containing StageTour.exe")
        command.add_argument("--data", type=Path, help="Writable song library location (defaults to the game folder)")
    arguments = sys.argv[1:]
    if arguments and arguments[0] not in {"import", "scan", "retry", "folders", "-h", "--help"}:
        arguments.insert(0, "import")
    args = parser.parse_args(arguments)
    for stream in (sys.stdout, sys.stderr):
        if hasattr(stream, "reconfigure"):
            stream.reconfigure(encoding="utf-8", errors="backslashreplace", line_buffering=True)
    try:
        game = game_path(args.game)
        data_root = args.data.resolve() if args.data else game
        data_root.mkdir(parents=True, exist_ok=True)
        with game_lock(data_root), AudioInspector(game) as inspector:
            if args.command == "folders":
                edit_folders(data_root, args.add, args.remove)
                return 0
            if args.command == "scan":
                return scan(data_root, inspector, args.progress_json, args.cancel_file, game_root=game)
            if args.command == "retry":
                return scan(data_root, inspector, args.progress_json, args.cancel_file,
                            retry_folder=args.song_folder, backing_choice=args.backing)
            backing = read_stem_choices(data_root).get(path_key(args.song_folder))
            source, ini, _, chart_file, audio_sources = open_song(args.song_folder, backing=backing, inspector=inspector)
            package, _ = build_package(source, ini, chart_file, audio_sources,
                                       audio_file_identity(audio_sources), inspector, backing=backing)
            identifier, files, skipped_opens = package
            invalidate_identical(data_root, identifier)
            target, status = install_package(data_root / "CustomSongs", identifier, files, args.replace)
    except (ValueError, OSError, configparser.Error, InvalidOperation, EOFError) as error:
        parser.exit(1, f"Song import failed: {error}\n")
    print(f"{status}: {target}")
    print(ignored_open_note_message(skipped_opens))
    report_chart_warnings({"path": str(args.song_folder)}, source.warnings, progress_json=False)
    _, numbered, _, _ = directory_stamp(args.song_folder)
    if numbered:
        print(f"Found {numbered} unsupported numbered vocal stems.")
    return 0


if __name__ == "__main__":
    from multiprocessing import freeze_support
    freeze_support()
    sys.exit(main())
