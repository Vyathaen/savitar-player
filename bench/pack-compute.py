"""Build the downloadable compute packs (PyTorch RIFE) for release.

One archive per vendor, each a single self-contained file uploaded as a release
asset of the public repo `Vyathaen/rife-torch-pack`:

    compute-pack-rocm10.2.zip   AMD   torch 2.15.0+rocm10.2.0   (measured)
    compute-pack-cuda13.zip     NVIDIA torch 2.14.1+cu130       (unmeasured)

The pack is what `bench/rife-torch.py --pack` used in the 2026-11-25
measurements: one folder that goes on `sys.path` (root-inserted) and holds the
venv's `site-packages` contents - torch, numpy, vsrife with its 4.25 weights,
the vendor runtime - minus `vapoursynth` (the player already ships its own,
version-matched, and a second copy would shadow it).

The trimmed bundled interpreter lacks ~30 stdlib extension modules plus
`libcrypto`/`libssl`; each venv got those at the root of its `site-packages`,
so they are already in the archive. `_build/<engine>/added.txt` records exactly
which ones, and the build fails if any of them is missing from the set.

Layout inside the zip is `compute-pack/<those files>`, so the player inserts
`<extract dir>\\compute-pack` on `sys.path` and imports `vsrife` directly. The
zip root also carries `THIRD-PARTY-NOTICES.txt` and `LICENSES/`, so the
licensing travels with the download instead of living only on the release page.

GitHub caps a release asset at 2 GiB, which is why there is exactly one archive
per vendor and no parts: a cu130 wheel is the only CUDA build that fits (1.99 GB
for torch 2.14.1 -> a 1.90 GiB pack; 2.15's cu132 wheel is 2.11 GB and its pack
would pass the cap), and the build refuses to produce an oversized asset instead
of silently splitting it.

Usage:  uv run python bench/pack-compute.py --engine rocm
        uv run python bench/pack-compute.py --engine cuda
Writes: bench/release/<name>.zip and bench/release/<name>.manifest.json
"""

from __future__ import annotations

import argparse
import hashlib
import json
import zipfile
from datetime import date
from pathlib import Path

ROOT = Path(__file__).resolve().parent
BUILD = ROOT / "_build"
OUT = ROOT / "release"
LEGAL = BUILD / "legal"
MAX_ASSET = 2 * 1024 * 1024 * 1024          # GitHub hard limit, per asset
SAFE_ASSET = MAX_ASSET - 32 * 1024 * 1024   # refuse to sail within 32 MiB

# Already in the player (dist/vapoursynth) and version-matched to it: shipping a
# second copy would shadow the shipped one on sys.path.
SKIP_TOP = {"vapoursynth", "pip", "setuptools", "__pycache__"}

ENGINES: dict[str, dict[str, object]] = {
    "rocm": {
        "name": "compute-pack-rocm10.2",
        "vendor": "amd",
        "runtime": "ROCm 10.2.0 / torch 2.15.0+rocm10.2.0 / vsrife 5.7.0 / model 4.25",
        "require": ("compute-pack/_rocm_sdk_core",),
        "measured": "docs/benchmarks/2026-11-25-rife-rocm-10.2.md",
        "unmeasured": None,
        "vendor_notice": (
            "AMD ROCm runtime components (_rocm_sdk_core, _rocm_sdk_libraries,\n"
            "amd_torch_device_gfx1100) are unmodified files from AMD's official\n"
            "wheels (stable.repo.amd.com/rocm/whl-next). ROCm is distributed by\n"
            "Advanced Micro Devices, Inc.; the licences shipped by those wheels\n"
            "(MIT, and per-component texts such as amd_comgr/hipcc) are under\n"
            "LICENSES/. No NVIDIA Software is included in this archive."
        ),
    },
    "cuda": {
        "name": "compute-pack-cuda13",
        "vendor": "nvidia",
        "runtime": "CUDA 13.0 / torch 2.14.1+cu130 / vsrife 5.7.0 / model 4.25",
        "require": ("compute-pack/torch/lib/torch_cuda.dll",),
        "measured": None,
        "unmeasured": (
            "No NVIDIA GPU on the build machine: this archive has only been "
            "verified to import (torch + vsrife), never to run a frame. "
            "CUDA 13 needs a 580-series or newer driver and Turing (sm_75) or "
            "newer silicon."
        ),
        "vendor_notice": (
            "NVIDIA CUDA 13.0 runtime libraries (cudart, cuBLAS/cuBLASLt, cuFFT,\n"
            "cuRAND, cuSPARSE, cuSOLVER, NVRTC) and cuDNN are unmodified copies\n"
            "from PyTorch's official torch-2.14.1+cu130 wheel. They are\n"
            "redistributed under the NVIDIA CUDA Toolkit End User License\n"
            "Agreement - Attachment A lists these DLLs as distributable - and the\n"
            "cuDNN Software License Agreement, which permits distributing the\n"
            "runtime .dll/.so files. Both licences are under LICENSES/ and at\n"
            "docs.nvidia.com/cuda/eula/index.html and\n"
            "docs.nvidia.com/deeplearning/cudnn/latest/reference/eula.html.\n"
            "No AMD Software is included in this archive."
        ),
    },
}


def keep(rel: Path) -> bool:
    parts = rel.parts
    if not parts:
        return False
    if parts[0] not in SKIP_TOP and parts[0].startswith("vapoursynth-"):
        return False  # its dist-info too: the module itself is not shipped
    return parts[0] not in SKIP_TOP and "__pycache__" not in parts


def read_metadata(dist: Path) -> dict[str, str]:
    fields: dict[str, str] = {}
    try:
        text = (dist / "METADATA").read_text(encoding="utf-8", errors="replace")
    except OSError:
        return fields
    for line in text.splitlines():
        if not line.strip():
            break
        head, _, value = line.partition(":")
        value = value.strip()
        if head in ("Name", "Version", "License-Expression") and value:
            fields.setdefault(head, value)
        elif head == "License" and value and len(value) <= 80:
            fields.setdefault("License", value)
        elif head == "Classifier" and "License ::" in value:
            fields.setdefault("Classifier", value.split("::")[-1].strip())
    return fields


def licences(site: Path) -> tuple[list[tuple[Path, str]], list[dict[str, str]]]:
    """License files to ship, and one row per distributed component."""
    files: list[tuple[Path, str]] = []
    rows: list[dict[str, str]] = []
    for dist in sorted(site.glob("*.dist-info")):
        module = dist.name.split("-")[0]
        if module.lower() in SKIP_TOP:
            continue
        meta = read_metadata(dist)
        found = [dist / "licenses"] if (dist / "licenses").is_dir() else []
        found += [p for pattern in ("LICENSE*", "COPYING*", "NOTICE*")
                  for p in sorted(dist.glob(pattern)) if p.is_file()]
        for root in found:
            candidates = ([root] if root.is_file()
                          else sorted(p for p in root.rglob("*") if p.is_file()))
            for path in candidates:
                rel = path.relative_to(dist).as_posix()
                files.append((path, f"LICENSES/{dist.name}/{rel}"))
        rows.append({
            "component": meta.get("Name", module),
            "version": meta.get("Version", ""),
            "license": meta.get("License-Expression") or meta.get("License")
                       or meta.get("Classifier") or "see LICENSES/",
        })
    # ROCm ships per-component texts outside a dist-info.
    for pattern in ("_rocm_sdk_core/share/doc/*/LICENSE*",
                    "_rocm_sdk_libraries/share/doc/*/LICENSE*"):
        for path in sorted(site.glob(pattern)):
            rel = path.relative_to(site).as_posix()
            files.append((path, f"LICENSES/{rel}"))
    return files, rows


def notice(engine: str, spec: dict[str, object], rows: list[dict[str, str]],
           entries: int, raw: int) -> bytes:
    table = ["{:<34}{:<20}{}".format("COMPONENT", "VERSION", "LICENSE"),
             "-" * 100]
    for row in rows:
        table.append("{:<34}{:<20}{}".format(row["component"][:33],
                                            row["version"][:19],
                                            row["license"][:44]))
    measured = spec["measured"]
    status = (f"Measured: {measured}" if measured
              else "NOT MEASURED. " + str(spec["unmeasured"]))
    text = f"""COMPUTE PACK - THIRD-PARTY NOTICES
=================================

Engine        : {engine} ({spec['vendor']})
Runtime       : {spec['runtime']}
Archive       : {spec['name']}.zip
Contents      : {entries} files, {raw:,} bytes uncompressed (published size,
                sha256 and entry count are in the release manifest)
Built from    : {"PyTorch/ROCm" if engine == "rocm" else "PyTorch/CUDA"} wheels, unmodified
Contents      : third-party binaries and the RIFE 4.25 model weights only.
                No application code, no application binary and no application
                assets are in this archive.

Bundled components
------------------
{chr(10).join(table)}

Network weights
---------------
flownet_v4.25.pkl (24.6 MB) is the RIFE 4.25 IFNet network used by vsrife,
from the Practical-RIFE / vs-rife projects (MIT). It is a data file, not code,
and it carries no licence text of its own.

Vendor components
-----------------
{spec['vendor_notice']}

Full licence texts
------------------
Every component that ships a licence file has it under LICENSES/ in this
archive, in the same layout pip installs it. If a component lists "see
LICENSES/" above and ships no file, its wheel declared the licence only in its
package metadata and the canonical text is at the upstream URL named by that
project.

Status
------
{status}
"""
    return text.encode("utf-8")


def build_zip(zip_path: Path, site: Path, engine: str) -> tuple[int, int, bytes]:
    spec = ENGINES[engine]
    files, rows = licences(site)
    count = 0
    raw = 0
    with zipfile.ZipFile(zip_path, "w", zipfile.ZIP_DEFLATED, compresslevel=6,
                         allowZip64=True) as z:
        for src, arcname in files:
            z.write(src, arcname)
        for src in LEGAL.glob("*") if LEGAL.is_dir() else []:
            if src.is_file():
                z.write(src, f"LICENSES/{src.name}")
        seen: set[str] = set()
        for src in sorted(site.rglob("*")):
            if not src.is_file():
                continue
            rel = src.relative_to(SITE_OF(engine))
            if not keep(rel):
                continue
            if src.suffix == ".pkl" and src.stat().st_size == 0:
                continue  # zero-byte model placeholder: crashes auto_download
            name = f"compute-pack/{rel.as_posix()}"
            if name in seen:
                raise SystemExit(f"duplicate archive entry: {name}")
            seen.add(name)
            z.write(src, name)
            count += 1
            raw += src.stat().st_size
        # Written last so the file count it states is the real one; the archive
        # size and sha256 live in the manifest rather than here (a file cannot
        # contain its own compressed size).
        body = notice(engine, spec, rows, count, raw)
        z.writestr("THIRD-PARTY-NOTICES.txt", body)
    return count, raw, body


def SITE_OF(engine: str) -> Path:
    return BUILD / engine / "venv" / "Lib" / "site-packages"


def main() -> int:
    ap = argparse.ArgumentParser(description=__doc__)
    ap.add_argument("--engine", choices=[*ENGINES, "all"], default="rocm")
    args = ap.parse_args()
    engines = list(ENGINES) if args.engine == "all" else [args.engine]

    for engine in engines:
        spec = ENGINES[engine]
        site = SITE_OF(engine)
        required = BUILD / engine / "added.txt"
        if not site.is_dir():
            raise SystemExit(f"{engine}: missing site-packages {site} "
                             f"(run bench/setup-{engine}-pack.ps1)")
        if not required.is_file():
            raise SystemExit(f"{engine}: missing {required}")
        missing = [n for n in required.read_text(encoding="utf-8").split()
                   if not (site / n).is_file()]
        if missing:
            raise SystemExit(f"{engine}: pack would miss stdlib extras: "
                             + ", ".join(missing))
        if not (site / "vsrife" / "models" / "flownet_v4.25.pkl").is_file():
            raise SystemExit(f"{engine}: pack would ship without the 4.25 weights")

        OUT.mkdir(parents=True, exist_ok=True)
        name = str(spec["name"])
        for old in OUT.glob(f"{name}*"):
            old.unlink()
        zip_path = OUT / f"{name}.zip"
        print(f"{engine}: zipping {site} -> {zip_path.name}", flush=True)
        count, raw, body = build_zip(zip_path, site, engine)
        total = zip_path.stat().st_size
        print(f"{engine}: entries {count}, {raw} bytes raw, {total} bytes zipped",
              flush=True)

        if total > SAFE_ASSET:
            raise SystemExit(
                f"{engine}: {total} bytes exceeds GitHub's 2 GiB asset cap "
                f"(safe limit {SAFE_ASSET}). Shrink the wheel set instead of "
                f"splitting: the player downloads one file per vendor.")

        with zipfile.ZipFile(zip_path) as z:
            bad = z.testzip()
            if bad is not None:
                raise SystemExit(f"{engine}: corrupt entry {bad}")
            names = z.namelist()
            if "THIRD-PARTY-NOTICES.txt" not in names:
                raise SystemExit(f"{engine}: archive has no notices file")
            shipped = z.read("THIRD-PARTY-NOTICES.txt")
            if shipped != body:
                raise SystemExit(f"{engine}: notices file did not round-trip")
        if len(names) != len(set(names)):
            raise SystemExit(f"{engine}: archive has duplicate entries")
        if not any(n == "compute-pack/vsrife/models/flownet_v4.25.pkl"
                   for n in names):
            raise SystemExit(f"{engine}: archive is missing the 4.25 weights")
        for need in spec["require"]:
            if not any(n == need or n.startswith(need + "/") for n in names):
                raise SystemExit(f"{engine}: archive is missing {need}")
        if any(n.startswith("compute-pack/vapoursynth/") for n in names):
            raise SystemExit(f"{engine}: archive must not carry vapoursynth")
        if not any(n.startswith("LICENSES/") for n in names):
            raise SystemExit(f"{engine}: archive carries no licence texts")

        digest = hashlib.sha256()
        with zip_path.open("rb") as f:
            for chunk in iter(lambda: f.read(1 << 24), b""):
                digest.update(chunk)
        manifest = {
            "name": name,
            "asset": zip_path.name,
            "engine": "torch",
            "vendor": spec["vendor"],
            "runtime": spec["runtime"],
            "measured": spec["measured"],
            "unmeasured": spec["unmeasured"],
            "sys_path_entry": "compute-pack",
            "zip_bytes": total,
            "zip_sha256": digest.hexdigest(),
            "entries": count,
            "release": "https://github.com/Vyathaen/rife-torch-pack/releases/latest",
            "built": date.today().isoformat(),
        }
        (OUT / f"{name}.manifest.json").write_text(
            json.dumps(manifest, indent=2) + "\n", encoding="utf-8")
        print(f"{engine}: {zip_path.name} {total} bytes "
              f"sha256 {manifest['zip_sha256']}")

    return 0


if __name__ == "__main__":
    raise SystemExit(main())
