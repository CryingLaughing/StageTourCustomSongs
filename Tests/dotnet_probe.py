"""Build isolated runtime probes with the installed SDK, without game assemblies."""

from pathlib import Path
from shutil import copyfile, which
import subprocess
from tempfile import TemporaryDirectory
import unittest


ROOT = Path(__file__).resolve().parents[1]


def build_probe(test_class, *sources, pronunciation=False):
    if not which("dotnet"):
        raise unittest.SkipTest("Runtime probe tests require a .NET SDK with C# 11")
    temp = TemporaryDirectory()
    test_class.addClassCleanup(temp.cleanup)
    directory = Path(temp.name)
    version = subprocess.run(["dotnet", "--version"], cwd=directory, capture_output=True, text=True)
    major = version.stdout.partition(".")[0].strip()
    if version.returncode or not major.isdigit() or int(major) < 7:
        raise unittest.SkipTest("Runtime probe tests require a .NET SDK with C# 11")
    target = f"net{major}.0"
    resources = ""
    if pronunciation:
        sources += ("dict/LipDictionary.cs", "dict/Pronunciation.bin")
        resources = """
  <ItemGroup>
    <EmbeddedResource Include="Pronunciation.bin" LogicalName="StageTourCustomSongs.Pronunciation" />
  </ItemGroup>"""
    for source in sources:
        copyfile(ROOT / source, directory / Path(source).name)
    (directory / "Probe.csproj").write_text(f"""<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>{target}</TargetFramework>
    <LangVersion>11</LangVersion>
    <AllowUnsafeBlocks>true</AllowUnsafeBlocks>
    <NuGetAudit>false</NuGetAudit>
  </PropertyGroup>{resources}
</Project>""", encoding="utf-8")
    subprocess.run(["dotnet", "build", "--nologo", "--verbosity", "quiet"], cwd=directory, check=True)
    return directory / "bin" / "Debug" / target / "Probe.dll"
