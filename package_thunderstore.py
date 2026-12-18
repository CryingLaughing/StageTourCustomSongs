"""Assemble the Windows Thunderstore release from tested build artifacts."""

import argparse
import json
from pathlib import Path, PurePosixPath
import re
import struct
import tempfile
from zipfile import ZIP_DEFLATED, ZipFile, ZipInfo


ROOT = Path(__file__).resolve().parent
PLUGIN_DIR = PurePosixPath("BepInEx/plugins/StageTourCustomSongs")
ZIP_METADATA = ("manifest.json", "README.md", "SongAuthoring.md", "LICENSE")
CMUDICT_NOTICE = "CMUdict-LICENSE.txt"
OPUS_NOTICES = ("Opus-1.6.1-COPYING.txt", "libogg-1.3.6-COPYING.txt", "opusfile-0.12-COPYING.txt")
VERSION = r"(?:0|[1-9][0-9]*)\.(?:0|[1-9][0-9]*)\.(?:0|[1-9][0-9]*)"
MANAGER_INSTALL = """1. Close STAGE TOUR. Open r2modman or Thunderstore Mod Manager, select **STAGE TOUR** and choose a profile.
2. Find **StageTourCustomSongs** in the online catalogue. Download it with its **BepInExPack IL2CPP** dependency.
3. Select **Start modded** in that profile. The first launch can take longer while BepInEx prepares the game.
4. Open **Settings → Custom Songs** in the game.

You can install Custom Songs and [Rebinding][rebind] in the same profile. Each mod also works on its own. Use the manager for updates and removal.

**Already installed manually?** Follow the [GitHub instructions](https://github.com/CryingLaughing/StageTourCustomSongs#install-on-windows) to update your existing installation. Avoid installing a second copy through a manager."""


REBINDING_FEATURE = """## Also from CryingLaughing

[![STAGE TOUR Rebinding on Thunderstore](https://raw.githubusercontent.com/CryingLaughing/StageTourRebinding/main/docs/images/rebinding.png)](https://thunderstore.io/c/stage-tour/p/CryingLaughing/StageTourRebinding/)

Use [Rebinding](https://thunderstore.io/c/stage-tour/p/CryingLaughing/StageTourRebinding/) to remap controls for each player and fine-tune the timing of each instrument.

"""


def manager_readme(text):
    start, end = "<!-- manual-install -->", "<!-- /manual-install -->"
    if text.count(start) != 1 or text.count(end) != 1 or text.index(start) > text.index(end):
        raise ValueError("README.md must mark the manual installation section exactly once.")
    before, manual = text.split(start)
    _, after = manual.split(end)
    before = before.replace("## Install on Windows", "## Install with a mod manager", 1)
    after = after.replace("## License\n", REBINDING_FEATURE + "## License\n", 1)
    return (before + MANAGER_INSTALL + after).encode("utf-8")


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


def validate_windows_dll(path, *, native=False):
    with path.open("rb") as binary:
        header = binary.read(64)
        if len(header) != 64 or header[:2] != b"MZ":
            raise ValueError(f"Invalid Windows binary: {path}")
        binary.seek(struct.unpack_from("<I", header, 60)[0])
        pe = binary.read(24)
    if len(pe) != 24 or pe[:4] != b"PE\0\0" or not (struct.unpack_from("<H", pe, 22)[0] & 0x2000):
        raise ValueError(f"Expected a Windows DLL: {path}")
    if native and struct.unpack_from("<H", pe, 4)[0] != 0x8664:
        raise ValueError(f"The native decoder must be built for Windows x64: {path}")


def package(args):
    manifest = read_manifest(ROOT / "manifest.json")
    validate_icon(args.icon)
    validate_windows_dll(args.plugin)
    validate_windows_dll(args.opus_decoder, native=True)

    inputs = {PurePosixPath(name): ROOT / name for name in ZIP_METADATA}
    readme = manager_readme((ROOT / "README.md").read_text(encoding="utf-8"))
    inputs[PurePosixPath("icon.png")] = args.icon
    inputs[PLUGIN_DIR / "CustomSongs.dll"] = args.plugin
    inputs[PLUGIN_DIR / CMUDICT_NOTICE] = ROOT / "dict" / CMUDICT_NOTICE
    inputs[PLUGIN_DIR / "Native/StageTourOpusDecoder.dll"] = args.opus_decoder
    for notice in OPUS_NOTICES:
        inputs[PLUGIN_DIR / "Native/Notices" / notice] = ROOT / "Native" / "Notices" / notice
    out = args.output or ROOT / "release" / f"{manifest['name']}-{manifest['version_number']}-thunderstore.zip"
    return write_zip(inputs, out, replacements={PurePosixPath("README.md"): readme})


def write_zip(inputs, out, *, replacements=None):
    replacements = replacements or {}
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
                if entry in replacements:
                    # Preserve the source timestamp across repeat builds.
                    info = ZipInfo.from_file(path, entry.as_posix())
                    archive.writestr(info, replacements[entry], compress_type=ZIP_DEFLATED)
                else:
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
    parser.add_argument("--opus-decoder", type=Path, required=True, help="tested 64-bit StageTourOpusDecoder.dll")
    parser.add_argument("--icon", type=Path, required=True, help="release icon, 256 x 256 PNG")
    parser.add_argument("--output", type=Path, help="destination ZIP, defaults to the release directory")
    args = parser.parse_args()
    try:
        print(package(args))
    except (OSError, ValueError) as exc:
        parser.exit(1, f"Packaging failed: {exc}\n")


if __name__ == "__main__":
    main()
