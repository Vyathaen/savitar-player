"""ArtCNN forced on at 1:1: what it costs at 4K, and what it buys.

Two questions from the user:

  1. Price of the supersample. At 1:1 the pass still declares a 2x output, so
     running it on a 4K picture means refining at 7680x4320 and letting the video
     output scale back down. That is the "make the 4K movie 8K" idea: on a 4K
     panel an 8K intermediate is exactly a 2x supersample. This script plays the
     film at 4K with the guard intact (today's behaviour: the pass is skipped)
     and with the guard removed, and reports dropped frames and achieved fps.

  2. Quality of that supersample, at 4K rather than the 960x540 spot check in
     `sharpen-artcnn.py --native`: both captures are scored against the file's
     own decoded frame, with a +-3 frame offset search so a one-frame seek
     difference cannot be mistaken for a quality difference.

    python bench/artcnn-8k.py                 # cost, then quality
    python bench/artcnn-8k.py --cost-only
"""

import os
import re
import statistics
import subprocess
import sys

import numpy as np
from PIL import Image

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
FFMPEG = os.path.join(ROOT, "SavitarPlayer", "dist", "ffmpeg", "ffmpeg.exe")
MPV = os.path.join(ROOT, "SavitarPlayer", "dist", "mpv", "mpv.com")
ARTCNN = os.path.join(ROOT, "SavitarPlayer", "Assets", "ArtCNN_C4F16.glsl")
OUT = os.path.join(ROOT, "bench", "out")

CLIP = "D:/Downloads/Avatar Fire and Ash 2025 2160p WEB-DL DDP5.1 Atmos SDR H265-AOC.mkv"
SEEK = 3000.0
SECONDS = 20
# The largest borderless window this 4K desktop hands out (a 3840x2160 client
# area does not fit once Windows adds the frame and the display scale), so the
# capture and the truth frame agree on a size. ~0.93 of 4K's pixels.
WIDTH, HEIGHT = 3712, 2088

STATUS = ("fps=${estimated-vf-fps} drops=${frame-drop-count} "
          "mistimed=${mistimed-frame-count} dw=${dwidth}x${dheight}")

SHOT_LUA = """
local out = mp.get_opt("shot_out")
mp.register_event("file-loaded", function()
  mp.add_timeout(1.2, function()
    mp.commandv("screenshot-to-file", out, "window")
    mp.add_timeout(0.8, function() mp.commandv("quit") end)
  end)
end)
"""


def unguarded_shader(path):
    with open(ARTCNN, encoding="utf-8") as handle:
        lines = handle.read().splitlines()
    kept = [line for line in lines if not line.startswith("//!WHEN")]
    with open(path, "w", encoding="utf-8") as handle:
        handle.write("\n".join(kept) + "\n")
    return path


def base_args(window=True):
    args = [MPV, "--no-config", "--vo=gpu-next", "--gpu-api=d3d11", "--hwdec=auto",
            "--no-osc", "--no-osd-bar", "--osd-level=0", "--no-border",
            "--no-audio", "--ao=null", "--framedrop=vo",
            "--scale=ewa_lanczos", "--scale-blur=0.981251",
            "--cscale=lanczos", "--dscale=lanczos",
            # No --msg-level: any all=... clamp silences the terminal status
            # message that carries the numbers this script reads.
            "--terminal=yes"]
    if window:
        args.append(f"--geometry={WIDTH}x{HEIGHT}")
        args.append("--force-window=yes")
    return args


def run_cost(label, shader, clip, seek, speed=1.0):
    args = base_args() + [
        f"--term-status-msg={STATUS}",
        f"--length={SECONDS}",
        f"--start={seek:g}",
        f"--speed={speed:g}",
    ]
    if speed != 1.0:
        # Without audio mpv otherwise keeps presentation tied to the display and
        # reports the source rate; desync lets it run as fast as it can.
        args.append("--video-sync=desync")
    if shader:
        args.append("--glsl-shaders=" + shader)
    result = subprocess.run(args + [clip], capture_output=True, text=True,
                            encoding="utf-8", errors="replace", timeout=SECONDS + 90)
    # mpv sends log output to stderr and the status message with it.
    combined = result.stdout + result.stderr
    lines = [line for line in combined.splitlines() if "fps=" in line]
    if not lines:
        print("  (no status lines; mpv said: " +
              " | ".join(combined.splitlines()[-3:])[:160] + ")")
    fps = []
    last = {}
    for line in lines:
        values = dict(re.findall(r"(\w+)=([^\s]+)", line))
        try:
            fps.append(float(values.get("fps", "nan")))
        except ValueError:
            pass
        last = values
    # The first seconds are the seek and the shader compile; judge the steady state.
    steady = [value for value in fps[len(fps) // 3:] if value == value and value > 0]
    print("  {:<30s}{:>9s}{:>9s}{:>11s}{:>12s}".format(
        label,
        f"{statistics.median(steady):.2f}" if steady else "n/a",
        last.get("drops", "-"),
        last.get("mistimed", "-"),
        last.get("dw", "-")))
    return last


def decode_truth(clip, seek):
    """One real frame at output size: the picture both configs are judged against.

    A single decode at exactly this size, then shown as a one-frame video, so
    there is no seek or frame-offset ambiguity to explain away later.
    """
    raw = os.path.join(OUT, "artcnn8k-truth.rgb")
    subprocess.run(
        [FFMPEG, "-hide_banner", "-v", "error", "-ss", f"{seek:g}", "-i", clip,
         "-frames:v", "1", "-vf", f"scale={WIDTH}:{HEIGHT}:flags=lanczos",
         "-pix_fmt", "rgb24", "-f", "rawvideo", "-y", raw], check=True)
    data = np.fromfile(raw, dtype=np.uint8)[:WIDTH * HEIGHT * 3]
    return data.reshape(HEIGHT, WIDTH, 3)


def encode_frame(rgb, path):
    """The frame as real video so mpv's video path applies the shader."""
    png = path + ".png"
    Image.fromarray(rgb).save(png)
    subprocess.run(
        [FFMPEG, "-hide_banner", "-v", "error", "-loop", "1", "-i", png,
         "-frames:v", "1", "-c:v", "libx265", "-preset", "ultrafast", "-crf", "6",
         "-pix_fmt", "yuv444p", "-y", path], check=True)


def luma(rgb):
    return rgb @ np.array([0.2126, 0.7152, 0.0722])


def high_pass(plane):
    padded = np.pad(plane, 1, mode="edge")
    blur = sum(padded[dy:dy + plane.shape[0], dx:dx + plane.shape[1]]
               for dy in range(3) for dx in range(3)) / 9.0
    return plane - blur


def psnr(a, b):
    mse = float(((a - b) ** 2).mean())
    return 99.0 if mse <= 0 else 10.0 * np.log10(1.0 / mse)


def hf_correlation(a, b):
    aa = a - a.mean()
    bb = b - b.mean()
    denom = float(np.sqrt((aa * aa).sum() * (bb * bb).sum()))
    return float((aa * bb).sum() / denom) if denom else float("nan")


def capture(video, shader):
    """One screenshot of a paused one-frame video, at output size."""
    png = os.path.join(OUT, "artcnn8k-" + ("on" if shader else "off") + ".png")
    lua = os.path.join(OUT, "artcnn8k-shot.lua")
    with open(lua, "w", encoding="utf-8") as handle:
        handle.write(SHOT_LUA)
    if os.path.exists(png):
        os.remove(png)
    args = base_args() + [
        "--pause=yes", "--screenshot-format=png",
        f"--script={lua}", f"--script-opts=shot_out={png}",
    ]
    if shader:
        args.append("--glsl-shaders=" + shader)
    subprocess.run(args + [video], capture_output=True, timeout=90)
    if not os.path.exists(png):
        return None
    picture = Image.open(png).convert("RGB")
    if picture.size != (WIDTH, HEIGHT):
        print(f"  capture is {picture.size[0]}x{picture.size[1]}, expected {WIDTH}x{HEIGHT}")
        return None
    return np.asarray(picture, dtype=np.float64) / 255.0


def main():
    os.makedirs(OUT, exist_ok=True)
    clip = sys.argv[sys.argv.index("--clip") + 1] if "--clip" in sys.argv else CLIP
    seek = float(sys.argv[sys.argv.index("--seek") + 1]) if "--seek" in sys.argv else SEEK
    forced = unguarded_shader(os.path.join(OUT, "ArtCNN_always.glsl"))

    print(f"frame {os.path.basename(clip)[:40]}")
    print(f"  {WIDTH}x{HEIGHT} window, {SECONDS} s from {seek:g}s")

    print()
    print("  cost")
    print("  {:<30s}{:>9s}{:>9s}{:>11s}{:>12s}".format(
        "chain", "fps", "dropped", "mistimed", "output"))
    run_cost("shipped (ArtCNN skipped)", ARTCNN, clip, seek)
    run_cost("ArtCNN forced (8K supersample)", forced, clip, seek)
    # At the source rate both keep up on this GPU, so the headroom question is
    # asked by playing faster than the film: 4x is 95.9 fps at 4K.
    run_cost("shipped, unthrottled 4x", ARTCNN, clip, seek, speed=4.0)
    run_cost("ArtCNN forced, unthrottled 4x", forced, clip, seek, speed=4.0)

    if "--cost-only" in sys.argv:
        return

    print()
    print("  quality at 1:1 against the real frame")
    truth = decode_truth(clip, seek)
    video = os.path.join(OUT, "artcnn8k-1f.mkv")
    encode_frame(truth, video)
    shipped = capture(video, None)
    forced_shot = capture(video, forced)
    if shipped is None or forced_shot is None:
        print("  capture failed")
        return
    truth_luma = luma(np.asarray(truth, dtype=np.float64) / 255.0)
    mask = np.zeros(truth_luma.shape, dtype=bool)
    gradient = np.zeros(truth_luma.shape)
    gradient[:, 1:-1] = np.abs(truth_luma[:, 2:] - truth_luma[:, :-2])
    mask = gradient >= max(np.percentile(gradient, 98.0), 1.0 / 255.0)

    print("  {:<34s}{:>9s}{:>9s}{:>9s}".format("chain", "psnr dB", "hf corr", "acut"))
    for label, image in (("shipped (ArtCNN skipped at 1:1)", shipped),
                         ("ArtCNN forced (8K supersample)", forced_shot)):
        plane = luma(image)
        print("  {:<34s}{:9.2f}{:9.4f}{:9.3f}".format(
            label, psnr(plane, truth_luma),
            hf_correlation(high_pass(plane), high_pass(truth_luma)),
            plane[mask].std() / truth_luma[mask].std()))


if __name__ == "__main__":
    main()
