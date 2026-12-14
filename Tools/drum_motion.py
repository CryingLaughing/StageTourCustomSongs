"""Select Stage Tour drummer patterns from authored hand cues or playable drums."""

from bisect import bisect_left, bisect_right
from collections import Counter
from statistics import median

from chart_codec import DIFFICULTIES
from drum_import import map_hit, representable


# Use the same bits as the compiled drum track. The kick has its own native controller.
SNARE, HIGH, MID, FLOOR, HAT, RIDE, CRASH = (1 << n for n in range(1, 8))
TOMS = HIGH | MID | FLOOR
MIDI_HANDS = {
    **dict.fromkeys(range(26, 30), SNARE), 30: HAT, 31: HAT, 32: MID,
    **dict.fromkeys(range(34, 42), CRASH), 42: RIDE, 43: RIDE, 44: CRASH, 45: CRASH,
    46: HIGH, 47: HIGH, 48: MID, 49: MID, 50: FLOOR, 51: FLOOR,
}

# DrummerBodyAnimationType. The first three variations of each groove are
# hi-hat, ride and crash. The fourth variation uses the middle tom.
NO_SNARE, TWO_BACK, TWO_FRONT, FOUR_BACK, FOUR_FRONT = 0, 3, 7, 11, 15
ROLLS = {SNARE: 33, HIGH: 34, MID: 35, FLOOR: 36, HAT: 37, RIDE: 38, CRASH: 39}
FLAM, CRASH_HIT, RIDE_HIT, SNARE_RIDE, SNARE_CRASH, TOM_HIT = 100, 102, 103, 104, 105, 106
FILL, IDLE = 111, 200
SPEEDS = (0.5, 0.75, 1.0, 1.5, 2.0)


def hand_hits(source, tempo):
    # Rock Band animations can include embellishments absent from every playable
    # tier. Fill uncovered passages only, so a slightly late gem won't double a hit.
    hands = {}
    hats = {}
    for tick, note, on in source.animation:
        if note == 25:
            hats[tick] = int(on)
        else:
            hands[tick] = hands.get(tick, 0) | MIDI_HANDS[note]
    authored = sorted(hands)
    for tier in reversed(DIFFICULTIES):
        playable = source.tiers.get(tier, {})
        if not any(hit.pads - {0} for hit in playable.values()):
            continue
        for tick, hit in playable.items():
            if authored:
                i = bisect_left(authored, tick)
                if ((i and tick - authored[i - 1] < tempo.resolution)
                        or (i < len(authored) and authored[i] - tick < tempo.resolution)):
                    continue
            mask = map_hit(hit, source.five_lane, lambda _: None)[0] & ~1
            if not (source.pro or source.five_lane):
                # On legacy four-pad charts yellow generally keeps time.
                if mask & HIGH:
                    mask = (mask ^ HIGH) | HAT
            if mask:
                hands[tick] = mask
        break
    return sorted(hands.items()), sorted(hats.items())


def pattern(hits, resolution):
    """Choose a native clip and tempo multiplier from a short run of hand strikes."""
    first = hits[0][1]
    if len(hits) == 1:
        if first & CRASH:
            return (SNARE_CRASH if first & SNARE else CRASH_HIT), 1.0
        if first & SNARE:
            return (SNARE_RIDE if first & RIDE else FLAM), 1.0
        return (TOM_HIT if first & TOMS else RIDE_HIT), 1.0

    spacing = median(b[0] - a[0] for a, b in zip(hits, hits[1:]))
    density = resolution / spacing
    strikes = Counter(lane for _, mask, _ in hits for lane in ROLLS if mask & lane)
    main = max(strikes, key=strikes.__getitem__)
    if len(strikes) == 1 and (main & (SNARE | TOMS) or density >= 2.8):
        kind, speed = ROLLS[main], density / 4
    elif sum(strikes[t] for t in (HIGH, MID, FLOOR)) > len(hits) / 2:
        return FILL, 1.0
    else:
        surface = max((HAT, RIDE, CRASH, MID), key=strikes.__getitem__)
        variant = (HAT, RIDE, CRASH, MID).index(surface)
        if not strikes[SNARE] and variant < 3:
            kind, speed = NO_SNARE + variant, density
        elif density < 1.5:
            kind, speed = (TWO_FRONT if first & SNARE else TWO_BACK) + variant, density
        else:
            kind, speed = (FOUR_FRONT if first & SNARE else FOUR_BACK) + variant, density / 2
    return kind, min(SPEEDS, key=lambda v: abs(v - speed))


def compile_motion(source, tempo, end_us):
    hands, hats = hand_hits(source, tempo)
    # Resolve to the same absolute times as the gems, including offsets and
    # tempo changes. Collapsed or out-of-bounds events must never reject a song.
    hands = [(tick, mask, time) for tick, mask in hands if 0 <= (time := tempo.time(tick)) < end_us]
    if not hands:
        return [], []
    body = []
    i = 0
    while i < len(hands):
        tick, _, start = hands[i]
        period = tempo.periods[bisect_right(tempo.ticks, tick) - 1]
        rest = max(900_000, min(1_600_000, period * 3 // 2))
        j = i + 1
        while (j < len(hands) and hands[j][0] - tick < 4 * tempo.resolution
               and hands[j][2] - hands[j - 1][2] < rest):
            j += 1
        cue = pattern(hands[i:j], tempo.resolution)
        if (not body or start - body[-1][0] >= 75_000) and (
                not body or cue != body[-1][1] or cue[0] >= 100):
            body.append((start, cue))
        last = hands[j - 1][2]
        if j == len(hands) or hands[j][2] - last >= rest:
            idle = min(last + min(period, 600_000), end_us - 1)
            if idle - body[-1][0] >= 75_000:
                body.append((idle, (IDLE, 1.0)))
        i = j

    changes = []
    for tick, mode in hats:
        time = max(0, tempo.time(tick))
        if time >= end_us:
            break
        if changes and changes[-1][0] == time:
            changes.pop()
        if mode != (changes[-1][1] if changes else 0):
            changes.append((time, mode))
    if changes and changes[-1][1] and changes[-1][0] < body[-1][0]:
        changes.append((body[-1][0], 0))
    if not representable(time for time, _ in body):
        return [], []
    return body, changes if representable(time for time, _ in changes) else []
