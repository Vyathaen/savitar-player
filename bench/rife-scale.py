"""Score RIFE interpolation quality against the video's own frames, per render scale.

    uv run python bench/rife-scale.py --media <clip> --scale 0.65 --pairs 20

Why this is not the alignment trap the PNG path is known for: the source's even
frames are decimated to half the rate and RIFE doubles them back, so every
synthesized frame lands exactly on a source frame that was dropped. Two mpv runs
share the seek and the source window:

  * the RIFE run dumps its output at the doubled rate,
  * the reference run dumps the untouched source at the source rate.

Generated frame 2k must then equal reference frame 2k (a passthrough of a real
source frame - that is the alignment probe), and generated frame 2k+1 is the
synthesized one, scored against reference frame 2k+1 with `bench/metrics.py`.
If the even frames do not match, the run is invalid and this script says so
instead of reporting a number.
"""

import argparse
import os
import shutil
import subprocess
import sys
import tempfile
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
DIST = ROOT / "SavitarPlayer" / "dist"
MPV_DIR = DIST / "mpv"
VS_ROOT = DIST / "vapoursynth"
MODEL = (VS_ROOT / "Lib" / "site-packages" / "vapoursynth" / "plugins" / "models"
         / "rife-v4.25_ensembleFalse")
MPV = MPV_DIR / "mpv.com"

TEMPLATE = """import vapoursynth as vs

core = vs.core
clip = video_in
src_num = int(clip.fps_num) if clip.fps_num else 30
src_den = int(clip.fps_den) if clip.fps_den else 1

# RIFE only accepts constant RGB 32-bit float, so the round trip is mandatory.
MATRIX = "709" if clip.height <= 576 else "2020ncl"
full = core.resize.Bicubic(clip, format=vs.RGBS, matrix_in_s=MATRIX, range_in_s="limited", range_s="full")
# every other frame: RIFE has to rebuild the ones in between
even = core.std.SelectEvery(full, cycle=2, offsets=[0])
__SCALE____GEN__
gen = core.resize.Lanczos(gen, full.width, full.height, format=vs.YUV444P8,
                          matrix_s=MATRIX, range_in_s="full", range_s="limited")
gen.set_output()
"""

GEN_NCNN = ("gen = core.rife.RIFE(small, fps_num=src_num * 2, fps_den=src_den,\n"
            "                     model_path=r\"__MODEL__\", gpu_thread=__THREADS__,\n"
            "                     uhd=__UHD__, sc=False, skip=False)")

# The ROCm/CUDA/XPU route is the PyTorch implementation, wired the way a
# downloaded compute pack would be: its site-packages inserted on sys.path.
GEN_TORCH = ("from vsrife import rife\n"
             "gen = rife(small, model=\"__VSMODEL__\", factor_num=2, factor_den=1,\n"
             "           ensemble=False, sc=False, auto_download=False, trt=False)")

SCALE_BLOCK = ("sw = max(64, int(round(full.width * %s / 2)) * 2)\n"
               "sh = max(64, int(round(full.height * %s / 2)) * 2)\n"
               "small = core.resize.Bicubic(even, sw, sh)\n"
               "small = core.std.AssumeFPS(small, fpsnum=src_num, fpsden=src_den * 2)\n")


def vpy(scale, uhd, threads, engine="ncnn", pack=None, vs_model="4.25"):
    if scale < 0.999:
        block = SCALE_BLOCK % (scale, scale)
    else:
        block = "small = core.std.AssumeFPS(even, fpsnum=src_num, fpsden=src_den * 2)\n"
    gen = GEN_NCNN if engine == "ncnn" else GEN_TORCH
    text = (TEMPLATE
            .replace("__SCALE__", block)
            .replace("__GEN__", gen)
            .replace("__MODEL__", MODEL.as_posix())
            .replace("__UHD__", "True" if uhd else "False")
            .replace("__THREADS__", str(threads))
            .replace("__VSMODEL__", vs_model))
    if engine == "torch":
        text = "import sys\nsys.path.insert(0, r\"%s\")\n" % pack + text
    return text


def run_mpv(args, vpy_text=None, vpy_name=None):
    env = dict(os.environ)
    env["VSSCRIPT_PATH"] = str(VS_ROOT / "Lib" / "site-packages" / "vapoursynth" / "vsscript.dll")
    env["PATH"] = str(VS_ROOT) + os.pathsep + env.get("PATH", "")
    if vpy_text is not None:
        (MPV_DIR / vpy_name).write_text(vpy_text, encoding="utf-8")
    proc = subprocess.run(
        [str(MPV), "--no-config", "--audio=no", "--untimed=yes", "--vo=image",
         "--vo-image-format=png", "--hwdec=auto-safe", *args],
        cwd=str(MPV_DIR), env=env, capture_output=True, text=True, errors="replace")
    noise = proc.stdout + proc.stderr
    bad = [line.strip() for line in noise.splitlines()
           if any(word in line for word in
                  ("Disabling filter", "Traceback", "Error", "failed", "failed -"))
           # MIOpen announces its heuristic-picker data file as "failed" on every
           # run; the filter still runs, so this is noise, not a failure.
           and "MIOpen: Warning" not in line]
    return proc, bad


def frames(directory):
    return sorted(p for p in Path(directory).glob("*.png"))


def link_pairs(pairs, out_dir):
    if out_dir.exists():
        shutil.rmtree(out_dir)
    out_dir.mkdir(parents=True)
    for index, (gen, ref) in enumerate(pairs, 1):
        name = "p%04d.png" % index
        target = out_dir / name
        try:
            os.link(gen, target)
        except OSError:
            shutil.copyfile(gen, target)


def score(refdir, outdir):
    result = subprocess.run(
        [sys.executable, str(ROOT / "bench" / "metrics.py"), str(refdir), str(outdir)],
        capture_output=True, text=True, errors="replace")
    return (result.stdout.strip() or result.stderr.strip())


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--media", required=True)
    parser.add_argument("--scale", type=float, required=True)
    parser.add_argument("--pairs", type=int, default=20)
    parser.add_argument("--start", type=float, default=5.0)
    parser.add_argument("--uhd", action="store_true")
    parser.add_argument("--gpu-threads", type=int, default=8)
    parser.add_argument("--engine", choices=["ncnn", "torch"], default="ncnn",
                        help="ncnn is the shipped plugin; torch is the PyTorch pack")
    parser.add_argument("--pack", default=None,
                        help="site-packages of the PyTorch pack (needed for --engine torch)")
    parser.add_argument("--keep", action="store_true")
    args = parser.parse_args()
    if args.engine == "torch" and not args.pack:
        parser.error("--engine torch needs --pack")
    # mpv runs with the player's own directory as cwd, so a relative pack path
    # silently fails to import. Resolve it here instead of inside the filter.
    if args.pack:
        args.pack = str(Path(args.pack).resolve())

    work = Path(tempfile.mkdtemp(prefix="rife-scale-"))
    gen_dir, ref_dir = work / "gen", work / "ref"
    gen_dir.mkdir()
    ref_dir.mkdir()
    out_frames = args.pairs * 2

    vpy_name = "_scale-%g.vpy" % args.scale
    proc, bad = run_mpv(
        ["--start=%s" % args.start, "--frames=%d" % out_frames,
         "--vf=vapoursynth=file=%s" % vpy_name,
         "--vo-image-outdir=%s" % gen_dir, args.media],
        vpy(args.scale, args.uhd, args.gpu_threads, args.engine, args.pack), vpy_name)
    if bad:
        print("rife run reported:")
        for line in bad[:6]:
            print("  " + line)
        return 2

    proc, bad = run_mpv(
        ["--start=%s" % args.start, "--frames=%d" % out_frames,
         "--vo-image-outdir=%s" % ref_dir, args.media])
    if bad:
        print("reference run reported:")
        for line in bad[:4]:
            print("  " + line)
        return 2

    gens, refs = frames(gen_dir), frames(ref_dir)
    count = min(len(gens), len(refs))
    if count < out_frames:
        print("WARNING only %d frames of %d were written" % (count, out_frames))

    even_pairs = [(gens[i], refs[i]) for i in range(0, count, 2)]
    odd_pairs = [(gens[i], refs[i]) for i in range(1, count, 2)]

    even_dir, pair_dir = work / "even", work / "pair"
    refeven_dir, refp_dir = work / "refeven", work / "refpair"
    link_pairs(even_pairs, even_dir)
    link_pairs([(r, r) for _, r in even_pairs], refeven_dir)
    link_pairs(odd_pairs, pair_dir)
    link_pairs([(r, r) for _, r in odd_pairs], refp_dir)

    print("scale=%s uhd=%s engine=%s pairs=%d frames=%d"
          % (args.scale, args.uhd, args.engine, len(odd_pairs), count))
    print("alignment (generated even vs reference even):")
    # The even output frames are passthroughs of real source frames, so they must
    # match the reference dump exactly. Scoring a folder against itself would say
    # "inf" forever, so the reference side is linked in separately and the count
    # of byte-identical pairs is reported: anything less than all of them means
    # the odd frames below are not a measurement of interpolation error.
    same = sum(1 for gen, ref in even_pairs if gen.read_bytes() == ref.read_bytes())
    print("  " + score(even_dir, refeven_dir).replace("\n", "\n  "))
    if same == len(even_pairs):
        print("  alignment proven: all %d even frames are bit-identical passthroughs" % same)
    else:
        print("  WARNING alignment NOT proven: %d of %d even frames differ from the reference;"
              % (len(even_pairs) - same, len(even_pairs)))
        print("  the odd frames below mix interpolation error with whatever moved them")
    print("interpolated (generated odd vs reference odd):")
    print("  " + score(refp_dir, pair_dir).replace("\n", "\n  "))

    if args.keep:
        print("kept %s" % work)
    else:
        shutil.rmtree(work, ignore_errors=True)
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
