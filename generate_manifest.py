#!/usr/bin/env python3
"""Builds the YouTube plugin, packages it in a zip, and writes the Jellyfin plugin repository manifest that offers it.

    ./generate_manifest.py                          build, package, and record the zip in dist/manifest.json
    ./generate_manifest.py --no-build               package the existing build/ output instead of building
    ./generate_manifest.py --base-url https://example.org/jellyfin/
    ./generate_manifest.py --changelog "Fixes the download folder check"

Upload everything in dist/ to the base URL: the zip, the plugin's image, and manifest.json. Then add
<base url>/manifest.json under Dashboard -> Plugins -> Catalog -> Repositories in Jellyfin.

The zip, <slug>_<version>.zip, holds the plugin's DLL, its image, and the meta.json Jellyfin reads from the plugin
folder, all at the archive root. Every sourceUrl, and the manifest's imageUrl, is the base URL and a file name.
An existing manifest.json in the output folder keeps the versions it lists, and the entries of other plugins: this
version is inserted, or replaced when the version is already listed. Newest versions come first.

What the manifest says comes from the project, so nothing is written twice: the version and the Jellyfin version the
plugin is built for are the csproj's, and the name, description, and GUID are Plugin.cs's. To release a new version,
change <Version> in the csproj and run this script.

Standard library only; building needs the dotnet SDK.
"""
import argparse
import hashlib
import json
import re
import subprocess
import sys
import uuid
import xml.etree.ElementTree as ET
import zipfile
from datetime import datetime, timezone
from pathlib import Path

REPO = Path(__file__).resolve().parent
PROJECT_NAME = "Jellyfin.Plugin.YouTube"
PROJECT_DIR = REPO / PROJECT_NAME
CSPROJ = PROJECT_DIR / f"{PROJECT_NAME}.csproj"
PLUGIN_SOURCE = PROJECT_DIR / "Plugin.cs"
BUILD_DIR = REPO / "build"
DLL_NAME = f"{PROJECT_NAME}.dll"

DEFAULT_BASE_URL = "https://download.maha.lol/jellyfin/"
DEFAULT_OUTPUT_DIR = REPO / "dist"
PACKAGE_SLUG = "youtube"
# The plugin's image: packed in the zip, and offered at <base url>/<this name> for the catalog
IMAGE_SOURCE = REPO / "logos" / "plugin-logo-512.png"
IMAGE_NAME = "youtube-plugin.png"
METADATA_NAME = "meta.json"

OVERVIEW = "Follow YouTube creators and search YouTube inside Jellyfin"
OWNER = "alchemyyy"
CATEGORY = "General"
# The File Transformation plugin adds the plugin's entry to each user's settings (see the README)
DEPENDENCIES = ["5e87cc92-571a-4d8d-8d98-d2d4147f9f90"]


class Fail(Exception):
    pass


def parse_version(version: str) -> tuple[int, ...]:
    try:
        parts = tuple(int(part) for part in version.split("."))
    except ValueError:
        parts = ()
    if len(parts) != 4:
        raise Fail(f"'{version}' is not a four-part version such as 1.0.0.0")
    return parts


def read_project() -> dict:
    """The version, and the Jellyfin version the plugin is built for, from the csproj."""
    project = ET.parse(CSPROJ).getroot()
    version = project.findtext(".//Version")
    controller = next((r.get("Version") for r in project.iter("PackageReference")
                       if r.get("Include") == "Jellyfin.Controller"), None)
    if not version or not controller:
        raise Fail(f"{CSPROJ.name} names no <Version> or no Jellyfin.Controller package")
    parse_version(version)
    # Jellyfin writes the ABI as four parts: 12.4.0 -> 12.4.0.0
    abi = ".".join((controller.split(".") + ["0"] * 4)[:4])
    return {"version": version, "targetAbi": abi}


def read_plugin() -> dict:
    """The name, description, and GUID from Plugin.cs."""
    source = PLUGIN_SOURCE.read_text(encoding="utf-8")
    found = {}
    for key, pattern in (("name", r'override string Name\s*=>\s*"([^"]+)"'),
                         ("description", r'override string Description\s*=>\s*"([^"]+)"'),
                         ("guid", r'override Guid Id\s*=>\s*new\("([0-9a-fA-F-]{36})"\)')):
        match = re.search(pattern, source)
        if not match:
            raise Fail(f"cannot find the plugin's {key} in {PLUGIN_SOURCE.name}")
        found[key] = match.group(1)
    found["guid"] = str(uuid.UUID(found["guid"]))
    return found


def build() -> None:
    print(f"Building {PROJECT_NAME} (Release) into {BUILD_DIR.name}/", flush=True)
    result = subprocess.run(["dotnet", "build", str(PROJECT_DIR), "-c", "Release", "-o", str(BUILD_DIR), "-v", "q", "-nologo"])
    if result.returncode != 0:
        raise Fail(f"dotnet build exited with {result.returncode}")


def write_package(metadata: dict, package_file: Path) -> None:
    """Zips the DLL, the image and meta.json at the archive root."""
    dll = BUILD_DIR / DLL_NAME
    if not dll.is_file():
        raise Fail(f"{dll} does not exist: build first (leave out --no-build)")
    package_file.parent.mkdir(parents=True, exist_ok=True)
    with zipfile.ZipFile(package_file, "w", compression=zipfile.ZIP_DEFLATED) as archive:
        archive.write(dll, DLL_NAME)
        # Jellyfin downloads a repository's imageUrl only when no file of that name is in the plugin folder
        archive.write(IMAGE_SOURCE, IMAGE_NAME)
        archive.writestr(METADATA_NAME, json.dumps(metadata, indent=4, sort_keys=True) + "\n")


def update_manifest(manifest_file: Path, metadata: dict, source_url: str, checksum: str, image_url: str) -> None:
    """Inserts or replaces this version, keeping its older versions and every other plugin's entry."""
    manifest = json.loads(manifest_file.read_text(encoding="utf-8")) if manifest_file.is_file() else []
    version = {
        "version": metadata["version"],
        "changelog": metadata["changelog"],
        "targetAbi": metadata["targetAbi"],
        "sourceUrl": source_url,
        "checksum": checksum,
        "timestamp": metadata["timestamp"],
        "dependencies": DEPENDENCIES,
    }
    previous = next((p.get("versions", []) for p in manifest if p.get("guid") == metadata["guid"]), [])
    versions = [v for v in previous if v.get("version") != metadata["version"]] + [version]
    versions.sort(key=lambda v: parse_version(v["version"]), reverse=True)
    entry = {
        "guid": metadata["guid"],
        "name": metadata["name"],
        "description": metadata["description"],
        "overview": metadata["overview"],
        "owner": metadata["owner"],
        "category": metadata["category"],
        "imageUrl": image_url,
        "versions": versions,
    }
    packages = [p for p in manifest if p.get("guid") != metadata["guid"]] + [entry]
    manifest_file.parent.mkdir(parents=True, exist_ok=True)
    manifest_file.write_text(json.dumps(packages, indent=2) + "\n", encoding="utf-8", newline="\n")


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--base-url", default=DEFAULT_BASE_URL,
                        help="where the files of dist/ will be served from (default: %(default)s)")
    parser.add_argument("--output", type=Path, default=DEFAULT_OUTPUT_DIR,
                        help="the folder for the zip, the image and manifest.json (default: dist)")
    parser.add_argument("--changelog", help="what this version changes (default: 'Release <version>')")
    parser.add_argument("--no-build", action="store_true", help="package the existing build/ instead of building")
    args = parser.parse_args()

    try:
        project, plugin = read_project(), read_plugin()
        if not IMAGE_SOURCE.is_file():
            raise Fail(f"{IMAGE_SOURCE} is missing")
        if not args.no_build:
            build()
        base = args.base_url.rstrip("/")
        timestamp = datetime.now(timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ")
        metadata = {
            "guid": plugin["guid"],
            "name": plugin["name"],
            "description": plugin["description"],
            "overview": OVERVIEW,
            "owner": OWNER,
            "category": CATEGORY,
            "version": project["version"],
            "changelog": args.changelog or f"Release {project['version']}",
            "targetAbi": project["targetAbi"],
            "timestamp": timestamp,
            # Relative to the plugin folder, for a plugin installed from the zip alone
            "imagePath": IMAGE_NAME,
        }
        output = args.output.resolve()
        package_file = output / f"{PACKAGE_SLUG}_{metadata['version']}.zip"
        write_package(metadata, package_file)
        checksum = hashlib.md5(package_file.read_bytes()).hexdigest()
        print(f"Packaged {package_file} (MD5 {checksum})")

        (output / IMAGE_NAME).write_bytes(IMAGE_SOURCE.read_bytes())
        manifest_file = output / "manifest.json"
        update_manifest(manifest_file, metadata, f"{base}/{package_file.name}", checksum, f"{base}/{IMAGE_NAME}")
        print(f"Recorded {metadata['version']} (Jellyfin {metadata['targetAbi']}) in {manifest_file}")
        print(f"sourceUrl: {base}/{package_file.name}")
        print(f"Upload {output}/ to {base}/ and add {base}/manifest.json as a plugin repository")
    except Fail as error:
        print(f"generate_manifest.py: {error}", file=sys.stderr)
        return 1
    return 0


if __name__ == "__main__":
    sys.exit(main())
