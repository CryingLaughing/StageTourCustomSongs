"""Read Clone Hero drum gems and compile Stage Tour's shared four-lane track."""

from collections import defaultdict
from dataclasses import dataclass, field
import re

from chart_codec import DIFFICULTIES, INT32_MAX


DRUM_TRACK_NAMES = ("PART DRUMS", "PART DRUM")
LANE_BASES = (60, 72, 84, 96)
MIDI_LANES = {base + lane: (tier, lane) for tier, base in zip(DIFFICULTIES, LANE_BASES) for lane in range(6)}
PLUS_KICK = 1
FLAM = 4
EXPERT = "expert"
PHRASE_ORDER = ("power", "solo", "single_roll", "double_roll", "fill", "disco_flip", "player_one", "player_two")
CHART_PHRASE_TYPES = {2: "power", 64: "fill", 65: "single_roll", 66: "double_roll"}
# The legacy guitar multiplier_note override does not change drum phrases.
MIDI_PHRASE_NOTES = {103: "solo", 105: "player_one", 106: "player_two", 116: "power",
                     126: "single_roll", 127: "double_roll"}
DRUM_INTERVAL_NOTES = {*MIDI_PHRASE_NOTES, 109, 110, 111, 112, *range(120, 125)}
MIX_EVENT = re.compile(r"mix[ _]+([0-3])[ _]+drums\d*(dnoflip|d)?\b", re.IGNORECASE)
CHART_HIT = re.compile(r"N\s+(?:[0-5]|32)(?=\s)", re.IGNORECASE)


@dataclass
class DrumHit:
    pads: set = field(default_factory=set)
    cymbals: set = field(default_factory=set)
    accents: set = field(default_factory=set)
    ghosts: set = field(default_factory=set)
    extra_kick: bool = False
    flam: bool = False


@dataclass
class DrumSource:
    tiers: dict = field(default_factory=dict)
    phrases: dict = field(default_factory=dict)
    global_phrases: dict = field(default_factory=dict)
    pro: bool = False
    five_lane: bool = False
    animation: list = field(default_factory=list)


@dataclass
class DrumTrack:
    notes: dict
    phrases: dict
    pro: bool
    body: list = field(default_factory=list)
    hats: list = field(default_factory=list)

    def playable_ends(self):
        ends = {}
        for tier, hits in self.notes.items():
            # A trailing double-kick alone is invisible on standard Expert.
            for time, lanes, _, flags in reversed(hits):
                if not flags & PLUS_KICK or lanes & ~1:
                    ends[tier] = time + 1
                    break
        if any(flags & PLUS_KICK for _, _, _, flags in self.notes.get(EXPERT, ())):
            ends["expert_plus"] = self.notes[EXPERT][-1][0] + 1
        return ends


def enabled(ini, key):
    return ini.get(key, "").strip().lower() in ("true", "1", "yes")


def has_chart_drums(sections):
    return any(CHART_HIT.match(value) for tier in DIFFICULTIES for _, _, value in sections.get(tier + "drums", ()))


def read_chart_drums(sections, ini):
    from chart_import import events, literal, positive_or_zero

    source = DrumSource(pro=enabled(ini, "pro_drums"), five_lane=enabled(ini, "five_lane_drums"))
    explicit_pro = source.pro and not source.five_lane
    for tier in DIFFICULTIES:
        hits = defaultdict(DrumHit)
        phrases = defaultdict(list)
        solo_marks = []
        mix_events = []
        for tick, kind, args, context in events(sections.get(tier + "drums", ())):
            if kind == "E":
                name = literal(args).strip("[] ").casefold()
                if name in {"solo", "solo_start", "soloend", "solo_end"}:
                    solo_marks.append((tick, name in {"solo", "solo_start"}))
                else:
                    mix_events.append((tick, name))
                continue
            fields = args.split()
            if kind not in ("S", "N") or len(fields) != 2:
                raise ValueError(f"{context}: unsupported drums event {kind}")
            code, duration = (positive_or_zero(value, context) for value in fields)
            if kind == "S":
                if code in CHART_PHRASE_TYPES:
                    phrases[CHART_PHRASE_TYPES[code]].append((tick, tick + duration))
                continue
            if 0 <= code <= 5:
                hits[tick].pads.add(code)
                source.five_lane |= code == 5 and not explicit_pro
            elif code == 32:
                hits[tick].extra_kick = True
            elif 34 <= code <= 38:
                hits[tick].accents.add(code - 33)
            elif 40 <= code <= 44:
                hits[tick].ghosts.add(code - 39)
            elif 66 <= code <= 68:
                hits[tick].cymbals.add(code - 64)
                source.pro = True
            elif code == 109:
                hits[tick].flam = True
        solo_start = None
        for tick, starts in sorted(solo_marks, key=lambda event: event[0]):
            if starts and solo_start is None:
                solo_start = tick
            elif not starts and solo_start is not None:
                phrases["solo"].append((solo_start, tick))
                solo_start = None
        source.tiers[tier] = {tick: hit for tick, hit in hits.items() if hit.pads or hit.extra_kick}
        phrases["disco_flip"] = disco_ranges(mix_events, max(hits, default=0), DIFFICULTIES.index(tier))
        source.phrases[tier] = dict(phrases)
    return source


def read_midi_drums(tracks, ini):
    from midi_import import TickRanges, paired_ranges

    drum = next((track for name in DRUM_TRACK_NAMES for track in tracks if track.name == name), None)
    if drum is None:
        return None
    source = DrumSource(pro=enabled(ini, "pro_drums"), five_lane=enabled(ini, "five_lane_drums"))
    intervals = defaultdict(list)
    marker_events = (event for event in drum.keys if event[2] in DRUM_INTERVAL_NOTES)
    for (_, note), ranges in paired_ranges(marker_events).items():
        intervals[note].extend(ranges)
    velocity = drum.drum_velocity
    source.pro |= any(intervals[note] for note in (110, 111, 112))
    fifth_notes = {base + 5 for base in LANE_BASES}
    source.five_lane |= not source.pro and any(starts and note in fifth_notes for _, _, note, starts in drum.keys)
    dynamics = any(text.strip("[] ").casefold() == "enable_chart_dynamics" for _, text in drum.text)
    toms = {pad: TickRanges(intervals[108 + pad]) for pad in (2, 3, 4)}
    flam = TickRanges(intervals[109])
    source.global_phrases = {label: intervals[note] for note, label in MIDI_PHRASE_NOTES.items()}
    source.global_phrases["fill"] = intervals[120] or next((intervals[note] for note in range(121, 125) if intervals[note]), [])
    last_tick = max((event[0] for event in drum.keys), default=0)

    source.tiers = {tier: defaultdict(DrumHit) for tier in DIFFICULTIES}
    for tick, channel, note, starts in drum.keys:
        if note == 25 or (starts and 26 <= note <= 51 and note != 33):
            source.animation.append((tick, note, starts))
            continue
        if not starts:
            continue
        if note == 95:
            source.tiers[EXPERT][tick].extra_kick = True
            continue
        chart_lane = MIDI_LANES.get(note)
        if chart_lane is None:
            continue
        tier, lane = chart_lane
        hit = source.tiers[tier][tick]
        hit.pads.add(lane)
        if source.pro and lane in toms and not toms[lane].contains(tick):
            hit.cymbals.add(lane)
        if dynamics and lane:
            strength = velocity.get((tick, channel, note))
            if strength == 127:
                hit.accents.add(lane)
            elif strength == 1:
                hit.ghosts.add(lane)
        hit.flam = flam.contains(tick)
    for tier_index, tier in enumerate(DIFFICULTIES):
        source.phrases[tier] = {"disco_flip": disco_ranges(drum.text, last_tick, tier_index)}
    return source


def disco_ranges(text, last_tick, tier_index):
    ranges = []
    start = None
    for tick, value in sorted(text, key=lambda event: event[0]):
        match = MIX_EVENT.fullmatch(value.strip("[] "))
        if not match or int(match[1]) != tier_index:
            continue
        if match[2] and match[2].casefold() == "d":
            if start is None:
                start = tick
        elif start is not None:
            ranges.append((start, tick))
            start = None
    if start is not None:
        ranges.append((start, last_tick + 1))
    return ranges


def compile_track(source, tempo, warn):
    if source is None or not any(source.tiers.values()):
        return None
    if source.five_lane:
        warn("Five-lane drum hits were mapped to the native four-lane Pro layout.")
    notes = {}
    for tier, hits in source.tiers.items():
        events = []
        for tick, hit in sorted(hits.items()):
            timestamp = tempo.time(tick)
            if timestamp < 0:
                raise ValueError(f"Drums chart: note at tick {tick} falls outside the song")
            if events and timestamp <= events[-1][0]:
                raise ValueError(f"Drums chart: notes at nearby ticks share a time at tick {tick}")
            lanes, dynamics = map_hit(hit, source.five_lane, warn)
            flags = 0
            # Clone Hero merges same-tick kick flags. A regular kick on the
            # same tick does not cancel the authored 2x Kick marker.
            if hit.extra_kick and tier == EXPERT:
                lanes |= 1
                flags |= PLUS_KICK
            if hit.flam:
                if tier == EXPERT:
                    flags |= FLAM
                else:
                    warn("The native chart stores flam markers only on Expert drums.")
            if lanes:
                events.append((timestamp, lanes, dynamics, flags))
        if events:
            notes[tier] = events
    if not notes:
        return None
    for hits in notes.values():
        if not representable(note[0] for note in hits):
            raise ValueError("A drum-note time gap exceeds the native chart's signed 32-bit delta range.")
    return DrumTrack(notes, {}, source.pro or source.five_lane)


def compile_phrases(source, tempo, notes, end_us, warn, *, variants=None):
    def mapped(raw, label):
        spans = ((max(0, tempo.time(start)), min(end_us, tempo.time(end))) for start, end in raw)
        intervals = sorted({(start, end - start) for start, end in spans if start < end})
        if not representable(start for start, _ in intervals) or any(length > INT32_MAX for _, length in intervals):
            warn(f"Drum {label.replace('_', ' ')} phrases were omitted because their timing exceeds the native chart range.")
            return []
        return intervals

    phrases = {}
    for label in PHRASE_ORDER:
        raw = next((source.phrases.get(tier, {}).get(label) for tier in reversed(DIFFICULTIES)
                    if tier in notes and source.phrases.get(tier, {}).get(label)), ())
        if not raw:
            raw = source.global_phrases.get(label, ())
        phrases[label] = mapped(raw, label)
    if variants is not None and len(notes) > 1:
        for tier in notes:
            own = mapped(source.phrases.get(tier, {}).get("power", ()), "power")
            if own != phrases["power"]:
                variants[f"6.{tier.title()}"] = own
    return phrases


def representable(times):
    previous = 0
    for time in times:
        if time - previous > INT32_MAX:
            return False
        previous = time
    return True


def map_hit(hit, five_lane, warn):
    lanes = dynamics = 0
    for lane in sorted(hit.pads):
        color = lane
        if lane == 5:
            # A stray fifth pad on Pro also means green tom. Move it to blue
            # on a collision without changing the rest of the chart's layout.
            color = native = 3 if 4 in hit.pads and 3 not in hit.pads else 4
            if five_lane and 4 in hit.pads and 3 in hit.pads:
                warn("A five-lane drum chord uses blue, orange and green together. Pro Drums keeps all three as distinct hits.")
        elif five_lane:
            native = lane + 3 if lane in (2, 4) else lane
        else:
            native = lane + 3 if lane in hit.cymbals else lane
        lanes |= 1 << native
        if lane in hit.accents and color:
            dynamics |= 1 << (color - 1)
        elif lane in hit.ghosts and color:
            dynamics |= 1 << (color + 3)
    return lanes, dynamics
