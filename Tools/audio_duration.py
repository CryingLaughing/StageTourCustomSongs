"""Read duration from common Clone Hero audio containers without decoding audio."""

from contextlib import suppress
from pathlib import Path
from struct import error as StructError, unpack_from
import wave


def pcm_wave_duration(path):
    with wave.open(str(path), "rb") as stream:
        return round(stream.getnframes() * 1_000_000 / stream.getframerate())


def ogg_duration(path):
    with path.open("rb") as stream:
        header = stream.read(27)
        if len(header) != 27 or header[:5] != b"OggS\x00":
            raise ValueError("missing Ogg page header")
        serial = header[14:18]
        lace = stream.read(header[26])
        if len(lace) != header[26]:
            raise ValueError("truncated Ogg page")
        payload = stream.read(sum(lace))
        if payload.startswith(b"\x01vorbis") and len(payload) >= 16:
            rate, preskip = unpack_from("<I", payload, 12)[0], 0
        else:
            raise ValueError("Ogg stream is not Vorbis")
        if not rate:
            raise ValueError("invalid Ogg sample rate")
        length = stream.seek(0, 2)
        stream.seek(max(0, length - 262_144))
        tail = stream.read()
    position = tail.rfind(b"OggS\x00")
    while position >= 0:
        page = tail[position:position + 27]
        if len(page) == 27 and page[14:18] == serial:
            segments = page[26]
            laces = tail[position + 27:position + 27 + segments]
            granule = unpack_from("<q", page, 6)[0]
            if len(laces) == segments and position + 27 + segments + sum(laces) <= len(tail) and granule > preskip:
                return round((granule - preskip) * 1_000_000 / rate)
        position = tail.rfind(b"OggS\x00", 0, position)
    raise ValueError("no final Ogg granule position")


def flac_duration(path):
    with path.open("rb") as stream:
        data = stream.read(42)
    if len(data) != 42 or data[:4] != b"fLaC" or data[4] & 127 or int.from_bytes(data[5:8], "big") != 34:
        raise ValueError("missing FLAC STREAMINFO block")
    packed = int.from_bytes(data[18:26], "big")
    rate, samples = packed >> 44, packed & (2**36 - 1)
    if not rate or not samples:
        raise ValueError("FLAC has no declared sample count")
    return round(samples * 1_000_000 / rate)


def mp3_frame(data, offset):
    if offset + 4 > len(data):
        return None
    bits = unpack_from(">I", data, offset)[0]
    version = (bits >> 19) & 3
    layer = (bits >> 17) & 3
    bitrate_code = (bits >> 12) & 15
    frequency_code = (bits >> 10) & 3
    if bits >> 21 != 0x7ff or version == 1 or layer != 1 or not 0 < bitrate_code < 15 or frequency_code == 3:
        return None
    rates = (44_100, 48_000, 32_000)
    bitrate_values = (0, 32, 40, 48, 56, 64, 80, 96, 112, 128, 160, 192, 224, 256, 320)
    low_bitrate_values = (0, 8, 16, 24, 32, 40, 48, 56, 64, 80, 96, 112, 128, 144, 160)
    rate = rates[frequency_code] // (1 if version == 3 else 2 if version == 2 else 4)
    bitrate = 1000 * (bitrate_values if version == 3 else low_bitrate_values)[bitrate_code]
    samples = 1152 if version == 3 else 576
    frame_size = (samples // 8 * bitrate) // rate + ((bits >> 9) & 1)
    is_mono = (bits >> 6) & 3 == 3
    side_info = (17 if is_mono else 32) if version == 3 else (9 if is_mono else 17)
    xing_offset = 4 + side_info + (0 if bits & (1 << 16) else 2)
    return frame_size, rate, samples, bitrate, xing_offset


def mp3_duration(path):
    with path.open("rb") as stream:
        start = 0
        tag = stream.read(10)
        if len(tag) == 10 and tag.startswith(b"ID3"):
            start = 10 + sum(value << (7 * position) for position, value in enumerate(reversed(tag[6:10])))
            if tag[3] == 4 and tag[5] & 0x10:
                start += 10
        stream.seek(start)
        head = stream.read(65_536)
        length = stream.seek(0, 2)
        if length >= 128:
            stream.seek(-128, 2)
            if stream.read(3) == b"TAG":
                length -= 128
    for position in range(len(head) - 4):
        if head[position] != 0xff:
            continue
        frame = mp3_frame(head, position)
        if frame is None:
            continue
        size, rate, samples, bitrate, xing = frame
        next_frame = mp3_frame(head, position + size)
        if next_frame is None or next_frame[1:3] != frame[1:3]:
            continue
        offset = position + xing
        if (offset + 12 <= len(head) and head[offset:offset + 4] in (b"Xing", b"Info")
                and unpack_from(">I", head, offset + 4)[0] & 1):
            count = unpack_from(">I", head, offset + 8)[0]
            if count:
                return round(count * samples * 1_000_000 / rate)
        offset = position + 36
        if offset + 18 <= len(head) and head[offset:offset + 4] == b"VBRI":
            count = unpack_from(">I", head, offset + 14)[0]
            if count:
                return round(count * samples * 1_000_000 / rate)
        if bitrate != next_frame[3]:
            raise ValueError("variable-bitrate MP3 does not have a Xing or VBRI duration header")
        return round((length - start - position) * 8_000_000 / bitrate)
    raise ValueError("no valid MP3 frames")


def aiff_duration(path):
    with path.open("rb") as stream:
        header = stream.read(12)
        if len(header) != 12 or header[:4] != b"FORM" or header[8:] not in (b"AIFF", b"AIFC"):
            raise ValueError("missing AIFF header")
        while len(chunk := stream.read(8)) == 8:
            name, size = unpack_from(">4sI", chunk)
            if name == b"COMM" and size >= 18:
                data = stream.read(18)
                samples = unpack_from(">I", data, 2)[0]
                exponent = unpack_from(">H", data, 8)[0]
                mantissa = unpack_from(">Q", data, 10)[0]
                if not 16383 <= exponent <= 16414 or not mantissa or not samples:
                    raise ValueError("invalid AIFF sample count or rate")
                rate = mantissa * 2.0**(exponent - 16383 - 63)
                return round(samples * 1_000_000 / rate)
            stream.seek(size + (size & 1), 1)
    raise ValueError("AIFF has no COMM block")


def duration_us(path):
    readers = {
        ".wav": pcm_wave_duration, ".ogg": ogg_duration, ".opus": ogg_duration,
        ".flac": flac_duration, ".mp3": mp3_duration, ".aiff": aiff_duration, ".aif": aiff_duration,
    }
    reader = readers.get(Path(path).suffix.casefold())
    if reader is not None:
        with suppress(ValueError, OSError, wave.Error, EOFError, StructError):
            duration = reader(path)
            return duration if duration > 0 else None
    return None
