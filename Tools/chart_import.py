"""Read conventional Feedback/Moonscraper charts for five-fret Lead and Groove."""

from bisect import bisect_right
from collections import defaultdict
from dataclasses import dataclass, field
from decimal import Decimal
from fractions import Fraction
import re

from chart_codec import DIFFICULTIES, INT32_MAX, make_stsg
from drum_import import CHART_HIT, DrumSource, compile_track as compile_drums, has_chart_drums, read_chart_drums


LANE_MASKS = {0: 2, 1: 4, 2: 8, 3: 16, 4: 32}
FORCE, TAP, OPEN = 5, 6, 7
OPEN_MASK = 0x01
GROOVE_TRACKS = (("doublebass", "Bass"), ("doublerhythm", "Rhythm guitar"))
GUITAR_TRACKS = ("single", *(suffix for suffix, _ in GROOVE_TRACKS))
SECTION = re.compile(r"\[([^\[\]]+)\]\s*(\{)?$")
NAMED_SECTION = re.compile(r"(?:section[ _]+|prc_)(.+)", re.IGNORECASE)
GUITAR_HIT = re.compile(r"N\s+\+?0*([0-47])\s+\+?\d+\Z", re.IGNORECASE)


def without_comment(line):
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


def positive_or_zero(value, context):
    try:
        parsed = int(value)
    except (TypeError, ValueError) as error:
        raise ValueError(f"{context}: expected a whole number, got {value!r}") from error
    if not 0 <= parsed <= INT32_MAX:
        raise ValueError(f"{context}: expected a non-negative 32-bit value")
    return parsed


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
    periods: list
    starts: list

    @classmethod
    def create(cls, resolution, offset_us, tempos):
        ticks = sorted(tempos)
        periods = [tempos[tick] for tick in ticks]
        starts = [Fraction(offset_us)]
        for index in range(1, len(ticks)):
            elapsed = Fraction((ticks[index] - ticks[index - 1]) * periods[index - 1], resolution)
            starts.append(starts[-1] + elapsed)
        return cls(resolution, offset_us, ticks, periods, starts)

    def exact_time(self, tick):
        index = bisect_right(self.ticks, tick) - 1
        return self.starts[index] + Fraction((tick - self.ticks[index]) * self.periods[index], self.resolution)

    def time(self, tick):
        return round(self.exact_time(tick))

    def tick_at(self, time):
        index = max(0, bisect_right(self.starts, time) - 1)
        return self.ticks[index] + (time - self.starts[index]) * self.resolution / self.periods[index]

    def tempo_points(self):
        origin = self.tick_at(0)
        first = max(0, bisect_right(self.starts, 0) - 1)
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
            period = value if code == "U" else round(Fraction(60_000_000_000, value))
            if not 0 < period <= INT32_MAX:
                raise ValueError(f"{context}: tempo exceeds the native chart's range")
            tempos[tick] = period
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
    last_tick = tempo.tick_at(duration_us)
    for index, (start, (numerator, exponent)) in enumerate(signatures):
        next_time = signatures[index + 1][0] if index + 1 < len(signatures) else last_tick
        stop = min(next_time, last_tick)
        beat_length = Fraction(tempo.resolution * 4, 2**exponent)
        beat_index = max(0, (tempo.tick_at(0) - start) // beat_length)
        tick = start + beat_index * beat_length
        while tick < stop:
            time = tempo.time(tick)
            if 0 <= time < duration_us:
                beats[time] = min(beats.get(time, 1), 1 if beat_index % numerator else 0)
            beat_index += 1
            tick += beat_length
    return sorted(beats.items())


def parse_guitar(rows, tempo, end_us, hopo_ticks):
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
    if gems:
        occupied = {tempo.time(tick) for tick in gems}
        for tick, length in sorted(opens.items()):
            time = tempo.time(tick)
            if time in occupied or not 0 <= time < end_us:
                skipped_opens += 1
            else:
                gems[tick][OPEN] = length
                occupied.add(time)
    else:
        skipped_opens += len(opens)
    notes = []
    previous_lanes = set()
    previous_tick = None
    for tick, lanes in sorted(gems.items()):
        time = tempo.time(tick)
        if not 0 <= time < end_us:
            raise ValueError(f"notes.chart: note at tick {tick} falls outside the song; check Offset, delay and audio length")
        if notes and notes[-1][0] >= time:
            raise ValueError(f"notes.chart: notes at nearby ticks collapse to the same microsecond at tick {tick}")
        hopo = previous_tick is not None and tick - previous_tick <= hopo_ticks and len(lanes) == 1 and lanes.keys() != previous_lanes
        if FORCE in modifiers[tick] and (previous_tick is not None or OPEN in lanes):
            hopo = not hopo
        style = "tap" if TAP in modifiers[tick] else "hopo" if hopo else "strum"
        by_sustain = defaultdict(int)
        for lane, length in lanes.items():
            finish = tempo.time(tick + length)
            if finish > end_us:
                finish = end_us
            by_sustain[finish - time] |= OPEN_MASK if lane == OPEN else LANE_MASKS[lane]
        notes.append((time, style, [(mask, length) for length, mask in sorted(by_sustain.items())]))
        previous_lanes = lanes.keys()
        previous_tick = tick

    mapped_powers = []
    for tick, length in sorted(powers.items()):
        start, finish = tempo.time(tick), tempo.time(tick + length)
        if start == finish:
            finish += 1
        start, finish = max(0, start), min(end_us, finish)
        if start < finish:
            mapped_powers.append((start, finish - start))
    solos = []
    start = None
    for tick, marker in sorted(markers, key=lambda entry: entry[0]):
        time = tempo.time(tick)
        if marker in {"solo", "solo_start"}:
            if start is None and 0 <= time < end_us:
                start = time
        elif start is not None and time > start:
            solos.append((start, min(time, end_us) - start))
            start = None
    return notes, mapped_powers, solos, skipped_opens


def compile_guitar_part(sections, suffix, part_name, tempo, end_us, hopo_ticks, warn):
    difficulties, phrase_lists, solo_lists = {}, [], []
    skipped_opens = 0
    for difficulty in DIFFICULTIES:
        notes, powers, solos, skipped = parse_guitar(sections.get(difficulty + suffix, []), tempo, end_us, hopo_ticks)
        skipped_opens += skipped
        if notes:
            difficulties[difficulty] = notes
            phrase_lists.append(powers)
            solo_lists.append(solos)
        elif powers and not skipped:
            warn(f"Ignored power phrases in the empty {difficulty.capitalize()} {part_name} chart.")
    powers = next((phrases for phrases in reversed(phrase_lists) if phrases), [])
    solos = next((phrases for phrases in reversed(solo_lists) if phrases), [])
    return (difficulties, powers, solos), skipped_opens


@dataclass
class SourceChart:
    sections: dict
    metadata: dict
    skipped_opens: int = 0
    warnings: list = field(default_factory=list)
    groove_midi: dict = field(default_factory=dict)
    drums_midi: DrumSource | None = None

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

    def last_hit_before(self, tempo, audio_us):
        latest = -1
        open_ends = {}
        chart_parts = (*((suffix, GUITAR_HIT) for suffix in GUITAR_TRACKS), ("drums", CHART_HIT))
        for suffix, hit in chart_parts:
            for difficulty in DIFFICULTIES:
                last_playable = last_open = -1
                for _, position, contents in self.sections.get(difficulty + suffix, ()):
                    match = hit.match(contents)
                    if not match:
                        continue
                    try:
                        tick = int(position)
                    except ValueError:
                        continue  # The part compiler reports malformed events in context.
                    if 0 <= tick <= INT32_MAX:
                        start = tempo.time(tick)
                        if 0 <= start < audio_us:
                            if hit is GUITAR_HIT and match[1] == str(OPEN):
                                last_open = max(last_open, start)
                            else:
                                last_playable = max(last_playable, start)
                if last_playable >= 0:
                    latest = max(latest, last_playable)
                    open_ends[suffix] = max(open_ends.get(suffix, -1), last_open)
        if self.drums_midi:
            for hits in self.drums_midi.tiers.values():
                for tick in hits:
                    start = tempo.time(tick)
                    if latest < start < audio_us:
                        latest = start
        # An open note can invalidate an end marker only on a track the compiler would use.
        for choices in ((("single", "Lead"),), GROOVE_TRACKS):
            if all(open_ends.get(suffix, -1) <= latest for suffix, _ in choices):
                continue
            for suffix, label in choices:
                if suffix not in open_ends or self.groove_midi.get(suffix, (0, None))[1] is not None:
                    continue
                try:
                    (difficulties, _, _), _ = compile_guitar_part(
                        self.sections, suffix, label, tempo, audio_us, tempo.resolution * 65 // 192, lambda _: None)
                except ValueError:
                    continue
                if difficulties:
                    used_opens = (time for notes in difficulties.values() for time, _, lanes in notes
                                  if any(mask == OPEN_MASK for mask, _ in lanes))
                    latest = max(latest, max(used_opens, default=-1))
                    break
        return latest

    def compile(self, audio_us, ini):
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
        end_markers = []
        for tick, code, args, _ in events(self.sections.get("events", [])):
            if code != "E":
                continue
            content = literal(args).strip().removeprefix("[").removesuffix("]")
            match = NAMED_SECTION.fullmatch(content)
            if match:
                practice_sections.append((tempo.time(tick), match[1].strip()))
            elif content.lower() == "end":
                explicit_end = tempo.time(tick)
                if 0 < explicit_end < audio_us:
                    end_markers.append(explicit_end)

        end_us = audio_us
        if end_markers:
            last_hit = self.last_hit_before(tempo, audio_us)
            end_us = min((end for end in end_markers if end > last_hit), default=audio_us)
            if any(end <= last_hit for end in end_markers):
                self.warn("Ignored a premature chart end marker before or on a playable note within the audio.")

        practice_sections = [(time, name) for time, name in practice_sections if 0 <= time < end_us and name]
        if not practice_sections:
            practice_sections.append((0, "Start"))
        hopo_error = None
        if ini.get("eighthnote_hopo", "").strip().lower() in {"1", "true"}:
            hopo_error = "song.ini eighthnote_hopo is unsupported; use .chart note modifiers and the default threshold"
        elif any(ini.get(key, "").strip() not in ("", "0", "-1") for key in ("hopo_frequency", "hopofreq")):
            hopo_error = "song.ini custom HOPO thresholds are unsupported; use .chart note modifiers"
        if hopo_error and any(
            (match := GUITAR_HIT.match(contents)) and int(match[1]) in LANE_MASKS
            for suffix in GUITAR_TRACKS for difficulty in DIFFICULTIES
            for _, _, contents in self.sections.get(difficulty + suffix, ())
        ):
            raise ValueError(hopo_error)

        hopo_ticks = resolution * 65 // 192
        lead_error = None
        try:
            lead, skipped_opens = compile_guitar_part(self.sections, "single", "Lead", tempo, end_us, hopo_ticks, self.warn)
        except ValueError as error:
            if not self.has_drums:
                raise
            lead_error = error
            lead, skipped_opens = ({}, (), ()), 0
        skipped_opens += self.skipped_opens
        groove = None
        for suffix, label in GROOVE_TRACKS:
            midi_open_count, midi_error = self.groove_midi.get(suffix, (0, None))
            skipped_opens += midi_open_count
            if midi_error is not None:
                self.warn(f"{label} chart skipped: {midi_error}")
                continue
            try:
                candidate, skipped = compile_guitar_part(self.sections, suffix, label, tempo, end_us, hopo_ticks, self.warn)
            except ValueError as error:
                self.warn(f"{label} chart skipped: {error}")
                continue
            skipped_opens += skipped
            if candidate[0]:
                groove = candidate
                break
        drums = None
        if self.has_drums:
            try:
                drum_source = self.drums_midi or read_chart_drums(self.sections, ini)
                drums = compile_drums(drum_source, tempo, end_us, self.warn)
            except ValueError as error:
                self.warn(f"Drums chart skipped: {error}")
        if lead_error is not None:
            if drums is None:
                raise lead_error
            self.warn(f"Lead chart skipped: {lead_error}")
        if not lead[0] and groove is None and drums is None:
            message = self.warnings[0] if self.warnings else f"Ignored {skipped_opens} open notes."
            raise ValueError(f"No playable Lead, Groove or Drums notes were found. {message}")

        origin = tempo.tick_at(0)
        signature_points = {0: signatures[0][1]}
        for tick, signature in signatures[1:]:
            signature_points[max(0, round(tick - origin))] = signature
        compiled = make_stsg(resolution, end_us, tempo.tempo_points(), sorted(signature_points.items()),
                             build_beat_track(tempo, signatures, end_us), sorted(practice_sections), *lead, groove=groove, drums=drums)
        parts = {}
        if lead[0]:
            parts["LeadGuitar"] = tuple(lead[0])
        if groove is not None:
            parts["RhythmGuitar"] = tuple(groove[0])
        if drums is not None:
            parts["Drums"] = drums.playable_tiers()
            if drums.pro:
                parts["ProDrums"] = parts["Drums"]
        return compiled, parts, round(60_000_000 / tempo.periods[0], 3), skipped_opens
