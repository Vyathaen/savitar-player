"""Packs the raster images the interface actually draws, with a manifest.

The player is vector XAML almost everywhere: the two files here are the whole
bitmap surface, so a theme replaces colours and keeps these. The icon's frames
are unpacked too, because each one is drawn at a different pixel size by
Explorer, the taskbar and the window chrome.

Run from the repository root:

    python bench/asset-pack.py

Writes SavitarPlayer_Assets_Current.zip beside the player project, and prints
the manifest it put inside.
"""

from __future__ import annotations

import csv
import io
import struct
import zipfile
from pathlib import Path

from PIL import Image

ROOT = Path(__file__).resolve().parent.parent
ASSETS = ROOT / "SavitarPlayer" / "Assets"
OUT = ROOT / "SavitarPlayer_Assets_Current.zip"


def ico_frames(path: Path) -> list[tuple[int, int, int, int, int]]:
    """(width, height, bits, byte offset) for every entry in an .ico."""
    data = path.read_bytes()
    _reserved, _type, count = struct.unpack("<HHH", data[:6])
    frames = []
    for index in range(count):
        offset = 6 + index * 16
        width, height, _colours, _reserved, _planes, bits, size, start = struct.unpack(
            "<BBBBHHII", data[offset : offset + 16]
        )
        frames.append((width or 256, height or 256, bits, start, size))
    return frames


def main() -> None:
    png = ASSETS / "SavitarPlayer.png"
    ico = ASSETS / "SavitarPlayer.ico"

    logo = Image.open(png)
    logo_size = logo.size
    bbox = logo.convert("RGBA").getchannel("A").getbbox()
    content = (bbox[2] - bbox[0], bbox[3] - bbox[1]) if bbox else (0, 0)

    rows: list[list[str]] = []

    def add(file: str, slot: str, kind: str, pixels: str, drawn: str, notes: str) -> None:
        rows.append([file, slot, kind, pixels, drawn, notes])

    add(
        "Images/SavitarPlayer.png",
        "logo",
        "mark",
        f"{logo_size[0]}x{logo_size[1]}",
        "22x22 (title bar and idle screen)",
        f"square PNG with alpha; the artwork occupies {content[0]}x{content[1]} inside the canvas",
    )
    add(
        "Images/SavitarPlayer.ico",
        "app icon",
        "icon bundle",
        "contains 16-256",
        "Explorer, taskbar, window chrome",
        "multi-resolution .ico; one PNG frame per size is included beside it",
    )

    frames = ico_frames(ico)
    icons: list[tuple[str, bytes]] = []
    for width, height, bits, start, size in frames:
        raw = ico.read_bytes()[start : start + size]
        image = Image.open(io.BytesIO(raw))
        buffer = io.BytesIO()
        image.save(buffer, format="PNG")
        name = f"Images/icon-{width}.png"
        icons.append((name, buffer.getvalue()))
        add(
            name,
            f"app icon {width}",
            "icon frame",
            f"{width}x{height}",
            f"{width}x{height}",
            f"{bits}-bit frame unpacked from SavitarPlayer.ico; redraw at this exact size",
        )

    manifest_md = [
        "# Savitar Player - current UI images",
        "",
        "This pack holds every raster image the interface draws, at the pixel size",
        "it is drawn. Everything else in the window is vector XAML: cards, switches,",
        "sliders, tabs and the playback bar are drawn from the theme's colours, so a",
        "new theme is a colour file, not a set of images.",
        "",
        "Keep each image at the size in the **Pixels** column. The **Drawn at**",
        "column is where the player scales it; an asset that is not square, or is",
        "smaller than its drawn size, is what makes a theme look wrong.",
        "",
        "| File | Slot | Kind | Pixels | Drawn at | Notes |",
        "| --- | --- | --- | --- | --- | --- |",
    ]
    for file, slot, kind, pixels, drawn, notes in rows:
        manifest_md.append(f"| `{file}` | {slot} | {kind} | {pixels} | {drawn} | {notes} |")
    manifest_md += [
        "",
        "## Replacing them",
        "",
        "The logo is a XAML resource (`Assets/SavitarPlayer.png`), the icon is the",
        "application icon (`Assets/SavitarPlayer.ico`, 9 frames: 16, 20, 24, 32, 40,",
        "48, 64, 128, 256). Replace the files at those paths, rebuild, and the whole",
        "player follows - there is no theme-specific copy of either.",
        "",
    ]
    manifest_text = "\n".join(manifest_md)

    manifest_csv = io.StringIO()
    writer = csv.writer(manifest_csv, lineterminator="\n")
    writer.writerow(["file", "slot", "kind", "width", "height", "drawn_at", "notes"])
    for file, slot, kind, pixels, drawn, notes in rows:
        width, height = ("16-256", "16-256") if kind == "icon bundle" else pixels.split("x")
        writer.writerow([file, slot, kind, width, height, drawn, notes])

    with zipfile.ZipFile(OUT, "w", zipfile.ZIP_DEFLATED) as bundle:
        bundle.write(png, "Images/SavitarPlayer.png")
        bundle.write(ico, "Images/SavitarPlayer.ico")
        for name, data in icons:
            bundle.writestr(name, data)
        bundle.writestr("manifest.md", manifest_text)
        bundle.writestr("manifest.csv", manifest_csv.getvalue())

    print(manifest_text)
    print(f"wrote {OUT.relative_to(ROOT)} ({OUT.stat().st_size:,} bytes, {len(rows)} images)")


if __name__ == "__main__":
    main()
