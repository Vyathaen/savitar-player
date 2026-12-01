"""How much sharpening ArtCNN already adds, so Auto can back the slider off.

Above a 1.3x output-to-delivered ratio the chain runs ArtCNN before
adaptive-sharpen, so the same slider means more total edge enhancement on an
upscaled title than on one shown at native size. This renders the same crop
through the bundled mpv with and without `ArtCNN_C4F16.glsl`, then applies the
`adaptive-sharpen` port on top, and reports the total.

    python bench/sharpen-artcnn.py

`acut` is edge-gradient energy against the unsharpened frame, `halo` is overshoot
past the source's local range (99th percentile, 8-bit codes).
"""

import importlib.util
import os
import subprocess
import sys

import numpy as np
from PIL import Image

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
FFMPEG = os.path.join(ROOT, "SavitarPlayer", "dist", "ffmpeg", "ffmpeg.exe")
MPV = os.path.join(ROOT, "SavitarPlayer", "dist", "mpv", "mpv.com")
ARTCNN = os.path.join(ROOT, "SavitarPlayer", "Assets", "ArtCNN_C4F16.glsl")
OUT = os.path.join(ROOT, "bench", "out")

WIDTH, HEIGHT = 960, 540
RATIO = 2.0
SLIDERS = [0, 40, 60, 80, 100]
MAX_CURVE = 3.0

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import importlib


def load(name, path):
    spec = importlib.util.spec_from_file_location(name, path)
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


SHOT_LUA = """
local out = mp.get_opt("shot_out")
mp.register_event("file-loaded", function()
  mp.add_timeout(0.8, function()
    mp.commandv("screenshot-to-file", out, "window")
    mp.add_timeout(0.8, function() mp.commandv("quit") end)
  end)
end)
"""


def frame(clip, seek):
    raw = os.path.join(OUT, "artcnn-crop.rgb")
    subprocess.run(
        [FFMPEG, "-hide_banner", "-v", "error", "-ss", f"{seek:g}", "-i", clip,
         "-frames:v", "1", "-vf",
         f"crop={WIDTH * 2}:{HEIGHT * 2}:{WIDTH}:{HEIGHT},"
         f"scale={WIDTH}:{HEIGHT}:flags=lanczos",
         "-pix_fmt", "rgb24", "-f", "rawvideo", "-y", raw], check=True)
    data = np.fromfile(raw, dtype=np.uint8)[:WIDTH * HEIGHT * 3]
    return data.reshape(HEIGHT, WIDTH, 3)


def upscaled(rgb):
    """The same crop after a 2x round trip: what an upscaled title looks like."""
    raw = os.path.join(OUT, "artcnn-up.rgb")
    small = (WIDTH // int(RATIO), HEIGHT // int(RATIO))
    subprocess.run(
        [FFMPEG, "-hide_banner", "-v", "error", "-f", "rawvideo", "-pix_fmt", "rgb24",
         "-s", f"{WIDTH}x{HEIGHT}", "-i", "-", "-vf",
         f"scale={small[0]}:{small[1]}:flags=lanczos,"
         f"scale={WIDTH}:{HEIGHT}:flags=lanczos",
         "-frames:v", "1", "-pix_fmt", "rgb24", "-f", "rawvideo", "-y", raw],
        input=rgb.tobytes(), check=True)
    return np.fromfile(raw, dtype=np.uint8)[:WIDTH * HEIGHT * 3].reshape(HEIGHT, WIDTH, 3)


def encode(rgb, path):
    """One frame as real video, so mpv's video path applies the shader.

    A still image does not go through the same filter chain (that is what made
    the 0.19 dither test read identically in four modes).
    """
    png = path + ".png"
    Image.fromarray(rgb).save(png)
    subprocess.run(
        [FFMPEG, "-hide_banner", "-v", "error", "-loop", "1", "-i", png,
         "-frames:v", "1", "-c:v", "libx265", "-preset", "ultrafast", "-crf", "6",
         "-pix_fmt", "yuv444p", "-y", path], check=True)


def render(video, shader, png_path):
    lua = os.path.join(OUT, "artcnn-shot.lua")
    os.makedirs(OUT, exist_ok=True)
    with open(lua, "w", encoding="utf-8") as handle:
        handle.write(SHOT_LUA)
    if os.path.exists(png_path):
        os.remove(png_path)
    args = [MPV, "--no-config", "--vo=gpu-next", "--gpu-api=d3d11", "--hwdec=no",
            "--no-osc", "--no-osd-bar", "--osd-level=0", "--no-border",
            "--scale=ewa_lanczos", "--scale-blur=0.981251",
            "--cscale=lanczos", "--dscale=lanczos",
            f"--geometry={WIDTH}x{HEIGHT}", "--ontop=no", "--force-window=yes",
            "--input-default-bindings=no", "--msg-level=all=error",
            "--screenshot-format=png", "--pause=yes",
            f"--script={lua}", f"--script-opts=shot_out={png_path}"]
    if shader:
        args.append("--glsl-shaders=" + shader)
    subprocess.run(args + [video], capture_output=True, timeout=40)
    if not os.path.exists(png_path):
        return None
    picture = Image.open(png_path).convert("RGB")
    if picture.size != (WIDTH, HEIGHT):
        picture = picture.resize((WIDTH, HEIGHT), Image.LANCZOS)
    return np.asarray(picture, dtype=np.float64) / 255.0


def luma(rgb):
    return rgb @ np.array([0.2126, 0.7152, 0.0722])


def high_pass(plane):
    """Detail the eye sees: the frame minus its 3-px box blur."""
    padded = np.pad(plane, 1, mode="edge")
    blur = sum(padded[dy:dy + plane.shape[0], dx:dx + plane.shape[1]]
               for dy in range(3) for dx in range(3)) / 9.0
    return plane - blur


def psnr(a, b):
    mse = float(((a - b) ** 2).mean())
    return 99.0 if mse <= 0 else 10.0 * np.log10(1.0 / mse)


def hf_correlation(a, b):
    """How closely the added detail matches the truth's own detail, not its amount."""
    aa = a - a.mean()
    bb = b - b.mean()
    denom = float(np.sqrt((aa * aa).sum() * (bb * bb).sum()))
    return float((aa * bb).sum() / denom) if denom else float("nan")


def acutance(plane, mask):
    gradient = np.zeros_like(plane)
    gradient[:, 1:-1] = np.abs(plane[:, 2:] - plane[:, :-2])
    return float(gradient[mask].mean()) if mask.any() else float("nan")


def halo(sharp, base, mask, radius=9):
    low = base.copy()
    high = base.copy()
    for dx in range(-radius, radius + 1):
        shifted = np.roll(base, dx, axis=1)
        low = np.minimum(low, shifted)
        high = np.maximum(high, shifted)
    over = np.maximum(sharp - high, 0.0) + np.maximum(low - sharp, 0.0)
    ring = np.zeros_like(mask)
    for dx in range(-6, 7):
        ring |= np.roll(mask, dx, axis=1)
    return float(np.percentile(over[ring & ~mask], 99.0) * 255)


def report(label, image, reference, mask, sim):
    base_luma = luma(reference)
    print(f"  {label}")
    print("  {:>7s}{:>9s}{:>8s}".format("slider", "acut %", "halo"))
    base_acut = acutance(base_luma, mask)
    for slider in SLIDERS:
        sharpened, _ = sim.apply_sharpen(image, slider / 100.0 * MAX_CURVE)
        plane = luma(sharpened)
        print("  {:7d}{:9.1f}{:8.2f}".format(
            slider, (acutance(plane, mask) / base_acut - 1.0) * 100.0,
            halo(plane, base_luma, mask)))


def artcnn_unGuarded(path):
    """A copy of the shipped shader with its WHEN guard deleted.

    ArtCNN is currently skipped whenever the output is not 1.3x the frame, so
    this is the only way to see what it would do to a picture shown at 1:1. Its
    hook still declares a 2x output, so at native size it runs as a supersample:
    refine at double size, then let the video output bring it back.
    """
    with open(ARTCNN, encoding="utf-8") as handle:
        lines = handle.read().splitlines()
    kept = [line for line in lines if not line.startswith("//!WHEN")]
    with open(path, "w", encoding="utf-8") as handle:
        handle.write("\n".join(kept) + "\n")
    return path


def native_mode(sim, clip, seek):
    """ArtCNN at 1:1 against adaptive sharpen at 1:1, both on the real frame."""
    truth_rgb = frame(clip, seek)
    truth = luma(np.asarray(truth_rgb, dtype=np.float64) / 255.0)
    video = os.path.join(OUT, "artcnn-native.mkv")
    encode(truth_rgb, video)
    last_guard = artcnn_unGuarded(os.path.join(OUT, "ArtCNN_always.glsl"))

    plain = render(video, None, os.path.join(OUT, "native-plain.png"))
    refined = render(video, last_guard, os.path.join(OUT, "native-artcnn.png"))
    if plain is None or refined is None:
        print("mpv capture failed")
        return

    mask = np.zeros(plain.shape[:2], dtype=bool)
    gradient = np.zeros(plain.shape[:2])
    plane = luma(plain)
    gradient[:, 1:-1] = np.abs(plane[:, 2:] - plane[:, :-2]) * 0.5
    mask = gradient >= max(np.percentile(gradient, 98.0), 1.0 / 255.0)
    truth_hf = high_pass(truth)
    truth_acut = acutance(truth, mask)

    print(f"frame {os.path.basename(clip)[:34]} @ {seek:g}s, "
          f"{WIDTH}x{HEIGHT} shown at 1:1, ArtCNN forced on")
    print("  {:<26s}{:>9s}{:>9s}{:>9s}{:>9s}".format(
        "chain", "psnr dB", "hf corr", "acut", "halo"))
    rows = [("plain (no sharpen)", plain), ("ArtCNN at 1:1", refined)]
    for slider in (40, 60, 100):
        sharpened, _ = sim.apply_sharpen(plain, slider / 100.0 * MAX_CURVE)
        rows.append((f"sharpen {slider}", sharpened))
    for slider in (60,):
        sharpened, _ = sim.apply_sharpen(refined, slider / 100.0 * MAX_CURVE)
        rows.append((f"ArtCNN + sharpen {slider}", sharpened))
    for label, image in rows:
        row = luma(image)
        print("  {:<26s}{:9.2f}{:9.4f}{:9.3f}{:9.2f}".format(
            label, psnr(row, truth),
            hf_correlation(high_pass(row), truth_hf),
            acutance(row, mask) / truth_acut,
            halo(row, luma(plain), mask)))


def main():
    os.makedirs(OUT, exist_ok=True)
    clip = (sys.argv[sys.argv.index("--clip") + 1] if "--clip" in sys.argv
            else "D:/Downloads/Avatar Fire and Ash 2025 2160p WEB-DL DDP5.1 Atmos SDR H265-AOC.mkv")
    seek = float(sys.argv[sys.argv.index("--seek") + 1]) if "--seek" in sys.argv else 3000.0

    sim = load("adaptive_sharpen_sim",
               os.path.join(ROOT, "bench", "adaptive-sharpen-sim.py"))
    print_truth = "--truth" in sys.argv
    if "--native" in sys.argv:
        os.makedirs(OUT, exist_ok=True)
        native_mode(sim, clip, seek)
        return

    source = frame(clip, seek)
    # ArtCNN is guarded by the output-to-frame ratio (> 1.3x) inside the shader,
    # so the file is encoded at half size and rendered into a 2x window: at 1:1
    # it correctly does nothing, which is what the first run measured.
    half = np.asarray(Image.fromarray(source).resize(
        (WIDTH // 2, HEIGHT // 2), Image.LANCZOS), dtype=np.uint8)
    video = os.path.join(OUT, "artcnn-up.mkv")
    encode(half, video)

    plain = render(video, None, os.path.join(OUT, "artcnn-off.png"))
    refined = render(video, ARTCNN, os.path.join(OUT, "artcnn-on.png"))
    if plain is None or refined is None:
        print("mpv capture failed")
        return

    # Edge mask from the frame the shaders see, so both rows use the same pixels.
    mask = np.zeros(plain.shape[:2], dtype=bool)
    gradient = np.zeros(plain.shape[:2])
    plane = luma(plain)
    gradient[:, 1:-1] = np.abs(plane[:, 2:] - plane[:, :-2]) * 0.5
    mask = gradient >= max(np.percentile(gradient, 99.0), 1.0 / 255.0)
    base_acut = acutance(plane, mask)

    artcnn = luma(refined)
    print(f"frame {os.path.basename(clip)[:34]} @ {seek:g}s, "
          f"{WIDTH}x{HEIGHT}, 2x round trip, mpv gpu-next")
    print(f"  ArtCNN alone: acut {((acutance(artcnn, mask) / base_acut) - 1) * 100:+.1f} %")

    if print_truth:
        # The real 4K frame is the truth; the shaders see a 2x smaller copy of it.
        # Fidelity against that is the only non-taste way to rank the two passes:
        # a sharpener can add acutance by moving away from the picture.
        truth = luma(np.asarray(source, dtype=np.float64) / 255.0)
        truth_hf = high_pass(truth)
        print()
        print("  against the real frame")
        print("  {:<28s}{:>9s}{:>9s}{:>9s}{:>9s}".format(
            "chain", "psnr dB", "hf corr", "acut err", "halo"))
        rows = [("plain upscale", plain)]
        for slider in (40, 60, 100):
            sharpened, _ = sim.apply_sharpen(plain, slider / 100.0 * MAX_CURVE)
            rows.append((f"sharpen {slider}", sharpened))
        rows.append(("ArtCNN", refined))
        for slider in (40, 60, 100):
            sharpened, _ = sim.apply_sharpen(refined, slider / 100.0 * MAX_CURVE)
            rows.append((f"ArtCNN + sharpen {slider}", sharpened))
        for label, image in rows:
            plane = luma(image)
            print("  {:<28s}{:9.2f}{:9.4f}{:9.3f}{:9.2f}".format(
                label,
                psnr(plane, truth),
                hf_correlation(high_pass(plane), truth_hf),
                acutance(plane, mask) / acutance(truth, mask),
                halo(plane, luma(plain), mask)))
    print()
    report("adaptive sharpen on the upscaled frame (no ArtCNN)", plain, plain, mask, sim)
    print()
    report("adaptive sharpen on top of ArtCNN", refined, plain, mask, sim)


if __name__ == "__main__":
    main()
