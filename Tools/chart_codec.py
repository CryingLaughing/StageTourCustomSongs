"""Encode the native chart blocks used by Stage Tour's five-fret reader."""

from struct import pack


SONG_VERSION = 26071401
CHART_VERSION = 26110701
SONG_HEADER_SIZE = 56
INT32_MAX = 2**31 - 1
DIFFICULTIES = ("easy", "medium", "hard", "expert")
STYLES = {"strum": 0, "hopo": 1, "tap": 2}


def unsigned_varint(value):
    if not 0 <= value <= INT32_MAX:
        raise ValueError(f"{value} is outside the native chart's 7-bit integer range")
    encoded = bytearray()
    while value >= 128:
        encoded.append((value & 127) | 128)
        value >>= 7
    encoded.append(value)
    return bytes(encoded)


def track_block(payload):
    return pack("<4sI", b"STtk", len(payload)) + payload


def delta_series(entries, encode_value):
    output = bytearray(pack("<I", len(entries)))
    previous = 0
    for time, value in entries:
        output += unsigned_varint(time - previous)
        output += encode_value(value)
        previous = time
    return output


def section_name(name):
    content = name.encode("utf-8")
    return unsigned_varint(len(content)) + content


def guitar_track(difficulties, powers, solos):
    # The six leading lists are powers, solos, two face-off lists, fret positions,
    # and active stem changes.
    block = delta_series(powers, unsigned_varint) + delta_series(solos, unsigned_varint) + bytes(16)
    for difficulty in DIFFICULTIES:
        notes = difficulties.get(difficulty, [])
        entries = []
        for time, style, lane_sustains in notes:
            for lane_mask, duration in lane_sustains:
                entries.append((time, (STYLES[style] << 6 | lane_mask, duration)))
        block += delta_series(entries, lambda value: bytes((value[0],)) + unsigned_varint(value[1]))
    return block


def drum_track(track):
    from drum_import import EXPERT, PHRASE_ORDER

    block = b"".join(delta_series(track.phrases[label], unsigned_varint) for label in PHRASE_ORDER)
    block += bytes(12)  # Empty body, leg, and hi-hat animation lists.
    for difficulty in DIFFICULTIES:
        hits = track.notes.get(difficulty, ())
        block += delta_series([(time, (lanes, dynamics)) for time, lanes, dynamics, _ in hits], bytes)
    flags = [(time, mark) for time, _, _, mark in track.notes.get(EXPERT, ()) if mark]
    return block + delta_series(flags, lambda mark: bytes((mark,)))


def make_stsg(resolution, duration_us, tempos, signatures, beats, sections, difficulties, powers, solos=(), *, groove=None, drums=None):
    sync = delta_series(tempos, lambda period: pack("<I", period))
    sync += delta_series(signatures, bytes)
    tracks = (
        sync, delta_series(beats, lambda kind: bytes((kind,))), delta_series(sections, section_name),
        b"", guitar_track(difficulties, powers, solos) if difficulties else b"",
        guitar_track(*groove) if groove else b"", drum_track(drums) if drums else b"", b"", b"", b"",
    )
    chart = pack("<4sIIq", b"STct", CHART_VERSION, resolution, duration_us)
    chart += b"".join(track_block(track) for track in tracks)
    return pack("<4sI6q", b"STSG", SONG_VERSION, -1, 0, SONG_HEADER_SIZE, len(chart), -1, 0) + chart
