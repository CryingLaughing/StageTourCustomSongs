"""Build Windows update and optional first-install ZIPs from the tested mod package."""

import argparse
from hashlib import file_digest, sha256
import json
from pathlib import Path
from shutil import copyfile
from tempfile import TemporaryDirectory
from zipfile import BadZipFile, ZIP_DEFLATED, ZipFile, ZipInfo

from package_thunderstore import CMUDICT_NOTICE, OPUS_NOTICES, PLUGIN_DIR, ROOT, ZIP_METADATA, read_manifest


BEPINEX_SHA256 = "5b63d7d0e92a2448ccd13b738ff95ff1cc1026c6d718555d4df8e6c824953ac4"
NOTICE_DIR = "BepInEx/Notices/StageTourLoader/"
FIRST_INSTALL = "READ FIRST - Stage Tour Custom Songs.txt"
# Normalize CRLF only for verification so Git checkout settings cannot break a build.
LOADER_NOTICES = {
    "BepInEx-Core-Third-Party-Notices.txt": "493baf977066ab179141825be7bcad36d6bfdae724112415218a430de7147f0e",
    "BepInEx-LGPL-2.1.txt": "f2ceca48af033d8adf337a8f9453e633cfad10a1f8c9fec2e5ae55a2d8ffe952",
    "Il2CppInterop-LGPL-3.0-and-GPL-3.0.txt": "5eecce16e59e24ddd9d3712012517a033f2cd0459ace22b43d5659d4624abff0",
    "LGPL-libraries.txt": "f47d1c6cd6755fe37d6d9eb617f9998e67f5ef7e20d50253b856a27b82415ac5",
    "Library-binaries.sha256": "28b31d562d0d1631f12ec5be4cdc9908259985918947869893e0857e6b142cee",
    "UnityDoorstop-LGPL-2.1.txt": "20c17d8b8c48a600800dfd14f95d5cb9ff47066a9641ddeab48dc54aec96e331",
    "dotnet-libraries-LICENSE.txt": "cfc21f5e8bd655ae997eec916138b707b1d290b83272c02a95c9f821b8c87310",
    "dotnet-libraries-THIRD-PARTY-NOTICES.txt": "df255d595f29db06c6d462ceb7c04b33d627e98ac2f1745e1f1fb9f08eaaecb0",
    "dotnet-runtime-distribution-thirdpartynotices.txt": "17eff2e2ea99d6f53448a9e5d800ec6961c047cf3b46c20d638372bf4862378f",
    "dotnet-runtime-LICENSE.txt": "cfc21f5e8bd655ae997eec916138b707b1d290b83272c02a95c9f821b8c87310",
    "dotnet-runtime-THIRD-PARTY-NOTICES.txt": "55ff71c32f96483c2f4e061eb78ee9bf3d8d562d00143c67b361bb4ce989fe44",
    "dotnet-runtime-Windows-LICENSE-MSFT.txt": "c50e462f7d9d966b50f4a9874ccfb896b83455ac0d2e7f30aaf4bb7ad5fbd12a",
    "Microsoft.DiaSymReader.Native-LICENSE.txt": "d50b52a78dac6c8e5ebabbbb9b3fe9158b1c04bf290aab4e3d0cc6e36d0219c0",
    "MsQuic-LICENSE.txt": "cfc21f5e8bd655ae997eec916138b707b1d290b83272c02a95c9f821b8c87310",
    "MsQuic-native-LICENSE.txt": "fd532481d828e13a0b13ccb598e02338a3617740675a862ee6bdc1541b68e93d",
    "MsQuic-native-THIRD-PARTY-NOTICES.txt": "fd4d104f2a12adf1b69b7f4dead5e27927fbb098d21731b5b0dc5ac40bd60af2",
}
MOD_FILES = (
    "CustomSongs.dll", CMUDICT_NOTICE, "Scanner/StageTourSongTool.exe",
    "Scanner/Python-LICENSE.txt", "Native/StageTourOpusDecoder.dll",
    *(f"Native/Notices/{name}" for name in OPUS_NOTICES),
)


def read_mod(path, manifest):
    files = [(PLUGIN_DIR / name).as_posix() for name in MOD_FILES]
    with ZipFile(path) as archive:
        if sorted(archive.namelist()) != sorted([*files, *ZIP_METADATA, "icon.png"]) or archive.testzip():
            raise ValueError("Unexpected or corrupt Thunderstore package.")
        if json.loads(archive.read("manifest.json")) != manifest:
            raise ValueError("Thunderstore manifest does not match this release.")
        entries = {name: archive.read(name) for name in files}
        entries[str(PLUGIN_DIR / "LICENSE.txt")] = archive.read("LICENSE")
        if not all(entries.values()) or archive.read("LICENSE") != (ROOT / "LICENSE").read_bytes():
            raise ValueError("Empty mod file or incorrect project license.")
        return entries, archive.getinfo(files[0]).date_time


def prepare_loader(source, destination, notices):
    # Appending to a copy preserves the loader's original compressed files and empty directories.
    copyfile(source, destination)
    with destination.open("rb") as stream:
        if file_digest(stream, "sha256").hexdigest() != BEPINEX_SHA256:
            raise ValueError("Expected the official BepInEx #793 Unity IL2CPP Windows x64 ZIP.")
    extra = {FIRST_INSTALL: (ROOT / "docs/FirstInstall.txt").read_bytes()}
    if not extra[FIRST_INSTALL].strip():
        raise ValueError("Empty first-install instructions.")
    for name, digest in LOADER_NOTICES.items():
        data = (notices / name).read_bytes()
        if sha256(data.replace(b"\r\n", b"\n")).hexdigest() != digest:
            raise ValueError(f"Incorrect loader notice: {name}")
        extra[NOTICE_DIR + name] = data
    return extra


def write_player(path, files, timestamp):
    with ZipFile(path, "a" if path.exists() else "x") as archive:
        expected = archive.namelist()
        if set(expected).intersection(files):
            raise ValueError("Package would overwrite a loader file.")
        for name, data in files.items():
            archive.writestr(ZipInfo(name, timestamp), data, compress_type=ZIP_DEFLATED)
    with ZipFile(path) as check:
        if sorted(check.namelist()) != sorted([*expected, *files]) or check.testzip():
            raise ValueError("Windows ZIP integrity check failed.")
        for name, data in files.items():
            if check.read(name) != data:
                raise ValueError(f"Windows ZIP verification failed: {name}")


def package(thunderstore, output_dir, bepinex=None, notices=None):
    manifest = read_manifest(ROOT / "manifest.json")
    base = f"{manifest['name']}-{manifest['version_number']}"
    mod_name = f"{base}-MOD-ONLY-Update-win-x64.zip"
    full_name = f"{base}-FULL-First-Install-Includes-BepInEx-win-x64.zip"
    outputs = [output_dir / mod_name]
    if bepinex:
        outputs.append(output_dir / full_name)
    for target in outputs:
        if target.resolve() == thunderstore.resolve() or (bepinex and target.resolve() == bepinex.resolve()):
            raise ValueError("An output would replace an input ZIP.")
    mod, timestamp = read_mod(thunderstore, manifest)
    output_dir.mkdir(parents=True, exist_ok=True)
    with TemporaryDirectory(dir=output_dir) as temp:
        stage = Path(temp)
        write_player(stage / mod_name, mod, timestamp)
        if bepinex:
            extra = prepare_loader(bepinex, stage / full_name, notices or ROOT / "LoaderNotices")
            write_player(stage / full_name, {**mod, **extra}, timestamp)
        for target in outputs:
            (stage / target.name).replace(target)
    return outputs


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--thunderstore", type=Path, required=True, help="tested ZIP from package_thunderstore.py")
    parser.add_argument("--bepinex", type=Path, help="official loader ZIP to also build the FULL package")
    parser.add_argument("--notices", type=Path, help="loader notice directory, defaults to LoaderNotices")
    parser.add_argument("--output-dir", type=Path, default=ROOT / "release")
    args = parser.parse_args()
    if args.notices and not args.bepinex:
        parser.error("--notices requires --bepinex")
    try:
        for result in package(args.thunderstore, args.output_dir, args.bepinex, args.notices):
            print(result.resolve())
    except (OSError, ValueError, BadZipFile) as error:
        parser.exit(1, f"Packaging failed: {error}\n")


if __name__ == "__main__":
    main()
