# RIFE chain for seekbench.ps1: a faithful copy of the script
# RifeFrameGenerator.BuildScript writes for the app's Advanced mode at the
# default tuning (scale 0.65, 8 GPU threads, rife-v4.25_ensembleFalse,
# target = 2x the source rate, cut protection on).
#
# The point of the benchmark is the cost of rebuilding this chain after a seek,
# not the exact colour handling, but keeping it identical means the numbers can
# be compared against playback measurements without a second explanation.
#
# Set SEEKBENCH_MODEL to the model folder; otherwise walk up to the repository
# root from this file (mpv's working directory is not reliable).
import os
import vapoursynth as vs

core = vs.core
clip = video_in
MODEL_REL = "vapoursynth/Lib/site-packages/vapoursynth/plugins/models/rife-v4.25_ensembleFalse"


def _find_model():
    forced = os.environ.get("SEEKBENCH_MODEL")
    if forced:
        return forced
    here = os.path.dirname(os.path.abspath(globals().get("__file__", os.getcwd())))
    for _ in range(5):
        candidate = os.path.join(here, "SavitarPlayer", "dist", MODEL_REL)
        if os.path.exists(candidate):
            return candidate
        here = os.path.dirname(here)
    raise RuntimeError("set SEEKBENCH_MODEL to the rife-v4.25-lite model folder")


MODEL = _find_model().replace("\\", "/")

try:
    src_num = int(clip.fps_num)
    src_den = int(clip.fps_den)
except Exception:
    src_num, src_den = 0, 1
if src_num <= 0 or src_den <= 0:
    src_num, src_den = 24000, 1001

# Cut protection, exactly as the app writes it. The consecutive-frame diff is
# computed over the whole clip; seeking cold pays for the stats lookahead too,
# which is part of the latency being measured.
small = core.resize.Bilinear(clip, 320, 180, format=vs.GRAY16)
diff = core.std.PlaneStats(small, core.std.Trim(small, first=1), prop="VPSc", plane=0)


def neighbour(before):
    if before:
        edge = core.std.Trim(diff, first=0, length=1)
        return core.std.Splice([edge, diff])
    edge = core.std.Trim(diff, first=diff.num_frames - 1, length=1)
    return core.std.Splice([core.std.Trim(diff, first=1), edge])


prev_diff = neighbour(True)
next_diff = neighbour(False)

CUT_FLOOR = 0.15
CUT_RATIO = 0.5
CUT_ALWAYS = 0.35


def mark_scene(n, f):
    out = f[0].copy()
    cur = f[0].props.get("VPScDiff", 1.0)
    prev = f[1].props.get("VPScDiff", 1.0)
    nxt = f[2].props.get("VPScDiff", 1.0)
    isolated = prev < CUT_RATIO * cur and nxt < CUT_RATIO * cur
    is_cut = cur > CUT_ALWAYS or (cur > CUT_FLOOR and isolated)
    out.props["_SceneChangeNext"] = 1 if is_cut else 0
    return out


marked = core.std.ModifyFrame(clip=diff, clips=[diff, prev_diff, next_diff], selector=mark_scene)
marked = core.std.Splice([marked, core.std.Trim(marked, first=marked.num_frames - 1, length=1)])

internal_scale = 0.65
int_w = max(64, int(round(clip.width * internal_scale / 2)) * 2)
int_h = max(64, int(round(clip.height * internal_scale / 2)) * 2)

if clip.format.color_family == vs.RGB:
    rgb = core.resize.Bicubic(clip, int_w, int_h, format=vs.RGBS, range_in_s="limited", range_s="full")
else:
    rgb = core.resize.Bicubic(clip, int_w, int_h, format=vs.RGBS, matrix_in_s="2020ncl", range_in_s="limited", range_s="full")

rgb = core.std.CopyFrameProps(rgb, marked)
rgb = core.std.AssumeFPS(rgb, fpsnum=src_num, fpsden=src_den)

out = core.rife.RIFE(
    rgb,
    fps_num=src_num * 2,
    fps_den=src_den,
    model_path=r"%s" % MODEL,
    gpu_thread=8,
    uhd=False,
    sc=True,
    skip=False,
)

src_fmt = clip.format
if src_fmt.color_family == vs.YUV and (src_fmt.subsampling_w or src_fmt.subsampling_h):
    out_fmt = src_fmt.replace(subsampling_w=0, subsampling_h=0).id
else:
    out_fmt = src_fmt.id

if src_fmt.color_family == vs.RGB:
    out = core.resize.Bicubic(out, format=out_fmt, range_in_s="full", range_s="limited")
else:
    out = core.resize.Bicubic(out, format=out_fmt, matrix_s="2020ncl", range_in_s="full", range_s="limited")

out.set_output()
