"""Read conventional Feedback/Moonscraper charts for five-fret Lead and Groove."""

from bisect import bisect_right
from collections import defaultdict
from dataclasses import dataclass, field, replace
from decimal import Decimal
from fractions import Fraction
from math import ceil, lcm
import re

from chart_codec import DIFFICULTIES, INT32_MAX, guitar_track, make_stsg, replace_track, without_animation
from drum_motion import compile_motion
from drum_import import (DrumSource, compile_phrases as drum_phrases, compile_track as compile_drums,
                         has_chart_drums, read_chart_drums)
from vocal_import import VocalSource, compile_vocals


LANE_MASKS = {0: 2, 1: 4, 2: 8, 3: 16, 4: 32}
FORCE, TAP, OPEN = 5, 6, 7
OPEN_MASK = 0x01
MAX_CHART_BEATS = 1_000_000
GROOVE_TRACKS = (("doublebass", "Bass"), ("doublerhythm", "Rhythm guitar"))
GUITAR_TRACKS = ("single", *(suffix for suffix, _ in GROOVE_TRACKS))
SECTION = re.compile(r"\[([^\[\]]+)\]\s*(\{)?$")
NAMED_SECTION = re.compile(r"(?:section|prc)[ _]+(.+)", re.IGNORECASE)
GUITAR_HIT = re.compile(r"N\s+\+?0*([0-47])\s+\+?\d+\Z", re.IGNORECASE)


def unplayable_reason(skipped_opens, *, keys, vocals, error=None):
    message = "No playable Lead, Groove, Drums or Vocals notes were found."
    if error:
        return f"{message} {error}"
    if skipped_opens:
        return f"{message} No open notes fall within the audio. Check the audio file, Offset and delay."
    if keys:
        message += " Custom keyboard parts are unsupported."
    if vocals:
        message += " Lead vocals require a playable PART VOCALS track in notes.mid."
    return message


def without_comment(line):
    if "//" not in line:
        return line.strip()
    for match in re.finditer(r'"[^"]*"|//', line):
        if match.group() == "//":
            return line[:match.start()].strip()
    return line.strip()


def split_sections(text):
    sections = {}
    current = None
    opened = False
    for line_number, raw in enumerate(text.splitlines(), 1):
        line = without_comment(raw)
        if not line:
            continue
        section = SECTION.fullmatch(line)
        if current is None and section:
            current = section[1].strip().lower()
            if current in sections:
                raise ValueError(f"notes.chart:{line_number}: repeated section [{section[1]}]")
            opened = section[2] is not None
            sections[current] = []
        elif current is not None and not opened and line == "{":
            opened = True
        elif current is not None and opened and line == "}":
            current = None
        elif current is not None and opened and "=" in line:
            key, value = line.split("=", 1)
            sections[current].append((line_number, key.strip(), value.strip()))
        else:
            raise ValueError(f"notes.chart:{line_number}: expected a section or field inside braces")
    if current is not None:
        raise ValueError(f"notes.chart: missing closing brace for [{current}]")
    return sections


def literal(value):
    return value[1:-1] if value.startswith('"') and value.endswith('"') else value


def event_text(value):
    value = value.strip()
    # Some MIDI authors supply a separate display name after a practice code.
    quoted = re.fullmatch(r'\[((?:section|prc)[ _]+.+?)\]\s+"(.+)"', value, re.IGNORECASE)
    if quoted:
        return "section " + quoted[2]
    return value[1:-1].strip() if value.startswith("[") and value.endswith("]") else value


def positive_or_zero(value, context):
    try:
        parsed = int(value)
    except (TypeError, ValueError) as error:
        raise ValueError(f"{context}: expected a whole number, got {value!r}") from error
    if not 0 <= parsed <= INT32_MAX:
        raise ValueError(f"{context}: expected a non-negative 32-bit value")
    return parsed


def ini_int(ini, key, default):
    value = ini.get(key, "").strip()
    try:
        return int(value) if value else default
    except ValueError as error:
        raise ValueError(f"song.ini {key} must be a whole number") from error


def guitar_hopo_threshold(resolution, ini, default):
    explicit = ini_int(ini, "hopo_frequency", 0)
    if explicit > 0:
        return explicit
    if ini.get("eighthnote_hopo", "").strip().lower() in {"1", "true"}:
        return resolution // 2 + 1
    return default


def guitar_sustain_cutoff(ini, default):
    value = ini_int(ini, "sustain_cutoff_threshold", default)
    return value if value >= 0 else default


def events(rows):
    for line, raw_tick, contents in rows:
        context = f"notes.chart:{line}"
        parts = contents.split(maxsplit=1)
        if len(parts) != 2:
            raise ValueError(f"{context}: incomplete chart event")
        yield positive_or_zero(raw_tick, context), parts[0].upper(), parts[1], context


@dataclass
class TempoMap:
    resolution: int
    offset_us: int
    ticks: list
    # Stage Tour's sync block can only store whole microseconds per quarter.
    periods: list
    scaled_starts: list
    scaled_steps: list
    units_per_us: int

    @classmethod
    def create(cls, resolution, offset_us, tempos):
        ticks = sorted(tempos)
        periods = [tempos[tick] for tick in ticks]
        # Keep fractional .chart periods through tempo changes. A shared
        # denominator keeps note lookups integer-only and MIDI unchanged.
        # For many unrelated BPMs, cap it at 48 fractional bits per quarter.
        scale = 1
        for period in periods:
            scale = lcm(scale, period.denominator)
            if scale > 1 << 48:
                scale = 1 << 48
                break
        steps = periods
        if scale != 1:
            steps = [round(period * scale) for period in periods]
            periods = [round(period) for period in periods]
        units_per_us = resolution * scale
        starts = [offset_us * units_per_us]
        for index in range(1, len(ticks)):
            elapsed = (ticks[index] - ticks[index - 1]) * steps[index - 1]
            starts.append(starts[-1] + elapsed)
        return cls(resolution, offset_us, ticks, periods, starts, steps, units_per_us)

    def _scaled_time(self, tick):
        index = bisect_right(self.ticks, tick) - 1
        if index < 0:  # A positive offset places the audio origin before tick zero.
            index = 0
        return self.scaled_starts[index] + (tick - self.ticks[index]) * self.scaled_steps[index]

    def exact_time(self, tick):
        return Fraction(self._scaled_time(tick), self.units_per_us)

    def time(self, tick):
        scaled = self._scaled_time(tick)
        if not isinstance(scaled, int):
            return round(Fraction(scaled, self.units_per_us))
        whole, remainder = divmod(scaled, self.units_per_us)
        # Match Fraction's half-even rounding, including negative offsets.
        doubled = remainder * 2
        return whole + (doubled > self.units_per_us or (doubled == self.units_per_us and whole & 1))

    def tick_at(self, time):
        scaled = time * self.units_per_us
        index = max(0, bisect_right(self.scaled_starts, scaled) - 1)
        return self.ticks[index] + Fraction(scaled - self.scaled_starts[index]) / self.scaled_steps[index]

    def tempo_points(self):
        origin = self.tick_at(0)
        first = max(0, bisect_right(self.scaled_starts, 0) - 1)
        points = {0: self.periods[first]}
        for tick, period in zip(self.ticks[first + 1:], self.periods[first + 1:]):
            points[round(tick - origin)] = period
        return sorted(points.items())


def parse_sync(rows):
    tempos, signatures = {}, {}
    for tick, code, raw_args, context in events(rows):
        fields = raw_args.split()
        if code in ("B", "U") and len(fields) == 1:
            value = positive_or_zero(fields[0], context)
            if not value or tick in tempos:
                raise ValueError(f"{context}: tempo must be positive and occur once at each tick")
            period = value if code == "U" else Fraction(60_000_000_000, value)
            native = round(period)
            if not 0 < native <= INT32_MAX:
                raise ValueError(f"{context}: tempo exceeds the native chart's range")
            tempos[tick] = native if native == period else period
        elif code == "TS" and 1 <= len(fields) <= 2:
            numerator = positive_or_zero(fields[0], context)
            exponent = positive_or_zero(fields[1], context) if len(fields) == 2 else 2
            if not 1 <= numerator <= 255 or exponent > 7 or tick in signatures:
                raise ValueError(f"{context}: time signature has an unsupported numerator, denominator, or duplicate tick")
            signatures[tick] = (numerator, exponent)
        elif code == "A" and len(fields) == 1:
            # The authoring anchor guides editors; the B event carries the exported tempo.
            positive_or_zero(fields[0], context)
        else:
            raise ValueError(f"{context}: use B for tempo, TS for time signature, or A for a tempo anchor")
    tempos.setdefault(0, 500_000)
    signatures.setdefault(0, (4, 2))
    return tempos, sorted(signatures.items())


def build_beat_track(tempo, signatures, duration_us):
    beats = {}
    origin = tempo.tick_at(0)
    last_tick = tempo.tick_at(duration_us)
    remaining = MAX_CHART_BEATS
    for index, (start, (numerator, exponent)) in enumerate(signatures):
        next_time = signatures[index + 1][0] if index + 1 < len(signatures) else last_tick
        stop = min(next_time, last_tick)
        denominator = 2**exponent
        length, remainder = divmod(tempo.resolution * 4, denominator)
        beat_length = Fraction(tempo.resolution * 4, denominator) if remainder else length
        beat_index = max(0, (origin - start) // beat_length)
        tick = start + beat_index * beat_length
        # A distant note at an extreme tempo must not create an unbounded beat grid.
        if stop > tick:
            remaining -= ceil((stop - tick) / beat_length)
            if remaining < 0:
                raise ValueError("The chart exceeds the beat limit. Check the tempo and final note.")
        while tick < stop:
            time = tempo.time(tick)
            if 0 <= time < duration_us:
                beats[time] = min(beats.get(time, 1), 1 if beat_index % numerator else 0)
            beat_index += 1
            tick += beat_length
    return sorted(beats.items())


def split_guitar_sustains(gems, ticks, cutoff):
    # Apply the authored cutoff once. Repeated attacks on a held fret split the
    # sustain at each attack and keep its final release, even across tempo changes.
    held = {}
    for tick in ticks:
        lanes = gems[tick]
        for lane, length in lanes.items():
            if length <= cutoff:
                length = 0
            previous = held.pop(lane, None)
            if previous is not None:
                remaining = gems[previous][lane] - (tick - previous)
                if remaining > 0:
                    gems[previous][lane] = tick - previous
                    length = max(length, remaining)
            if length:
                held[lane] = tick
            lanes[lane] = length


def parse_guitar(rows, tempo, audio_us, hopo_ticks, sustain_cutoff, strict):
    gems = defaultdict(dict)
    modifiers = defaultdict(set)
    powers = {}
    markers = []
    opens = {}
    skipped_opens = 0
    for tick, code, args, context in events(rows):
        values = args.split()
        if code == "E":
            marker = literal(args).strip().strip("[]").lower()
            if marker in {"solo", "solo_start", "soloend", "solo_end"}:
                markers.append((tick, marker))
            continue
        if code not in ("N", "S") or len(values) != 2:
            raise ValueError(f"{context}: unsupported five-fret guitar event {code}")
        kind, length = (positive_or_zero(value, context) for value in values)
        if code == "S":
            if kind == 2:
                powers[tick] = max(length, powers.get(tick, 0))
        elif kind in LANE_MASKS:
            if kind in gems[tick]:
                raise ValueError(f"{context}: the same fret is charted more than once at tick {tick}")
            gems[tick][kind] = length
        elif kind == OPEN:
            if tick in opens:
                skipped_opens += 1
            opens[tick] = max(length, opens.get(tick, 0))
        elif kind in (FORCE, TAP):
            if kind in modifiers[tick]:
                raise ValueError(f"{context}: duplicate note modifier at tick {tick}")
            modifiers[tick].add(kind)
        else:
            raise ValueError(f"{context}: unsupported five-fret note type {kind}")

    orphaned = modifiers.keys() - gems.keys() - opens.keys()
    if orphaned:
        tick = min(orphaned)
        raise ValueError(f"notes.chart: modifier at tick {tick} has no playable note")
    if opens:
        occupied = {tempo.time(tick) for tick in gems}
        for tick, length in sorted(opens.items()):
            time = tempo.time(tick)
            if time in occupied or time < 0:
                skipped_opens += 1
            else:
                gems[tick][OPEN] = length
                occupied.add(time)
    notes = []
    last_release = 0
    previous_lanes = set()
    previous_tick = None
    ticks = sorted(gems)
    split_guitar_sustains(gems, ticks, sustain_cutoff)
    for tick in ticks:
        lanes = gems[tick]
        time = tempo.time(tick)
        if time < 0 or (strict and time >= audio_us and OPEN not in lanes):
            raise ValueError(f"Note at tick {tick} ({time / 1_000_000:.3f} s) falls outside the song "
                             f"({audio_us / 1_000_000:.3f} s). Check the audio file, Offset and delay.")
        if time - (notes[-1][0] if notes else 0) > INT32_MAX:
            raise ValueError(f"Note gap at tick {tick} exceeds the native chart's signed 32-bit delta range.")
        if notes and notes[-1][0] >= time:
            raise ValueError(f"notes.chart: notes at nearby ticks collapse to the same microsecond at tick {tick}")
        hopo = previous_tick is not None and tick - previous_tick <= hopo_ticks and len(lanes) == 1 and lanes.keys() != previous_lanes
        if FORCE in modifiers[tick]:
            hopo = not hopo
        style = "tap" if TAP in modifiers[tick] else "hopo" if hopo else "strum"
        by_sustain = defaultdict(int)
        for lane, length in lanes.items():
            finish = tempo.time(tick + length) if length else time
            if finish - time > INT32_MAX:
                raise ValueError(f"Sustain at tick {tick} exceeds the native chart's signed 32-bit length range.")
            if finish > last_release:
                last_release = finish
            by_sustain[finish - time] |= OPEN_MASK if lane == OPEN else LANE_MASKS[lane]
        notes.append((time, style, [(mask, length) for length, mask in sorted(by_sustain.items())]))
        previous_lanes = lanes.keys()
        previous_tick = tick

    mapped_powers = []
    for tick, length in sorted(powers.items()):
        start, finish = tempo.time(tick), tempo.time(tick + length)
        start = max(0, start)
        if start < finish:
            mapped_powers.append((start, finish - start))
    solos = []
    start = None
    for tick, marker in sorted(markers, key=lambda entry: entry[0]):
        time = tempo.time(tick)
        if marker in {"solo", "solo_start"}:
            if start is None and 0 <= time:
                start = time
        elif start is not None and time > start:
            solos.append((start, time - start))
            start = None
    # A long held fret may outlast every subsequent attack in this tier.
    end = max(notes[-1][0] + 1, last_release) if notes else 0
    return notes, mapped_powers, solos, skipped_opens, end


def encodable_guitar_phrases(tiers, end_us, part_name, kind, warn):
    # Use the highest tier with a phrase inside the final playable timeline.
    raw = next((entries for entries in reversed(tiers) if entries and entries[0][0] < end_us), ())
    phrases = [(start, min(length, end_us - start)) for start, length in raw if start < end_us]
    kept = []
    previous = 0
    for start, length in phrases:
        if start - previous > INT32_MAX:
            # Starts are sorted, so no later start can fit after the last emitted phrase.
            break
        if length <= INT32_MAX:
            kept.append((start, length))
            previous = start
    omitted = len(phrases) - len(kept)
    if omitted:
        label = f"{part_name} {kind} phrase" + ("s" if omitted != 1 else "")
        warn(f"Omitted {omitted} {label} because the timing exceeds the native chart range.")
    return kept


def compile_guitar_part(sections, suffix, part_name, tempo, audio_us, hopo_ticks, warn, sustain_cutoff,
                        *, strict=False):
    difficulties, phrase_lists, solo_lists = {}, [], []
    skipped_opens = 0
    ends = {}
    for difficulty in DIFFICULTIES:
        notes, powers, solos, skipped, end = parse_guitar(
            sections.get(difficulty + suffix, []), tempo, audio_us, hopo_ticks, sustain_cutoff, strict)
        skipped_opens += skipped
        if notes:
            difficulties[difficulty] = notes
            ends[difficulty] = end
            phrase_lists.append(powers)
            solo_lists.append(solos)
        elif powers and not skipped:
            warn(f"Ignored power phrases in the empty {difficulty.capitalize()} {part_name} chart.")
    return (difficulties, phrase_lists, solo_lists), skipped_opens, ends


def finish_guitar(track, end_us, part_name, warn, *, variants=None, index=4):
    difficulties, powers, solos = track
    shared = encodable_guitar_phrases(powers, end_us, part_name, "power", warn)
    if variants is not None and len(powers) > 1:
        for tier, phrases in zip(difficulties, powers):
            own = encodable_guitar_phrases([phrases], end_us, part_name, "power", warn)
            if own != shared:
                variants[f"{index}.{tier.title()}"] = own
    return difficulties, shared, encodable_guitar_phrases(solos, end_us, part_name, "solo", warn)


def split_hand_events(rows):
    """FeedBack's global H events describe the lead guitarist only."""
    other, positions = [], []
    for row in rows:
        _, tick, contents = row
        fields = contents.split()
        if not fields or fields[0].upper() != "H":
            other.append(row)
            continue
        if len(fields) not in (2, 3):
            continue
        try:
            start, position = int(tick), int(fields[1])
            length = int(fields[2]) if len(fields) == 3 else 0
        except ValueError:
            continue  # A malformed animation must not invalidate the song.
        if 0 <= start <= INT32_MAX and 0 <= position < 20 and 0 <= length <= INT32_MAX:
            positions.append((start, start + length, position))
    return other, positions


def compile_hand_positions(markers, tempo, end_us):
    # The source has twenty relative positions along the neck. The native
    # animation has twelve. Keep the hand in place until its next change.
    positions = {}
    for start, end, position in markers:
        time = tempo.time(start)
        if time >= end_us or (time < 0 and tempo.time(end) <= 0):
            continue
        time = max(0, time)
        if positions.setdefault(time, position) != position:
            positions[time] = None  # Conflicting cues at one instant are ambiguous.
    changes = []
    for time, position in sorted(positions.items()):
        if position is None:
            continue
        value = round(position * 11 / 19)
        if changes and value == changes[-1][1]:
            continue
        if time - (changes[-1][0] if changes else 0) > INT32_MAX:
            break
        changes.append((time, value))
    return changes


@dataclass
class SourceChart:
    sections: dict
    metadata: dict
    skipped_opens: int = 0
    warnings: list = field(default_factory=list)
    groove_midi: dict = field(default_factory=dict)
    drums_midi: DrumSource | None = None
    is_midi: bool = False
    vocals_midi: VocalSource | None = None
    gameplay_end_us: int = field(default=0, init=False)
    power_variants: dict = field(default_factory=dict, init=False, repr=False)
    pre_solo_chart: bytes | None = field(default=None, init=False, repr=False)
    pre_percussion_chart: bytes | None = field(default=None, init=False, repr=False)
    pre_percussion_solo_chart: bytes | None = field(default=None, init=False, repr=False)

    @property
    def has_drums(self):
        return (self.drums_midi is not None and any(self.drums_midi.tiers.values())) or has_chart_drums(self.sections)

    @property
    def has_groove(self):
        return bool(self.groove_midi) or any(
            difficulty + suffix in self.sections for suffix, _ in GROOVE_TRACKS for difficulty in DIFFICULTIES
        )

    def warn(self, message):
        if message not in self.warnings:
            self.warnings.append(message)

    @classmethod
    def from_text(cls, text):
        sections = split_sections(text)
        if "song" not in sections or "synctrack" not in sections:
            raise ValueError("notes.chart requires [Song] and [SyncTrack] sections")
        metadata = {}
        for line, key, value in sections["song"]:
            key = key.lower()
            if key in metadata:
                raise ValueError(f"notes.chart:{line}: duplicate [Song] field {key}")
            metadata[key] = literal(value)
        return cls(sections, metadata)

    def compile(self, audio_us, ini, *, allow_partial_lead=True, _legacy_score=False):
        self.gameplay_end_us = 0
        resolution = positive_or_zero(self.metadata.get("resolution"), "[Song] Resolution")
        if not resolution:
            raise ValueError("notes.chart: Resolution must be positive")
        delay = Decimal(ini.get("delay", "").strip() or "0") * 1_000
        offset = Decimal(self.metadata.get("offset", "0")) * 1_000_000 + delay
        if not offset.is_finite() or abs(offset) > INT32_MAX:
            raise ValueError("Chart Offset and song.ini delay must have a finite combined offset within 35 minutes")
        offset_us = round(offset)
        tempos, signatures = parse_sync(self.sections["synctrack"])
        tempo = TempoMap.create(resolution, offset_us, tempos)
        practice_sections = []
        end_marker = None
        global_rows = self.sections.get("events", [])
        if self.is_midi:
            lead_markers = self.sections.get("singlepositions", ())
        else:
            global_rows, lead_markers = split_hand_events(global_rows)
        for tick, code, args, _ in events(global_rows):
            if code != "E":
                continue
            content = event_text(literal(args))
            match = NAMED_SECTION.fullmatch(content)
            if match:
                practice_sections.append((tempo.time(tick), match[1].strip()))
            elif content.lower() == "end" and end_marker is None:
                end_marker = tick

        hopo_ticks = resolution * 65 // 192
        sustain_cutoff = 0
        # The MIDI adapter has already applied its own thresholds and emitted .chart-style force rows.
        if not self.is_midi:
            try:
                automatic = ("", "0", "-1")
                if ini.get("hopofreq", "").strip() not in automatic and ini.get("hopo_frequency", "").strip() in automatic:
                    raise ValueError("song.ini legacy hopofreq is unsupported; use hopo_frequency in chart ticks")
                hopo_ticks = guitar_hopo_threshold(resolution, ini, hopo_ticks)
            except ValueError:
                if any(GUITAR_HIT.match(contents)
                       for suffix in GUITAR_TRACKS for difficulty in DIFFICULTIES
                       for _, _, contents in self.sections.get(difficulty + suffix, ())):
                    raise
            try:
                sustain_cutoff = guitar_sustain_cutoff(ini, 0)
            except ValueError as error:
                self.warn(f"Ignored an invalid text-chart sustain cutoff: {error}.")
        ends = {}
        lead_error = None
        try:
            lead, skipped_opens, lead_ends = compile_guitar_part(
                self.sections, "single", "Lead", tempo, audio_us, hopo_ticks, self.warn, sustain_cutoff,
                strict=not allow_partial_lead)
            if lead_ends:
                ends["LeadGuitar"] = lead_ends
        except ValueError as error:
            if not self.has_drums and self.vocals_midi is None:
                raise
            lead_error = error
            lead, skipped_opens = ({}, (), ()), 0
        skipped_opens += self.skipped_opens
        groove = None
        groove_markers = ()
        for suffix, label in GROOVE_TRACKS:
            midi_open_count, midi_error = self.groove_midi.get(suffix, (0, None))
            skipped_opens += midi_open_count
            if midi_error is not None:
                self.warn(f"{label} chart skipped: {midi_error}")
                continue
            try:
                candidate, skipped, groove_ends = compile_guitar_part(
                    self.sections, suffix, label, tempo, audio_us, hopo_ticks, self.warn, sustain_cutoff)
            except ValueError as error:
                self.warn(f"{label} chart skipped: {error}")
                continue
            skipped_opens += skipped
            if candidate[0]:
                groove = candidate
                if self.is_midi:
                    groove_markers = self.sections.get(suffix + "positions", ())
                ends["RhythmGuitar"] = groove_ends
                break
        drums = None
        if self.has_drums:
            try:
                drum_source = self.drums_midi or read_chart_drums(self.sections, ini)
                drums = compile_drums(drum_source, tempo, self.warn)
                if drums is not None:
                    ends["Drums"] = drums.playable_ends()
                    if drums.pro:
                        ends["ProDrums"] = ends["Drums"]
            except ValueError as error:
                self.warn(f"Drums chart skipped: {error}")

        # Clone Hero uses a single end across the whole song, including unselected tiers.
        last_instrument = max((end for tiers in ends.values() for end in tiers.values()), default=0)

        def valid_marker(latest):
            # Compare ticks, not a fixed time interval. The tempo can change during this beat.
            return end_marker is not None and end_marker >= round(tempo.tick_at(latest)) + resolution

        def song_end(vocal_end):
            latest = max(last_instrument, vocal_end)
            full = max(audio_us, latest)
            return min(tempo.time(end_marker), full) if valid_marker(latest) else full

        vocals, vocal_note_end = b"", 0
        if self.vocals_midi is not None:
            try:
                vocals, vocal_note_end = compile_vocals(self.vocals_midi, tempo, audio_us, self.warn, song_end,
                                                         percussion=not _legacy_score)
                ends["Vocals"] = {"expert": vocal_note_end}
            except ValueError as error:
                self.warn(f"Vocals chart skipped: {error}")
        if lead_error is not None:
            if drums is None and not vocals:
                raise lead_error
            self.warn(f"Lead chart skipped: {lead_error}")
        if not lead[0] and groove is None and drums is None and not vocals:
            error = next((warning for warning in self.warnings if "chart skipped:" in warning), None)
            raise ValueError(unplayable_reason(
                skipped_opens, error=error, keys=any(name.endswith("keyboard") for name in self.sections),
                vocals=any(name.endswith("vocals") for name in self.sections)))

        end_us = song_end(vocal_note_end)
        if end_us > INT32_MAX * 1000:
            raise ValueError("Chart duration is outside the game's signed 32-bit millisecond range.")
        if end_marker is not None and not valid_marker(max(last_instrument, vocal_note_end)):
            self.warn("Ignored a premature chart end marker less than one beat after the last note or sustain.")
        practice_sections = [(time, name) for time, name in practice_sections if 0 <= time < end_us and name]
        if not practice_sections:
            practice_sections.append((0, "Start"))
        # STSG has one power list per instrument. Only text charts can
        # author a different list (including an empty list) on each tier.
        self.power_variants = {}
        variants = None if self.is_midi else self.power_variants
        lead = finish_guitar(lead, end_us, "Lead", self.warn, variants=variants)
        if groove is not None:
            groove = finish_guitar(groove, end_us, label, self.warn, variants=variants, index=5)
        if drums is not None:
            drums.phrases = drum_phrases(drum_source, tempo, drums.notes, end_us, self.warn, variants=variants)
            if not _legacy_score:
                drums.body, drums.hats = compile_motion(drum_source, tempo, end_us)
        origin = tempo.tick_at(0)
        signature_points = {0: signatures[0][1]}
        for tick, signature in signatures[1:]:
            signature_points[max(0, round(tick - origin))] = signature
        lead_positions, groove_positions = [], []
        if not _legacy_score:
            if lead[0] and lead_markers:
                lead_positions = compile_hand_positions(lead_markers, tempo, end_us)
            if groove_markers:
                groove_positions = compile_hand_positions(groove_markers, tempo, end_us)
        compiled = make_stsg(resolution, end_us, tempo.tempo_points(), sorted(signature_points.items()),
                             build_beat_track(tempo, signatures, end_us), sorted(practice_sections, key=lambda s: s[0]), *lead,
                             groove=groove, drums=drums, vocals=vocals,
                             lead_positions=lead_positions, groove_positions=groove_positions)
        # Only Lead scoring changed. Recreate the old bytes for other parts' score keys.
        self.pre_solo_chart = None
        if self.is_midi and lead[2] and len(ends) > 1:
            self.pre_solo_chart = replace_track(without_animation(compiled), 4, guitar_track(lead[0], lead[1], ()))
        self.pre_percussion_chart = self.pre_percussion_solo_chart = None
        if not _legacy_score and vocals and self.vocals_midi.percussion:
            previous, old_end = compile_vocals(self.vocals_midi, tempo, audio_us, self.warn, song_end,
                                               percussion=False)
            if previous != vocals:
                if song_end(old_end) == end_us:
                    self.pre_percussion_chart = replace_track(without_animation(compiled), 7, previous)
                    if self.pre_solo_chart is not None:
                        self.pre_percussion_solo_chart = replace_track(self.pre_solo_chart, 7, previous)
                else:
                    # A late clap can invalidate an end marker and change several other blocks.
                    prior = replace(self, warnings=[])
                    self.pre_percussion_chart = prior.compile(audio_us, ini, allow_partial_lead=allow_partial_lead,
                                                              _legacy_score=True)[0]
                    self.pre_percussion_solo_chart = prior.pre_solo_chart
        parts = {part: tuple(tiers) for part, tiers in ends.items()}
        self.gameplay_end_us = end_us
        return compiled, parts, round(60_000_000 / float(tempos[0]), 3), skipped_opens
