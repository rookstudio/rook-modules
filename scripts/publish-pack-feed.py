#!/usr/bin/env python3
"""Publish a separately shipped recipe-pack feed.

The feed is not a module package. It is a directory containing an index, a detached signature over
the exact index bytes, and one pack document per entry. The launcher trusts the feed only through
the configured module publisher keys, so this script refuses to produce an unsigned feed unless
``--unsigned`` is explicit (useful for local fixtures that the launcher will refuse anyway).
"""

from __future__ import annotations

import argparse
import base64
import hashlib
import json
import re
import shutil
import subprocess
import sys
from pathlib import Path

SCHEMA = 1
PACK_ID = re.compile(r"^[a-z0-9][a-z0-9-]{0,63}$")
VERSION = re.compile(r"^[0-9]+\.[0-9]+\.[0-9]+(?:-[0-9A-Za-z.-]+)?$")


def load_pack(path: Path) -> tuple[str, str, bytes]:
    try:
        raw = path.read_bytes()
        document = json.loads(raw)
    except (OSError, json.JSONDecodeError) as error:
        raise SystemExit(f"{path}: {error}") from error
    if not isinstance(document, dict):
        raise SystemExit(f"{path}: pack document must be an object")
    pack_id = document.get("id")
    version = document.get("version")
    game = document.get("game")
    if not isinstance(pack_id, str) or not PACK_ID.fullmatch(pack_id):
        raise SystemExit(f"{path}: id must be a lowercase pack id")
    if not isinstance(version, str) or not VERSION.fullmatch(version):
        raise SystemExit(f"{path}: version must be semantic version text")
    if not isinstance(game, dict):
        raise SystemExit(f"{path}: game must be an object")
    storage_key = game.get("storageKey")
    if storage_key != pack_id:
        raise SystemExit(
            f"{path}: storageKey must equal the pack id for a separately shipped feed"
        )
    return pack_id, version, raw


def build(packs_dir: Path) -> tuple[bytes, list[tuple[str, bytes]]]:
    if not packs_dir.is_dir():
        raise SystemExit(f"{packs_dir}: packs directory is missing")
    entries: list[dict[str, str]] = []
    files: list[tuple[str, bytes]] = []
    seen: set[str] = set()
    for path in sorted(packs_dir.glob("*.json")):
        if path.name == "index.json":
            continue
        pack_id, version, raw = load_pack(path)
        if pack_id in seen:
            raise SystemExit(f"{path}: duplicate pack id '{pack_id}'")
        seen.add(pack_id)
        name = f"{pack_id}.json"
        entries.append(
            {
                "id": pack_id,
                "version": version,
                "sha256": hashlib.sha256(raw).hexdigest(),
                "file": name,
            }
        )
        files.append((name, raw))
    if not entries:
        raise SystemExit(f"{packs_dir}: no pack documents found")
    entries.sort(key=lambda entry: entry["id"])
    index = json.dumps({"schema": SCHEMA, "packs": entries}, indent=2, ensure_ascii=True)
    return index.encode("utf-8") + b"\n", files


def previous_files(out: Path) -> set[str]:
    index_path = out / "index.json"
    if not index_path.exists():
        return set()
    try:
        document = json.loads(index_path.read_bytes())
    except (OSError, json.JSONDecodeError):
        return set()
    names = {"index.json", "index.sig"}
    packs = document.get("packs") if isinstance(document, dict) else None
    if isinstance(packs, list):
        for entry in packs:
            name = entry.get("file") if isinstance(entry, dict) else None
            if (
                isinstance(name, str)
                and name not in (".", "..")
                and "/" not in name
                and "\\" not in name
                and ":" not in name
                and "\0" not in name
            ):
                names.add(name)
    return names


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument(
        "--packs",
        type=Path,
        default=Path("modules/Re.Module.Recipes/packs"),
    )
    parser.add_argument("--out", type=Path, required=True)
    parser.add_argument("--key", type=Path, help="ECDSA P-256 private key in PEM form")
    parser.add_argument(
        "--unsigned",
        action="store_true",
        help="write an unsigned feed for a local fixture; the launcher refuses it",
    )
    parser.add_argument(
        "--force",
        action="store_true",
        help="replace a previous feed in --out, removing only the files it listed",
    )
    args = parser.parse_args()

    if args.unsigned == (args.key is not None):
        parser.error("pass exactly one of --key or --unsigned")
    if args.key is not None and not args.key.is_file():
        raise SystemExit(f"{args.key}: signing key is missing")
    if args.out.resolve() == args.packs.resolve():
        raise SystemExit("--out must differ from --packs")

    index, files = build(args.packs)
    if args.out.exists():
        if not args.out.is_dir():
            raise SystemExit(f"{args.out}: output path is not a directory")
        stale = previous_files(args.out)
        remaining = [path for path in args.out.iterdir() if path.name not in stale]
        if remaining:
            raise SystemExit(
                f"{args.out}: output directory contains files this feed does not own"
            )
        if args.force:
            for name in stale:
                (args.out / name).unlink(missing_ok=True)
    args.out.mkdir(parents=True, exist_ok=True)

    for name, raw in files:
        (args.out / name).write_bytes(raw)
    (args.out / "index.json").write_bytes(index)

    if args.unsigned:
        (args.out / "index.sig").unlink(missing_ok=True)
        print(f"wrote unsigned feed to {args.out} ({len(files)} packs)")
        return 0

    signature_path = args.out / "index.sig.tmp"
    try:
        subprocess.run(
            [
                "openssl",
                "dgst",
                "-sha256",
                "-sign",
                str(args.key),
                "-out",
                str(signature_path),
                str(args.out / "index.json"),
            ],
            check=True,
        )
        signature = base64.b64encode(signature_path.read_bytes()).decode("ascii")
    except (OSError, subprocess.CalledProcessError) as error:
        raise SystemExit(f"could not sign {args.out / 'index.json'}: {error}") from error
    finally:
        signature_path.unlink(missing_ok=True)
    (args.out / "index.sig").write_text(signature + "\n", encoding="ascii", newline="\n")
    print(f"wrote signed feed to {args.out} ({len(files)} packs)")
    return 0


if __name__ == "__main__":
    sys.exit(main())
