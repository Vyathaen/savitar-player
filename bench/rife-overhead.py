"""Attribute RIFE frame time to decode, the colour wrapper, and the network.

    uv run python bench/rife-overhead.py --media <clip> --scale 0.65 --reps 2

`rife-bench.ps1` reports one number for a whole script, and its script is not the
one the player runs: the bench upscales the generated frame back to full
resolution with Lanczos, while `RifeFrameGenerator.BuildScript` deliberately
leaves the picture at the inference resolution and lets mpv's GPU scaler finish
the job. So the bench number cannot say how much of the time is the network and
how much is the wrapper around it.

This runs four variants over the same window and the same fps, each measuring
wall time per frame the same way `rife-bench.ps1` does (1.5 s of startup
subtracted):

  decode   no filter at all - the cost of getting frames out of mpv
  wrapper  YUV -> RGBS at the render scale, back to YUV 4:4:4, no RIFE
  rife     the shipped script: colour + downscale, RIFE, colour back
  bench    `rife-bench.ps1`'s script: the same, plus the full-res Lanczos pass

Wrapper and rife run at the source rate's frame count per second of content, so
"ms per source frame" is the comparable column; the network's share is rife minus
wrapper, and the bench-only pass is bench minus rife.
"""

import argparse
import os
import subprocess
import sys
import time
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
DIST = ROOT / "SavitarPlayer" / "dist"
MPV_DIR = DIST / "mpv"
VS_ROOT = DIST / "vapoursynth"
MPV = MPV_DIR / "mpv.com"

HEADER = """import vapoursynth as vs
core = vs.core
clip = video_in
int_w = max(64, int(round(clip.width * {scale} / 2)) * 2)
int_h = max(64, int(round(clip.height * {scale} / 2)) * 2)
"""

COLOUR_IN = """rgb = core.resize.Bicubic(clip, int_w, int_h, format=vs.RGBS,
                          matrix_in_s="{matrix}", range_in_s="limited", range_s="full")
"""

# The shipped script's scene detection: a 320x180 grey probe of consecutive
# frames, copied onto the RGB frames RIFE consumes.
SCENE = """
small = core.resize.Bilinear(rgb, 320, 180, format=vs.GRAY16, matrix_s="{matrix}")
next_small = core.std.Trim(small, first=1)
stats = core.std.PlaneStats(small, next_small, prop="VPSc", plane=0)
def mark_scene(n, f):
    out = f[0].copy()
    diff = f[1].props.get("VPScDiff", 1.0)
    out.props["_SceneChangeNext"] = 1 if (diff > 0.10 or diff < 0.0006) else 0
    return out
marked = core.std.ModifyFrame(clip=small, clips=[small, stats], selector=mark_scene)
rgb = core.std.CopyFrameProps(rgb, marked)
rgb = core.std.SetFrameProps(rgb, _Matrix=vs.MATRIX_RGB, _ColorRange=vs.RANGE_FULL)
"""

COLOUR_OUT = """src_fmt = clip.format
if src_fmt.color_family == vs.YUV and (src_fmt.subsampling_w or src_fmt.subsampling_h):
    out_fmt = src_fmt.replace(subsampling_w=0, subsampling_h=0).id
else:
    out_fmt = src_fmt.id
"""

RIFE = """
rgb = core.std.AssumeFPS(rgb, fpsnum=src_num, fpsden=src_den)
out = core.rife.RIFE(rgb, fps_num=src_num * 2, fps_den=src_den,
                     model_path=r"{model}", gpu_thread={threads}, uhd=False, sc=True, skip=False)
out = core.std.SetFrameProps(out, _Matrix=vs.MATRIX_RGB, _ColorRange=vs.RANGE_FULL)
"""

FINISH_KEEP = """out = core.resize.Bicubic(out, format=out_fmt, matrix_s="{matrix}",
                          range_in_s="full", range_s="limited")
out.set_output()
"""

FINISH_FULL = """out = core.resize.Bicubic(out, format=out_fmt, matrix_s="{matrix}",
                          range_in_s="full", range_s="limited")
out = core.resize.Lanczos(out, clip.width, clip.height, format=out_fmt,
                          matrix_s="{matrix}", range_in_s="full", range_s="limited")
out.set_output()
"""


def vpy(kind, scale, matrix, threads, model):
    if kind == "decode":
        return None
    body = HEADER.format(scale=scale) + COLOUR_IN.format(matrix=matrix)
    if kind == "wrapper":
        body += COLOUR_OUT + "out = rgb\n" + FINISH_KEEP.format(matrix=matrix)
        return body
    body += "src_num = int(clip.fps_num) if clip.fps_num else 30\n"
    body += "src_den = int(clip.fps_den) if clip.fps_den else 1\n"
    body += SCENE.format(matrix=matrix)
    body += RIFE.format(model=model, threads=threads)
    body += COLOUR_OUT
    body += (FINISH_KEEP if kind == "rife" else FINISH_FULL).format(matrix=matrix)
    return body


def run(media, start, frames, script_text, name):
    args = [str(MPV), "--no-config", "--vo=null", "--hwdec=auto-safe", "--audio=no",
            "--untimed=yes", "--start=%s" % start, "--frames=%d" % frames]
    if script_text is not None:
        (MPV_DIR / name).write_text(script_text, encoding="utf-8")
        # mpv's filter takes the file name with its extension (rife-bench.ps1
        # does the same); dropping ".vpy" here was the first failure of this
        # harness and it looks like a script error, not a path error.
        args.append("--vf=vapoursynth=file=%s:buffered-frames=6:concurrent-frames=4" % name)
    args.append(media)
    env = dict(os.environ)
    env["VSSCRIPT_PATH"] = str(VS_ROOT / "Lib" / "site-packages" / "vapoursynth" / "vsscript.dll")
    env["PATH"] = str(VS_ROOT) + os.pathsep + env.get("PATH", "")
    started = time.perf_counter()
    proc = subprocess.run(args, cwd=str(MPV_DIR), env=env,
                          capture_output=True, text=True, errors="replace")
    elapsed = time.perf_counter() - started
    noise = proc.stdout + proc.stderr
    bad = [line.strip() for line in noise.splitlines()
           if any(w in line for w in ("Disabling filter", "Traceback", "Error", "failed"))]
    return elapsed, bad


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--media", required=True)
    parser.add_argument("--scale", type=float, default=0.65)
    parser.add_argument("--reps", type=int, default=2)
    parser.add_argument("--start", type=float, default=5.0)
    parser.add_argument("--seconds", type=float, default=4.0)
    parser.add_argument("--gpu-threads", type=int, default=8)
    parser.add_argument("--matrix", default="2020ncl")
    args = parser.parse_args()

    model = (VS_ROOT / "Lib" / "site-packages" / "vapoursynth" / "plugins" / "models"
             / "rife-v4.25_ensembleFalse").as_posix()
    src_frames = int(round(args.seconds * 30))
    # mpv's startup (decode open, Vulkan init in the RIFE variants) is not frame
    # time, and --vo=null is fast enough that the old fixed 1.5 s subtraction
    # went negative. So each variant is timed twice: once for the window, once
    # for two frames, and only the difference is divided by the frame count.
    rows = {}
    for rep in range(1, args.reps + 1):
        for kind in ("decode", "wrapper", "rife", "bench"):
            frames = src_frames * 2 if kind in ("rife", "bench") else src_frames
            text = vpy(kind, args.scale, args.matrix, args.gpu_threads, model)
            name = "_overhead-%s.vpy" % kind
            warm, bad = run(args.media, args.start, 2, text, name)
            if bad:
                print("%s failed:" % kind)
                for line in bad[:6]:
                    print("  " + line)
                return 2
            elapsed, bad = run(args.media, args.start, frames, text, name)
            if bad:
                print("%s failed:" % kind)
                for line in bad[:6]:
                    print("  " + line)
                return 2
            steady = max(0.0, elapsed - warm)
            per_out = 1000.0 * steady / max(1, frames - 2)
            per_src = per_out * (2 if kind in ("rife", "bench") else 1)
            rows.setdefault(kind, []).append((steady, per_out, per_src))
            print("OVERHEAD[%s rep=%d] wall=%.2fs warm=%.2fs frames=%d => %.1f ms/output, %.1f ms/source"
                  % (kind, rep, elapsed, warm, frames, per_out, per_src))

    print("\nscale=%s gpu_thread=%d, mean of %d rep(s):" % (args.scale, args.gpu_threads, args.reps))
    print("| Variant | ms/source frame | share |")
    print("|---|---|---|")
    base = None
    for kind in ("decode", "wrapper", "rife", "bench"):
        if kind not in rows:
            continue
        value = sum(r[2] for r in rows[kind]) / len(rows[kind])
        if base is None:
            base = value
        print("| %s | %.1f | %+.1f vs decode |" % (kind, value, value - base))
    if "rife" in rows and "wrapper" in rows:
        w = sum(r[2] for r in rows["wrapper"]) / len(rows["wrapper"])
        r_ = sum(r[2] for r in rows["rife"]) / len(rows["rife"])
        d = sum(r[2] for r in rows["decode"]) / len(rows["decode"])
        print("\nnetwork = rife - wrapper = %.1f ms/source frame; wrapper = %.1f; decode = %.1f"
              % (r_ - w, w - d, d))
    if "rife" in rows and "bench" in rows:
        r_ = sum(r[2] for r in rows["rife"]) / len(rows["rife"])
        b = sum(r[2] for r in rows["bench"]) / len(rows["bench"])
        print("bench-only full-res Lanczos pass = %.1f ms/source frame (%.0f %% of the bench number)"
              % (b - r_, 100.0 * (b - r_) / b))
    for kind in rows:
        (MPV_DIR / ("_overhead-%s.vpy" % kind)).unlink(missing_ok=True)
    return 0


if __name__ == "__main__":
    sys.exit(main())
