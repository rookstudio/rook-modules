#!/usr/bin/env python3
"""Refresh the pinned compatibility catalogs from the upstream release APIs.

Proton offers come from GE-Proton, Proton-CachyOS (stable and preview), DW-Proton,
Proton-Wineland, Proton-RTSP and Luxtorpeda. GE-Proton keeps the newest builds, and every other
provider keeps several releases per channel. Retain older stable pins, but publish only
previews with live upstream assets: nightly releases are routinely withdrawn. Proton-EM is pinned
manually because its release publishes a SHA-256 sum while the Proton catalog stores SHA-512;
it is preserved byte-for-byte. The Wine entries in the library runner catalog are preserved;
only Proton entries are regenerated.

The embedded catalogs are generated here. The runtime can additionally install a SHA-512-pinned
catalog document with `rl proton catalog refresh`; it never fetches unpinned release metadata.
This script reads each provider's published SHA-512 sidecar and requires every managed channel.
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
GITHUB_API = "https://api.github.com/repos/{repo}/releases?per_page=100"
CODEBERG_API = "https://codeberg.org/api/v1/repos/{repo}/releases?limit=30"

_SHA512 = re.compile(r"^[0-9a-f]{128}$")
_GE_TAG = re.compile(r"^GE-Proton(?P<major>\d+)-(?P<minor>\d+)$")

HISTORY = 5

GE = {
    "provider": "proton-ge",
    "repo": "GloriousEggroll/proton-ge-custom",
    "source": "github",
    "channels": [("stable", False)],
    "max": 10,
}
PROVIDERS = [
    {
        "provider": "proton-cachyos",
        "checksum_replace": ".tar.xz",
        "repo": "CachyOS/proton-cachyos",
        "source": "github",
        "channels": [("stable", False), ("preview", True)],
        "asset_prefix": "proton-cachyos-",
        "asset_suffix": "-x86_64.tar.xz",
        "id_prefix": "proton-cachyos-",
        "folder_prefix": "Proton-CachyOS-",
        "display_prefix": "Proton-CachyOS ",
        "checksum_suffix": ".sha512sum",
    },
    {
        "provider": "dw-proton",
        "checksum_replace": ".tar.xz",
        "repo": "dawn-winery/dwproton-mirror",
        "source": "github",
        "channels": [("stable", False)],
        "asset_prefix": "dwproton-",
        "asset_suffix": "-x86_64.tar.xz",
        "id_prefix": "dw-proton-",
        "folder_prefix": "DW-Proton-",
        "display_prefix": "DW-Proton ",
        "checksum_suffix": ".sha512sum",
    },
    {
        "provider": "proton-wineland",
        "checksum_replace": ".tar.xz",
        "repo": "nanomatters/proton-salkim",
        "source": "github",
        "channels": [("stable", False)],
        "asset_prefix": "proton-wineland-",
        "asset_suffix": "-x86_64.tar.xz",
        "id_prefix": "proton-wineland-",
        "folder_prefix": "Proton-Wineland-",
        "display_prefix": "Proton-Wineland ",
        "checksum_suffix": ".sha512sum",
    },
    {
        "provider": "proton-rtsp",
        "repo": "SpookySkeletons/proton-rtsp",
        "source": "github",
        "channels": [("stable", False)],
        "asset_prefix": "proton-rtsp-",
        "asset_suffix": ".tar.gz",
        "id_prefix": "proton-rtsp-",
        "folder_prefix": "Proton-RTSP-",
        "display_prefix": "Proton-RTSP ",
        "checksum_suffix": ".sha512sum",
    },
    {
        "provider": "luxtorpeda",
        "repo": "luxtorpeda/luxtorpeda",
        "source": "codeberg",
        "channels": [("stable", False)],
        "asset_prefix": "luxtorpeda-",
        "asset_suffix": ".tar.xz",
        "id_prefix": "luxtorpeda-",
        "folder_prefix": "Luxtorpeda-",
        "display_prefix": "Luxtorpeda ",
        "checksum_suffix": ".sha512",
    },
]


def _request(url: str, token: str | None, *, api: bool = False) -> bytes:
    headers = {"Accept": "application/json", "User-Agent": "rook-proton-catalog"}
    if token and api and "api.github.com" in url:
        headers["Authorization"] = f"Bearer {token}"
    request = urllib.request.Request(url, headers=headers)
    try:
        with urllib.request.urlopen(request, timeout=90) as response:
            return response.read()
    except urllib.error.HTTPError as error:
        hint = " (set GITHUB_TOKEN to raise the API limit)" if error.code == 403 else ""
        raise SystemExit(f"GET {url} failed: HTTP {error.code}{hint}") from error
    except urllib.error.URLError as error:
        raise SystemExit(f"GET {url} failed: {error.reason}") from error


def _releases(spec: dict, token: str | None) -> list[dict]:
    url = (CODEBERG_API if spec["source"] == "codeberg" else GITHUB_API).format(
        repo=spec["repo"])
    try:
        releases = json.loads(_request(url, token, api=True))
    except json.JSONDecodeError as error:
        raise SystemExit(f"{spec['repo']} returned invalid JSON: {error}") from error
    if not isinstance(releases, list):
        raise SystemExit(f"{spec['repo']} releases response is not a list")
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


def _matching_asset(release: dict, spec: dict) -> dict | None:
    prefix = spec["asset_prefix"]
    suffix = spec["asset_suffix"]
    for asset in release.get("assets", []):
        name = asset.get("name", "")
        if name.startswith(prefix) and name.endswith(suffix):
            return asset
    return None


def _entry(
    spec: dict,
    release: dict,
    asset: dict,
    channel: str,
    token: str | None,
) -> dict:
    version = asset["name"][len(spec["asset_prefix"]):-len(spec["asset_suffix"])]
    checksum_name = asset["name"] + spec["checksum_suffix"]
    if spec.get("checksum_replace"):
        checksum_name = asset["name"].removesuffix(spec["checksum_replace"]) + spec["checksum_suffix"]
    checksum = _asset(release, checksum_name)
    if checksum is None:
        raise SystemExit(
            f"{spec['provider']}: {asset['name']} has no "
            f"{spec['checksum_suffix']} sidecar")
    return {
        "id": spec["id_prefix"] + version,
        "displayName": spec["display_prefix"] + version,
        "folder": spec["folder_prefix"] + version,
        "channel": channel,
        "version": spec.get("version_prefix", "") + version,
        "url": asset["browser_download_url"],
        "sha512": _checksum(checksum, token),
        "bytes": int(asset["size"]),
        "provider": spec["provider"],
        "architecture": spec.get("architecture", "x86_64"),
    }


def _preserve(
    fresh: list[dict],
    existing: list[dict],
    provider: str,
    channel: str,
) -> list[dict]:
    """Keep already-pinned builds that the current upstream scan did not return."""
    seen = {entry["id"] for entry in fresh}
    preserved = []
    for entry in existing:
        if (entry.get("provider") == provider
                and entry.get("channel") == channel
                and entry.get("id") not in seen):
            preserved.append(entry)
            seen.add(entry.get("id"))
    return fresh + preserved


def _ge_entries(
    token: str | None,
    maximum: int,
    existing: list[dict] = (),
) -> list[dict]:
    entries = []
    for release in _releases(GE, token):
        if release.get("draft") or release.get("prerelease"):
            continue
        tag = release.get("tag_name")
        if not isinstance(tag, str):
            continue
        match = _GE_TAG.fullmatch(tag)
        if match is None:
            continue
        archive = _asset(release, f"{tag}-x86_64.tar.gz")
        checksum = _asset(release, f"{tag}-x86_64.sha512sum")
        if archive is None or checksum is None:
            continue
        entries.append({
            "id": f"ge-proton-{match.group('major')}-{match.group('minor')}",
            "displayName": f"GE-Proton {match.group('major')}-{match.group('minor')}",
            "folder": tag,
            "channel": "stable",
            "version": tag,
            "url": archive["browser_download_url"],
            "sha512": _checksum(checksum, token),
            "bytes": int(archive["size"]),
            "provider": "proton-ge",
            "architecture": "x86_64",
        })
        if len(entries) == maximum:
            return _preserve(entries, existing, GE["provider"], "stable")
    raise SystemExit(
        f"Only {len(entries)} stable GE-Proton releases with an x86_64 archive and "
        f"SHA-512 were found; expected {maximum}")


def _provider_entries(
    spec: dict,
    token: str | None,
    history: int = HISTORY,
    existing: list[dict] = (),
) -> list[dict]:
    releases = _releases(spec, token)
    entries = []
    for channel, prerelease in spec["channels"]:
        fresh = []
        for release in releases:
            if release.get("draft") or bool(release.get("prerelease")) != prerelease:
                continue
            asset = _matching_asset(release, spec)
            if asset is None:
                continue
            fresh.append(_entry(spec, release, asset, channel, token))
            if len(fresh) == history:
                break
        if not fresh:
            raise SystemExit(
                f"{spec['provider']}: no {channel} release with asset "
                f"{spec['asset_prefix']}*{spec['asset_suffix']}")
        entries.extend(fresh if prerelease else _preserve(fresh, existing, spec["provider"], channel))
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
        "id": entry["id"].replace("ge-proton-", "proton-ge-", 1)
            if entry.get("provider") == "proton-ge" else entry["id"],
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
    parser.add_argument(
        "--max", type=int, default=10,
        help="newest GE-Proton releases to fetch (1-50; older pinned builds are preserved)")
    parser.add_argument(
        "--history",
        type=int,
        default=HISTORY,
        help=f"newest releases per non-GE provider/channel to fetch (1-50, default {HISTORY})")
    parser.add_argument(
        "--check",
        action="store_true",
        help="fail if a catalog differs instead of writing it",
    )
    parser.add_argument("--token", help="GitHub token; defaults to GITHUB_TOKEN")
    options = parser.parse_args()
    if not 1 <= options.max <= 50:
        parser.error("--max must be between 1 and 50")
    if not 1 <= options.history <= 50:
        parser.error("--history must be between 1 and 50")
    token = options.token or os.environ.get("GITHUB_TOKEN")

    try:
        current = json.loads(PROTON_CATALOG.read_text())
    except (OSError, json.JSONDecodeError) as error:
        raise SystemExit(f"Could not read {PROTON_CATALOG}: {error}") from error
    managed = {"proton-ge"} | {spec["provider"] for spec in PROVIDERS}
    current_entries = current.get("entries", [])
    manual = [
        entry for entry in current_entries
        if entry.get("provider") not in managed
    ]

    entries = _ge_entries(token, options.max, current_entries)
    for spec in PROVIDERS:
        entries.extend(
            _provider_entries(spec, token, options.history, current_entries))
    entries.extend(manual)

    outputs = {
        PROTON_CATALOG: _proton_catalog(entries),
        RUNNER_CATALOG: _runner_catalog(entries),
    }
    changed = []
    for path, text in outputs.items():
        try:
            current_text = path.read_text()
        except OSError as error:
            raise SystemExit(f"Could not read {path}: {error}") from error
        if current_text != text:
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
