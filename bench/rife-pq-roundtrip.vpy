# Measures the player's RIFE chain on a 10-bit PQ source without leaving 10-bit
# planes: VapourSynth's own PlaneStats diff the chain against the same frame
# converted straight to 4:4:4, so no output conversion can hide a level shift.
#
# One still frame is looped, so RIFE interpolates identical pairs: every
# difference is colour conversion plus the model's level bias, never motion
# error. RT_MODE selects rife (real interpolation), none (colour-only control)
# or skip (RIFE copy mode, needs a VMAF plugin this build does not ship).
#
# Run from the repository root:
#   $env:VSSCRIPT_PATH="$PWD\dist\vapoursynth\Lib\site-packages\vapoursynth\vsscript.dll"
#   $env:PATH="$PWD\dist\vapoursynth;$env:PATH"; $env:RT_MODE="rife"
#   dist\mpv\mpv.com --no-config --vo=null --vf="vapoursynth=file=bench\rife-pq-roundtrip.vpy" `
#       --start=32 --frames=3 --audio=no --hwdec=no --untimed=yes "<hdr file>"
import os
import vapoursynth as vs

core = vs.core
clip = video_in
OUT = os.environ.get("RT_OUT", "rife-roundtrip.txt")
MODEL_REL = "vapoursynth/Lib/site-packages/vapoursynth/plugins/models/rife-v4.25_ensembleFalse"


def _find_model():
    """RT_MODEL wins; otherwise walk up to the repository root."""
    forced = os.environ.get("RT_MODEL")
    if forced:
        return forced
    here = os.path.dirname(os.path.abspath(globals().get("__file__", os.getcwd())))
    for _ in range(5):
        candidate = os.path.join(here, "SavitarPlayer", "dist", MODEL_REL)
        if os.path.exists(candidate):
            return candidate
        here = os.path.dirname(here)
    raise RuntimeError("set RT_MODEL to the rife-v4.25 model folder")


MODEL = _find_model().replace("\\", "/")
MODE = os.environ.get("RT_MODE", "rife")
# Scale 1.0 on purpose: this measures the colour round trip, not the resample.
still = core.std.Loop(core.std.Trim(clip, first=0, length=1), times=4)
rgb = core.resize.Bicubic(still, format=vs.RGBS, matrix_in_s="2020ncl",
                          range_in_s="limited", range_s="full")
rgb = core.std.AssumeFPS(rgb, fpsnum=60000, fpsden=1001)
if MODE == "none":
    processed = rgb
else:
    processed = core.rife.RIFE(rgb, fps_num=120000, fps_den=1001, model_path=MODEL,
                               gpu_thread=8, uhd=False, sc=True, skip=(MODE == "skip"))
back = core.resize.Bicubic(processed, format=vs.YUV444P10, matrix_s="2020ncl",
                           range_in_s="full", range_s="limited")
# video_in does not forward _Matrix, so every YUV->YUV resize needs matrix_in_s.
src = core.std.Loop(core.resize.Bicubic(still, format=vs.YUV444P10,
                                        matrix_in_s="2020ncl", matrix_s="2020ncl"), times=4)


def log(text):
    with open(OUT, "a") as fh:
        fh.write(text + "\n")


log("MODE %s back=%s src=%s" % (MODE, back.format.name, src.format.name))

diff = core.std.Expr([back, src], ["x y - abs"])
bands = [
    ("all", None),
    ("dark<300", "x 300 < 65535 0 ?"),
    ("mid300-600", "x 300 >= x 600 < and 65535 0 ?"),
    ("bright>600", "x 600 >= 65535 0 ?"),
]
zero = core.std.BlankClip(diff, color=[0, 512, 512])
names = []
clips = []
for name, expr in bands:
    target = diff
    if expr is not None:
        target = core.std.MaskedMerge(zero, diff, core.std.Expr([src], [expr]))
    names.append(name)
    clips.append(core.std.PlaneStats(target))


def show(n, f):
    parts = []
    for i, name in enumerate(names):
        p = f[i].props
        parts.append("%s avg=%.3f max=%d" % (name, p["PlaneStatsAverage"], p["PlaneStatsMax"]))
    log("RTSTAT mode=%s frame=%d %s" % (MODE, n, " | ".join(parts)))
    return f[0]


final = core.std.ModifyFrame(clip=clips[0], clips=clips, selector=show)
# mpv asks a length-changing filter for frames past its end, so loop the result
# long enough to cover the whole timeline (Loop is O(1), no frames are decoded).
final = core.std.Loop(core.std.Trim(final, first=0, length=4), times=10000)
final = core.std.SetFrameProps(final, _Matrix=vs.MATRIX_BT2020_NCL, _ColorRange=vs.RANGE_LIMITED)
final.set_output()
