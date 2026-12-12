#!/usr/bin/env python3
"""Refresh the pinned GE-Proton offers from the upstream GitHub releases.

The catalog is shipped inside the module, so the runtime never needs network access to list an
offer. This script is the only writer of the two embedded catalog files: it resolves the latest
stable releases, reads each release's published SHA-512 sum, and rewrites both the Proton tool
catalog and the Proton entries of the library runner catalog.
"""

from __future__ import annotations

import argparse
import json
import os
import re
import sys
import urllib.error
import urllib.request
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
PROTON_CATALOG = ROOT / "modules/Re.Module.Proton/proton-catalog.json"
RUNNER_CATALOG = ROOT / "modules/Re.Module.Proton/Compatibility/runner-catalog.json"
API = "https://api.github.com/repos/GloriousEggroll/proton-ge-custom/releases?per_page=100"

_TAG = re.compile(r"^GE-Proton(?P<major>\d+)-(?P<minor>\d+)$")
_SHA512 = re.compile(r"^[0-9a-f]{128}$")


def _request(url: str, token: str | None) -> bytes:
    headers = {
        "Accept": "application/vnd.github+json",
        "User-Agent": "rook-proton-catalog",
    }
    if token:
        headers["Authorization"] = f"Bearer {token}"
    request = urllib.request.Request(url, headers=headers)
    try:
        with urllib.request.urlopen(request, timeout=60) as response:
            return response.read()
    except urllib.error.HTTPError as error:
        hint = " (set GITHUB_TOKEN to raise the API limit)" if error.code == 403 else ""
        raise SystemExit(f"GET {url} failed: HTTP {error.code}{hint}") from error
    except urllib.error.URLError as error:
        raise SystemExit(f"GET {url} failed: {error.reason}") from error


def _releases(token: str | None) -> list[dict]:
    try:
        releases = json.loads(_request(API, token))
    except json.JSONDecodeError as error:
        raise SystemExit(f"GitHub released invalid JSON: {error}") from error
    if not isinstance(releases, list):
        raise SystemExit("GitHub releases response is not a list")
    return releases


def _asset(release: dict, name: str) -> dict | None:
    for asset in release.get("assets", []):
        if asset.get("name") == name:
            return asset
    return None


def _checksum(asset: dict, token: str | None) -> str:
    try:
        text = _request(asset["browser_download_url"], token).decode("utf-8")
    except UnicodeDecodeError as error:
        raise SystemExit(f"{asset.get('name')}: checksum file is not UTF-8") from error
    fields = text.split()
    if not fields or not _SHA512.fullmatch(fields[0].lower()):
        raise SystemExit(f"{asset.get('name')}: checksum file has no SHA-512 digest")
    return fields[0].lower()


def _entries(releases: list[dict], token: str | None, maximum: int) -> list[dict]:
    entries: list[dict] = []
    for release in releases:
        if release.get("draft") or release.get("prerelease"):
            continue
        tag = release.get("tag_name")
        if not isinstance(tag, str):
            continue
        match = _TAG.fullmatch(tag)
        if match is None:
            continue
        archive = _asset(release, f"{tag}-x86_64.tar.gz")
        checksum = _asset(release, f"{tag}-x86_64.sha512sum")
        if archive is None or checksum is None:
            continue
        major = match.group("major")
        minor = match.group("minor")
        entries.append({
            "id": f"ge-proton-{major}-{minor}",
            "displayName": f"GE-Proton {major}-{minor}",
            "folder": tag,
            "channel": "stable",
            "version": tag,
            "url": archive["browser_download_url"],
            "sha512": _checksum(checksum, token),
            "bytes": int(archive["size"]),
        })
        if len(entries) == maximum:
            break
    if len(entries) != maximum:
        raise SystemExit(
            f"Only {len(entries)} stable GE-Proton releases with an x86_64 archive and SHA-512 "
            f"were found; expected {maximum}. Check the upstream asset names before shrinking the catalog."
        )
    return entries


def _proton_catalog(entries: list[dict]) -> str:
    return json.dumps({"schemaVersion": 1, "entries": entries}, indent=2) + "\n"


def _runner_catalog(entries: list[dict]) -> str:
    try:
        current = json.loads(RUNNER_CATALOG.read_text())
    except (OSError, json.JSONDecodeError) as error:
        raise SystemExit(f"Could not read {RUNNER_CATALOG}: {error}") from error
    if current.get("schemaVersion") != 1 or not isinstance(current.get("entries"), list):
        raise SystemExit(f"{RUNNER_CATALOG}: unsupported schema")
    kept = [entry for entry in current["entries"] if entry.get("kind") != "proton"]
    proton = [{
        "id": entry["id"].replace("ge-proton-", "proton-ge-", 1),
        "kind": "proton",
        "version": entry["version"],
        "url": entry["url"],
        "hash": entry["sha512"],
        "hashAlgorithm": "sha512",
        "bytes": entry["bytes"],
    } for entry in entries]
    return json.dumps({"schemaVersion": 1, "entries": kept + proton}, indent=2) + "\n"


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--max", type=int, default=10, help="maximum Proton offers (1-50)")
    parser.add_argument(
        "--check",
        action="store_true",
        help="fail if a catalog differs instead of writing it",
    )
    parser.add_argument("--token", help="GitHub token; defaults to GITHUB_TOKEN")
    options = parser.parse_args()
    if not 1 <= options.max <= 50:
        parser.error("--max must be between 1 and 50")
    token = options.token or os.environ.get("GITHUB_TOKEN")

    entries = _entries(_releases(token), token, options.max)
    outputs = {
        PROTON_CATALOG: _proton_catalog(entries),
        RUNNER_CATALOG: _runner_catalog(entries),
    }
    changed = []
    for path, text in outputs.items():
        try:
            current = path.read_text()
        except OSError as error:
            raise SystemExit(f"Could not read {path}: {error}") from error
        if current != text:
            changed.append(path)
            if not options.check:
                path.write_text(text)
    if options.check and changed:
        for path in changed:
            print(f"stale: {path.relative_to(ROOT)}", file=sys.stderr)
        return 1
    summary = ", ".join(entry["id"] for entry in entries)
    state = "stale" if changed and options.check else "updated" if changed else "current"
    print(f"{state}: {len(entries)} offers ({summary})")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
