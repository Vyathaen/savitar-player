"""What reaches the screen, against what mpv produced.

A driver-level video enhancement (AMD's Video Upscale / sharpness) runs on the
presented surface, after mpv's own framebuffer, so no mpv screenshot can see it.
This captures both sides of that boundary for the same paused frame:

  A  mpv's own screenshot      - the picture the player produced
  B  a desktop grab (gdigrab)  - the picture the screen was given

With the driver feature off they should match; any difference is a layer no
plugin, shader or setting inside the player can control, so it has to be known
before slider numbers are compared with what the user sees.

    python bench/driver-capture.py --label off
    python bench/driver-capture.py --label on

Both runs save their desktop grab as `bench/out/driver-<label>.png`, and a run
with `--compare off on` diffs the two grabs directly (the question the labels
exist for).

A central crop is compared rather than the whole frame, so the taskbar, OSD or a
non-client edge cannot be mistaken for a picture difference.
"""

import os
import subprocess
import sys
import time

import numpy as np
from PIL import Image

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
FFMPEG = os.path.join(ROOT, "SavitarPlayer", "dist", "ffmpeg", "ffmpeg.exe")
MPV = os.path.join(ROOT, "SavitarPlayer", "dist", "mpv", "mpv.com")
OUT = os.path.join(ROOT, "bench", "out")

CLIP = "D:/Downloads/Avatar Fire and Ash 2025 2160p WEB-DL DDP5.1 Atmos SDR H265-AOC.mkv"
SEEK = 3000.0
CROP = (900, 500)  # half-size of the compared window, centred

SHOT_LUA = """
local out = mp.get_opt("shot_out")
mp.register_event("file-loaded", function()
  mp.add_timeout(1.5, function()
    mp.commandv("screenshot-to-file", out, "window")
    mp.add_timeout(0.6, function() mp.commandv("quit") end)
  end)
end)
"""


def mpv_args(paused=True, seek=SEEK):
    args = [MPV, "--no-config", "--vo=gpu-next", "--gpu-api=d3d11", "--hwdec=auto",
            "--no-osc", "--no-osd-bar", "--osd-level=0", "--no-border",
            "--no-audio", "--ao=null", "--fs",
            "--scale=ewa_lanczos", "--scale-blur=0.981251",
            "--cscale=lanczos", "--dscale=lanczos",
            "--terminal=no"]
    if paused:
        args += [f"--start={seek:g}", "--pause=yes"]
    return args


def player_shot(clip, seek=SEEK):
    png = os.path.join(OUT, "driver-player.png")
    lua = os.path.join(OUT, "driver-shot.lua")
    with open(lua, "w", encoding="utf-8") as handle:
        handle.write(SHOT_LUA)
    if os.path.exists(png):
        os.remove(png)
    subprocess.run(mpv_args(seek=seek) + ["--screenshot-format=png",
                                 f"--script={lua}", f"--script-opts=shot_out={png}",
                                 clip], capture_output=True, timeout=120)
    if not os.path.exists(png):
        return None
    return np.asarray(Image.open(png).convert("RGB"), dtype=np.float64) / 255.0


def desktop_shot(label, clip=CLIP, seek=SEEK):
    """One frame of the composed desktop while the player sits on it."""
    png = os.path.join(OUT, f"driver-{label}.png")
    if os.path.exists(png):
        os.remove(png)
    player = subprocess.Popen(mpv_args(seek=seek) + [clip],
                              stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
    try:
        time.sleep(6.0)  # window up, shaders compiled, frame on screen
        subprocess.run([FFMPEG, "-hide_banner", "-v", "error", "-f", "gdigrab",
                        "-framerate", "5", "-i", "desktop", "-frames:v", "1",
                        "-y", png], capture_output=True, timeout=60)
    finally:
        player.terminate()
        try:
            player.wait(timeout=10)
        except subprocess.TimeoutExpired:
            player.kill()
    if not os.path.exists(png):
        return None
    return np.asarray(Image.open(png).convert("RGB"), dtype=np.float64) / 255.0


def luma(rgb):
    return rgb @ np.array([0.2126, 0.7152, 0.0722])


def crop(plane):
    height, width = plane.shape
    y, x = height // 2 - CROP[1], width // 2 - CROP[0]
    return plane[y:y + 2 * CROP[1], x:x + 2 * CROP[0]]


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


def compare(one, other, name_one, name_other):
    a, b = crop(luma(one)), crop(luma(other))
    # Gain of the second capture's detail over the first: >1 means the screen
    # carried more high-frequency energy than the player's own frame.
    acut = (np.abs(high_pass(b)).mean() / np.abs(high_pass(a)).mean())
    print(f"  {name_one} vs {name_other}: "
          f"psnr {psnr(a, b):.2f} dB, hf corr {hf_correlation(high_pass(a), high_pass(b)):.4f}, "
          f"detail ratio {acut:.3f}")


def main():
    os.makedirs(OUT, exist_ok=True)
    if "--compare" in sys.argv:
        index = sys.argv.index("--compare")
        first, second = sys.argv[index + 1], sys.argv[index + 2]
        one = np.asarray(Image.open(os.path.join(OUT, f"driver-{first}.png"))
                         .convert("RGB"), dtype=np.float64) / 255.0
        other = np.asarray(Image.open(os.path.join(OUT, f"driver-{second}.png"))
                           .convert("RGB"), dtype=np.float64) / 255.0
        if one.shape != other.shape:
            print(f"  sizes differ: {one.shape} vs {other.shape}")
            return
        compare(one, other, first, second)
        return

    label = sys.argv[sys.argv.index("--label") + 1] if "--label" in sys.argv else "off"
    clip = sys.argv[sys.argv.index("--clip") + 1] if "--clip" in sys.argv else CLIP
    seek = float(sys.argv[sys.argv.index("--seek") + 1]) if "--seek" in sys.argv else SEEK

    print(f"frame {os.path.basename(clip)[:40]} @ {seek:g}s, fullscreen 4K")
    player = player_shot(clip, seek)
    screen = desktop_shot(label, clip, seek)
    if player is None or screen is None:
        print("  capture failed" + ("" if player is None or screen is None else ""))
        return
    print(f"  player frame {player.shape[1]}x{player.shape[0]}, "
          f"desktop {screen.shape[1]}x{screen.shape[0]}")
    if player.shape[:2] != screen.shape[:2]:
        # Fullscreen on a 4K panel should match. Say so instead of resampling a
        # comparison whose whole job is to notice pixel differences.
        print("  sizes disagree; desktop capture is not the presented video")
        return
    compare(player, screen, "player", f"screen({label})")
    print(f"  saved bench/out/driver-{label}.png")


if __name__ == "__main__":
    main()
