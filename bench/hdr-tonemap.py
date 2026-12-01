"""Scores mpv's SDR tone-mapping settings on a known PQ chart.

Every "HDR looks wrong" report so far was judged by eye, which cannot separate
"this curve is gentler" from "this curve tints the shadows green". This renders
a synthetic BT.2020/PQ chart (neutral stair from 0.05 to 4000 nits plus
saturated primaries at 10/100/1000 nits) through the bundled mpv with one
candidate setting at a time, reads the patches back, and prints the numbers that
matter: shadow tint, green excess, black level, mid-tone response and channel
clipping.

    python bench/hdr-tonemap.py                    # all candidates on the chart
    python bench/hdr-tonemap.py --clip <video>     # real frames: shadow tint only
    python bench/hdr-tonemap.py --only bt.2390     # candidates whose name matches

The chart is built with the bundled ffmpeg, rendered by the bundled mpv with
`--vo=gpu-next`, and captured through mpv's `screenshot-to-file` IPC command, so
the pixels come from the same pipeline the player uses. Screenshots are kept in
`bench/out/hdr-<candidate>.png` for looking at afterwards.

Reading the numbers:
  tint%      neutral patch channel spread (max-min)/mean. A neutral grey must be
             neutral; this is where a green or magenta cast shows up.
  green      G - (R+B)/2 on the neutral patches, in 8-bit codes (positive = green).
  black      output code for the 0.5-nit patch (0 = no lift, 255 = grey).
  mid 18     output code for an 18-nit (18 %) grey against 100-nit white.
  clipped    saturated patches with any channel at 0 or 255: the cost of
             `gamut-mapping-mode=clip` is exactly this.
"""

import ctypes
import json
import os
import re
import subprocess
import sys
import tempfile
import time

import numpy as np
from PIL import Image

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
FFMPEG = os.path.join(ROOT, "SavitarPlayer", "dist", "ffmpeg", "ffmpeg.exe")
MPV = os.path.join(ROOT, "SavitarPlayer", "dist", "mpv", "mpv.com")
OUT = os.path.join(ROOT, "bench", "out")

CHART_W, CHART_H = 1280, 720
PATCH_W, PATCH_H = 160, 180

# (column, row) -> (label, nits, linear RGB). Neutrals fill the top row; the
# primaries are repeated at three luminance levels.
#
# The stair is scaled to the class of title under examination: a master that
# peaks at 400 nits cannot carry a 4000-nit patch, so the top two steps are the
# class's own peak and six tenths of it. Comparing candidates inside one class
# is what a per-title choice is about; comparing the classes against each other
# is not, because they are different pictures.
def neutral_steps(peak=4000.0):
    values = [0.05, 0.5, 2.0, 10.0, 18.0, 100.0, float(peak) * 0.62, float(peak)]
    return [(f"{value:g} nit", value) for value in values]


NEUTRALS = neutral_steps()
PRIMARIES = [("R", (1, 0, 0)), ("G", (0, 1, 0)), ("B", (0, 0, 1)),
             ("C", (0, 1, 1)), ("M", (1, 0, 1)), ("Y", (1, 1, 0))]
LEVELS = [1000.0, 100.0, 10.0]

# The SDR dynamic transform base: ST 2094-40 with per-scene metadata, no peak
# detection against the container (measured lifting shadows 36 %), perceptual
# gamut mapping (measured: "clip" pinned a channel at 255 on 2 % of bright
# pixels), and the ITU reference EOTF + BT.709 destination. The target peak, the
# contrast floor and the reference white are appended per run from the resolved
# panel capability (see --peak / --target-contrast / --hdr-reference-white), not
# chosen here: mpv's own "auto" guesses a ~200-nit peak on an SDR desktop and a
# 1000:1 black floor everywhere, both of which measured wrong (the fixed 300 was
# 50 % hot; auto's floor crushed shadow detail).
SDR_TARGET = ["--tone-mapping=st2094-40", "--tone-mapping-param=default",
              "--hdr-compute-peak=no", "--gamut-mapping-mode=perceptual",
              "--target-trc=gamma2.2", "--target-prim=bt.709",
              "--target-gamut=auto", "--icc-profile-auto=no", "--icc-profile="]

SDR_TARGET_DEFAULTS = {"peak": 600, "contrast": "auto", "white": 80}


def sdr_target_args(peak, contrast, white):
    # mpv parses these as integers: "--target-peak=400.0" is a fatal option
    # error, not a 400-nit peak (every capture used to abort with an empty log).
    peak = f"{float(peak):g}" if float(peak) != int(float(peak)) else str(int(float(peak)))
    white = f"{float(white):g}" if float(white) != int(float(white)) else str(int(float(white)))
    return [f"--target-peak={peak}", f"--target-contrast={contrast}",
            f"--hdr-reference-white={white}"]

CANDIDATES = [
    ("dynamic_now", ["--tone-mapping=bt.2446a", "--tone-mapping-param=default",
                     "--hdr-compute-peak=yes", "--gamut-mapping-mode=clip"]),
    ("bt2446a_peakoff_clip", ["--tone-mapping=bt.2446a", "--hdr-compute-peak=no",
                              "--gamut-mapping-mode=clip"]),
    ("bt2446a_peakon_perceptual", ["--tone-mapping=bt.2446a", "--hdr-compute-peak=yes",
                                   "--gamut-mapping-mode=perceptual"]),
    ("bt2390_peakoff_clip", ["--tone-mapping=bt.2390", "--hdr-compute-peak=no",
                             "--gamut-mapping-mode=clip"]),
    ("bt2390_peakoff_perceptual", ["--tone-mapping=bt.2390", "--hdr-compute-peak=no",
                                   "--gamut-mapping-mode=perceptual"]),
    ("bt2390_peakon_perceptual", ["--tone-mapping=bt.2390", "--hdr-compute-peak=yes",
                                  "--gamut-mapping-mode=perceptual"]),
    ("static_now", ["--tone-mapping=mobius", "--tone-mapping-param=0.3",
                    "--hdr-compute-peak=no", "--gamut-mapping-mode=clip"]),
    # The shipped SDR dynamic transform, as of 0.48.7: ST 2094-40 with per-scene
    # metadata, no peak detection against the container, perceptual mapping, and
    # the target handed in from the resolved panel capability (--peak).
    ("dynamic_new", ["--tone-mapping=st2094-40", "--tone-mapping-param=default",
                     "--hdr-compute-peak=no", "--gamut-mapping-mode=perceptual"]),
    ("mobius_perceptual", ["--tone-mapping=mobius", "--tone-mapping-param=0.3",
                           "--hdr-compute-peak=no", "--gamut-mapping-mode=perceptual"]),
    ("spline_perceptual", ["--tone-mapping=spline", "--tone-mapping-param=0.5",
                           "--hdr-compute-peak=no", "--gamut-mapping-mode=perceptual"]),
    ("st2094_40_perceptual", ["--tone-mapping=st2094-40", "--hdr-compute-peak=no",
                              "--gamut-mapping-mode=perceptual"]),
]


def pq(nits):
    """SMPTE ST 2084 inverse EOTF: absolute nits -> PQ code 0..1."""
    y = max(0.0, nits) / 10000.0
    m1, m2 = 2610 / 16384, 2523 / 32
    c1, c2, c3 = 3424 / 4096, 2413 / 128, 2392 / 128
    p = y ** m1
    return ((c1 + c2 * p) / (1 + c3 * p)) ** m2


def to_yuv2020(rgb_pq):
    """PQ RGB (BT.2020 primaries) -> limited-range BT.2020 YCbCr, 10 bit."""
    red, green, blue = rgb_pq
    luma = 0.2627 * red + 0.6780 * green + 0.0593 * blue
    cb = (blue - luma) / (2 * (1 - 0.0593))
    cr = (red - luma) / (2 * (1 - 0.2627))
    return (int(round(64 + 876 * luma)),
            int(round(512 + 896 * cb)),
            int(round(512 + 896 * cr)))


def patch_layout(steps=None, levels=None):
    """(label, x, y, w, h, expected nits, linear rgb) for every patch."""
    steps = NEUTRALS if steps is None else steps
    levels = LEVELS if levels is None else levels
    patches = []
    for column, (label, nits) in enumerate(steps):
        code = pq(nits)
        patches.append((label, column * PATCH_W, 0, PATCH_W, PATCH_H, nits,
                        (code, code, code), "neutral"))
    for row, level in enumerate(levels, start=1):
        for column, (label, rgb) in enumerate(PRIMARIES):
            code = tuple(pq(level) if channel else 0.0 for channel in rgb)
            patches.append((f"{label}{int(level)}", column * PATCH_W, row * PATCH_H,
                            PATCH_W, PATCH_H, level, code, "primary"))
    # Bottom-right two cells: a true black and a 100-nit reference white.
    patches.append(("black", 6 * PATCH_W, 3 * PATCH_H, PATCH_W, PATCH_H, 0.0,
                    (0.0, 0.0, 0.0), "neutral"))
    patches.append(("203 nit", 7 * PATCH_W, 3 * PATCH_H, PATCH_W, PATCH_H, 203.0,
                    (pq(203.0),) * 3, "neutral"))
    return patches


def build_chart(path, peak=4000.0, metadata=True):
    """Write the PQ chart, tagged with `peak` nits of mastering metadata.

    `metadata=False` writes the same pixels with no mastering display or content
    light block, which is a real class of release (and the only honest way to
    ask what peak detection does when a file carries no numbers).
    """
    steps = neutral_steps(peak)
    levels = [min(1000.0, float(peak) * 0.6), 100.0, 10.0]
    patches = patch_layout(steps, levels)
    planes = [np.zeros((CHART_H, CHART_W), dtype=np.uint16) for _ in range(3)]
    for _, x, y, w, h, _, rgb, _ in patches:
        ycode, cb, cr = to_yuv2020(rgb)
        planes[0][y:y + h, x:x + w] = ycode
        planes[1][y:y + h, x:x + w] = cb
        planes[2][y:y + h, x:x + w] = cr

    raw = b"".join(plane.astype("<u2").tobytes() for plane in planes)

    # x265, not ffv1: matroska drops the colour element for ffv1 and mpv then
    # treats the chart as SDR (it printed bt2020nc/unknown/unknown). x265 writes
    # the HDR10 mastering metadata too, so a candidate with
    # hdr-compute-peak=no maps against a real 4000-nit peak instead of a guess.
    params = "colorprim=bt2020:transfer=smpte2084:colormatrix=bt2020nc"
    if metadata:
        master = ("G(13250,34500)B(7500,3000)R(34000,16000)WP(15635,16450)"
                  f"L({int(peak * 10000)},1)")
        params += f":master-display={master}:max-cll={peak:g},{peak / 10:g}"
    subprocess.run(
        [FFMPEG, "-y", "-hide_banner", "-v", "error",
         "-f", "rawvideo", "-pix_fmt", "yuv444p10le",
         "-s", f"{CHART_W}x{CHART_H}", "-r", "1", "-i", "-",
         "-c:v", "libx265", "-preset", "ultrafast", "-crf", "8",
         "-pix_fmt", "yuv420p10le", "-frames:v", "1",
         "-colorspace", "bt2020nc", "-color_primaries", "bt2020",
         "-color_trc", "smpte2084", "-color_range", "tv",
         "-x265-params", params,
         path],
        input=raw, check=True, capture_output=True)


SHOT_LUA = """
local out = mp.get_opt(\"probe_out\")
local delay = tonumber(mp.get_opt(\"probe_delay\") or 0.6)
mp.register_event(\"file-loaded\", function()
  mp.add_timeout(delay, function()
    -- \"window\", not \"video\": tone mapping happens in the VO, so a \"video\"
    -- screenshot hands back the untone-mapped frame (the first run measured
    -- raw PQ codes for every curve, target-peak 100 and 1000 alike).
    mp.commandv(\"screenshot-to-file\", out, \"window\")
    mp.add_timeout(0.8, function() mp.commandv(\"quit\") end)
  end)
end)
"""


def capture(video, flags, png_path, seek=0.0, settle=0.6):
    """Render one frame through mpv and save it as PNG; returns True on success.

    A tiny lua script takes the screenshot on file-loaded and quits, so there is
    no IPC to block on and mpv always exits by itself.

    `settle` is how long the frame is shown first. Anything above a second plays
    the file on `--loop=inf` instead of holding one paused frame, because peak
    detection is per rendered frame: a paused chart never converges, and the
    first run of the metadata-free rows measured an unsettled guess.
    """
    if os.path.exists(png_path):
        os.remove(png_path)

    script = os.path.join(os.path.dirname(os.path.abspath(__file__)), "out", "shot.lua")
    os.makedirs(os.path.dirname(script), exist_ok=True)
    with open(script, "w", encoding="utf-8") as handle:
        handle.write(SHOT_LUA)

    args = [MPV, "--no-config", "--vo=gpu-next", "--gpu-api=d3d11", "--hwdec=no",
            "--no-osc", "--no-osd-bar", "--osd-level=0", "--no-border",
            f"--geometry={CHART_W}x{CHART_H}", "--ontop=no", "--force-window=yes",
            "--input-default-bindings=no", "--msg-level=all=error",
            "--screenshot-format=png",
            f"--script={script}",
            f"--script-opts=probe_out={png_path},probe_delay={settle:g}",
            f"--start={seek}"]
    args += ["--loop=inf", "--pause=no"] if settle > 1.0 else ["--pause=yes"]
    args += flags + [video]

    log = png_path + ".log"
    with open(log, "w", encoding="utf-8") as stderr:
        process = subprocess.Popen(args, stdout=subprocess.DEVNULL, stderr=stderr)
        try:
            process.wait(timeout=30)
        except subprocess.TimeoutExpired:
            process.kill()
            return False

    if os.path.exists(png_path):
        return True

    print(f"    mpv failed: {open(log, encoding='utf-8', errors='replace').read()[-300:]}")
    return False


def read_patches(png_path, steps=None, levels=None):
    picture = Image.open(png_path).convert("RGB")
    if picture.size != (CHART_W, CHART_H):
        # The window screenshot comes back at the display's pixel size (an odd
        # DPI scale would offset every patch centre); nearest keeps patch
        # colours exact instead of averaging them with their neighbours.
        picture = picture.resize((CHART_W, CHART_H), Image.NEAREST)
    image = np.asarray(picture, dtype=np.float32)
    results = {}
    for label, x, y, w, h, nits, _, kind in patch_layout(steps, levels):
        cx, cy = x + w // 2, y + h // 2
        block = image[cy - 12:cy + 12, cx - 12:cx + 12].reshape(-1, 3)
        results[label] = (block.mean(axis=0), nits, kind)
    return results


def score(results, steps=None, levels=None):
    neutral = [(label, values) for label, (values, _, kind) in results.items()
               if kind == "neutral"]
    tints = []
    greens = []
    for label, values in neutral:
        mean = float(values.mean())
        if mean < 2.0:                      # black is not a tint measurement
            continue
        tints.append((float(values.max() - values.min()) / max(mean, 1e-6) * 100, label))
        greens.append((float(values[1] - (values[0] + values[2]) / 2), label))

    # A primary patch has zeros by construction (R is G=0,B=0), so only a
    # channel the source actually carried can have been clipped: check the
    # patch's own RGB against the output, not the output alone.
    expected = {label: rgb for label, _, _, _, _, _, rgb, _ in patch_layout(steps, levels)}
    clipped = []
    for label, (values, _, kind) in results.items():
        if kind != "primary":
            continue
        rgb = expected.get(label, ())
        carried = [i for i in range(3) if rgb and rgb[i] > 0]
        if any(float(values[i]) <= 1.0 for i in carried) or float(values.max()) >= 254.0:
            clipped.append(label)

    def value(name):
        return float(results[name][0].mean()) if name in results else float("nan")

    return {
        "tint_avg": float(np.mean([t[0] for t in tints])) if tints else float("nan"),
        "tint_max": max((t[0] for t in tints), default=float("nan")),
        "tint_worst": max(tints, default=(0, "-"))[1],
        "green_avg": float(np.mean([g[0] for g in greens])) if greens else float("nan"),
        "green_max": max((g[0] for g in greens), default=float("nan")),
        "black": value("black"),
        "mid18": value("18 nit"),
        "white100": value("100 nit"),
        "clipped": ",".join(clipped) if clipped else "-",
    }


def probe_colour_tags(video):
    """Print the source's colour tags so a mis-tagged chart cannot pass quietly."""
    output = subprocess.run(
        [FFMPEG, "-hide_banner", "-i", video], capture_output=True, text=True).stderr
    match = re.search(r"Video: .*?\n", output)
    return match.group(0).strip() if match else output.strip()[:200]


def shadow_tint(png_path):
    """Green and red excess in the dark part of a real frame (luma < 40).

    A neutral shadow has R = G = B, so whichever channel sits above the mean of
    the other two is the cast the eye reports. Measured in 8-bit codes.
    """
    image = np.asarray(Image.open(png_path).convert("RGB"), dtype=np.float32)
    luma = image @ np.array([0.2126, 0.7152, 0.0722], dtype=np.float32)
    dark = image[luma < 40]
    if dark.shape[0] < 1000:
        return float("nan"), float("nan"), 0
    green = float(np.mean(dark[:, 1] - (dark[:, 0] + dark[:, 2]) / 2))
    red = float(np.mean(dark[:, 0] - (dark[:, 1] + dark[:, 2]) / 2))
    return green, red, int(dark.shape[0])


# --- native HDR path (Windows desktop in HDR) ------------------------------
#
# mpv's own screenshot cannot measure this path. gpu-next renders a screenshot
# through its own target, so the PNG carries mpv's screenshot transfer instead of
# the PQ the display is handed: a transfer built from mpv's own captures put the
# 18-nit patch at 246 "nits", which is how the mistake was found.
#
# What the display is handed is the composited desktop, so that is what gets
# measured: Desktop Duplication (ffmpeg ddagrab) of the screen with mpv
# fullscreen on the chart or the frame. Its 10-bit HDR path returns the
# compositor's R10G10B10A2 PQ surface, so these numbers are absolute nits off the
# same surface Windows composites and the panel receives. (The RGBAF16 path is
# not usable: it saturates at scRGB 1.0, its SDR white, and cannot express a
# panel peak above it.)
#
# The swapchain itself is not visible in any pixel capture; it is read from
# mpv's log ("Swapchain successfully configured to color space ..."), which is
# where an SDR-surface regression shows up.
HDR_MODES = [
    ("off", ["--target-colorspace-hint=yes"]),
    ("passthrough", ["--target-colorspace-hint=yes"]),
    # Static on an HDR desktop keeps the peak-aware default: bt.2390 renders
    # 31.7 on an 18-nit patch there against 18.0 untouched, because against a PQ
    # target it runs its EETF over the content's 4000-nit range (see --peak).
    ("static", ["--target-colorspace-hint=yes",
                "--gamut-mapping-mode=perceptual", "--target-peak=auto"]),
    # Dynamic on an HDR output adds no curve - the destination is the same
    # BT.2020 panel the signal is already in - it hands mpv the panel's own peak
    # and contrast instead of "auto".
    ("dynamic", ["--target-colorspace-hint=yes", "--tone-mapping=auto",
                 "--tone-mapping-param=default", "--gamut-mapping-mode=clip",
                 "--target-trc=auto", "--target-prim=auto"]),
]
HDR_REPORT = ["18 nit", "100 nit", "203 nit", "1000 nit", "4000 nit"]


# The composited 10-bit capture is not PQ: it is scRGB linear light scaled so
# that 512 = 1.0 = 80 nits, which is why 1023 = 2.0 = 160 nits and nothing above
# 160 nits is representable. The scale is measured, not assumed: the chart's own
# 18/10/2-nit patches read 115.2/65.2/14.1 codes, i.e. 17.97/10.19/2.19 nits.
NITS_PER_CODE = 80.0 / 512.0
CAPTURE_CEILING = 1023 * NITS_PER_CODE

# ...so the 10-bit format cannot see a highlight. The same duplication session can
# be asked for RGBAF16 instead, which carries the whole composite (it read 14.4 on
# the chart's 4000-nit patch, i.e. ~2300 nits, where the 10-bit frame was pinned at
# its 160-nit ceiling everywhere). Two traps, both measured:
#   * read it as raw `rgbaf16le`. `-pix_fmt gbrpf32le` clamps float RGB to 1.0 as it
#     leaves swscale, which puts every highlight back under the old ceiling and
#     makes the wide capture look identical to the 10-bit one.
#   * its unit is not the 10-bit unit. Here 1.0 = ~160 nits, not 80, and that number
#     is fitted per run against the pixels the 10-bit surface can still see, instead
#     of being hardcoded from one machine.
CALIBRATION_MIN, CALIBRATION_MAX = 1.0, 140.0
NITS_PER_UNIT = None


def pq_array(nits):
    """PQ code 0..1 for absolute nits, vectorised."""
    y = np.maximum(np.asarray(nits, dtype=np.float64), 0.0) / 10000.0
    m1, m2 = 2610 / 16384, 2523 / 32
    c1, c2, c3 = 3424 / 4096, 2413 / 128, 2392 / 128
    p = y ** m1
    return ((c1 + c2 * p) / (1 + c3 * p)) ** m2


def pq_codes(image_nits):
    """Linear nits -> 8-bit PQ codes, so tint and percentile numbers stay comparable."""
    return np.clip(np.round(pq_array(image_nits) * 255.0), 0, 255).astype(np.float32)


def _window_rect(title):
    """Physical-pixel rect of the window with this title.

    Matched by title, not pid: mpv.com is a console wrapper and the window
    belongs to the mpv.exe child process.
    """
    from ctypes import wintypes
    try:
        ctypes.windll.shcore.SetProcessDpiAwareness(2)
    except Exception:
        try:
            ctypes.windll.user32.SetProcessDPIAware()
        except Exception:
            pass
    user32 = ctypes.windll.user32

    @ctypes.WINFUNCTYPE(ctypes.c_bool, wintypes.HWND, wintypes.LPARAM)
    def collect(hwnd, _):
        if not user32.IsWindowVisible(hwnd):
            return True
        name = ctypes.create_unicode_buffer(256)
        user32.GetWindowTextW(hwnd, name, 256)
        if name.value != title:
            return True
        box = wintypes.RECT()
        if user32.GetWindowRect(hwnd, ctypes.byref(box)) == 0:
            return True
        width, height = box.right - box.left, box.bottom - box.top
        if width > 200 and height > 200:
            best = (box.left, box.top, width, height)
            if collect.best is None or width * height > collect.best[2] * collect.best[3]:
                collect.best = best
        return True

    collect.best = None
    for _ in range(40):                       # the window appears after launch
        collect.best = None
        user32.EnumWindows(collect, 0)
        if collect.best:
            return collect.best
        time.sleep(0.25)
    return None


def _grab_surface(rect, wide):
    """One composited-desktop grab: nits (10-bit) or raw units (16-bit)."""
    left, top, width, height = rect
    width -= width % 2
    height -= height % 2
    raw = os.path.join(OUT, "desktop-wide.raw" if wide else "desktop.raw")
    if wide:
        grab = (f"ddagrab=output_idx=0:framerate=30:draw_mouse=0:output_fmt=16bit"
                f":offset_x={left}:offset_y={top}:video_size={width}x{height}")
        download, pixel_format, dtype, depth = (
            "hwdownload,format=rgbaf16", "rgbaf16le", np.float16, 4)
    else:
        grab = (f"ddagrab=output_idx=0:framerate=30:draw_mouse=0:output_fmt=10bit"
                f":offset_x={left}:offset_y={top}:video_size={width}x{height}")
        download, pixel_format, dtype, depth = (
            "hwdownload,format=x2bgr10le", "gbrp10le", np.uint16, 3)
    result = subprocess.run(
        [FFMPEG, "-hide_banner", "-v", "error", "-f", "lavfi", "-i", grab,
         "-frames:v", "3", "-vf", download,
         "-pix_fmt", pixel_format, "-f", "rawvideo", "-y", raw],
        capture_output=True)
    if result.returncode != 0 or not os.path.exists(raw):
        print("    desktop capture failed: " + result.stderr.decode(errors="replace")[-200:])
        return None
    data = np.fromfile(raw, dtype=dtype)
    frame = width * height * depth
    if data.size < frame:
        print("    desktop capture short")
        return None
    if wide:
        # RGBAF16, straight to floats: scRGB-style linear light, negatives are
        # dither noise below black and are dropped.
        rgb = data[-frame:].reshape(height, width, 4)[:, :, :3].astype(np.float64)
        return np.maximum(rgb, 0.0)
    green, blue, red = data[-frame:].reshape(3, height, width)
    code = np.stack([red, green, blue], axis=-1).astype(np.float64)
    return code * NITS_PER_CODE


def _screen_capture(rect):
    """The window's pixels as float32 nits, from the composited HDR desktop.

    The 10-bit surface is the calibration and the fallback: absolute nits, but it
    stops at 160. The 16-bit surface carries the highlights, in units fitted
    against the 10-bit pixels of the same frame.
    """
    global NITS_PER_UNIT
    wide = _grab_surface(rect, wide=True)
    ten = _grab_surface(rect, wide=False)
    if wide is None:
        return ten
    if ten is not None and ten.shape == wide.shape:
        seen = (ten > CALIBRATION_MIN) & (ten < CALIBRATION_MAX) & (wide > 0.0)
        if int(seen.sum()) >= 1000:
            NITS_PER_UNIT = float(np.median(ten[seen] / wide[seen]))
    if NITS_PER_UNIT is None:
        return ten
    return (wide * NITS_PER_UNIT).astype(np.float32)


def hdr_capture(video, flags, seek=0.0, loop=False):
    """Show the frame in an mpv window, then read that window's composited pixels."""
    args = [MPV, "--no-config", "--vo=gpu-next", "--gpu-api=d3d11", "--hwdec=no",
            "--no-osc", "--no-osd-bar", "--osd-level=0", "--no-border",
            "--ontop=yes", "--force-window=yes", "--title=HDR Probe",
            f"--geometry={CHART_W}x{CHART_H}+80+80",
            "--input-default-bindings=no", "--no-audio", "--msg-level=all=error"]
    if loop:
        args.append("--loop=inf")
    else:
        args += ["--pause=yes", f"--start={seek}"]
    process = subprocess.Popen(args + flags + [video],
                               stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
    try:
        rect = _window_rect("HDR Probe")
        if rect is None:
            print("    no probe window appeared")
            return None
        # A 4K DV seek plus HDR swapchain negotiation: 2 s still caught the
        # frame mid-settle (p99.5 73.1 against 129.1 on the same config).
        time.sleep(5.0)
        return _screen_capture(rect)
    finally:
        # mpv.com is a console stub: killing it leaves the real mpv.exe (and its
        # "HDR Probe" window) alive. A later capture then matches that stale
        # window by title and reports the previous run's pixels as this one's
        # (observed: the same config reading mean 5.58 and 6.36 in one sweep).
        # Kill the tree, never just the stub.
        subprocess.run(["taskkill", "/F", "/T", "/PID", str(process.pid)],
                       stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
        try:
            process.wait(timeout=10)
        except subprocess.TimeoutExpired:
            pass


def _unit_note():
    """What the capture window is, for the table headers."""
    if NITS_PER_UNIT is None:
        return (f"10-bit fallback, ceiling {CAPTURE_CEILING:.0f} nit "
                f"(a cell at the ceiling means '>= 160')")
    return f"1.0 = {NITS_PER_UNIT:.1f} nit fitted per run, nothing above it is clipped"


def screen_patches(image):
    """Chart patch means from a full-screen capture scaled from 1280x720."""
    sx = image.shape[1] / CHART_W
    sy = image.shape[0] / CHART_H
    half = max(4, int(10 * min(sx, sy)))
    results = {}
    for label, x, y, w, h, nits, _, kind in patch_layout():
        cx, cy = int((x + w // 2) * sx), int((y + h // 2) * sy)
        block = image[cy - half:cy + half, cx - half:cx + half].reshape(-1, 3)
        results[label] = (block.mean(axis=0), nits, kind)
    return results


def save_preview(image, path):
    codes = pq_codes(image).astype(np.uint8)
    Image.fromarray(codes).resize((960, 540), Image.NEAREST).save(path)


def hdr_chart():
    chart = os.path.join(OUT, "chart-hdr.mkv")
    build_chart(chart)
    print("HDR desktop, PQ chart, absolute nits off the composited screen")
    print("  {:12s}".format("mode") + "".join(f"{label:>11s}" for label in HDR_REPORT))
    rows = {}
    for name, flags in HDR_MODES:
        image = hdr_capture(chart, flags, loop=True)
        if image is None:
            print(f"  {name:12s} capture failed")
            continue
        results = screen_patches(image)
        rows[name] = {label: float(results[label][0].mean()) for label in HDR_REPORT}
        save_preview(image, os.path.join(OUT, f"hdron-{name}.png"))
        print(f"  {name:12s}" + "".join(f"{rows[name][label]:11.1f}" for label in HDR_REPORT))

    print("  capture: 16-bit composite, " + _unit_note())
    if "off" in rows and "passthrough" in rows:
        worst = max(abs(rows["off"][label] - rows["passthrough"][label]) for label in HDR_REPORT)
        print(f"  off vs passthrough: max difference {worst:.2f} nit")


# The capability tiers the card offers, minus the two that are not a peak
# (OLED declares infinite contrast, Manual takes a typed number). Auto defers to
# the panel; every other row is a peak the player hands to mpv (0.50.10).
TIER_PEAKS = [("auto", "auto"), ("400", 400), ("500", 500), ("600", 600),
              ("1000", 1000), ("1400", 1400)]
TIER_REPORT = ["18 nit", "100 nit", "203 nit", "1000 nit", "4000 nit"]


def hdr_tiers(white=None):
    """What each display-capability tier does above the panel peak.

    The tiers were indistinguishable before 0.50.10, and the 160-nit capture
    ceiling meant the highlights that separate them could not be read at all.
    The shipped target is reproduced, not just a peak: the nominal 800,000:1
    floor and the OS reference white go with the tier's peak (0.50.9 onward), so
    this is the flag set the player actually launches with.
    """
    chart = os.path.join(OUT, "chart-hdr.mkv")
    build_chart(chart)
    base = [flag for flag in dict(HDR_MODES)["dynamic"]
            if not flag.startswith("--target-peak")]
    base.append("--target-contrast=800000")
    if white:
        base.append(f"--hdr-reference-white={white:g}")
    print("HDR desktop, PQ chart, one capability tier's target peak at a time")
    print(f"  target: contrast 800,000:1, reference white {white if white else 'mpv default'}")
    print("  {:10s}".format("peak") + "".join(f"{label:>11s}" for label in TIER_REPORT))
    for name, peak in TIER_PEAKS:
        image = hdr_capture(chart, base + [f"--target-peak={peak}"], loop=True)
        if image is None:
            print(f"  {name:10s} capture failed")
            continue
        results = screen_patches(image)
        print(f"  {name:10s}" + "".join(
            f"{float(results[label][0].mean()):11.1f}" for label in TIER_REPORT))
    print("  capture: 16-bit composite, " + _unit_note())


PEAK_SWEEP = [100, 150, 200, 250, 300, 350, 400, 450, 500, 700, 1000, 2000, 4000]
# Once every patch is readable, the mid ones carry the discrimination as well as
# the low ones: the 2/10/18-nit patches separate candidates up to 4000 nit, and
# the 100/203-nit ones pin the neighbourhood of a real panel peak.
PEAK_REPORT = ["0.5 nit", "2 nit", "10 nit", "18 nit", "100 nit", "203 nit"]


def hdr_peak():
    """Read the peak that `--target-peak=auto` resolves to, by bisection.

    mpv does not print the resolved peak, but the rendered chart is a function of
    it: the explicit value whose
    picture matches `auto` is the value mpv used.
    """
    chart = os.path.join(OUT, "chart-hdr.mkv")
    build_chart(chart)
    # Through st2094-40, not bt.2390: bt.2390 renders identically for every
    # target peak from 350 to 4000 on this chart (it is not honouring the
    # resolved peak), so its output cannot be used to read one back.
    base = [flag for flag in dict(HDR_MODES)["dynamic"]
            if not flag.startswith("--target-peak")]

    def patches(flags):
        image = hdr_capture(chart, flags, loop=True)
        if image is None:
            return None
        results = screen_patches(image)
        return np.array([float(results[label][0].mean()) for label in PEAK_REPORT])

    auto = patches(base + ["--target-peak=auto"])
    if auto is None:
        print("  auto capture failed")
        return

    print("peak hunt, static flags, " + _unit_note())
    print("  {:>6s}".format("peak") + "".join(f"{label:>9s}" for label in PEAK_REPORT) + "  distance")
    print("  {:>6s}".format("auto") + "".join(f"{v:9.2f}" for v in auto))
    best = None
    for peak in PEAK_SWEEP:
        row = patches(base + [f"--target-peak={peak}"])
        if row is None:
            continue
        distance = float(np.abs(row - auto).max())
        print("  {:6d}".format(peak) + "".join(f"{v:9.2f}" for v in row)
              + f"  {distance:8.2f}")
        if best is None or distance < best[1]:
            best = (peak, distance)
    if best:
        print(f"  auto matches target-peak={best[0]} (max patch difference {best[1]:.2f} nit)")


def hdr_clip(clip, seek):
    print(f"real frame: {os.path.basename(clip)} @ {seek:g}s, HDR desktop, nits")
    print("  {:12s} {:>8s} {:>8s} {:>7s} {:>7s} {:>7s} {:>9s}".format(
        "mode", "mean", "p99.5", "dark%", "green", "red", "peak"))
    for name, flags in HDR_MODES:
        image = hdr_capture(clip, flags, seek=seek)
        if image is None:
            print(f"  {name:12s} capture failed")
            continue
        codes = pq_codes(image)
        luma_codes = codes @ np.array([0.2126, 0.7152, 0.0722], dtype=np.float32)
        luma_nits = image @ np.array([0.2126, 0.7152, 0.0722], dtype=np.float32)
        dark = codes[luma_codes < 40]
        green = float(np.mean(dark[:, 1] - (dark[:, 0] + dark[:, 2]) / 2)) if dark.size else float("nan")
        red = float(np.mean(dark[:, 0] - (dark[:, 1] + dark[:, 2]) / 2)) if dark.size else float("nan")
        save_preview(image, os.path.join(OUT, f"hdrclip-{name}.png"))
        print("  {:12s} {:8.1f} {:8.1f} {:7.1f} {:7.2f} {:7.2f} {:9.0f}".format(
            name, float(luma_nits.mean()), float(np.percentile(luma_nits, 99.5)),
            float(dark.shape[0]) / luma_codes.size * 100.0, green, red,
            float(luma_nits.max())))
    print("  capture: 16-bit composite, " + _unit_note())


# --- per-title tuning -----------------------------------------------------
#
# A per-title choice is only worth shipping if it beats the one setting the
# player uses for every file. The question is asked on charts that are tagged
# like real releases: a 400-nit master (near-SDR HDR), a 1000-nit one, and a
# 4000-nit one, plus each of those with the mastering metadata stripped, which
# is what peak detection exists for.
#
# The reading that decides it is the neutral stair: everything below the panel
# peak should keep its own level (a curve that lifts 18 nits toward 40 is
# washing out the shadows of a title that did not need touching), the top two
# steps must stay apart (a 4000-nit patch pinned to the same 255 as the 600-nit
# one has lost its highlight), and neutral must stay neutral.
TITLE_CLASSES = [400.0, 1000.0, 4000.0]
TITLE_CURVES = [
    ("st2094-40", ["--tone-mapping=st2094-40", "--tone-mapping-param=default",
                   "--hdr-compute-peak=no", "--gamut-mapping-mode=perceptual"]),
    ("spline", ["--tone-mapping=spline", "--tone-mapping-param=0.5",
                "--hdr-compute-peak=no", "--gamut-mapping-mode=perceptual"]),
    ("mobius", ["--tone-mapping=mobius", "--tone-mapping-param=0.3",
                "--hdr-compute-peak=no", "--gamut-mapping-mode=perceptual"]),
    ("bt.2390", ["--tone-mapping=bt.2390", "--tone-mapping-param=default",
                 "--hdr-compute-peak=no", "--gamut-mapping-mode=perceptual"]),
    ("clip", ["--tone-mapping=clip", "--hdr-compute-peak=no",
              "--gamut-mapping-mode=perceptual"]),
]
TITLE_METALESS = [
    ("no master/off", ["--tone-mapping=st2094-40", "--hdr-compute-peak=no",
                       "--gamut-mapping-mode=perceptual"]),
    ("no master/detect", ["--tone-mapping=st2094-40", "--hdr-compute-peak=yes",
                          "--hdr-peak-decay-rate=120",
                          "--gamut-mapping-mode=perceptual"]),
]


def titles(panel_peak, contrast, white):
    target = sdr_target_args(panel_peak, contrast, white)
    print(f"per-title HDR: {panel_peak:g}-nit SDR target, contrast {contrast}, "
          f"reference white {white:g} nits")
    for peak in TITLE_CLASSES:
        chart = os.path.join(OUT, f"chart-hdr-{int(peak)}.mkv")
        build_chart(chart, peak)
        steps = neutral_steps(peak)
        levels = [min(1000.0, peak * 0.6), 100.0, 10.0]
        print("\n  master " + probe_colour_tags(chart))
        print("  {:14s}".format("curve") +
              "".join(f"{label:>9s}" for label, _ in steps) +
              f"{'gap':>7s}{'tint':>6s}")
        reference = None
        for name, flags in TITLE_CURVES:
            png = os.path.join(OUT, f"title-{int(peak)}-{name.replace('.', '')}.png")
            if not capture(chart, target + flags, png):
                print(f"  {name:14s} capture failed")
                continue
            results = read_patches(png, steps, levels)
            codes = [float(results[label][0].mean()) for label, _ in steps]
            metrics = score(results, steps, levels)
            print(f"  {name:14s}" + "".join(f"{code:9.1f}" for code in codes) +
                  f"{codes[-1] - codes[-2]:7.1f}{metrics['tint_avg']:6.2f}")
            if name == "st2094-40":
                reference = codes

        # Does detection hurt a title that does carry its own numbers? If it
        # does, the per-title rule is "detect only when the master is missing".
        png = os.path.join(OUT, f"title-{int(peak)}-tagged-detect.png")
        if reference and capture(chart, target + TITLE_METALESS[1][1], png, settle=3.0):
            results = read_patches(png, steps, levels)
            codes = [float(results[label][0].mean()) for label, _ in steps]
            distance = float(np.mean(np.abs(np.array(codes) - np.array(reference))))
            print(f"  {'tagged+detect':14s}" +
                  "".join(f"{code:9.1f}" for code in codes) +
                  f"  distance {distance:5.2f}")

        free = os.path.join(OUT, f"chart-hdr-{int(peak)}-nometa.mkv")
        build_chart(free, peak, metadata=False)
        print("  no mastering metadata · distance from the correctly tagged map")
        for name, flags in TITLE_METALESS:
            png = os.path.join(OUT, f"title-{int(peak)}-free-{name.split('/')[1]}.png")
            if not capture(free, target + flags, png, settle=3.0):
                print(f"  {name:14s} capture failed")
                continue
            results = read_patches(png, steps, levels)
            codes = [float(results[label][0].mean()) for label, _ in steps]
            distance = (float(np.mean(np.abs(np.array(codes) - np.array(reference))))
                        if reference else float("nan"))
            print(f"  {name:14s}" + "".join(f"{code:9.1f}" for code in codes) +
                  f"  distance {distance:5.2f}")


def main():
    os.makedirs(OUT, exist_ok=True)

    clip = None
    if "--clip" in sys.argv:
        clip = sys.argv[sys.argv.index("--clip") + 1]
    seek = float(sys.argv[sys.argv.index("--seek") + 1]) if "--seek" in sys.argv else 12.0
    only = sys.argv[sys.argv.index("--only") + 1] if "--only" in sys.argv else None

    peak = SDR_TARGET_DEFAULTS["peak"]
    contrast = SDR_TARGET_DEFAULTS["contrast"]
    white = SDR_TARGET_DEFAULTS["white"]
    args = sys.argv[1:]

    def value_of(name, default, cast=float):
        """The option's value, or the default.

        `--peak` is also the HDR switch (`--hdr --peak` hunts the resolved peak),
        so a flag with no value after it must not be read as one.
        """
        if name not in args:
            return default
        index = args.index(name) + 1
        if index >= len(args):
            return default
        try:
            return cast(args[index])
        except ValueError:
            return default

    peak = value_of("--peak", peak)
    contrast = value_of("--target-contrast", contrast, str)
    white = value_of("--hdr-reference-white", white)
    target = sdr_target_args(peak, contrast, white)

    # --titles asks the per-title question on the SDR path: charts tagged like
    # real 400 / 1000 / 4000-nit masters, each with and without metadata.
    if "--titles" in sys.argv:
        titles(peak, contrast, white)
        return

    # --hdr measures the native-HDR path; the desktop must be in HDR for it, and
    # bench/display-hdr.ps1 says whether it is.
    if "--hdr" in sys.argv:
        if "--peak" in sys.argv:
            hdr_peak()
        elif "--tiers" in sys.argv:
            hdr_tiers(white if "--hdr-reference-white" in args else None)
        elif clip:
            hdr_clip(clip, seek)
        else:
            hdr_chart()
        return

    candidates = [c for c in CANDIDATES if not only or only in c[0]]

    with tempfile.TemporaryDirectory() as tmp:
        chart = os.path.join(tmp, "chart.mkv") if not clip else clip
        if not clip:
            build_chart(chart)
            print("chart: " + probe_colour_tags(chart))

        if clip:
            print(f"real frame: {os.path.basename(clip)} @ {seek:g}s - shadow cast in 8-bit codes")
            print("  candidate                     green    red  dark px  png")
            for name, flags in candidates:
                png = os.path.join(OUT, f"hdr-{name}.png")
                if not capture(chart, target + flags, png, seek):
                    print(f"  {name:28s} capture failed")
                    continue
                green, red, pixels = shadow_tint(png)
                print(f"  {name:28s} {green:6.2f} {red:6.2f} {pixels:8d}  {os.path.basename(png)}")
                image = Image.open(png)
                image.thumbnail((900, 900))
                image.convert("RGB").save(png.replace(".png", ".jpg"), quality=88)
            return

        print(f"PQ chart through mpv, dynamic (st2094-40), target peak {peak:g} nits, "
              f"contrast {contrast}, reference white {white:g} nits")
        header = ("candidate", "tint%", "worst", "green", "black", "mid18",
                  "white100", "clipped")
        print("  {:28s} {:>6s} {:>8s} {:>6s} {:>6s} {:>6s} {:>8s}  {}".format(*header))
        rows = []
        for name, flags in candidates:
            png = os.path.join(OUT, f"hdr-{name}.png")
            if not capture(chart, target + flags, png):
                print(f"  {name:28s} capture failed")
                continue
            metrics = score(read_patches(png))
            rows.append((name, metrics))
            print("  {:28s} {:6.2f} {:>8s} {:6.2f} {:6.1f} {:6.1f} {:8.1f}  {}".format(
                name, metrics["tint_avg"], metrics["tint_worst"], metrics["green_avg"],
                metrics["black"], metrics["mid18"], metrics["white100"],
                metrics["clipped"]))

        if rows:
            best = min(rows, key=lambda row: (abs(row[1]["green_avg"]),
                                              row[1]["tint_max"]))
            print(f"  least shadow tint: {best[0]}")


if __name__ == "__main__":
    main()
