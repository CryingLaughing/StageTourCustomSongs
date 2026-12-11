"""Assemble the Windows Thunderstore release from tested build artifacts."""

import argparse
import json
from pathlib import Path, PurePosixPath
import re
import struct
import sys
import tempfile
from zipfile import ZIP_DEFLATED, ZipFile


ROOT = Path(__file__).resolve().parent
PLUGIN_DIR = PurePosixPath("BepInEx/plugins/StageTourCustomSongs")
EXAMPLE_FILES = ("song.ini", "notes.chart", "song.wav")
ZIP_METADATA = ("manifest.json", "README.md", "SongAuthoring.md", "LICENSE")
OPUS_NOTICES = ("Opus-1.6.1-COPYING.txt", "libogg-1.3.6-COPYING.txt", "opusfile-0.12-COPYING.txt")
VERSION = r"(?:0|[1-9][0-9]*)\.(?:0|[1-9][0-9]*)\.(?:0|[1-9][0-9]*)"


def read_manifest(path):
    manifest = json.loads(path.read_text(encoding="utf-8"))
    if not isinstance(manifest, dict):
        raise ValueError("manifest.json must contain an object")
    rules = {
        "name": r"[A-Za-z0-9_]{1,128}",
        "version_number": VERSION,
        "description": r"[^\r\n]{1,250}",
        "website_url": r"(?:https?://[^\s]+)?",
    }
    for key, pattern in rules.items():
        value = manifest.get(key)
        if not isinstance(value, str) or not re.fullmatch(pattern, value):
            raise ValueError(f"Invalid Thunderstore manifest field: {key}")
    dependencies = manifest.get("dependencies")
    if not isinstance(dependencies, list) or any(
        not isinstance(dep, str) or not re.fullmatch(
            rf"[A-Za-z0-9_]+-[A-Za-z0-9_]+-{VERSION}", dep
        )
        for dep in dependencies
    ):
        raise ValueError("dependencies must list Thunderstore Team-Package-Version strings")
    return manifest


def validate_icon(path):
    with path.open("rb") as icon:
        header = icon.read(24)
    png_start = b"\x89PNG\r\n\x1a\n\x00\x00\x00\x0dIHDR"
    if len(header) != 24 or header[:16] != png_start or struct.unpack(">II", header[16:]) != (256, 256):
        raise ValueError(f"Thunderstore requires a 256 × 256 PNG icon: {path}")


def validate_windows_binary(path, dll):
    with path.open("rb") as binary:
        header = binary.read(64)
        if len(header) != 64 or header[:2] != b"MZ":
            raise ValueError(f"Invalid Windows binary: {path}")
        binary.seek(struct.unpack_from("<I", header, 60)[0])
        pe = binary.read(24)
    if len(pe) != 24 or pe[:4] != b"PE\0\0" or bool(struct.unpack_from("<H", pe, 22)[0] & 0x2000) != dll:
        raise ValueError(f"Expected a Windows {'DLL' if dll else 'EXE'}: {path}")
    if not dll and struct.unpack_from("<H", pe, 4)[0] != 0x8664:
        raise ValueError(f"The bundled scanner must be built for Windows x64: {path}")


def package(args):
    manifest = read_manifest(ROOT / "manifest.json")
    validate_icon(args.icon)
    validate_windows_binary(args.plugin, dll=True)
    validate_windows_binary(args.scanner, dll=False)
    validate_windows_binary(args.opus_decoder, dll=True)

    inputs = {PurePosixPath(name): ROOT / name for name in ZIP_METADATA}
    inputs[PurePosixPath("icon.png")] = args.icon
    inputs[PLUGIN_DIR / "CustomSongs.dll"] = args.plugin
    inputs[PLUGIN_DIR / "Scanner/StageTourSongTool.exe"] = args.scanner
    inputs[PLUGIN_DIR / "Scanner/Python-LICENSE.txt"] = args.python_license
    inputs[PLUGIN_DIR / "Native/StageTourOpusDecoder.dll"] = args.opus_decoder
    for notice in OPUS_NOTICES:
        inputs[PLUGIN_DIR / "Native/Notices" / notice] = ROOT / "Native" / "Notices" / notice
    example = PLUGIN_DIR / "Examples/First Light"
    for name in EXAMPLE_FILES:
        inputs[example / name] = ROOT / "Examples" / "First Light" / name
    out = args.output or ROOT / "release" / f"{manifest['name']}-{manifest['version_number']}-thunderstore.zip"
    return write_zip(inputs, out)


def write_zip(inputs, out):
    for entry, path in inputs.items():
        if not path.is_file() or path.stat().st_size == 0:
            raise ValueError(f"Missing or empty input for {entry}: {path}")
    if out.suffix.lower() != ".zip":
        raise ValueError("The output filename must end in .zip")
    out.parent.mkdir(parents=True, exist_ok=True)
    with tempfile.NamedTemporaryFile(dir=out.parent, suffix=".zip", delete=False) as temporary:
        temp_path = Path(temporary.name)
    try:
        with ZipFile(temp_path, "w", ZIP_DEFLATED) as archive:
            for entry, path in sorted(inputs.items()):
                archive.write(path, entry.as_posix())
        with ZipFile(temp_path) as archive:
            if archive.testzip() is not None or set(archive.namelist()) != {entry.as_posix() for entry in inputs}:
                raise ValueError("ZIP verification failed")
        temp_path.replace(out)
    finally:
        temp_path.unlink(missing_ok=True)
    return out.resolve()


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--plugin", type=Path, required=True, help="tested CustomSongs.dll")
    parser.add_argument("--scanner", type=Path, required=True, help="tested StageTourSongTool.exe")
    parser.add_argument("--opus-decoder", type=Path, required=True, help="tested 64-bit StageTourOpusDecoder.dll")
    parser.add_argument("--icon", type=Path, required=True, help="release icon, 256 x 256 PNG")
    parser.add_argument("--python-license", type=Path, required=True, help="LICENSE.txt from the Python runtime used to freeze the scanner")
    parser.add_argument("--output", type=Path, help="destination ZIP, defaults to the release directory")
    args = parser.parse_args()
    try:
        print(package(args))
    except (OSError, ValueError) as exc:
        parser.exit(1, f"Packaging failed: {exc}\n")


if __name__ == "__main__":
    main()
