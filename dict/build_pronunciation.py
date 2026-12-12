"""Rebuild the embedded pronunciation table from the pinned CMUdict wheel."""

from argparse import ArgumentParser
from hashlib import sha256
from io import BytesIO
from pathlib import Path
import re
from struct import pack
from zipfile import ZipFile


HERE = Path(__file__).resolve().parent
WHEEL_SHA256 = "e4d421341bf9fa774bcded8e7d6c5d73a1bf8f88edbe129207713850abac4995"
DATA_SHA256 = "81917843c7f44ce2b094ac63873c2c7a4cf802040792c455ba3ca406891c3d22"
BLOCK_WORDS = 16
PHONE_IDS = {
    "AA": 0, "AE": 0, "EH": 1, "AH": 2, "AO": 3, "UH": 4, "UW": 4, "IH": 5, "IY": 5,
    "R": 6, "W": 7, "S": 8, "Z": 8, "F": 9, "V": 9, "TH": 10, "DH": 10,
    "M": 11, "B": 11, "P": 11, "SH": 12, "ZH": 12, "CH": 12, "JH": 12,
    "G": 14, "K": 14, "NG": 14, "L": 15, "N": 15, "T": 15, "D": 15,
    "AY": 16, "EY": 17, "OY": 18, "AW": 19, "OW": 20, "HH": 21, "Y": 21, "ER": 22,
}
VARIANT = re.compile(r"\(\d+\)$")
WORD = re.compile(r"[a-z'.-]+", re.ASCII)


def read_words(wheel):
    raw = wheel.read_bytes()
    if sha256(raw).hexdigest() != WHEEL_SHA256:
        raise ValueError("Expected the CMUdict 1.1.3 wheel with the recorded checksum")
    with ZipFile(BytesIO(raw)) as archive:
        data = archive.read("cmudict/data/cmudict.dict")
        license_text = archive.read("cmudict/data/LICENSE")
    if sha256(data).hexdigest() != DATA_SHA256:
        raise ValueError("The bundled pronunciation data has an unexpected checksum")
    words = {}
    for line_number, row in enumerate(data.decode("utf-8").splitlines(), 1):
        fields = row.split("#", 1)[0].split()
        if not fields or VARIANT.search(fields[0]):
            continue
        key, *sounds = fields
        if not WORD.fullmatch(key) or not sounds or key in words:
            raise ValueError(f"Invalid primary CMUdict entry at line {line_number}")
        words[key] = [PHONE_IDS[phone.rstrip("012")] for phone in sounds]
    return words, license_text


def pack_phones(phones):
    data = bytearray()
    bits = available = 0
    for phone in phones:
        bits |= phone << available
        available += 5
        if available >= 8:
            data.append(bits & 255)
            bits >>= 8
            available -= 8
    if available:
        data.append(bits)
    return data


def encode(words):
    max_key = max(map(len, words))
    if max_key > 255 or max(map(len, words.values())) > 255:
        raise ValueError("The word or phone count exceeds the pronunciation record format")
    blocks = (len(words) + BLOCK_WORDS - 1) // BLOCK_WORDS
    buffer = bytearray()
    index = bytearray(pack("<4sII", b"LPD1", len(words), max_key))
    data_start = len(index) + 4 * blocks
    previous = b""
    for word_index, (word, phones) in enumerate(sorted(words.items())):
        key = word.encode("ascii")
        if word_index % BLOCK_WORDS == 0:
            index.extend(pack("<I", data_start + len(buffer)))
            previous = b""
        prefix = 0
        while prefix < min(len(previous), len(key)) and previous[prefix] == key[prefix]:
            prefix += 1
        buffer.extend((prefix, len(key) - prefix, len(phones)))
        buffer.extend(key[prefix:])
        buffer.extend(pack_phones(phones))
        previous = key
    return index + buffer


def main():
    parser = ArgumentParser(description=__doc__)
    parser.add_argument("--wheel", type=Path, required=True, help="Path to cmudict-1.1.3-py3-none-any.whl")
    args = parser.parse_args()
    words, license_text = read_words(args.wheel)
    packed = encode(words)
    (HERE / "Pronunciation.bin").write_bytes(packed)
    (HERE / "CMUdict-LICENSE.txt").write_bytes(license_text)
    print(f"{len(words):,} primary words, {len(packed):,} bytes, SHA-256 {sha256(packed).hexdigest()}")


if __name__ == "__main__":
    main()
