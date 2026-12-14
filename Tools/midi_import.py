"""Adapt a Clone Hero MIDI chart to the shared Stage Tour compiler."""

from bisect import bisect_right
from collections import defaultdict
from dataclasses import dataclass, field
from pathlib import Path
from struct import unpack

from chart_codec import DIFFICULTIES
from chart_import import (NAMED_SECTION, SourceChart, event_text, guitar_hopo_threshold, guitar_sustain_cutoff,
                          ini_int, unplayable_reason)
from drum_import import read_midi_drums
from vocal_import import HARMONY_TRACK_NAMES, LEAD_VOCALS, read_midi_vocals


MAX_MIDI_BYTES = 32 * 1024 * 1024
LEAD_TRACKS = ("PART GUITAR", "T1 GEMS")
GROOVE_TRACKS = (("PART BASS", "doublebass"), ("PART RHYTHM", "doublerhythm"))
KEY_ANIMATION_TRACKS = ("PART KEYS_ANIM_LH", "PART KEYS_ANIM_RH")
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
        offset = self.offset
        if offset >= len(self.data):
            raise ValueError("notes.mid: truncated MIDI header, track, or event")
        self.offset = offset + 1
        return self.data[offset]

    def variable(self):
        first = self.byte()
        if first < 0x80:
            return first
        number = first & 0x7f
        for _ in range(3):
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
    lyrics: list = field(default_factory=list)
    error: str | None = None


def decode_text(payload):
    raw = bytes(payload)
    try:
        return raw.decode("utf-8").strip("\0 \t\r\n")
    except UnicodeDecodeError:
        return raw.decode("cp1252", errors="replace").strip("\0 \t\r\n")


def parse_track(data, warnings=None, *, track=None):
    reader = MidiBytes(data)
    track = MidiTrack() if track is None else track
    tick = 0
    running = None
    invalid_key_releases = 0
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
            elif kind == 5 and track.name in ("", LEAD_VOCALS):
                track.lyrics.append((tick, decode_text(payload)))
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
            # Some Rock Band 3 conversions write 255 as a release velocity
            # in the two keyboard animation tracks. Their note offs stay note offs.
            if (first_data is None and marker == 0x80 and pitch < 128 and value == 0xff
                    and track.name in KEY_ANIMATION_TRACKS):
                value = 127
                invalid_key_releases += 1
            else:
                raise ValueError("notes.mid: invalid MIDI channel data byte")
        if kind in (8, 9):
            starts = kind == 9 and value > 0
            channel = marker & 0xf
            track.keys.append((tick, channel, pitch, starts))
            if starts and value in (1, 127):
                track.drum_velocity[(tick, channel, pitch)] = value
    if invalid_key_releases and warnings is not None:
        warnings.append(f"Normalized {invalid_key_releases} out-of-range note-off velocities in {track.name} animation.")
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
            track = MidiTrack()
            try:
                parse_track(data, warnings, track=track)
            except ValueError as error:
                if track.name != LEAD_VOCALS and track.name not in HARMONY_TRACK_NAMES:
                    raise
                track = MidiTrack(name=track.name, error=str(error))
            tracks.append(track)
    if len(tracks) < track_count:
        raise ValueError("notes.mid: fewer MIDI tracks than declared in the header")
    return resolution, tracks


def paired_ranges(events):
    # Clone Hero closes the newest matching note or Phase Shift marker first.
    active = defaultdict(list)
    results = defaultdict(list)
    for tick, scope, kind, starts in events:
        key = (scope, kind)
        stack = active[key]
        if starts:
            stack.append(tick)
        elif stack:
            results[key].append((stack.pop(), tick))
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


def row(tick, contents):
    return tick, str(tick), contents


def hand_positions(paired, enhanced=False):
    # Legacy five-fret tracks use 40..59 as neck positions. Enhanced opens
    # reclaim 59 for the playable open gem on Easy.
    return [(start, end, pitch - 40)
            for (_, pitch), ranges in paired.items() if 40 <= pitch <= (58 if enhanced else 59)
            for start, end in ranges if end > start]


def five_fret_difficulties(track, resolution, ini, suffix, warn):
    paired = paired_ranges(track.keys)
    note_ranges = defaultdict(list)
    for (_, key), note_events in paired.items():
        note_ranges[key].extend(note_events)
    phase = paired_ranges(track.sysex)
    enhanced = any(text.strip("[]").upper() == "ENHANCED_OPENS" for _, text in track.text)
    authored_hopo = guitar_hopo_threshold(resolution, ini, resolution // 3 + 1)
    compiler_hopo = resolution * 65 // 192
    sustain_cutoff = guitar_sustain_cutoff(ini, resolution // 3 + 1)

    power_setting = "star_power_note" if ini.get("star_power_note", "").strip() else "multiplier_note"
    power_key = ini_int(ini, power_setting, 0)
    if power_key not in (-1, 0, 103, 116):
        raise ValueError("song.ini star_power_note or multiplier_note must be 103 or 116")
    if power_key <= 0:
        power_key = 103 if track.name == "T1 GEMS" and not note_ranges[116] else 116
    powers = [row(start, f"S 2 {end - start}") for start, end in sorted(set(note_ranges[power_key])) if end > start]
    solos = []
    # Older charts can assign 103 to Star Power instead of a solo on either part.
    if power_key != 103:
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
                # A Phase Shift open marker covers every fret, including whole chords.
                lane = OPEN_LANE if key_offset < 0 or opens.contains(start) else key_offset
                duration = end - start
                duration = duration if duration > sustain_cutoff else 0
                notes[start][lane] = max(notes[start].get(lane, 0), duration)
        if not notes:
            continue

        compiled = []
        previous_tick, previous_lanes = None, set()
        for tick, lanes in sorted(notes.items()):
            if len(lanes) > 1 and OPEN_LANE in lanes:
                del lanes[OPEN_LANE]
                skipped_opens += 1
                warn("Ignored MIDI open notes that coincide with fretted notes.")
            can_hopo = previous_tick is not None and len(lanes) == 1 and lanes.keys() != previous_lanes
            # A fret from the preceding chord is a natural strum in MIDI charts.
            natural_midi_hopo = (can_hopo and lanes.keys().isdisjoint(previous_lanes)
                                 and tick - previous_tick <= authored_hopo)
            compiled.extend(row(tick, f"N {lane} {duration}") for lane, duration in sorted(lanes.items()))
            if taps.contains(tick):
                compiled.append(row(tick, "N 6 0"))
            else:
                hopo = forced_hopo.contains(tick)
                strum = forced_strum.contains(tick)
                if hopo and strum:
                    warn("Used forced HOPO where MIDI HOPO and strum markers overlap, matching Clone Hero.")
                midi_hopo = hopo or (not strum and natural_midi_hopo)
                default_hopo = can_hopo and tick - previous_tick <= compiler_hopo
                if midi_hopo != default_hopo:
                    compiled.append(row(tick, "N 5 0"))
            previous_tick, previous_lanes = tick, lanes.keys()
        if compiled:
            result[DIFFICULTIES[difficulty] + suffix] = powers + solos + compiled
    if result and (positions := hand_positions(paired, enhanced)):
        result[suffix + "positions"] = positions
    return result, skipped_opens


def synchronization(tracks, warn):
    points = {}
    for index, track in enumerate(tracks):
        for tick, kind, values in track.sync:
            key = (tick, kind)
            previous = points.setdefault(key, values)
            if previous != values:
                if index:
                    raise ValueError(f"notes.mid: conflicting {kind} events at tick {tick}")
                # Conductor changes are applied in file order, even when no ticks elapse between them.
                points[key] = values
                warn("Used the last MIDI conductor event at ticks with conflicting tempo or time signature changes.")
    return [row(tick, f"{kind} " + " ".join(map(str, values))) for (tick, kind), values in sorted(points.items())]


def global_events(tracks):
    rows = []
    for track in tracks:
        if track.name != "EVENTS":
            continue
        for tick, text in track.text:
            value = event_text(text)
            # Some older MIDI exports double the closing bracket. Keep balanced
            # labels such as [1/3] intact when refreshing the solo track.
            if value.endswith("]") and "[" not in value:
                value = value.rstrip("]").rstrip()
            if value.lower() == "end" or NAMED_SECTION.fullmatch(value):
                rows.append(row(tick, f'E "{value}"'))
    # Keep file order at coincident markers. Practice uses the last one.
    return sorted(rows, key=lambda entry: entry[0])


def read_midi(path, ini=None):
    """Read a notes.mid into SourceChart format, keeping MIDI's exact tempo periods."""
    warnings = []
    resolution, tracks = read_tracks(path, warnings)
    ini = {} if ini is None else ini
    source = SourceChart({"song": []}, {"resolution": str(resolution)}, warnings=warnings, is_midi=True)
    try:
        source.vocals_midi = read_midi_vocals(tracks)
    except ValueError as error:
        source.warn(f"Vocals chart skipped: {error}")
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
            if not source.has_drums and source.vocals_midi is None:
                raise
            source.warn(f"Lead chart skipped: {error}")
            continue
        source.skipped_opens += opens
        if difficulties:
            source.sections.update(difficulties)
            # Guitar Hero 1 kept the single guitarist's hand cues in ANIM.
            if track_name == "T1 GEMS" and "singlepositions" not in difficulties:
                animation = next((item for item in tracks if item.name == "ANIM"), None)
                if animation is not None:
                    source.sections["singlepositions"] = hand_positions(paired_ranges(animation.keys))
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

    if not playable and not source.has_drums and source.vocals_midi is None:
        skipped = source.skipped_opens + sum(opens for opens, _ in source.groove_midi.values())
        grooved_error = next((error for _, error in source.groove_midi.values() if error is not None), None)
        names = {track.name for track in tracks}
        reason = unplayable_reason(
            skipped, error=grooved_error or next((w for w in source.warnings if "chart skipped:" in w), None),
            keys="PART KEYS" in names or any(name.startswith("PART REAL_KEYS") for name in names),
            vocals=bool(names & ({LEAD_VOCALS} | HARMONY_TRACK_NAMES)))
        raise ValueError(f"notes.mid: {reason}")
    source.sections.update(synctrack=synchronization(tracks, source.warn), events=global_events(tracks))
    return source
