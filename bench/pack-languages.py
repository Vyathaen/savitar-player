"""Write `packs/manifest.json` for the public language-pack repository.

The player checks a downloaded language pack against a SHA-256 published beside
it, at

    https://raw.githubusercontent.com/Vyathaen/savitar-language-packs/main/packs/manifest.json

so until that file exists no pack is hash-checked at all: `LocalizationService`
logs `language: the repository publishes no hash for <id>` and accepts the pack
on its own `id` field. The hash cannot be compiled into the player the way the
compute and subtitles archives' hashes are, because a pack is refreshed without
a release - so this file is the trust anchor, and it has to be regenerated every
time a pack is pushed, or moved next to the copy of the packs it describes.

Format, as `LocalizationService.PublishedHashAsync` reads it (a flat map of the
same keys is also accepted):

    { "packs": { "es": "<sha256 of es.json>", "fr": "..." } }

Keys are pack ids, values lowercase hex SHA-256 over the pack file's bytes. Any
other key must sit outside `packs`, because the reader ignores - does not skip -
a `packs` entry that is not a string.

Usage:
    uv run python bench/pack-languages.py
        writes bench/out/packs/manifest.json from SavitarPlayer/Languages
    uv run python bench/pack-languages.py --packs <repo>/packs --out <repo>/packs/manifest.json
        writes it in the repository itself, from the files that are served
    uv run python bench/pack-languages.py --check <repo>/packs/manifest.json --packs <repo>/packs
        exits 1 if the manifest no longer matches the packs (for a pre-push gate)

Packs whose `strings` are empty (English, which ships no pack) are skipped rather
than listed: nothing downloads them, and a hash for a file nobody fetches only
invites a stale entry.
"""

from __future__ import annotations

import argparse
import hashlib
import json
import sys
from datetime import date
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
DEFAULT_PACKS = ROOT / "SavitarPlayer" / "Languages"
DEFAULT_OUT = ROOT / "bench" / "out" / "packs" / "manifest.json"


def describe(packs: Path) -> tuple[dict[str, str], list[str], list[str]]:
    """Hash every pack in `packs`: (hashes, skipped, faults)."""

    hashes: dict[str, str] = {}
    skipped: list[str] = []
    faults: list[str] = []

    for path in sorted(packs.glob("*.json")):
        if path.name == "manifest.json":
            continue

        raw = path.read_bytes()
        try:
            pack = json.loads(raw.decode("utf-8"))
        except (UnicodeDecodeError, json.JSONDecodeError) as error:
            faults.append(f"{path.name}: not readable JSON ({error})")
            continue

        pack_id = pack.get("id")
        strings = pack.get("strings")

        if not isinstance(pack_id, str) or not pack_id:
            faults.append(f"{path.name}: no id")
            continue

        if pack_id != path.stem:
            faults.append(f"{path.name}: id is '{pack_id}', so the player would "
                          f"ask for {pack_id}.json and never see this hash")
            continue

        if not isinstance(strings, dict) or not strings:
            skipped.append(path.name)
            continue

        hashes[pack_id] = hashlib.sha256(raw).hexdigest()

    return hashes, skipped, faults


def main() -> int:
    parser = argparse.ArgumentParser(
        description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--packs", type=Path, default=DEFAULT_PACKS,
                        help=f"folder of <id>.json packs (default {DEFAULT_PACKS})")
    parser.add_argument("--out", type=Path, default=DEFAULT_OUT,
                        help=f"where to write the manifest (default {DEFAULT_OUT})")
    parser.add_argument("--check", type=Path, default=None,
                        help="compare against this manifest instead of writing; "
                             "exits 1 on any difference")
    parser.add_argument("--stamp", action="store_true",
                        help="add a 'generated' date (off by default, so a "
                             "regeneration with no pack change is not a diff)")
    args = parser.parse_args()

    if not args.packs.is_dir():
        print(f"packs: {args.packs} is not a folder", file=sys.stderr)
        return 1

    hashes, skipped, faults = describe(args.packs)

    for name in skipped:
        print(f"skipped {name}: no strings (nothing downloads it)")
    for fault in faults:
        print(f"FAULT {fault}", file=sys.stderr)

    if not hashes:
        print(f"packs: no pack with strings in {args.packs}", file=sys.stderr)
        return 1

    manifest: dict[str, object] = {}
    if args.stamp:
        manifest["generated"] = date.today().isoformat()
    manifest["packs"] = dict(sorted(hashes.items()))

    if args.check is not None:
        if not args.check.is_file():
            print(f"check: {args.check} does not exist", file=sys.stderr)
            return 1

        try:
            published = json.loads(args.check.read_text(encoding="utf-8"))
        except json.JSONDecodeError as error:
            print(f"check: {args.check} is not JSON ({error})", file=sys.stderr)
            return 1

        served = published.get("packs", published)
        if not isinstance(served, dict):
            print(f"check: {args.check} has no 'packs' object", file=sys.stderr)
            return 1

        drift: list[str] = []
        for pack_id, digest in manifest["packs"].items():
            if pack_id not in served:
                drift.append(f"{pack_id}: missing from the manifest")
            elif served[pack_id] != digest:
                drift.append(f"{pack_id}: manifest {served[pack_id]}, pack {digest}")
        for pack_id in served:
            if pack_id not in manifest["packs"]:
                drift.append(f"{pack_id}: listed but no such pack")

        for line in drift:
            print(f"DRIFT {line}", file=sys.stderr)

        if drift or faults:
            return 1

        print(f"ok: {len(manifest['packs'])} packs match {args.check.name}")
        return 0

    args.out.parent.mkdir(parents=True, exist_ok=True)
    args.out.write_text(json.dumps(manifest, indent=2) + "\n", encoding="utf-8")

    for pack_id, digest in manifest["packs"].items():
        print(f"{pack_id}  {digest}")
    print(f"wrote {args.out} ({len(manifest['packs'])} packs)")
    print("copy it to the language-pack repository as packs/manifest.json, and "
          "regenerate it whenever a pack is pushed - a stale entry fails every "
          "download of that language")

    return 1 if faults else 0


if __name__ == "__main__":
    raise SystemExit(main())
