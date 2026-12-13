import configparser
from pathlib import Path
import subprocess
import sys
from tempfile import NamedTemporaryFile
from xml.etree import ElementTree
from zipfile import ZIP_DEFLATED, ZipFile


ADDON_PROJECT = Path(__file__).resolve().parent
PACKAGE_FILES = (
    "manifest.ini",
    "installTasks.py",
    "doc/pl/readme.html",
    "doc/en/readme.html",
    "locale/en/manifest.ini",
    "locale/en/strings.json",
    "globalPlugins/trashCleaner/__init__.py",
    "globalPlugins/trashCleaner/localization.py",
    "globalPlugins/trashCleaner/operation.py",
    "globalPlugins/trashCleaner/schedule.py",
)
ENGINE_STEM = "TrashCleaner.Engine"
ENGINE_FILES = tuple(f"{ENGINE_STEM}{extension}" for extension in
                     (".exe", ".dll", ".deps.json", ".runtimeconfig.json"))


def build(workspace: Path) -> Path:
    source = ADDON_PROJECT / "addon"
    manifest = configparser.ConfigParser(interpolation=None)
    manifest.read_string("[addon]\n" + (source / "manifest.ini").read_text(encoding="utf-8"))
    version = manifest["addon"]["version"].strip('"')
    props = ElementTree.parse(ADDON_PROJECT.parent / "Directory.Build.props")
    if version != props.findtext("PropertyGroup/Version"):
        raise ValueError("The engine and NVDA manifest versions must match")
    engine_output = workspace / "Engine"
    subprocess.run([
        "dotnet", "build", str(ADDON_PROJECT / "Engine" / "TrashCleaner.Engine.csproj"),
        "-c", "Release", "--runtime", "win-x64", "--no-self-contained",
        "--artifacts-path", str(workspace / "Build"),
        "-o", str(engine_output), "-p:DebugType=none", "-warnaserror",
    ], check=True)
    edition = ADDON_PROJECT.parent / "Installfiles" / f"trashCleaner-{version}.nvda-addon"
    edition.parent.mkdir(exist_ok=True)
    with NamedTemporaryFile(dir=edition.parent, suffix=".tmp", delete=False) as file:
        temporary = Path(file.name)
    try:
        with ZipFile(temporary, "w", ZIP_DEFLATED, compresslevel=9) as package:
            for archive_name in PACKAGE_FILES:
                package.write(source / archive_name, archive_name)
            package.write(ADDON_PROJECT.parent / "CleanupTargets.json", "cleanup-targets.json")
            for name in ENGINE_FILES:
                package.write(engine_output / name, f"engine/{name}")
        temporary.replace(edition)
    finally:
        temporary.unlink(missing_ok=True)
    return edition


if __name__ == "__main__":
    if len(sys.argv) != 2:
        raise SystemExit("Usage: python build.py <build workspace>")
    print(build(Path(sys.argv[1]).resolve()))
