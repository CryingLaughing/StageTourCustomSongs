"""Compile authored solo MIDI vocals for Stage Tour."""

from bisect import bisect_right
from collections import defaultdict
from dataclasses import dataclass
from struct import pack

from chart_codec import delta_series, section_name, unsigned_varint


LEAD_VOCALS = "PART VOCALS"
HARMONY_TRACK_NAMES = {"HARM1", "HARM2", "HARM3", "PART HARM1", "PART HARM2", "PART HARM3"}
PHRASE_NOTES = (105, 106)
POWER_NOTE = 116
MIN_PITCH, MAX_PITCH = 36, 84
TALKIE_PITCH = 0
SPLINE_ON = 0x80


@dataclass
class VocalSource:
    notes: list
    phrases: list
    powers: list


def phrase_intervals(intervals):
    result = []
    for start, end in sorted(set(intervals)):
        if end <= start:
            continue
        if result and start < result[-1][1]:
            start, previous_end = result.pop()
            end = max(previous_end, end)
        result.append((start, end))
    return result


def vocal_words(track, note_ticks):
    words = {}
    # Rock Band exports use lyric metadata. Some other editors use text
    # metadata, which also carries directives such as [idle] or [play].
    for explicit, events in ((True, track.lyrics), (False, track.text)):
        for tick, lyric in events:
            if not lyric or not explicit and lyric.startswith("[") and lyric.endswith("]"):
                continue
            if tick not in note_ticks:
                continue
            if explicit and tick in words and words[tick] != lyric:
                raise ValueError(f"conflicting lyrics at MIDI tick {tick}")
            words.setdefault(tick, lyric)
    return words


def read_midi_vocals(tracks):
    from midi_import import paired_ranges

    candidates = [track for track in tracks if track.name == LEAD_VOCALS]
    if not candidates:
        return None
    if len(candidates) != 1:
        raise ValueError("more than one PART VOCALS track")
    track, = candidates
    if track.error:
        raise ValueError(track.error)

    markers = defaultdict(list)
    notes = set()
    # Ignore unrelated animation and effects notes. Paired ranges preserve
    # authored duration and omit incomplete MIDI note-ons.
    for (_, pitch), intervals in paired_ranges(track.keys).items():
        if MIN_PITCH <= pitch <= MAX_PITCH:
            notes.update((start, end, pitch) for start, end in intervals if end > start)
        elif pitch in (*PHRASE_NOTES, POWER_NOTE):
            markers[pitch].extend(intervals)
    phrases = phrase_intervals(interval for pitch in PHRASE_NOTES for interval in markers[pitch])
    words = vocal_words(track, {start for start, _, _ in notes})
    if not notes or not phrases or not words:
        raise ValueError("PART VOCALS requires paired notes, timed lyrics and authored phrases")
    powers = phrase_intervals(markers[POWER_NOTE])
    return VocalSource([(start, end, pitch, words.get(start, "")) for start, end, pitch in sorted(notes)],
                       phrases, powers)


def timed_phrases(phrases, tempo, limit_us):
    for start, end in phrases:
        left, right = max(0, tempo.time(start)), tempo.time(end)
        if limit_us is not None:
            right = min(limit_us, right)
        if left < right:
            yield left, right


def vocal_phrase_series(phrases, *, typed=False):
    data = bytearray(pack("<I", len(phrases)))
    previous_end = 0
    for start, end, *kind in phrases:
        data += unsigned_varint(start - previous_end)
        data += unsigned_varint(end - start)
        if typed:
            data += bytes(kind)
        previous_end = end
    return bytes(data)


def encode_vocals(phrases, lyrics, spline):
    powers = [(start, end) for start, end, power in phrases if power]
    windows = []
    power_available = False
    for left, right in zip(phrases, phrases[1:]):
        power_available |= bool(left[2])
        if power_available and left[1] < right[0]:
            windows.append((left[1], right[0]))
    return b"".join((
        vocal_phrase_series(phrases, typed=True),
        bytes(12),  # Secondary phrases, range shifts, lyric shifts.
        vocal_phrase_series(windows),
        vocal_phrase_series(powers),
        pack("<i", 0),  # Concert tuning.
        delta_series(lyrics, section_name),
        delta_series(spline, lambda raw: bytes((raw,))),
        bytes(12),  # Playable percussion, percussion sounds, key signatures.
    ))


def compile_vocals(source, tempo, audio_us, warn, song_end, *, bounded=False):
    limit_us = audio_us if bounded else None
    phrases = list(timed_phrases(source.phrases, tempo, limit_us))
    powers = list(timed_phrases(source.powers, tempo, limit_us))
    phrase_starts = [start for start, _ in phrases]
    power_starts = [start for start, _ in powers]
    used_phrases = set()
    lyrics, spline = [], []
    skipped, trimmed = 0, 0
    previous_end = -1
    previous_pitch = 0
    previous_phrase = -1

    for start_tick, end_tick, pitch, authored in source.notes:
        start, end = tempo.time(start_tick), tempo.time(end_tick)
        phrase = bisect_right(phrase_starts, start) - 1
        if start < 0 or phrase < 0 or start >= phrases[phrase][1] or end <= start:
            skipped += 1
            continue
        if start < previous_end:
            if not bounded and start >= audio_us:
                # A malformed overlapping tail must not invalidate an otherwise playable track.
                return compile_vocals(source, tempo, audio_us, warn, song_end, bounded=True)
            raise ValueError(f"overlapping solo vocal notes at MIDI tick {start_tick}")
        limit = min(end, phrases[phrase][1])
        if limit < end:
            end = limit
            trimmed += 1
        lyric = authored.rstrip("#^")
        if lyric != authored:
            pitch = TALKIE_PITCH
        slide = lyric == "+"
        if slide:
            lyric = ""

        # A spline segment is active from its On point to the next point.
        # Express adjacent notes without a duplicate timestamp or moving the
        # second attack. A continuation keeps the preceding segment active.
        if start == previous_end:
            if start - 1 <= spline[-2][0]:
                raise ValueError(f"adjacent vocal notes are too short at MIDI tick {start_tick}")
            spline[-1] = start - 1, previous_pitch
        if slide and previous_pitch and pitch and previous_phrase == phrase:
            spline[-1] = spline[-1][0], previous_pitch | SPLINE_ON

        lyrics.append((start, lyric))
        spline.extend(((start, pitch | SPLINE_ON), (end, pitch)))
        used_phrases.add(phrase)
        previous_phrase, previous_end, previous_pitch = phrase, end, pitch

    if not spline or not any(lyric for _, lyric in lyrics):
        raise ValueError("no vocal notes with timed lyrics were found within the audio and authored phrases")

    # Only sung syllables determine the end. Phrase padding and power ranges follow it.
    note_end = spline[-1][0]
    end_us = song_end(note_end)
    compiled_phrases = []
    for index in sorted(used_phrases):
        start, end = phrases[index]
        end = min(end, end_us)
        power_index = bisect_right(power_starts, start) - 1
        powered = power_index >= 0 and end <= powers[power_index][1]
        compiled_phrases.append((start, end, int(powered)))
    if skipped:
        label = "note" if skipped == 1 else "notes"
        warn(f"Ignored {skipped} vocal {label} outside the audio or authored phrases, or too short to play.")
    if trimmed:
        label = "note" if trimmed == 1 else "notes"
        warn(f"Trimmed {trimmed} vocal {label} at an authored phrase or audio boundary.")
    return encode_vocals(compiled_phrases, lyrics, spline), note_end
