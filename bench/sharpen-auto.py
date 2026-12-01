"""Scores adaptive-sharpen strength against how far the picture was upscaled.

The player already decides per file whether it upscales (ArtCNN above a 1.3x
output-to-frame ratio); what it has never done is decide how hard to sharpen.
The candidate signal is that ratio: a 1080p film on a 4K panel arrives softer,
and a pass that is harmless at native size can ring on a lanczos upscale.

    python bench/sharpen-auto.py                    # the ratio sweep
    python bench/sharpen-auto.py --clip "D:/x.mkv" --seek 3000
    python bench/sharpen-auto.py --ratios 1,2

A real frame is cropped, then downscaled and upscaled back for a ratio above 1
(the upscaler the player uses is ewa_lanczos; ffmpeg's lanczos is the closest
stand-in here) and rendered through `adaptive-sharpen-sim.py`, the numpy port
checked against gpu-next at mean |sim - gpu| 0.109 codes.

Reading the numbers (8-bit code units):

  acut  edge-gradient energy gain over the unsharpened frame, in %: what the
        pass is for.
  halo  the worst overshoot/undershoot in the 6 px beside a strong edge, in
        codes. A halo is what makes sharpening look artificial.
  noise high-pass sigma in flat blocks, against the unsharpened frame: a pass
        that lives on amplification lifts this too.
"""

import importlib.util
import os
import re
import subprocess
import sys

import numpy as np

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
FFMPEG = os.path.join(ROOT, "SavitarPlayer", "dist", "ffmpeg", "ffmpeg.exe")
OUT = os.path.join(ROOT, "bench", "out")

DEFAULT_CLIP = "D:/Downloads/Avatar Fire and Ash 2025 2160p WEB-DL DDP5.1 Atmos SDR H265-AOC.mkv"
DEFAULT_SEEK = 3000.0

WIDTH, HEIGHT = 960, 540
PERCENTS = [0, 25, 50, 75, 100]
MAX_CURVE = 3.0


def load_sim():
    path = os.path.join(ROOT, "bench", "adaptive-sharpen-sim.py")
    spec = importlib.util.spec_from_file_location("adaptive_sharpen_sim", path)
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


def crop(clip, seek):
    """A 4K crop, read as 8-bit RGB, straight from the film."""
    raw = os.path.join(OUT, "sharpen-crop.rgb")
    result = subprocess.run(
        [FFMPEG, "-hide_banner", "-v", "error", "-ss", f"{seek:g}", "-i", clip,
         "-frames:v", "1", "-vf",
         f"crop={WIDTH * 2}:{HEIGHT * 2}:{WIDTH}:{HEIGHT},scale={WIDTH}x{HEIGHT}:flags=lanczos",
         "-pix_fmt", "rgb24", "-f", "rawvideo", "-y", raw], capture_output=True)
    if result.returncode != 0:
        raise RuntimeError(result.stderr.decode(errors="replace")[-300:])
    data = np.fromfile(raw, dtype=np.uint8)[:WIDTH * HEIGHT * 3]
    return data.reshape(HEIGHT, WIDTH, 3).astype(np.float64) / 255.0


def resample(image, ratio):
    """Downscale by `ratio`, then upscale back: a picture that had to be upscaled."""
    if ratio <= 1.001:
        return image.copy()
    raw = os.path.join(OUT, "sharpen-resample.rgb")
    data = (np.clip(image, 0, 1) * 255).astype(np.uint8).tobytes()
    small_w, small_h = int(WIDTH / ratio) & ~1, int(HEIGHT / ratio) & ~1
    result = subprocess.run(
        [FFMPEG, "-hide_banner", "-v", "error", "-f", "rawvideo",
         "-pix_fmt", "rgb24", "-s", f"{WIDTH}x{HEIGHT}", "-i", "-",
         "-vf", f"scale={small_w}:{small_h}:flags=lanczos,"
                f"scale={WIDTH}:{HEIGHT}:flags=lanczos",
         "-frames:v", "1", "-pix_fmt", "rgb24", "-f", "rawvideo", "-y", raw],
        input=data, capture_output=True)
    if result.returncode != 0:
        raise RuntimeError(result.stderr.decode(errors="replace")[-300:])
    out = np.fromfile(raw, dtype=np.uint8)[:WIDTH * HEIGHT * 3]
    return out.reshape(HEIGHT, WIDTH, 3).astype(np.float64) / 255.0


def compress(image, crf):
    """Round-trip the crop through the encoder at `crf`.

    A per-title signal the player can afford is the source's own compression
    headroom, so the sweep has to know what sharpening does to a thin encode as
    well as a clean one.
    """
    if crf is None:
        return image.copy()
    clip_path = os.path.join(OUT, "sharpen-compress.mkv")
    raw = os.path.join(OUT, "sharpen-compress.rgb")
    data = (np.clip(image, 0, 1) * 255).astype(np.uint8).tobytes()
    # Two steps, encode then decode: a single command that also scale-converts
    # the decoded frame wrote a truncated buffer (9 410 bytes for 540 rows).
    encode = subprocess.run(
        [FFMPEG, "-hide_banner", "-v", "error", "-f", "rawvideo",
         "-pix_fmt", "rgb24", "-s", f"{WIDTH}x{HEIGHT}", "-i", "-",
         "-c:v", "libx265", "-preset", "medium", "-crf", f"{crf:g}",
         "-pix_fmt", "yuv420p", "-frames:v", "1", "-y", clip_path],
        input=data, capture_output=True)
    if encode.returncode != 0:
        raise RuntimeError(encode.stderr.decode(errors="replace")[-300:])
    decode = subprocess.run(
        [FFMPEG, "-hide_banner", "-v", "error", "-i", clip_path,
         "-frames:v", "1", "-pix_fmt", "rgb24", "-f", "rawvideo", "-y", raw],
        capture_output=True)
    if decode.returncode != 0:
        raise RuntimeError(decode.stderr.decode(errors="replace")[-300:])
    out = np.fromfile(raw, dtype=np.uint8)[:WIDTH * HEIGHT * 3]
    if out.size < WIDTH * HEIGHT * 3:
        raise RuntimeError(f"compressed frame is short: {out.size}")
    return out.reshape(HEIGHT, WIDTH, 3).astype(np.float64) / 255.0


def luma(rgb):
    return rgb @ np.array([0.2126, 0.7152, 0.0722])


def edges_of(plane):
    """Strong horizontal-gradient columns, as a boolean edge mask."""
    gradient = np.zeros_like(plane)
    gradient[:, 1:-1] = np.abs(plane[:, 2:] - plane[:, :-2]) * 0.5
    threshold = np.percentile(gradient, 99.0)
    return gradient >= max(threshold, 1.0 / 255.0)


def acutance(plane, mask):
    gradient = np.zeros_like(plane)
    gradient[:, 1:-1] = np.abs(plane[:, 2:] - plane[:, :-2])
    return float(gradient[mask].mean()) if mask.any() else float("nan")


def local_range(plane, radius=9):
    """Lowest and highest value in a (2r+1) window, by horizontal passes."""
    low = plane.copy()
    high = plane.copy()
    for dx in range(-radius, radius + 1):
        shifted = np.roll(plane, dx, axis=1)
        low = np.minimum(low, shifted)
        high = np.maximum(high, shifted)
    return low, high


def halo(sharp, base, mask):
    """Overshoot past the picture's own local range, in 8-bit codes.

    A sharpened edge legitimately steepens, so |sharpened - source| beside an
    edge is not a halo. A halo is a value that leaves the range the source had
    in that neighbourhood, which is what reads as a bright or dark outline.
    """
    low, high = local_range(base)
    over = np.maximum(sharp - high, 0.0) + np.maximum(low - sharp, 0.0)
    near = np.zeros_like(mask)
    for dx in range(-6, 7):
        near |= np.roll(mask, dx, axis=1)
    ring = near & ~mask
    if not ring.any():
        return float("nan")
    return float(np.percentile(over[ring], 99.0) * 255)


def blocking(plane):
    """Energy sitting on the 8-px coding grid, against the rows either side.

    A compressed source carries its quantisation on an 8-px lattice; a pass that
    amplifies that lattice is sharpening the codec's artefacts rather than the
    picture.
    """
    gx = np.abs(np.diff(plane, axis=1))
    gy = np.abs(np.diff(plane, axis=0))
    vertical = gx.mean(axis=0)
    horizontal = gy.mean(axis=1)
    cols = np.arange(vertical.size)
    rows = np.arange(horizontal.size)
    on = vertical[(cols % 8) == 7].mean() + horizontal[(rows % 8) == 7].mean()
    off = vertical[(cols % 8) != 7].mean() + horizontal[(rows % 8) != 7].mean()
    return float(on / off) if off else float("nan")


def noise(plane, base):
    """High-pass sigma over the flattest quarter of 32 px blocks, as a ratio."""
    block = 32
    rows, columns = plane.shape[0] // block, plane.shape[1] // block
    sigma = plane[:rows * block, :columns * block].reshape(
        rows, block, columns, block).std(axis=(1, 3)).ravel()
    flat = sigma <= np.percentile(sigma, 25)
    shaped = lambda p: p[:rows * block, :columns * block].reshape(
        rows, block, columns, block)
    src, out = shaped(base), shaped(plane)
    src_sigma = np.array([src[r, c].std() for r, c in
                          (divmod(int(i), columns) for i in np.flatnonzero(flat))])
    out_sigma = np.array([out[r, c].std() for r, c in
                          (divmod(int(i), columns) for i in np.flatnonzero(flat))])
    return float(out_sigma.mean() / src_sigma.mean()) if src_sigma.mean() else float("nan")


def main():
    os.makedirs(OUT, exist_ok=True)
    clip = sys.argv[sys.argv.index("--clip") + 1] if "--clip" in sys.argv else DEFAULT_CLIP
    seek = float(sys.argv[sys.argv.index("--seek") + 1]) if "--seek" in sys.argv else DEFAULT_SEEK
    ratios = [1.0, 1.5, 2.0]
    if "--ratios" in sys.argv:
        ratios = [float(value) for value in sys.argv[sys.argv.index("--ratios") + 1].split(",")]

    crf = float(sys.argv[sys.argv.index("--crf") + 1]) if "--crf" in sys.argv else None

    sim = load_sim()
    base = compress(crop(clip, seek), crf)
    print(f"frame: {os.path.basename(clip)[:40]} @ {seek:g}s, "
          f"{WIDTH}x{HEIGHT} crop"
          + (f", re-encoded at crf {crf:g}" if crf is not None else ", clean")
          + f", adaptive-sharpen sim (curve 0-{MAX_CURVE:g})")

    for ratio in ratios:
        image = resample(base, ratio)
        reference = luma(image)
        mask = edges_of(reference)
        print(f"\n  upscale ratio {ratio:g}x  ({int(WIDTH / ratio)}x{int(HEIGHT / ratio)} "
              f"to {WIDTH}x{HEIGHT})")
        print("  {:>7s}{:>9s}{:>8s}{:>8s}{:>8s}".format(
            "slider", "gain %", "halo", "noise", "block"))
        flat_ok = []
        for percent in PERCENTS:
            curve = percent / 100.0 * MAX_CURVE
            sharpened, _ = sim.apply_sharpen(image, curve)
            sharp_luma = luma(sharpened)
            gain = (acutance(sharp_luma, mask) / acutance(reference, mask) - 1.0) * 100.0
            base_blocking = blocking(reference)
            row = {
                "percent": percent,
                "gain": gain,
                "halo": halo(sharp_luma, reference, mask),
                "noise": noise(sharp_luma, reference),
                "block": blocking(sharp_luma) / base_blocking if base_blocking else float("nan"),
            }
            print("  {:7d}{:9.1f}{:8.2f}{:8.3f}{:8.3f}".format(
                percent, row["gain"], row["halo"], row["noise"], row["block"]))
            if percent and row["halo"] <= 2.0:
                flat_ok.append(row)
        if flat_ok:
            best = max(flat_ok, key=lambda row: row["gain"])
            print(f"  strongest under a 2-code halo: slider {best['percent']} "
                  f"({best['gain']:+.1f} % acutance, {best['halo']:.2f} code halo)")
        else:
            print("  every non-zero slider exceeds a 2-code halo")


if __name__ == "__main__":
    main()
