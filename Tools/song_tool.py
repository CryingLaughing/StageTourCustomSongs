"""Index conventional chart folders for Stage Tour using their original audio."""

import argparse
import base64
import configparser
from contextlib import contextmanager
from decimal import Decimal, InvalidOperation
import hashlib
import json
import os
from pathlib import Path
import re
import stat
import sys
import tempfile
import unicodedata

from audio_duration import duration_us as audio_duration_us
from chart_import import SourceChart, positive_or_zero
from fmod_audio import AudioInspector


SUPPORTED_EXTENSIONS = {".wav", ".ogg", ".opus", ".mp3", ".flac", ".aiff", ".aif"}
NUMBERED_DRUM = re.compile(r"drums_?([0-9]+)\Z", re.ASCII)
NUMBERED_VOCALS = re.compile(r"vocals_?[0-9]+\Z", re.ASCII)
MAX_DRUM_STEMS = 8
STEM_FILES = {
    "song": "musicstream", "guitar": "guitarstream", "bass": "bassstream", "rhythm": "rhythmstream",
    "keys": "keysstream", "drums": "drumstream", "vocals": "vocalstream", "crowd": "crowdstream",
    "count-in": "countinstream",
}
EXPLICIT_ID = re.compile(r"custom_[a-z0-9][a-z0-9_]{0,55}")
FOLDERS_FILE = "Song Folders.json"
CACHE_FILE = "Song Import Cache.json"
JOURNAL_FILE = "Song Import Journal.jsonl"
STEM_CHOICES_FILE = "Song Stem Choices.json"
PACKAGE_FILES = ("manifest.json", "chart.stsg", "audio.sources.json")
MIDI_TIMING_OPTIONS = {"hopo_frequency", "hopofreq", "eighthnote_hopo"}
CACHE_VERSION = 5
CHART_READER_VERSION = 3
DRUM_READER_VERSION = 2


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


class BackingChoiceError(ValueError):
    def __init__(self, message, code, candidates):
        super().__init__(message)
        self.code = code
        self.candidates = sorted(path.name for path in candidates)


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


def select_audio_sources(folder, source, backing=None):
    folder = folder.resolve()
    available = [path for path in folder.iterdir() if path.is_file() and path.suffix.casefold() in SUPPORTED_EXTENSIONS]
    selected = {}
    used = set()
    canonical_drums = False
    for stem, metadata_name in STEM_FILES.items():
        declared = source.metadata.get(metadata_name)
        matches = []
        if stem == "song" and backing is not None:
            candidates = [path for path in available if path.stem.casefold() == "song"]
            matches = [path for path in candidates if path.name == backing]
            if not matches:
                raise BackingChoiceError(f"The selected backing file {backing!r} is unavailable.",
                                         "unavailable_backing_choice", candidates)
        elif declared:
            relative = Path(declared)
            numbered_drum = stem == "drums" and NUMBERED_DRUM.fullmatch(relative.stem.casefold())
            if not numbered_drum and not relative.is_absolute() and relative.parent == Path("."):
                matches = [path for path in available if path.name.casefold() == relative.name.casefold()]
        if not matches:
            matches = [path for path in available if path.stem.casefold() == stem]
        if len(matches) > 1:
            names = ", ".join(sorted(path.name for path in matches))
            if stem == "song":
                raise BackingChoiceError(f"Multiple audio files match the song stem: {names}. Choose a backing file.",
                                         "ambiguous_backing", matches)
            raise ValueError(f"Multiple audio files match the {stem} stem: {names}. Keep one or choose it in [Song]")
        if matches:
            if stem == "drums":
                canonical_drums = True
            path = matches[0].resolve()
            if path.parent != folder:
                raise ValueError(f"Audio file resolves outside its song folder: {path}")
            identifier = path_key(path)
            if identifier not in used:
                selected[stem] = path
                used.add(identifier)
    if not canonical_drums:
        try:
            drums = split_drum_sources(folder, available, used)
            if drums:
                selected["drums"] = drums
        except ValueError as error:
            if not selected.keys() - {"crowd", "count-in"}:
                raise
            source.warn(f"Ignored split drum audio: {error}")
    if not selected.keys() - {"crowd", "count-in"}:
        raise ValueError("No original song or instrument audio was found. Supported formats are WAV, Ogg Vorbis, Ogg Opus, FLAC, MP3 and AIFF")
    return selected


def split_drum_sources(folder, available, used):
    by_number = {}
    for candidate in available:
        match = NUMBERED_DRUM.fullmatch(candidate.stem.casefold())
        if not match:
            continue
        number = int(match[1])
        path = candidate.resolve()
        if path.parent != folder:
            raise ValueError(f"{candidate.name!r} resolves outside its song folder")
        if number in by_number:
            names = sorted((by_number[number].name, candidate.name))
            raise ValueError(f"Both {names[0]!r} and {names[1]!r} are drum stem {number}")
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
        "Chart": {"Author": ini.get("charter") or ini.get("frets") or chart.get("charter") or artist,
                  "PreviewStart": preview, "PreviewEnd": preview_end, "AudioStart": 0,
                  "FileSize": len(chart_data) + audio_size, "ChartHash": file_hash(chart_data),
                  "AudioHash": file_hash(audio_identity)},
        "Difficulty": {"Band": 0, **{
            part: {("ExpertPlus" if name == "expert_plus" else name.title()): {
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


def open_song(folder, *, backing=None):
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
    audio_sources = select_audio_sources(folder, source, backing)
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
        return compile_package(source, ini, chart_file, audio_sources, audio_identity, inspector, previous_id)
    except ChartCompileError as chart_error:
        fallback, alternative = try_midi_chart(chart_file, ini, chart_error)
        try:
            fallback_audio = select_audio_sources(alternative.parent, fallback, backing)
            result = compile_package(fallback, ini, alternative, fallback_audio,
                                     audio_file_identity(fallback_audio), inspector, previous_id)
        except BackingChoiceError:
            raise
        except (ValueError, OSError, InvalidOperation, EOFError) as midi_error:
            raise ValueError(f"notes.chart failed ({chart_error}); notes.mid also failed ({midi_error})") from midi_error
        for warning in fallback.warnings:
            source.warn(warning)
        return result


def compile_package(source, ini, chart_file, audio_sources, audio_identity, inspector, previous_id):
    durations = {}
    split_error = None
    for stem, paths in audio_sources.items():
        split = isinstance(paths, tuple)
        lengths = []
        for path in paths if split else (paths,):
            try:
                length = audio_duration_us(path)
                lengths.append(inspector.duration_us(path) if length is None else length)
            except (OSError, ValueError) as error:
                if split:
                    split_error = f"Cannot read original split drums audio {path.name!r}: {error}"
                    source.warn(f"Ignored split drum audio: {split_error}")
                    break
                if stem in {"crowd", "count-in"}:
                    source.warn(f"Ignored unreadable optional {stem} audio {path.name!r}: {error}")
                    break
                raise ValueError(f"Cannot read original {stem} audio {path.name!r}: {error}") from error
        else:
            durations[stem] = max(lengths)
    duration_us = max((value for stem, value in durations.items() if stem not in {"crowd", "count-in"}), default=0)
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
    if len(durations) != len(audio_sources):
        audio_sources = {stem: audio_sources[stem] for stem in durations}
        audio_identity = {stem: audio_identity[stem] for stem in durations}
    audio_size = sum(sum(identity[1] for identity in audio_identity[stem]) if isinstance(value, tuple)
                     else audio_identity[stem][1] for stem, value in audio_sources.items())
    identifier, entry = manifest_entry(ini, source.metadata, chart_data, json_content(audio_identity),
                                       audio_size, duration_ms, bpm, parts, chart_file.parent, previous_id)
    manifest = {"Source": "Base", "Songs": {identifier: entry}, "Genres": {}}
    files = {"manifest.json": json_content(manifest), "chart.stsg": chart_data,
             "audio.sources.json": json_content({stem: [str(path) for path in value] if isinstance(value, tuple) else str(value)
                                                 for stem, value in audio_sources.items()})}
    return identifier, files, skipped_opens


def write_json(path, data):
    descriptor, name = tempfile.mkstemp(prefix=".song-import-", suffix=".tmp", dir=path.parent)
    temporary = Path(name)
    try:
        with os.fdopen(descriptor, "w", encoding="utf-8", newline="\n") as stream:
            json.dump(data, stream, ensure_ascii=False, indent=2)
            stream.write("\n")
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


def scan_sources(game, folders, cancelled):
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
        issues = []
        for directory, children, files in os.walk(root, onerror=issues.append):
            if cancelled():
                return
            folder = Path(directory)
            key = path_key(folder)
            if key in visited:
                children.clear()
                continue
            visited.add(key)
            children[:] = sorted(name for name in children if not ((child := folder / name).is_symlink()
                                 or getattr(child, "is_junction", lambda: False)() or child.resolve() == cache_path))
            names = {name.casefold() for name in files}
            if "song.ini" in names and {"notes.chart", "notes.mid"}.intersection(names):
                yield folder, None
        for issue in issues:
            yield Path(issue.filename or root), str(issue)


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


def source_fingerprint(paths, audio_identity):
    digest = hashlib.sha256()
    for path in paths:
        digest.update(path.name.encode("utf-8") + b"\0")
        with path.open("rb") as stream:
            digest.update(hashlib.file_digest(stream, "sha256").digest())
    digest.update(json_content(audio_identity))
    return digest.hexdigest()


def directory_stamp(folder):
    stamps = []
    numbered = 0
    with os.scandir(folder) as entries:
        for entry in entries:
            filename = entry.name.casefold()
            if filename not in ("song.ini", "notes.chart", "notes.mid") and Path(filename).suffix not in SUPPORTED_EXTENSIONS:
                continue
            if entry.is_file():
                stat = entry.stat()
                stamps.append((entry.name, stat.st_size, stat.st_mtime_ns))
                if NUMBERED_VOCALS.fullmatch(Path(filename).stem):
                    numbered += 1
    return hashlib.sha256(json_content(sorted(stamps))).hexdigest(), numbered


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
    package = custom_root / identifier
    return all((package / name).is_file() and (package / name).stat().st_size == sizes.get(name) for name in PACKAGE_FILES)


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


def journal_record(file, key, record, backing=None, moved_from=None):
    entry = {"key": key, "record": record}
    if backing is not None:
        entry["backing"] = backing
    if moved_from is not None:
        entry["moved_from"] = moved_from
    with file.open("a", encoding="utf-8", newline="\n") as stream:
        stream.write("\n" + json.dumps(entry, ensure_ascii=True, separators=(",", ":")) + "\n")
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


def relocation_candidates(sources, cache, stale, stale_owners, choices, protected, cancelled):
    old_by_stamp = {}
    saved_backings = set()
    for key, record in stale.items():
        if cancelled():
            return {}, {}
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
        return {}, {}

    stamps = {}
    matches = {}
    destinations = {}
    for folder in sources:
        if cancelled():
            return {}, {}
        key = path_key(folder)
        if key in cache:
            continue
        try:
            raw_stamp, numbered = directory_stamp(folder)
        except OSError:
            continue
        stamps[key] = (raw_stamp, numbered)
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
    return moves, stamps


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
        return sorted(path.name for path in folder.iterdir()
                      if valid_backing_choice(path.name) and path.is_file() and path.resolve().parent == folder)
    except (OSError, RuntimeError):
        return []


def scan(data_root, inspector, progress_json=False, cancel_file=None, *, retry_folder=None, backing_choice=None):
    def cancelled():
        return cancel_file is not None and cancel_file.exists()

    folders = configured_folders(data_root) if retry_folder is None else []
    choices = read_stem_choices(data_root)
    cache = read_cache(data_root)
    custom_root = data_root / "CustomSongs"
    journal = data_root / JOURNAL_FILE
    recover_interrupted_packages(cache, custom_root)
    choices_changed = replay_journal(journal, cache, custom_root, choices)
    sources = [retry_folder.resolve()] if retry_folder is not None else []
    warnings = []
    for folder, error in scan_sources(data_root, folders, cancelled):
        if error:
            warnings.append((folder, error))
        else:
            sources.append(folder)
    root_paths = [Path(path_key(folder)) for folder in folders]
    protected = [Path(path_key(folder)) for folder, _ in warnings]
    discovered = {path_key(folder) for folder in sources}
    stale = {} if retry_folder is not None or cancelled() else {
        key: value for key, value in cache.items() if scan_record_is_stale(key, root_paths, protected, discovered)
    }
    stale_owners = {record_identifier(value): value for value in stale.values()
                    if package_is_owned(value, custom_root)}
    moves, stamps = relocation_candidates(sources, cache, stale, stale_owners, choices, protected, cancelled)
    pending_moves = set(moves.values())
    imported = unchanged = failed = removed = skipped_opens = numbered_folders = unsupported_stems = 0
    emit_progress(progress_json, "start", total=len(sources), folders=1 if retry_folder is not None else len(folders))
    for folder, error in warnings:
        if not progress_json:
            print(error, file=sys.stderr, flush=True)
        emit_progress(progress_json, "song", total=len(sources), path=str(folder), status="failed", error=error)
        failed += 1
    for index, folder in enumerate(sources, 1):
        if cancelled():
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
            key = path_key(folder)
            record = cache.get(key)
            cached = cached_package_exists(record, custom_root)
            backing = backing_choice if backing_choice is not None else choices.get(key)
            if backing_choice is not None and not valid_backing_choice(backing_choice):
                raise ValueError("Choose a supported song audio filename from this folder.")
            raw_stamp, numbered = stamps[key] if key in stamps else directory_stamp(folder)
            quick_stamp = stamp_with_backing(raw_stamp, backing)
            if numbered:
                numbered_folders += 1
                unsupported_stems += numbered
                current["unsupportedNumberedStems"] = numbered
                current["warning"] = "Numbered vocal stems are not played by this version."
            chart_reader = record.get("chart_reader_version") if cached else None
            # Revalidate both chart timing and audio metadata once per source, including
            # legacy packages that had no skipped open notes or drum parts.
            checked_chart = chart_reader == CHART_READER_VERSION
            checked_drums = cached and record.get("drum_reader_version") == DRUM_READER_VERSION
            if retry_folder is None and checked_chart and checked_drums and record.get("quick_stamp") == quick_stamp:
                record["chart_reader_version"] = CHART_READER_VERSION
                unchanged += 1
                skipped = record.get("skipped_open_notes", 0)
                if type(skipped) is int and skipped >= 0:
                    skipped_opens += skipped
                report_chart_warnings(current, record.get("chart_warnings"), progress_json)
                emit_progress(progress_json, "song", **current, status="unchanged", id=record["id"], skippedOpenNotes=skipped)
                continue
            moved_from = moves.get(key)
            original_backing = backing
            if moved_from is not None:
                backing = choices.get(moved_from)
                record = stale[moved_from]
                cached = True
            while True:
                source, ini, ini_file, chart_file, audio_sources = open_song(folder, backing=backing)
                audio_identity = audio_file_identity(audio_sources)
                alternative = chart_file.with_name("notes.mid" if chart_file.suffix.casefold() == ".chart" else "notes.chart")
                has_two_charts = alternative.is_file()
                dependencies = (ini_file, chart_file, alternative) if has_two_charts else (ini_file, chart_file)
                if moved_from is None or matches_relocated_source(stale[moved_from], moved_from, custom_root,
                                                                  dependencies, audio_identity):
                    break
                pending_moves.discard(moved_from)
                moved_from = None
                record = None
                cached = False
                if backing == original_backing:
                    break
                backing = original_backing
            quick_stamp = stamp_with_backing(raw_stamp, backing)
            fingerprint = source_fingerprint(dependencies, audio_identity)
            if (retry_folder is None and cached and not has_two_charts and record.get("fingerprint") == fingerprint
                    and checked_chart
                    and (checked_drums or not source.has_drums)
                    and all(warning in (record.get("chart_warnings") or ()) for warning in source.warnings
                            if warning.startswith("Ignored split drum audio:"))):
                record["quick_stamp"] = quick_stamp
                # Each legacy record is marked separately so a cancelled scan leaves unvisited charts eligible.
                record["chart_reader_version"] = CHART_READER_VERSION
                record["drum_reader_version"] = DRUM_READER_VERSION
                unchanged += 1
                skipped = record.get("skipped_open_notes", 0)
                if type(skipped) is int and skipped >= 0:
                    skipped_opens += skipped
                report_chart_warnings(current, record.get("chart_warnings"), progress_json)
                emit_progress(progress_json, "song", **current, status="unchanged", id=record["id"], skippedOpenNotes=skipped)
                continue
            previous_id = record_identifier(record)
            identifier, files, skipped = build_package(source, ini, chart_file, audio_sources, audio_identity,
                                                        inspector, previous_id, backing=backing)
            if cancelled():
                break
            owned = record_identifier(record) == identifier and package_is_owned(record, custom_root)
            if identifier in stale_owners:
                owned = True
            target = custom_root / identifier
            next_record = {"id": identifier, "fingerprint": fingerprint, "quick_stamp": quick_stamp,
                           "chart_reader_version": CHART_READER_VERSION, "drum_reader_version": DRUM_READER_VERSION,
                           "skipped_open_notes": skipped, "managed": owned or not target.exists(),
                           "hashes": {name: hashlib.sha256(content).hexdigest() for name, content in files.items()},
                           "sizes": {name: len(content) for name, content in files.items()}}
            if source.warnings:
                next_record["chart_warnings"] = source.warnings
            new_backing = backing_choice if backing_choice != choices.get(key) else None
            if moved_from is not None:
                new_backing = backing
            # Record the install intent and choice together. Recovery applies them
            # only after the package matches its expected contents.
            if next_record["managed"] or new_backing is not None:
                journal_record(journal, key, next_record, new_backing, moved_from)
            target, status = install_package(custom_root, identifier, files, owned)
            choices_changed |= apply_install(cache, choices, key, next_record, new_backing, moved_from)
            stale_owners.pop(identifier, None)
            if moved_from is not None:
                stale.pop(moved_from)
                current["movedFrom"] = moved_from
            skipped_opens += skipped
            report_chart_warnings(current, source.warnings, progress_json)
            if status == "Imported":
                imported += 1
                if not progress_json:
                    print(f"Imported: {target}", flush=True)
                emit_progress(progress_json, "song", **current, status="imported", id=identifier, skippedOpenNotes=skipped)
            else:
                unchanged += 1
                emit_progress(progress_json, "song", **current, status="unchanged", id=identifier, skippedOpenNotes=skipped)
        except (ValueError, OSError, configparser.Error, InvalidOperation, EOFError) as error:
            if not progress_json:
                print(f"{folder}: {error}", file=sys.stderr, flush=True)
            if isinstance(error, BackingChoiceError):
                current.update(issueCode=error.code, backingChoices=error.candidates)
            elif valid_backing_choice(backing) and len(options := backing_options(folder)) > 1:
                current.update(issueCode="backing_retry_failed", backingChoices=options)
            if cached:
                current["cachedId"] = record_identifier(record)
            emit_progress(progress_json, "song", **current, status="failed", error=str(error))
            failed += 1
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
    write_json(data_root / CACHE_FILE, {"version": CACHE_VERSION, "sources": cache})
    if choices_changed:
        write_json(data_root / STEM_CHOICES_FILE, choices)
    journal.unlink(missing_ok=True)
    was_cancelled = cancelled()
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
                return scan(data_root, inspector, args.progress_json, args.cancel_file)
            if args.command == "retry":
                return scan(data_root, inspector, args.progress_json, args.cancel_file,
                            retry_folder=args.song_folder, backing_choice=args.backing)
            backing = read_stem_choices(data_root).get(path_key(args.song_folder))
            source, ini, _, chart_file, audio_sources = open_song(args.song_folder, backing=backing)
            identifier, files, skipped_opens = build_package(source, ini, chart_file, audio_sources,
                                                              audio_file_identity(audio_sources), inspector, backing=backing)
            target, status = install_package(data_root / "CustomSongs", identifier, files, args.replace)
    except (ValueError, OSError, configparser.Error, InvalidOperation, EOFError) as error:
        parser.exit(1, f"Song import failed: {error}\n")
    print(f"{status}: {target}")
    print(ignored_open_note_message(skipped_opens))
    report_chart_warnings({"path": str(args.song_folder)}, source.warnings, progress_json=False)
    _, numbered = directory_stamp(args.song_folder)
    if numbered:
        print(f"Found {numbered} unsupported numbered vocal stems.")
    return 0


if __name__ == "__main__":
    sys.exit(main())
