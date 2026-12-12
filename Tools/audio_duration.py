"""Read duration from common Clone Hero audio containers without decoding audio."""

from pathlib import Path
from struct import error as StructError, unpack_from
import wave


class MissingAudioPayload(ValueError):
    """A supported container declares samples but has no complete audio data."""


def pcm_wave_duration(path):
    with path.open("rb") as file, wave.open(file, "rb") as stream:
        # wave.open has read the data header. Count only complete frames
        # actually present if the declared audio payload was truncated.
        data_start = file.tell()
        frame_bytes = stream.getnchannels() * stream.getsampwidth()
        available_frames = (file.seek(0, 2) - data_start) // frame_bytes
        frames = min(stream.getnframes(), available_frames)
        if frames <= 0:
            raise MissingAudioPayload("The WAV file contains no complete audio frames")
        return round(frames * 1_000_000 / stream.getframerate())


def ogg_bos_packets(stream):
    """Yield bounded identification prefixes from the start of an Ogg file."""
    for _ in range(16):
        header = stream.read(27)
        if len(header) != 27 or header[:5] != b"OggS\x00" or not header[5] & 2:
            return
        laces = stream.read(header[26])
        if not laces or len(laces) != header[26]:
            return
        count = min(laces[0], 16)
        packet = stream.read(count)
        if len(packet) != count:
            return
        stream.seek(sum(laces) - count, 1)
        yield header[14:18], packet


def is_ogg_opus(path):
    with path.open("rb") as stream:
        return any(packet.startswith(b"OpusHead") for _, packet in ogg_bos_packets(stream))


def ogg_duration(path):
    with path.open("rb") as stream:
        packets = list(ogg_bos_packets(stream))
        if not packets:
            raise ValueError("missing Ogg page header")
        serial, first = packets[0]
        if len(first) < 16 or not first.startswith(b"\x01vorbis") or any(
            packet.startswith(b"OpusHead") for _, packet in packets
        ):
            raise ValueError("Ogg stream is not Vorbis")
        rate = unpack_from("<I", first, 12)[0]
        if not rate:
            raise ValueError("invalid Ogg sample rate")
        granule = ogg_end_granule(stream, serial)
        return round(granule * 1_000_000 / rate)


def ogg_end_granule(stream, serial):
    # Grow the tail window only if the last usable page spans more bytes.
    length = tail_start = stream.seek(0, 2)
    tail = b""
    for window in (16_384, 65_536, 262_144):
        next_start = max(0, length - window)
        stream.seek(next_start)
        prefix_length = tail_start - next_start
        prefix = stream.read(prefix_length)
        if len(prefix) != prefix_length:
            raise ValueError("Ogg file size changed during inspection")
        tail = prefix + tail
        granule = latest_ogg_granule(tail, serial)
        if granule is not None:
            return granule
        if not next_start:
            break
        tail_start = next_start
    raise ValueError("no final Ogg granule position")


def latest_ogg_granule(tail, serial):
    position = tail.rfind(b"OggS\x00")
    while position >= 0:
        page = tail[position:position + 27]
        if len(page) == 27 and page[14:18] == serial:
            segments = page[26]
            laces = tail[position + 27:position + 27 + segments]
            granule = unpack_from("<q", page, 6)[0]
            if len(laces) == segments and position + 27 + segments + sum(laces) <= len(tail) and granule > 0:
                return granule
        position = tail.rfind(b"OggS\x00", 0, position)
    return None


def flac_duration(path):
    with path.open("rb") as stream:
        data = stream.read(42)
        if len(data) != 42 or data[:4] != b"fLaC" or data[4] & 127 or int.from_bytes(data[5:8], "big") != 34:
            raise ValueError("missing FLAC STREAMINFO block")
        block_header = data[4:8]
        for _ in range(64):
            if block_header[0] & 128:
                break
            block_header = stream.read(4)
            if len(block_header) != 4:
                raise MissingAudioPayload("The FLAC file ends before its audio frames")
            stream.seek(int.from_bytes(block_header[1:4], "big"), 1)
        else:
            raise ValueError("FLAC metadata exceeds the quick inspection limit")
        first_frame = stream.read(2)
        if len(first_frame) < 2:
            raise MissingAudioPayload("The FLAC file ends before its audio frames")
        if first_frame[0] != 0xff or first_frame[1] & 0xfe != 0xf8:
            raise ValueError("Could not identify the first FLAC audio frame")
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
        end = stream.seek(0, 2)
        stream.seek(0)
        header = stream.read(12)
        if len(header) != 12 or header[:4] != b"FORM" or header[8:] not in (b"AIFF", b"AIFC"):
            raise ValueError("missing AIFF header")
        end = min(end, unpack_from(">I", header, 4)[0] + 8)
        common = None
        sound_bytes = None
        while stream.tell() + 8 <= end:
            chunk = stream.read(8)
            name, size = unpack_from(">4sI", chunk)
            start = stream.tell()
            available = min(size, end - start)
            if name == b"COMM" and available >= 18:
                common = stream.read(18)
            elif name == b"SSND" and available >= 8:
                offset = unpack_from(">I", stream.read(8))[0]
                sound_bytes = max(0, available - 8 - offset)
            if common is not None and sound_bytes is not None:
                break
            stream.seek(start + size + (size & 1))
    if common is None:
        raise ValueError("AIFF has no COMM block")
    if not sound_bytes:
        raise MissingAudioPayload("The AIFF file contains no audio data in its SSND chunk")
    channels, samples, bits, exponent, mantissa = unpack_from(">HIHHQ", common)
    if not 16383 <= exponent <= 16414 or not mantissa or not samples:
        raise ValueError("invalid AIFF sample count or rate")
    if header[8:] == b"AIFF":
        frame_bytes = channels * ((bits + 7) // 8)
        if not frame_bytes:
            raise ValueError("invalid AIFF frame size")
        samples = min(samples, sound_bytes // frame_bytes)
        if not samples:
            raise MissingAudioPayload("The AIFF file contains no complete audio frames")
    rate = mantissa * 2.0**(exponent - 16383 - 63)
    return round(samples * 1_000_000 / rate)


def duration_us(path):
    readers = {
        ".wav": pcm_wave_duration, ".ogg": ogg_duration, ".opus": ogg_duration,
        ".flac": flac_duration, ".mp3": mp3_duration, ".aiff": aiff_duration, ".aif": aiff_duration,
    }
    path = Path(path)
    reader = readers.get(path.suffix.casefold())
    if reader is not None:
        try:
            duration = reader(path)
            return duration if duration > 0 else None
        except MissingAudioPayload:
            raise
        except (ValueError, OSError, wave.Error, EOFError, StructError):
            pass
    return None
