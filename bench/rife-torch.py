"""Time the PyTorch (ROCm/CUDA/XPU) RIFE filter against the shipped ncnn one.

    uv run python bench/rife-torch.py --media <clip> --scale 0.65 --reps 2

The shipped `librife.dll` is ncnn + Vulkan. The only way to reach a vendor GPU
backend (ROCm for AMD, CUDA/TensorRT for NVIDIA, XPU for Intel) is the PyTorch
implementation, `vsrife`, which needs a multi-gigabyte framework install. Before
any of that is offered to users as a download, this asks the only question that
matters: is it faster, in the player's own pipeline, on real frames?

Both variants run the same colour path at the same inference scale and convert
back to 4:4:4 at the inference resolution, exactly like
`RifeFrameGenerator.BuildScript`; only the interpolator differs. Wall time is
measured the same way as `rife-bench.ps1`: a two-frame run for startup, then the
window.

The PyTorch side needs a prepared pack directory (`--pack`) holding torch and
vsrife; the script inserts it on `sys.path` inside the filter, which is how a
downloaded compute pack would have to be wired.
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
MODEL = (VS_ROOT / "Lib" / "site-packages" / "vapoursynth" / "plugins" / "models"
         / "rife-v4.25_ensembleFalse")

HEADER = """import vapoursynth as vs
core = vs.core
clip = video_in
src_num = int(clip.fps_num) if clip.fps_num else 30
src_den = int(clip.fps_den) if clip.fps_den else 1
int_w = max(64, int(round(clip.width * {scale} / 2)) * 2)
int_h = max(64, int(round(clip.height * {scale} / 2)) * 2)
src_fmt = clip.format
if src_fmt.color_family == vs.YUV and (src_fmt.subsampling_w or src_fmt.subsampling_h):
    out_fmt = src_fmt.replace(subsampling_w=0, subsampling_h=0).id
else:
    out_fmt = src_fmt.id
"""

NCNN = """rgb = core.resize.Bicubic(clip, int_w, int_h, format=vs.RGBS,
                          matrix_in_s="{matrix}", range_in_s="limited", range_s="full")
rgb = core.std.AssumeFPS(rgb, fpsnum=src_num, fpsden=src_den)
out = core.rife.RIFE(rgb, fps_num=src_num * 2, fps_den=src_den,
                     model_path=r"{model}", gpu_thread={threads}, uhd=False, sc=False, skip=False)
out = core.std.SetFrameProps(out, _Matrix=vs.MATRIX_RGB, _ColorRange=vs.RANGE_FULL)
out = core.resize.Bicubic(out, format=out_fmt, matrix_s="{matrix}",
                          range_in_s="full", range_s="limited")
out.set_output()
"""

TORCH = """sys.path.insert(0, r"{pack}")
from vsrife import rife
# RGBH means vsrife runs its weights in fp16, the closest match to the shipped
# plugin's fp16 storage; RGBS would run it in fp32 and lose on a technicality.
rgb = core.resize.Bicubic(clip, int_w, int_h, format=vs.RGBH,
                          matrix_in_s="{matrix}", range_in_s="limited", range_s="full")
rgb = core.std.AssumeFPS(rgb, fpsnum=src_num, fpsden=src_den)
out = rife(rgb, model="{vs_model}", factor_num=2, factor_den=1, ensemble=False,
           sc=False, auto_download=True, trt=False)
out = core.std.SetFrameProps(out, _Matrix=vs.MATRIX_RGB, _ColorRange=vs.RANGE_FULL)
out = core.resize.Bicubic(out, format=out_fmt, matrix_s="{matrix}",
                          range_in_s="full", range_s="limited")
out.set_output()
"""


def vpy(kind, scale, matrix, threads, pack, vs_model):
    body = "import sys\n" + HEADER.format(scale=scale)
    if kind == "ncnn":
        return body + NCNN.format(matrix=matrix, model=MODEL.as_posix(), threads=threads)
    return body + TORCH.format(matrix=matrix, pack=pack, vs_model=vs_model)


def run(media, start, frames, text, name):
    (MPV_DIR / name).write_text(text, encoding="utf-8")
    args = [str(MPV), "--no-config", "--vo=null", "--hwdec=auto-safe", "--audio=no",
            "--untimed=yes", "--start=%s" % start, "--frames=%d" % frames,
            "--vf=vapoursynth=file=%s:buffered-frames=6:concurrent-frames=4" % name,
            media]
    env = dict(os.environ)
    env["VSSCRIPT_PATH"] = str(VS_ROOT / "Lib" / "site-packages" / "vapoursynth" / "vsscript.dll")
    env["PATH"] = str(VS_ROOT) + os.pathsep + env.get("PATH", "")
    started = time.perf_counter()
    proc = subprocess.run(args, cwd=str(MPV_DIR), env=env,
                          capture_output=True, text=True, errors="replace")
    elapsed = time.perf_counter() - started
    noise = proc.stdout + proc.stderr
    bad = [line.strip() for line in noise.splitlines()
           if any(w in line for w in ("Disabling filter", "Traceback", "Error:",
                                      "failed", "NameError", "ModuleNotFound"))]
    # A filter that segfaults prints nothing at all, so a clean stderr is not
    # evidence of a clean run: the exit code is the only witness.
    return elapsed, bad, noise, proc.returncode


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--media", required=True)
    parser.add_argument("--pack", required=True)
    parser.add_argument("--scale", type=float, default=0.65)
    parser.add_argument("--reps", type=int, default=2)
    parser.add_argument("--start", type=float, default=5.0)
    parser.add_argument("--seconds", type=float, default=4.0)
    parser.add_argument("--gpu-threads", type=int, default=8)
    parser.add_argument("--matrix", default="2020ncl")
    parser.add_argument("--vs-model", default="4.25")
    parser.add_argument("--only", default="")
    args = parser.parse_args()

    out_frames = int(round(args.seconds * 60))
    kinds = ["ncnn", "torch"] if not args.only else [args.only]
    results = {}
    for rep in range(1, args.reps + 1):
        for kind in kinds:
            text = vpy(kind, args.scale, args.matrix, args.gpu_threads, args.pack, args.vs_model)
            name = "_vs-%s.vpy" % kind
            warm, bad, noise, rc = run(args.media, args.start, 2, text, name)
            if bad or rc != 0:
                print("%s failed on the warm-up run (exit %s):" % (kind, rc))
                for line in bad[:8]:
                    print("  " + line)
                return 2
            elapsed, bad, noise, rc = run(args.media, args.start, out_frames, text, name)
            if bad or rc != 0:
                print("%s failed (exit %s):" % (kind, rc))
                for line in bad[:8]:
                    print("  " + line)
                return 2
            per_frame = 1000.0 * max(0.0, elapsed - warm) / (out_frames - 2)
            results.setdefault(kind, []).append(per_frame)
            print("TORCHBENCH[%s rep=%d] exit=%d wall=%.2fs warm=%.2fs frames=%d => %.1f ms/output frame"
                  % (kind, rep, rc, elapsed, warm, out_frames, per_frame))
            (MPV_DIR / name).unlink(missing_ok=True)

    print("\nscale=%s, mean of %d rep(s), %.1f fps target:" % (
        args.scale, args.reps, 60.0))
    base = None
    for kind in kinds:
        value = sum(results[kind]) / len(results[kind])
        if base is None:
            base = value
        print("  %-6s %.1f ms/frame  (%.1f fps, %+.0f %% vs %s)"
              % (kind, value, 1000.0 / max(1e-6, value),
                 100.0 * (value - base) / max(1e-6, base), kinds[0]))
    return 0


if __name__ == "__main__":
    sys.exit(main())
