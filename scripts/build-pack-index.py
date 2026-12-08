#!/usr/bin/env python3
"""Build the digest index embedded beside the official recipe packs.

The index and the packs are covered by the recipes module manifest signature. `--check` fails
when the tracked index does not match the pack bytes, which is what the modules gate runs.
"""

from __future__ import annotations

import argparse
import hashlib
import json
import sys
from pathlib import Path

SCHEMA = 1


def build(packs_dir: Path) -> str:
    entries = []
    for path in sorted(packs_dir.glob("*.json")):
        if path.name == "index.json":
            continue
        try:
            document = json.loads(path.read_text(encoding="utf-8"))
        except (OSError, json.JSONDecodeError) as error:
            raise SystemExit(f"{path}: {error}") from error
        pack_id = document.get("id")
        version = document.get("version")
        if not isinstance(pack_id, str) or not isinstance(version, str):
            raise SystemExit(f"{path}: id and version must be strings")
        entries.append(
            {
                "id": pack_id,
                "version": version,
                "sha256": hashlib.sha256(path.read_bytes()).hexdigest(),
            }
        )
    entries.sort(key=lambda entry: entry["id"])
    document = {"schema": SCHEMA, "packs": entries}
    return json.dumps(document, indent=2, ensure_ascii=True) + "\n"


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--check", action="store_true")
    parser.add_argument(
        "--packs",
        type=Path,
        default=Path("modules/Re.Module.Recipes/packs"),
    )
    args = parser.parse_args()

    index_path = args.packs / "index.json"
    expected = build(args.packs)
    if args.check:
        if not index_path.exists():
            raise SystemExit(f"{index_path}: pack index is missing")
        actual = index_path.read_text(encoding="utf-8")
        if actual != expected:
            raise SystemExit(
                f"{index_path}: pack index is stale; run scripts/build-pack-index.py"
            )
        print(f"pack index matches {index_path}")
        return 0

    index_path.write_text(expected, encoding="utf-8", newline="\n")
    print(f"wrote {index_path}")
    return 0


if __name__ == "__main__":
    sys.exit(main())
