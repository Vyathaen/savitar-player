"""Scores deband settings against a source whose depth is known.

0.19 picked `iterations 4 / range 16 / threshold 48 / grain 0` on 8-bit
material, where a ramp quantises into ~26 visible bands. A 10-bit source
quantises the same ramp into ~105 steps, so the pass has far less to remove and
the same settings can only cost texture — that is the per-title question a
title's own pixel format could answer.

    python bench/deband-tiers.py              # both depths, the tier sweep
    python bench/deband-tiers.py --depth 10   # one depth
    python bench/deband-tiers.py --real "D:/clip.mp4" --seek 25

The frame is rendered through libplacebo — the same deband the player's
renderer runs — with `dithering=none` and a float RGB output. Both matter: the
filter's own blue-noise dither first measured as 3 codes of per-pixel noise and
made every texture number meaningless, and an 8-bit output round trip would hide
the difference between an 8-bit and a 10-bit source.

Numbers are in 8-bit code units (/219 of the signal range):

  step     max jump of the 3-px-smoothed row profile across the ramp: the
           visible band contour. Lower is the whole point of the pass.
  tone     mean local tone shift against the float truth (41-px box).
  flat     high-pass sigma in a flat patch: noise the pass added.
  tex      high-pass ratio in a texture patch against the same patch in the
           source; below 1 is texture the pass removed.
  corr     blur-3 correlation of that patch with the source (smearing).
  edge     mean |step| across a 20-code edge: softer edges are a cost.
"""

import os
import re
import subprocess
import sys

import numpy as np

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
FFMPEG = os.path.join(ROOT, "SavitarPlayer", "dist", "ffmpeg", "ffmpeg.exe")
OUT = os.path.join(ROOT, "bench", "out")

W, H = 1280, 720
RAMP = (0, 640)
FLAT = (660, 40, 320, 240)
TEXTURE = (660, 300, 320, 380)
EDGES = (1000, 40, 270, 640)

# The ramp spans ~26 8-bit codes, which is 0.19's chart. At 10 bits the same
# ramp has ~105 steps, so a 10-bit source has no visible band to remove.
RAMP_LOW, RAMP_HIGH = 0.32, 0.44
CODE_SCALE = 219.0          # 8-bit code units across the signal range


def truth_image():
    """Float luma in 0..1 of the signal range, before quantisation."""
    image = np.zeros((H, W), dtype=np.float64)
    image[:, RAMP[0]:RAMP[1]] = np.tile(
        np.linspace(RAMP_LOW, RAMP_HIGH, RAMP[1] - RAMP[0]), (H, 1))

    fx, fy, fw, fh = FLAT
    image[fy:fy + fh, fx:fx + fw] = 0.35

    tx, ty, tw, th = TEXTURE
    yy, xx = np.mgrid[0:th, 0:tw]
    rng = np.random.default_rng(7)
    noise = rng.normal(0.0, 0.03, (th, tw))
    kernel = np.ones(5) / 5.0
    noise = np.apply_along_axis(lambda row: np.convolve(row, kernel, mode="same"), 1, noise)
    noise = np.apply_along_axis(lambda col: np.convolve(col, kernel, mode="same"), 0, noise)
    image[ty:ty + th, tx:tx + tw] = (
        0.5 + 0.02 * np.sin(2 * np.pi * xx / 7.0) + 0.02 * np.sin(2 * np.pi * yy / 11.0) + noise)

    ex, ey, ew, eh = EDGES
    stripe = np.where((np.arange(ew) // 30) % 2 == 0, 0.40, 0.40 + 20.0 / CODE_SCALE)
    image[ey:ey + eh, ex:ex + ew] = np.tile(stripe, (eh, 1))
    return np.clip(image, 0.0, 1.0)


def quantise(image, depth):
    """Float signal (0..1) -> limited-range code values at `depth`."""
    low, top = (16, 235) if depth == 8 else (64, 940)
    codes = np.round(image * (top - low) + low)
    return np.clip(codes, low, top).astype(np.uint16)


def source_units(image, depth):
    """What the quantiser actually kept, in 8-bit code units."""
    low = 16 if depth == 8 else 64
    span = 219.0 if depth == 8 else 876.0
    return (quantise(image, depth).astype(np.float64) - low) * CODE_SCALE / span


def write_raw(codes, depth, path):
    """YUV 4:2:0, neutral chroma, at `depth`."""
    height, width = codes.shape
    mid = ((1 << depth) - 1) // 2
    chroma = np.full((height // 2, width // 2), mid, dtype=np.uint16)
    if depth == 8:
        payload = (codes.astype(np.uint8).tobytes()
                   + chroma.astype(np.uint8).tobytes()
                   + chroma.astype(np.uint8).tobytes())
    else:
        payload = (codes.astype("<u2").tobytes()
                   + chroma.astype("<u2").tobytes()
                   + chroma.astype("<u2").tobytes())
    with open(path, "wb") as handle:
        handle.write(payload)


def render(source_path, depth, options, out_path, width=W, height=H):
    """Run one frame through libplacebo's deband; return luma in 8-bit units."""
    pixel_format = "yuv420p" if depth == 8 else "yuv420p10le"
    # `deband=0` for the reference row keeps the same colour pipeline, so the
    # only difference between rows is the filter itself. Dithering off: it would
    # otherwise add ~3 codes of per-pixel noise to every measurement.
    pass_options = (options or "deband=0") + ":dithering=none:format=gbrpf32le"
    result = subprocess.run(
        [FFMPEG, "-hide_banner", "-v", "error", "-f", "rawvideo",
         "-pix_fmt", pixel_format, "-s", f"{width}x{height}", "-i", source_path,
         "-vf", "libplacebo=" + pass_options, "-frames:v", "1",
         "-f", "rawvideo", "-pix_fmt", "gbrpf32le", "-y", out_path],
        capture_output=True)
    if result.returncode != 0:
        raise RuntimeError(result.stderr.decode(errors="replace")[-400:])
    data = np.fromfile(out_path, dtype="<f4")
    if data.size < 3 * width * height:
        raise RuntimeError(f"short read: {data.size} of {3 * width * height}")
    green, blue, red = data[:3 * width * height].reshape(3, height, width)
    luma = 0.2126 * red + 0.7152 * green + 0.0722 * blue
    return luma.astype(np.float64) * CODE_SCALE


def box_mean(image, size):
    """Mean over a size x size window, via an integral image."""
    pad = size // 2
    padded = np.pad(image, pad, mode="edge")
    integral = np.pad(padded.cumsum(0).cumsum(1), ((1, 0), (1, 0)))
    total = (integral[size:, size:] - integral[:-size, size:]
             - integral[size:, :-size] + integral[:-size, :-size])
    return total / (size * size)


def high_pass(image, size=3):
    return image - box_mean(image, size)


def correlation(a, b):
    a = a - a.mean()
    b = b - b.mean()
    denominator = np.sqrt((a * a).sum() * (b * b).sum())
    return float((a * b).sum() / denominator) if denominator else float("nan")


def metrics(out, src, truth):
    profile = box_mean(out[:, RAMP[0]:RAMP[1]], 3).mean(axis=0)
    step = float(np.abs(np.diff(profile)).max())
    tone = float(np.abs(box_mean(out, 41) - box_mean(truth, 41)).mean())

    # Patches are read from their interiors: a debander's reach is the range
    # option, so the pixels beside a patch border are not the patch.
    fx, fy, fw, fh = FLAT
    fx, fy, fw, fh = fx + 24, fy + 24, fw - 48, fh - 48
    flat = float(high_pass(out[fy:fy + fh, fx:fx + fw]).std())

    tx, ty, tw, th = TEXTURE
    tx, ty, tw, th = tx + 24, ty + 24, tw - 48, th - 48
    out_tex = high_pass(out[ty:ty + th, tx:tx + tw])
    src_tex = high_pass(src[ty:ty + th, tx:tx + tw])
    tex = float(out_tex.std() / src_tex.std()) if src_tex.std() else float("nan")
    corr = correlation(box_mean(out[ty:ty + th, tx:tx + tw], 3),
                       box_mean(src[ty:ty + th, tx:tx + tw], 3))

    ex, ey, ew, eh = EDGES
    column = out[ey:ey + eh, ex:ex + ew].mean(axis=0)
    edge = float(np.abs(np.diff(column)).mean())

    return {"step": step, "tone": tone, "flat": flat,
            "tex": tex, "corr": corr, "edge": edge}


# The shipped tier, then candidates that only ever *lighten* it: 0.19 measured
# range 24+ and threshold 56+ smearing texture and range 32 breaking the
# reconstruction, so nothing here goes above the shipped range or threshold.
SHIPPED = "deband=1:deband_iterations=4:deband_radius=16:deband_threshold=48:deband_grain=0"
TIERS = [
    ("off", None),
    ("shipped i4 t48 r16", SHIPPED),
    ("light i2 t48 r16", "deband=1:deband_iterations=2:deband_radius=16:"
                         "deband_threshold=48:deband_grain=0"),
    ("light i1 t48 r16", "deband=1:deband_iterations=1:deband_radius=16:"
                         "deband_threshold=48:deband_grain=0"),
    ("light i2 t40 r12", "deband=1:deband_iterations=2:deband_radius=12:"
                         "deband_threshold=40:deband_grain=0"),
    ("wide i4 t48 r24", "deband=1:deband_iterations=4:deband_radius=24:"
                        "deband_threshold=48:deband_grain=0"),
    ("candidate 10-bit i1 t40 r12", "deband=1:deband_iterations=1:deband_radius=12:"
                                    "deband_threshold=40:deband_grain=0"),
    ("mid i2 t44 r14", "deband=1:deband_iterations=2:deband_radius=14:"
                       "deband_threshold=44:deband_grain=0"),
    ("i1 t40 r12", "deband=1:deband_iterations=1:deband_radius=12:"
                   "deband_threshold=40:deband_grain=0"),
    ("i4 t40 r12", "deband=1:deband_iterations=4:deband_radius=12:"
                   "deband_threshold=40:deband_grain=0"),
]

DEPTHS = [8, 10]


def synth(depths):
    truth = truth_image()
    truth8 = truth * CODE_SCALE
    for depth in depths:
        source_path = os.path.join(OUT, f"deband-src-{depth}.yuv")
        write_raw(quantise(truth, depth), depth, source_path)
        src8 = source_units(truth, depth)
        print(f"\n  synthetic {depth}-bit ramp over {RAMP[1] - RAMP[0]} px")
        print("  {:22s}{:>7s}{:>7s}{:>7s}{:>7s}{:>8s}{:>7s}".format(
            "tier", "step", "tone", "flat", "tex", "corr", "edge"))
        for name, options in TIERS:
            out = render(source_path, depth, options,
                         os.path.join(OUT, f"deband-out-{depth}.raw"))
            row = metrics(out, src8, truth8)
            print("  {:22s}{:7.3f}{:7.3f}{:7.3f}{:7.2f}{:8.4f}{:7.2f}".format(
                name, row["step"], row["tone"], row["flat"],
                row["tex"], row["corr"], row["edge"]))


def clip_size(clip):
    info = subprocess.run([FFMPEG, "-hide_banner", "-i", clip],
                          capture_output=True, text=True).stderr
    match = re.search(r", (\d{2,5})x(\d{2,5})[\s,\[]", info)
    return (int(match.group(1)), int(match.group(2))) if match else (0, 0)


def band_ratio(out, src):
    """Step size across the quietest blocks, against the source's own.

    0.19 scored banding on real frames as a contour RMS over flat blocks; this
    is the same idea in one number: in the flattest quarter of 64x64 blocks,
    take the largest jump of the 3-px-smoothed row profile and average it. A
    pass that removes the quantiser's contour lowers this ratio; one that only
    softens the picture leaves it at 1.
    """
    block = 64
    rows, columns = out.shape[0] // block, out.shape[1] // block
    if rows < 4 or columns < 4:
        return float("nan")
    shaped = lambda plane: plane[:rows * block, :columns * block].reshape(
        rows, block, columns, block)
    out_blocks, src_blocks = shaped(out), shaped(src)
    sigma = src_blocks.std(axis=(1, 3)).ravel()
    flat = sigma <= np.percentile(sigma, 25)

    def contours(blocks):
        # Mean, not max, and smoothed over 9 px: a debander re-dithers what it
        # reconstructs, and a maximum over an 8-bit profile is then measuring
        # ±1 code of noise instead of the contour the pass was meant to remove.
        values = []
        for index in np.flatnonzero(flat.ravel()):
            r, c = divmod(int(index), columns)
            profile = box_mean(blocks[r, c], 9).mean(axis=0)
            values.append(float(np.abs(np.diff(profile)).mean()))
        return float(np.mean(values)) if values else float("nan")

    source = contours(src_blocks)
    return contours(out_blocks) / source if source else float("nan")


def real(clip, seek, depths=None):
    """One real frame per depth, scored against the source itself."""
    width, height = clip_size(clip)
    if not width:
        print("  could not read the clip's frame size")
        return
    for depth in (DEPTHS if depths is None else depths):
        pixel_format = "yuv420p10le" if depth == 10 else "yuv420p"
        grab = os.path.join(OUT, f"deband-real-{depth}.yuv")
        result = subprocess.run(
            [FFMPEG, "-hide_banner", "-v", "error", "-ss", f"{seek:g}", "-i", clip,
             "-frames:v", "1", "-pix_fmt", pixel_format, "-f", "rawvideo",
             "-y", grab], capture_output=True)
        if result.returncode != 0:
            print(f"  {depth}-bit grab failed: " +
                  result.stderr.decode(errors="replace")[-200:])
            continue
        data = np.fromfile(grab, dtype="<u2" if depth == 10 else np.uint8)
        if data.size < width * height * 3 // 2:
            print(f"  {depth}-bit grab is short, skipped")
            continue
        plane = data[:width * height].reshape(height, width).astype(np.float64)
        low = 16 if depth == 8 else 64
        span = 219.0 if depth == 8 else 876.0
        src8 = (plane - low) * CODE_SCALE / span
        print(f"\n  real frame {os.path.basename(clip)[:40]} @ {seek:g}s, "
              f"{width}x{height} {depth}-bit")
        print("  {:29s}{:>7s}{:>7s}{:>8s}{:>7s}".format(
            "tier", "noise", "hp", "corr", "band"))
        for name, options in TIERS:
            out = render(grab, depth, options,
                         os.path.join(OUT, f"deband-real-out-{depth}.raw"),
                         width, height)
            # "noise" is the median block sigma of the darkest quiet blocks, the
            # 0.19 reading for grain a pass adds; "hp" is the whole-frame
            # high-pass energy against the source (below 1 = texture removed).
            block = 32
            rows, columns = height // block, width // block
            grid = out[:rows * block, :columns * block].reshape(rows, block, columns, block)
            sigmas = grid.std(axis=(1, 3)).ravel()
            luma = grid.mean(axis=(1, 3)).ravel()
            dark = sigmas[luma <= np.percentile(luma, 10)]
            print("  {:29s}{:7.3f}{:7.3f}{:8.4f}{:7.3f}".format(
                name,
                float(np.median(dark)) if dark.size else float("nan"),
                float(high_pass(out).std() / high_pass(src8).std()),
                correlation(box_mean(out, 3), box_mean(src8, 3)),
                band_ratio(out, src8)))


def banded(clip, seek, depth, step):
    """A real frame re-quantised into known bands, with the original as truth.

    A real frame has no ground truth for "how much banding was there", so the
    contour ratio of a debanded frame cannot be read on its own: the filter's
    reconstruction adds high-frequency energy at the same time. Posterising a
    real frame to `step` codes creates bands whose truth is the original frame,
    which gives both numbers the decision needs: how much of the synthetic
    contour a tier removes, and how far it drifted from the picture.
    """
    width, height = clip_size(clip)
    if not width:
        print("  could not read the clip's frame size")
        return
    pixel_format = "yuv420p" if depth == 8 else "yuv420p10le"
    grab = os.path.join(OUT, f"deband-banded-{depth}.yuv")
    result = subprocess.run(
        [FFMPEG, "-hide_banner", "-v", "error", "-ss", f"{seek:g}", "-i", clip,
         "-frames:v", "1", "-pix_fmt", pixel_format, "-f", "rawvideo",
         "-y", grab], capture_output=True)
    if result.returncode != 0:
        print(f"  grab failed: {result.stderr.decode(errors='replace')[-200:]}")
        return
    data = np.fromfile(grab, dtype="<u2" if depth == 10 else np.uint8)
    plane = data[:width * height].reshape(height, width).astype(np.float64)
    low = 16 if depth == 8 else 64
    span = 219.0 if depth == 8 else 876.0
    truth = (plane - low) * CODE_SCALE / span

    banded_codes = np.clip(np.round(truth / step) * step, 0, CODE_SCALE)
    post = os.path.join(OUT, "deband-banded-src.yuv")
    write_raw(np.round(banded_codes * 876.0 / CODE_SCALE + 64).astype(np.uint16), 10, post)

    print(f"\n  real frame {os.path.basename(clip)[:34]} @ {seek:g}s, "
          f"{width}x{height}, {depth}-bit quantised to {step:g}-code bands")
    print("  {:29s}{:>7s}{:>7s}".format("tier", "band", "drift"))
    for name, options in TIERS:
        out = render(post, 10, options,
                     os.path.join(OUT, "deband-banded-out.raw"), width, height)
        print("  {:29s}{:7.3f}{:7.3f}".format(
            name, band_ratio(out, banded_codes), float(np.abs(out - truth).mean())))


def main():
    os.makedirs(OUT, exist_ok=True)
    depths = DEPTHS
    if "--depth" in sys.argv:
        depths = [int(sys.argv[sys.argv.index("--depth") + 1])]
    if "--banded" in sys.argv:
        seek = float(sys.argv[sys.argv.index("--seek") + 1]) if "--seek" in sys.argv else 25.0
        step = float(sys.argv[sys.argv.index("--step") + 1]) if "--step" in sys.argv else 4.0
        banded(sys.argv[sys.argv.index("--banded") + 1], seek, depths[0], step)
    elif "--real" in sys.argv:
        seek = float(sys.argv[sys.argv.index("--seek") + 1]) if "--seek" in sys.argv else 25.0
        real(sys.argv[sys.argv.index("--real") + 1], seek, depths)
    else:
        synth(depths)


if __name__ == "__main__":
    main()
