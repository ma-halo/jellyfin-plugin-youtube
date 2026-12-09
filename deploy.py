#!/usr/bin/env python3
"""Releases the plugin: packages it with generate_manifest.py and uploads the zip and the manifest to the web server.

    ./deploy.py                                      release the version in the csproj
    ./deploy.py --changelog "Fixes the frame rate"   with what it changes
    ./deploy.py --dry-run                            package it and show what would be uploaded, upload nothing
    ./deploy.py --replace                            upload again a version that is already published

The server's manifest.json is the starting point, so what it lists (older versions, other plugins) stays: dist/ is
brought up to it before this version is added. A published version is not overwritten without --replace, as Jellyfin
would not offer the changed zip to anybody who has that version: raise <Version> in the csproj instead.

Nothing on the server is deleted. The zip and the image go up first and manifest.json last, each put in place in one
move, so the manifest never names a file that is not wholly there.

Reads .creds.contabo (IP=, USERNAME=, PASSWORD=). Needs ssh, sshpass and rsync here, rsync on the server, and the
dotnet SDK to build.
"""
import argparse
import hashlib
import json
import os
import shlex
import subprocess
import sys
import tempfile
import urllib.request
from pathlib import Path

sys.dont_write_bytecode = True
import generate_manifest as package  # noqa: E402

REPO = Path(__file__).resolve().parent
CREDENTIALS = REPO / ".creds.contabo"
REMOTE_DIR = "/var/www/html/download/jellyfin"
MANIFEST = "manifest.json"


class Fail(Exception):
    pass


def run(arguments: list, **options) -> subprocess.CompletedProcess:
    try:
        result = subprocess.run(arguments, **options)
    except FileNotFoundError:
        raise Fail(f"{arguments[0]} is not installed") from None
    if result.returncode != 0:
        detail = result.stderr.decode(errors="replace").strip() if result.stderr else ""
        raise Fail(f"{Path(arguments[0]).name} exited with {result.returncode}{': ' + detail if detail else ''}")
    return result


class Server:
    """One SSH connection that every command and copy goes through."""

    def __init__(self, credentials: Path):
        if not credentials.is_file():
            raise Fail(f"{credentials} is missing (IP=, USERNAME=, PASSWORD=)")
        pairs = {}
        for line in credentials.read_text(encoding="utf-8").splitlines():
            key, found, value = line.strip().partition("=")
            if found and not key.startswith("#"):
                pairs[key.strip()] = value.strip()
        missing = [key for key in ("IP", "USERNAME", "PASSWORD") if not pairs.get(key)]
        if missing:
            raise Fail(f"{credentials.name} has no {', '.join(missing)}")
        self.target = f"{pairs['USERNAME']}@{pairs['IP']}"
        self._password = pairs["PASSWORD"]

    def __enter__(self):
        # a short path: a Unix socket name is limited to about 100 characters
        self._folder = tempfile.TemporaryDirectory(prefix="dp-", dir=os.environ.get("XDG_RUNTIME_DIR") or "/tmp")
        self._socket = f"{self._folder.name}/ssh"
        # the password goes to sshpass through the environment, never on a command line
        run(["sshpass", "-e", "ssh", "-M", "-S", self._socket, "-fNT", "-o", "StrictHostKeyChecking=accept-new",
             "-o", "ConnectTimeout=15", self.target],
            env={**os.environ, "SSHPASS": self._password}, stdin=subprocess.DEVNULL)
        return self

    def __exit__(self, *_):
        subprocess.run(["ssh", "-S", self._socket, "-O", "exit", self.target], capture_output=True)
        self._folder.cleanup()

    def read(self, script: str) -> bytes:
        command = ["ssh", "-S", self._socket, self.target, "bash -c " + shlex.quote("set -e\n" + script)]
        return run(command, capture_output=True, stdin=subprocess.DEVNULL).stdout

    def upload(self, file: Path, folder: str) -> None:
        """Copies a file into the folder, readable by the web server, replacing one of that name in one move."""
        part, target = f"{folder}/.{file.name}.part", f"{folder}/{file.name}"
        run(["rsync", "-t", "--chmod=F644", "-e", f"ssh -S {shlex.quote(self._socket)}", str(file), f"{self.target}:{part}"],
            capture_output=True)
        self.read(f"mv -f {shlex.quote(part)} {shlex.quote(target)}")


def published_manifest(server: Server, folder: str) -> bytes | None:
    """The server's manifest.json; None when there is none yet."""
    path = shlex.quote(f"{folder}/{MANIFEST}")
    content = server.read(f"if [ -e {path} ]; then cat {path}; fi")
    if not content:
        return None
    try:
        if not isinstance(json.loads(content), list):
            raise ValueError("it is not a list of plugins")
    except ValueError as error:
        raise Fail(f"the server's {MANIFEST} cannot be read, so it is not replaced: {error}") from None
    return content


def versions_of(manifest: bytes | None, guid: str) -> list:
    plugins = json.loads(manifest) if manifest else []
    return [v["version"] for p in plugins if p.get("guid") == guid for v in p.get("versions", [])]


def check_public(url: str, file: Path) -> bool:
    """Whether the address serves what was uploaded, as Jellyfin will fetch it."""
    try:
        request = urllib.request.Request(url, headers={"User-Agent": "deploy.py", "Cache-Control": "no-cache"})
        with urllib.request.urlopen(request, timeout=60) as answer:
            served = answer.read()
    except OSError as error:
        print(f"  {url}: {error}")
        return False
    same = hashlib.sha256(served).digest() == hashlib.sha256(file.read_bytes()).digest()
    print(f"  {url}: {'as uploaded' if same else 'serves something else (a cache in front of the server?)'}")
    return same


def deploy(args: argparse.Namespace) -> None:
    version, plugin = package.read_project()["version"], package.read_plugin()
    output = args.output.resolve()
    folder = args.remote_dir.rstrip("/")
    base = args.base_url.rstrip("/")
    with Server(args.creds) as server:
        published = published_manifest(server, folder)
        listed = versions_of(published, plugin["guid"])
        print(f"{plugin['name']} {version} -> {server.target}:{folder}")
        print(f"Published: {', '.join(listed) or 'nothing yet'}")
        if version in listed and not args.replace:
            raise Fail(f"{version} is already published: raise <Version> in {package.CSPROJ.name}, or use --replace")

        if published is not None:
            output.mkdir(parents=True, exist_ok=True)
            (output / MANIFEST).write_bytes(published)
        command = [sys.executable, "-B", str(REPO / "generate_manifest.py"), "--base-url", base, "--output", str(output)]
        if args.changelog:
            command += ["--changelog", args.changelog]
        if args.no_build:
            command.append("--no-build")
        sys.stdout.flush()
        run(command)

        files = [output / f"{package.PACKAGE_SLUG}_{version}.zip", output / package.IMAGE_NAME, output / MANIFEST]
        if args.dry_run:
            print("Dry run: nothing uploaded. Would upload " + ", ".join(f.name for f in files))
            return

        server.read(f"mkdir -p {shlex.quote(folder)}")
        for file in files:
            # another release may have been made while this one was building
            if file.name == MANIFEST and published_manifest(server, folder) != published:
                raise Fail(f"the server's {MANIFEST} changed meanwhile: run this again")
            print(f"Uploading {file.name} ({file.stat().st_size:,} bytes)", flush=True)
            server.upload(file, folder)

    print("Checking what is served")
    if not all([check_public(f"{base}/{file.name}", file) for file in files]):
        raise Fail("uploaded, but not everything is served as uploaded yet")
    print(f"Released {version}. Repository address for Jellyfin: {base}/{MANIFEST}")


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--changelog", help="what this version changes (default: 'Release <version>')")
    parser.add_argument("--dry-run", action="store_true", help="package and compare with the server, upload nothing")
    parser.add_argument("--replace", action="store_true", help="overwrite this version where it is already published")
    parser.add_argument("--no-build", action="store_true", help="package the existing build/ instead of building")
    parser.add_argument("--creds", type=Path, default=CREDENTIALS, help="the server's login (default: .creds.contabo)")
    parser.add_argument("--remote-dir", default=REMOTE_DIR, help="the folder on the server (default: %(default)s)")
    parser.add_argument("--base-url", default=package.DEFAULT_BASE_URL,
                        help="where that folder is served (default: %(default)s)")
    parser.add_argument("--output", type=Path, default=package.DEFAULT_OUTPUT_DIR, help="the local folder (default: dist)")
    try:
        deploy(parser.parse_args())
    except (Fail, package.Fail) as error:
        sys.stdout.flush()   # after what led to it
        print(f"deploy.py: {error}", file=sys.stderr)
        return 1
    return 0


if __name__ == "__main__":
    sys.exit(main())
