"""Adapt a Clone Hero five-fret MIDI chart to the shared Stage Tour compiler."""

from bisect import bisect_right
from collections import defaultdict, deque
from dataclasses import dataclass, field
from pathlib import Path
from struct import unpack

from chart_codec import DIFFICULTIES
from chart_import import NAMED_SECTION, SourceChart
from drum_import import read_midi_drums


MAX_MIDI_BYTES = 32 * 1024 * 1024
LEAD_TRACKS = ("PART GUITAR", "T1 GEMS")
GROOVE_TRACKS = (("PART BASS", "doublebass"), ("PART RHYTHM", "doublerhythm"))
DIFFICULTY_KEYS = (60, 72, 84, 96)
PS_GUITAR_OPEN = 1
PS_GUITAR_TAP = 4
OPEN_LANE = 7


class MidiBytes:
    def __init__(self, data):
        self.data = memoryview(data)
        self.offset = 0

    def __bool__(self):
        return self.offset < len(self.data)

    def read(self, size):
        end = self.offset + size
        if end > len(self.data):
            raise ValueError("notes.mid: truncated MIDI header, track, or event")
        data = self.data[self.offset:end]
        self.offset = end
        return data

    def byte(self):
        return self.read(1)[0]

    def variable(self):
        number = 0
        for _ in range(4):
            byte = self.byte()
            number = (number << 7) | (byte & 0x7f)
            if not byte & 0x80:
                return number
        raise ValueError("notes.mid: invalid MIDI variable-length integer")

    def chunk(self):
        name, size = unpack(">4sI", self.read(8))
        return name, self.read(size)


@dataclass
class MidiTrack:
    name: str = ""
    text: list = field(default_factory=list)
    sync: list = field(default_factory=list)
    keys: list = field(default_factory=list)
    sysex: list = field(default_factory=list)
    drum_velocity: dict = field(default_factory=dict)


def decode_text(payload):
    raw = bytes(payload)
    try:
        return raw.decode("utf-8").strip("\0 \t\r\n")
    except UnicodeDecodeError:
        return raw.decode("cp1252", errors="replace").strip("\0 \t\r\n")


def parse_track(data):
    reader = MidiBytes(data)
    track = MidiTrack()
    tick = 0
    running = None
    while reader:
        tick += reader.variable()
        if tick > 0x7fffffff:
            raise ValueError("notes.mid: a track tick exceeds the chart format range")
        marker = reader.byte()
        first_data = None
        if marker < 0x80:
            if running is None:
                raise ValueError("notes.mid: MIDI data byte without a channel status")
            first_data, marker = marker, running

        if marker == 0xff:
            kind = reader.byte()
            payload = reader.read(reader.variable())
            if kind == 0x2f:
                if payload:
                    raise ValueError("notes.mid: invalid end-of-track event")
                break
            if kind == 3 and not track.name:
                track.name = decode_text(payload).upper()
            elif kind in (1, 6):
                track.text.append((tick, decode_text(payload)))
            elif kind == 0x51:
                if len(payload) != 3 or not (period := int.from_bytes(payload, "big")):
                    raise ValueError("notes.mid: invalid set-tempo event")
                track.sync.append((tick, "U", (period,)))
            elif kind == 0x58:
                if len(payload) != 4 or not payload[0] or payload[1] > 7:
                    raise ValueError("notes.mid: invalid or unsupported time signature")
                track.sync.append((tick, "TS", (payload[0], payload[1])))
            continue

        if marker in (0xf0, 0xf7):
            payload = bytes(reader.read(reader.variable()))
            if len(payload) == 8 and payload.endswith(b"\xf7"):
                payload = payload[:-1]
            if len(payload) == 7 and payload[:4] == b"PS\0\0":
                # Some legacy Phase Shift exports reuse the preceding channel status.
                difficulty, code, value = payload[4:]
                if difficulty in (0, 1, 2, 3, 0xff) and code in (PS_GUITAR_OPEN, PS_GUITAR_TAP) and value in (0, 1):
                    track.sysex.append((tick, difficulty, code, bool(value)))
            else:
                running = None
            continue

        if marker > 0xef:
            raise ValueError(f"notes.mid: unsupported MIDI status 0x{marker:02x}")
        running = marker
        kind = marker >> 4
        pitch = reader.byte() if first_data is None else first_data
        value = 0 if kind in (0xc, 0xd) else reader.byte()
        if pitch >= 128 or value >= 128:
            raise ValueError("notes.mid: invalid MIDI channel data byte")
        if kind in (8, 9):
            starts = kind == 9 and value > 0
            channel = marker & 0xf
            track.keys.append((tick, channel, pitch, starts))
            if starts and value in (1, 127):
                track.drum_velocity[(tick, channel, pitch)] = value
    return track


def read_tracks(path, warnings=None):
    path = Path(path)
    with path.open("rb") as source:
        contents = source.read(MAX_MIDI_BYTES + 1)
    if len(contents) > MAX_MIDI_BYTES:
        raise ValueError("notes.mid: MIDI chart exceeds 32 MiB")
    reader = MidiBytes(contents)
    name, header = reader.chunk()
    if name != b"MThd" or len(header) < 6:
        raise ValueError("notes.mid: missing Standard MIDI header")
    file_type, track_count, resolution = unpack(">HHH", header[:6])
    if file_type not in (0, 1) or not track_count or (file_type == 0 and track_count != 1):
        raise ValueError("notes.mid: use a synchronous MIDI format 0 or 1")
    if not 0 < resolution < 0x8000:
        raise ValueError("notes.mid: use ticks per quarter note instead of SMPTE timing")
    tracks = []
    while reader:
        chunk_start = reader.offset
        try:
            name, data = reader.chunk()
        except ValueError:
            prefix = bytes(reader.data[chunk_start:chunk_start + 4])
            if len(tracks) < track_count or b"MTrk".startswith(prefix):
                raise
            if warnings is not None:
                warnings.append("Ignored non-track bytes after all declared MIDI tracks.")
            break
        if name == b"MTrk":
            tracks.append(parse_track(data))
    if len(tracks) < track_count:
        raise ValueError("notes.mid: fewer MIDI tracks than declared in the header")
    return resolution, tracks


def paired_ranges(events):
    active = defaultdict(deque)
    results = defaultdict(list)
    for tick, scope, kind, starts in events:
        key = (scope, kind)
        queue = active[key]
        if starts:
            queue.append(tick)
        elif queue:
            results[key].append((queue.popleft(), tick))
    return results


class TickRanges:
    def __init__(self, ranges):
        merged = []
        for start, end in sorted(ranges):
            end = max(start + 1, end)
            if merged and start <= merged[-1][1]:
                merged[-1] = (merged[-1][0], max(merged[-1][1], end))
            else:
                merged.append((start, end))
        self.starts = [start for start, _ in merged]
        self.ends = [end for _, end in merged]

    def contains(self, tick):
        index = bisect_right(self.starts, tick) - 1
        return index >= 0 and tick < self.ends[index]


def ini_int(ini, key, default):
    value = ini.get(key, "").strip()
    try:
        return int(value) if value else default
    except ValueError as error:
        raise ValueError(f"song.ini {key} must be a whole number") from error


def midi_hopo_threshold(resolution, ini):
    explicit = ini_int(ini, "hopo_frequency", 0)
    if explicit > 0:
        return explicit
    if ini.get("eighthnote_hopo", "").strip().lower() in {"1", "true"}:
        return resolution // 2
    return resolution // 3 + 1


def row(tick, contents):
    return tick, str(tick), contents


def five_fret_difficulties(track, resolution, ini, suffix, warn):
    paired = paired_ranges(track.keys)
    note_ranges = defaultdict(list)
    for (_, key), note_events in paired.items():
        note_ranges[key].extend(note_events)
    phase = paired_ranges(track.sysex)
    enhanced = any(text.strip("[]").upper() == "ENHANCED_OPENS" for _, text in track.text)
    authored_hopo = midi_hopo_threshold(resolution, ini)
    compiler_hopo = resolution * 65 // 192
    sustain_cutoff = ini_int(ini, "sustain_cutoff_threshold", resolution // 3 + 1)
    if sustain_cutoff < 0:
        sustain_cutoff = resolution // 3 + 1

    power_setting = "star_power_note" if ini.get("star_power_note", "").strip() else "multiplier_note"
    power_key = ini_int(ini, power_setting, 0)
    if power_key not in (-1, 0, 103, 116):
        raise ValueError("song.ini star_power_note or multiplier_note must be 103 or 116")
    if power_key <= 0:
        power_key = 103 if track.name == "T1 GEMS" and not note_ranges[116] else 116
    powers = [row(start, f"S 2 {end - start}") for start, end in sorted(set(note_ranges[power_key])) if end > start]
    solos = []
    if suffix != "single" and power_key != 103:
        # Preserve the existing Lead MIDI output. The new Groove tracks carry their own solo phrases.
        for start, end in sorted(set(note_ranges[103])):
            if end > start:
                solos.extend((row(start, 'E "solo"'), row(end, 'E "soloend"')))

    result = {}
    skipped_opens = 0
    for difficulty, key in enumerate(DIFFICULTY_KEYS):
        opens = TickRanges(phase[difficulty, PS_GUITAR_OPEN] + phase[0xff, PS_GUITAR_OPEN])
        taps = TickRanges(phase[difficulty, PS_GUITAR_TAP] + phase[0xff, PS_GUITAR_TAP] + note_ranges[104])
        forced_hopo = TickRanges(note_ranges[key + 5])
        forced_strum = TickRanges(note_ranges[key + 6])
        notes = defaultdict(dict)
        for key_offset in range(-1 if enhanced else 0, 5):
            for start, end in note_ranges[key + key_offset]:
                lane = OPEN_LANE if key_offset < 0 or (key_offset == 0 and opens.contains(start)) else key_offset
                duration = end - start
                duration = duration if duration > sustain_cutoff else 0
                notes[start][lane] = max(notes[start].get(lane, 0), duration)
        if not notes:
            continue

        compiled = []
        previous_source_tick, previous_source_lanes = None, set()
        previous_compiler_tick, previous_compiler_lanes = None, set()
        for tick, source_lanes in sorted(notes.items()):
            lanes = {lane: duration for lane, duration in source_lanes.items() if lane != OPEN_LANE}
            skipped_opens += OPEN_LANE in source_lanes
            eligible = (previous_source_tick is not None and len(source_lanes) == 1
                        and source_lanes.keys() != previous_source_lanes)
            natural_midi_hopo = eligible and tick - previous_source_tick <= authored_hopo
            previous_source_tick, previous_source_lanes = tick, source_lanes.keys()
            if not lanes:
                continue
            compiled.extend(row(tick, f"N {lane} {duration}") for lane, duration in sorted(lanes.items()))
            if taps.contains(tick):
                compiled.append(row(tick, "N 6 0"))
            else:
                hopo = forced_hopo.contains(tick)
                strum = forced_strum.contains(tick)
                if hopo and strum:
                    warn("Used forced HOPO where MIDI HOPO and strum markers overlap, matching Clone Hero.")
                midi_hopo = hopo or (not strum and natural_midi_hopo)
                eligible = (previous_compiler_tick is not None and len(lanes) == 1
                            and lanes.keys() != previous_compiler_lanes)
                default_hopo = eligible and tick - previous_compiler_tick <= compiler_hopo
                if previous_compiler_tick is not None and midi_hopo != default_hopo:
                    compiled.append(row(tick, "N 5 0"))
            previous_compiler_tick, previous_compiler_lanes = tick, lanes.keys()
        if compiled:
            result[DIFFICULTIES[difficulty] + suffix] = powers + solos + compiled
    return result, skipped_opens


def synchronization(tracks):
    points = {}
    for track in tracks:
        for tick, kind, values in track.sync:
            key = (tick, kind)
            previous = points.setdefault(key, values)
            if previous != values:
                raise ValueError(f"notes.mid: conflicting {kind} events at tick {tick}")
    return [row(tick, f"{kind} " + " ".join(map(str, values))) for (tick, kind), values in sorted(points.items())]


def global_events(tracks):
    rows = []
    used = set()
    for track in tracks:
        if track.name != "EVENTS":
            continue
        for tick, text in track.text:
            value = text.strip("[]").strip()
            if value.lower() == "end" or NAMED_SECTION.fullmatch(value):
                event = (tick, value)
                if event not in used:
                    used.add(event)
                    rows.append(row(tick, f'E "{value}"'))
    return sorted(rows)


def read_midi(path, ini=None):
    """Read a notes.mid into SourceChart format, keeping MIDI's exact tempo periods."""
    warnings = []
    resolution, tracks = read_tracks(path, warnings)
    ini = {} if ini is None else ini
    source = SourceChart({"song": []}, {"resolution": str(resolution)}, warnings=warnings)
    try:
        source.drums_midi = read_midi_drums(tracks, ini)
    except ValueError as error:
        source.warn(f"Drums chart skipped: {error}")
    playable = False
    for track_name in LEAD_TRACKS:
        track = next((item for item in tracks if item.name == track_name), None)
        if track is None:
            continue
        try:
            difficulties, opens = five_fret_difficulties(track, resolution, ini, "single", source.warn)
        except ValueError as error:
            if not source.has_drums:
                raise
            source.warn(f"Lead chart skipped: {error}")
            continue
        source.skipped_opens += opens
        if difficulties:
            source.sections.update(difficulties)
            playable = True
            break
    for track_name, suffix in GROOVE_TRACKS:
        track = next((item for item in tracks if item.name == track_name), None)
        if track is None:
            continue
        try:
            difficulties, opens = five_fret_difficulties(track, resolution, ini, suffix, source.warn)
        except ValueError as error:
            source.groove_midi[suffix] = (0, str(error))
            continue
        source.groove_midi[suffix] = (opens, None)
        if difficulties:
            source.sections.update(difficulties)
            playable = True

    if not playable and not source.has_drums:
        skipped = source.skipped_opens + sum(opens for opens, _ in source.groove_midi.values())
        grooved_error = next((error for _, error in source.groove_midi.values() if error is not None), None)
        message = grooved_error or f"Ignored {skipped} open notes."
        raise ValueError(f"notes.mid: add playable notes to PART GUITAR, PART BASS, PART RHYTHM or PART DRUMS. {message}")
    source.sections.update(synctrack=synchronization(tracks), events=global_events(tracks))
    return source
