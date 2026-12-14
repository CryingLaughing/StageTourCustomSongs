"""Compile authored solo MIDI vocals for Stage Tour."""

from bisect import bisect_right
from collections import defaultdict
from dataclasses import dataclass
from struct import pack

from chart_codec import INT32_MAX, delta_series, section_name, unsigned_varint


LEAD_VOCALS = "PART VOCALS"
HARMONY_TRACK_NAMES = {"HARM1", "HARM2", "HARM3", "PART HARM1", "PART HARM2", "PART HARM3"}
PHRASE_NOTES = (105, 106)
POWER_NOTE = 116
PERCUSSION_NOTE = 96
MIN_PITCH, MAX_PITCH = 36, 84
TALKIE_PITCH = 0
CLAP_PITCH = 1
CLAP_LENGTH_US = 80_000
POWERED_PHRASE, PERCUSSION_PHRASE = 1, 2
SPLINE_ON = 0x80


@dataclass
class VocalSource:
    notes: list
    phrases: list
    powers: list
    percussion: tuple[int, ...] = ()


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


def lyric_parts(raw):
    # A syllable can carry several MIDI controls in either order. Leave
    # punctuation inside the word alone, including a literal sharp in F#-F.
    word = raw.rstrip("-=#^%/$")
    suffix = raw[len(word):]
    join = "-" in suffix or "=" in suffix
    return word, join, "#" in suffix or "^" in suffix


def vocal_words(track, note_ticks):
    words = {}
    # Rock Band exports use lyric metadata. Some other editors use text
    # metadata, which also carries directives such as [idle] or [play].
    for explicit, events in ((True, track.lyrics), (False, track.text)):
        for tick, lyric in events:
            if not lyric or lyric.startswith("[") and lyric.endswith("]"):
                continue
            if tick not in note_ticks:
                continue
            if explicit and tick in words and words[tick] != lyric:
                # Some exports put a slide and the next word on one note.
                # Prefer the word regardless of event order. If both events
                # are slides, retain any syllable join.
                old, old_join, _ = lyric_parts(words[tick])
                new, new_join, _ = lyric_parts(lyric)
                if old == "+" and new == "+":
                    if new_join and not old_join:
                        words[tick] = lyric
                elif old == "+":
                    words[tick] = lyric
                elif new != "+":
                    raise ValueError(f"conflicting lyrics at MIDI tick {tick}")
                continue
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
        elif pitch in (*PHRASE_NOTES, POWER_NOTE, PERCUSSION_NOTE):
            markers[pitch].extend(intervals)
    phrases = phrase_intervals(interval for pitch in PHRASE_NOTES for interval in markers[pitch])
    words = vocal_words(track, {start for start, _, _ in notes})
    if not notes or not phrases or not words:
        raise ValueError("PART VOCALS requires paired notes, timed lyrics and authored phrases")
    powers = phrase_intervals(markers[POWER_NOTE])
    # MIDI 97 is a sound-only cue. Only 96 carries a playable attack.
    taps = tuple(sorted({start for start, end in markers[PERCUSSION_NOTE] if end > start}))
    return VocalSource([(start, end, pitch, words.get(start, "")) for start, end, pitch in sorted(notes)],
                       phrases, powers, taps)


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


def encode_vocals(phrases, lyrics, spline, taps=()):
    powers = [(start, end) for start, end, kind in phrases if kind == POWERED_PHRASE]
    windows = []
    power_available = False
    for left, right in zip(phrases, phrases[1:]):
        power_available |= left[2] == POWERED_PHRASE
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
        delta_series([(start, None) for start in taps], lambda _: b""),
        bytes(8),  # Percussion sounds, key signatures.
    ))


def add_percussion(ticks, tempo, phrases, phrase_starts, sung_phrases, lyrics, spline):
    # The engine builds clap notes from the pitch spline. The matching event
    # list alone doesn't create a playable note. Leave every sung phrase intact.
    attacks = []
    for tick in ticks:
        start = tempo.time(tick)
        phrase = bisect_right(phrase_starts, start) - 1
        if phrase < 0 or phrase in sung_phrases or start >= phrases[phrase][1]:
            continue
        if attacks and start == attacks[-1][0]:
            continue
        attacks.append((start, phrase))

    taps, tap_phrases, points = [], set(), []
    for i, (start, phrase) in enumerate(attacks):
        end = min(start + CLAP_LENGTH_US, phrases[phrase][1])
        if i + 1 < len(attacks):
            end = min(end, attacks[i + 1][0] - 1)
        # Adjacent phrases may share a boundary with a singing onset or release.
        pos = bisect_right(spline, (start, 255))
        if pos and spline[pos - 1][0] == start:
            continue
        if pos < len(spline):
            end = min(end, spline[pos][0] - 1)
        if end <= start:
            continue
        if start - (taps[-1] if taps else 0) > INT32_MAX or len(taps) + len(lyrics) >= 100_000:
            break  # Native timestamp limits and the runtime reader's syllable limit.
        taps.append(start)
        tap_phrases.add(phrase)
        points.extend(((start, CLAP_PITCH | SPLINE_ON), (end, CLAP_PITCH)))
    if taps:
        lyrics.extend((start, "") for start in taps)
        lyrics.sort()
        spline.extend(points)
        spline.sort()
    return taps, tap_phrases


def compile_vocals(source, tempo, audio_us, warn, song_end, *, bounded=False, percussion=True):
    limit_us = audio_us if bounded else None
    phrases = list(timed_phrases(source.phrases, tempo, limit_us))
    powers = list(timed_phrases(source.powers, tempo, limit_us))
    phrase_starts = [start for start, _ in phrases]
    power_starts = [start for start, _ in powers]
    singing = {}
    lyrics, spline = [], []
    skipped, trimmed = 0, 0
    previous_end = -1
    previous_pitch = 0
    previous_phrase = -1
    syllable = None

    for start_tick, end_tick, pitch, authored in source.notes:
        start, end = tempo.time(start_tick), tempo.time(end_tick)
        phrase = bisect_right(phrase_starts, start) - 1
        if start < 0 or phrase < 0 or start >= phrases[phrase][1] or end <= start:
            skipped += 1
            continue
        if start < previous_end:
            if not bounded and start >= audio_us:
                # A malformed overlapping tail must not invalidate an otherwise playable track.
                return compile_vocals(source, tempo, audio_us, warn, song_end, bounded=True, percussion=percussion)
            raise ValueError(f"overlapping solo vocal notes at MIDI tick {start_tick}")
        limit = min(end, phrases[phrase][1])
        if limit < end:
            end = limit
            trimmed += 1
        lyric, join, talkie = lyric_parts(authored)
        if talkie:
            pitch = TALKIE_PITCH
        slide = lyric == "+"
        if previous_phrase != phrase:
            syllable = None
        if slide:
            lyric = ""
            if join and syllable is not None:
                when, word = lyrics[syllable]
                if not word.endswith("-"):
                    lyrics[syllable] = when, word + "-"
        else:
            syllable = len(lyrics) if lyric else None
            if join and lyric:
                lyric += "-"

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
        singing[phrase] = (singing[phrase][0] if phrase in singing else start, end)
        previous_phrase, previous_end, previous_pitch = phrase, end, pitch

    if not spline or not any(lyric for _, lyric in lyrics):
        raise ValueError("no vocal notes with timed lyrics were found within the audio and authored phrases")

    taps, tap_phrases = (), set()
    if percussion and source.percussion:
        taps, tap_phrases = add_percussion(source.percussion, tempo, phrases, phrase_starts,
                                           singing, lyrics, spline)
    # Only playable notes determine the end. Phrase padding and power ranges follow it.
    note_end = spline[-1][0]
    end_us = song_end(note_end)
    compiled_phrases = []
    for index in sorted(singing.keys() | tap_phrases):
        start, end = phrases[index]
        end = min(end, end_us)
        if index in tap_phrases:
            compiled_phrases.append((start, end, PERCUSSION_PHRASE))
            continue
        # Stage Tour awards a whole phrase. Require the power marker to
        # cover every sung note, allowing silent padding on either side.
        first, last = singing[index]
        power_index = bisect_right(power_starts, first) - 1
        powered = power_index >= 0 and last <= powers[power_index][1]
        compiled_phrases.append((start, end, int(powered)))
    try:
        encoded = encode_vocals(compiled_phrases, lyrics, spline, taps)
    except ValueError:
        if not taps:
            raise
        # An unencodable percussion phrase must never cost the song its vocals.
        return compile_vocals(source, tempo, audio_us, warn, song_end, bounded=bounded, percussion=False)
    if skipped:
        label = "note" if skipped == 1 else "notes"
        warn(f"Ignored {skipped} vocal {label} outside the audio or authored phrases, or too short to play.")
    if trimmed:
        label = "note" if trimmed == 1 else "notes"
        warn(f"Trimmed {trimmed} vocal {label} at an authored phrase or audio boundary.")
    return encoded, note_end
