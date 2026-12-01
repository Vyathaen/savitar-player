using System.Globalization;
using System.IO;
using System.Text;

namespace SavitarPlayer.Services;

/// <summary>
/// Writes the per-playback VapourSynth script that drives RIFE through the
/// bundled portable runtime. The script converts to RGB float, lets RIFE
/// synthesize arbitrary intermediate timesteps from the original frames
/// (never by chaining generated frames), then converts back to the source
/// colour space so mpv can present the result untouched.
/// </summary>
public static class RifeFrameGenerator
{
    private const string ModelFolder = "rife-v4.25_ensembleFalse";

    public static string RuntimeRoot => Path.Combine(AppContext.BaseDirectory, "vapoursynth");

    public static string GetVsscriptPath(string runtimeRoot)
        => Path.Combine(runtimeRoot, "Lib", "site-packages", "vapoursynth", "vsscript.dll");

    public static string GetModelPath(string runtimeRoot)
        => Path.Combine(
            runtimeRoot,
            "Lib",
            "site-packages",
            "vapoursynth",
            "plugins",
            "models",
            ModelFolder);

    /// <summary>
    /// True when Quality can run at all. The Vulkan path needs the bundled
    /// plugin and the 4.25 ncnn model; the PyTorch path needs the same
    /// VapourSynth host but ships its interpolator in the compute pack instead
    /// (vsrife plus the 4.25 weights).
    /// </summary>
    public static bool IsAvailable(
        string? runtimeRoot = null,
        ComputePackEngine runtime = ComputePackEngine.None,
        string? packRoot = null)
    {
        runtimeRoot ??= RuntimeRoot;
        if (runtime != ComputePackEngine.None)
        {
            return File.Exists(GetVsscriptPath(runtimeRoot)) &&
                   !string.IsNullOrWhiteSpace(packRoot) &&
                   File.Exists(Path.Combine(packRoot!, "torch", "__init__.py")) &&
                   File.Exists(Path.Combine(
                       packRoot!, "vsrife", "models", "flownet_v4.25.pkl"));
        }

        var model = GetModelPath(runtimeRoot);
        return File.Exists(GetVsscriptPath(runtimeRoot)) &&
               File.Exists(Path.Combine(
                   runtimeRoot,
                   "Lib",
                   "site-packages",
                   "vapoursynth",
                   "plugins",
                   "librife.dll")) &&
               File.Exists(Path.Combine(model, "flownet.bin")) &&
               File.Exists(Path.Combine(model, "flownet.param"));
    }

    public static string WriteScript(
        RifeTuning tuning,
        double targetFps,
        double sourceFps,
        string? colorMatrix,
        string? colorRange,
        int sourceMultiple = 0,
        string? runtimeRoot = null)
    {
        var script = BuildScript(
            tuning, targetFps, sourceFps, colorMatrix, colorRange, sourceMultiple, runtimeRoot);
        var directory = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "SavitarPlayer");
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "frame-generation.vpy");
        File.WriteAllText(path, script, new UTF8Encoding(false));
        return path;
    }

    public static string BuildScript(
        RifeTuning tuning,
        double targetFps,
        double sourceFps,
        string? colorMatrix,
        string? colorRange,
        int sourceMultiple = 0,
        string? runtimeRoot = null,
        ComputePackEngine runtime = ComputePackEngine.None,
        string? packRoot = null,
        VulkanDeviceInfo? device = null)
    {
        runtimeRoot ??= RuntimeRoot;

        if (runtime != ComputePackEngine.None && !string.IsNullOrWhiteSpace(packRoot))
        {
            return BuildTorchScript(
                tuning, targetFps, sourceFps, colorMatrix, colorRange, sourceMultiple, packRoot!,
                device);
        }

        var fpsNum = Math.Max(1, (int)Math.Round(targetFps * 1000));
        var fpsDen = 1000;
        // 2, 3 or 4 for the source-multiple presets; 0 when the rate is the
        // display refresh instead (Match Display Hz).
        var targetMultiple = sourceMultiple >= 2
            ? Math.Min(sourceMultiple, FrameGenerationPlanner.MaxFactor)
            : 0;
        var (sourceNum, sourceDen) = RationalizeSourceFps(sourceFps);
        var matrix = MapMatrix(colorMatrix);
        var range = string.Equals(colorRange, "full", StringComparison.OrdinalIgnoreCase)
            ? "full"
            : "limited";
        var modelPath = GetModelPath(runtimeRoot).Replace('\\', '/');
        var gpuThreads = tuning.Threads;
        var skip = GetTuningBool("SAVITAR_RIFE_SKIP", false);
        var deviceIndex = tuning.DeviceIndex;
        var gpuArgument = deviceIndex >= 0
            ? "    gpu_id=" + deviceIndex.ToString(CultureInfo.InvariantCulture) + ",\n"
            : string.Empty;
        var internalScaleText = RifeTuningService.ClampScale(tuning.Scale)
            .ToString("0.####", CultureInfo.InvariantCulture);

        return $"""
import vapoursynth as vs

core = vs.core
clip = video_in

# The source rate is carried as an exact rational, and the target is a whole
# multiple of it. That is what puts every second (or third, or fourth) output
# frame exactly on a source frame's timestamp, so the real frames pass through
# untouched and only the gaps are synthesized. A rate rounded to a decimal - or
# a fraction of the display refresh, which is not a multiple of the source -
# drifts off that grid and makes RIFE synthesize the real frames as well, at a
# higher GPU cost and with the model's small level bias on every frame.
try:
    src_num = int(clip.fps_num)
    src_den = int(clip.fps_den)
except Exception:
    src_num, src_den = 0, 1
if src_num <= 0 or src_den <= 0:
    src_num = {sourceNum.ToString(CultureInfo.InvariantCulture)}
    src_den = {sourceDen.ToString(CultureInfo.InvariantCulture)}

# Strict cut protection, in two tiers. A real cut is normally an ISOLATED spike:
# the consecutive-frame difference jumps, then collapses on both neighbouring
# pairs. Fast motion and fades are sustained plateaus instead - one shot in this
# film holds 0.098-0.128 for 86 consecutive frames - and a flat 0.10 threshold
# turned that plateau into 59 duplicated output frames (measured directly: RIFE
# emits the source frame twice for every flagged pair). A duplicate is not a
# dropped frame, so the drop counter stays at zero while the picture judders at
# roughly 10 Hz; that is the reported stutter in fast-motion shots.
#
# Requiring the spike to stand alone on both sides rejects plateaus by
# construction, because inside a plateau the neighbours are as large as the
# spike. That test alone is too strict for a rapid montage, where two real cuts
# land on consecutive boundaries and each inflates the other's neighbour, so
# anything above CUT_ALWAYS is taken as a cut regardless of its neighbours. In
# the 4K test film only 36 boundaries of 283,893 exceed 0.35 and every one is a
# real cut. Near-identical pairs are deliberately NOT passed through: RIFE's
# interpolated frames carry a tiny level bias, so mixing passthrough frames with
# interpolated ones makes dark fades pop (visible flicker on the OLED demo).
# Interpolating a duplicate pair reproduces the same image, so it needs no
# special case.
small = core.resize.Bilinear(clip, 320, 180, format=vs.GRAY16)
# diff[i] is how different source frame i is from frame i+1; the two shifted
# copies below re-index it so one frame sees its neighbours as well.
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
# The difference clip is one frame shorter than the source, so repeat its last
# result to keep the properties aligned with the RGB clip frame for frame.
marked = core.std.Splice([marked, core.std.Trim(marked, first=marked.num_frames - 1, length=1)])

# Inference runs at {internalScaleText} of the source size. Resizing and
# converting to RGB float in a single pass avoids materialising a full-resolution
# float frame pair. The output stays at the inference resolution and is restored
# by mpv's GPU scaler. Even dimensions keep the ratio exact.
internal_scale = {internalScaleText}
int_w = max(64, int(round(clip.width * internal_scale / 2)) * 2)
int_h = max(64, int(round(clip.height * internal_scale / 2)) * 2)

if clip.format.color_family == vs.RGB:
    rgb = core.resize.Bicubic(clip, int_w, int_h, format=vs.RGBS, range_in_s="{range}", range_s="full")
else:
    rgb = core.resize.Bicubic(clip, int_w, int_h, format=vs.RGBS, matrix_in_s="{matrix}", range_in_s="{range}", range_s="full")

rgb = core.std.CopyFrameProps(rgb, marked)
rgb = core.std.AssumeFPS(rgb, fpsnum=src_num, fpsden=src_den)

# RIFE estimates forward and backward flow, warps both directions, and blends
# them with its learned occlusion mask. fps_num/fps_den define the presentation
# rate; the plugin synthesizes each timestep from the original master frames.
target_multiple = {targetMultiple.ToString(CultureInfo.InvariantCulture)}
if target_multiple >= 2:
    out_num = src_num * target_multiple
    out_den = src_den
else:
    out_num = {fpsNum.ToString(CultureInfo.InvariantCulture)}
    out_den = {fpsDen.ToString(CultureInfo.InvariantCulture)}

out = core.rife.RIFE(
    rgb,
    fps_num=out_num,
    fps_den=out_den,
    model_path=r"{modelPath}",
{gpuArgument}    gpu_thread={gpuThreads.ToString(CultureInfo.InvariantCulture)},
    uhd=False,
    sc=True,
    skip={PythonBool(skip)},
)

# Output at 4:4:4 when the source is YUV. The model works in RGB at the
# internal resolution, so its chroma is full-resolution there; subsampling to
# 4:2:0 on the way out throws half of it away before mpv upscales the frame,
# and the 4:2:0 chroma pass is also the slower of the two conversions
# (measured at 0.65x of 4K: 5.8 ms/frame for 4:2:0, 2.8 ms/frame for 4:4:4).
# Grey and RGB sources keep their own format.
src_fmt = clip.format
if src_fmt.color_family == vs.YUV and (src_fmt.subsampling_w or src_fmt.subsampling_h):
    # replace() derives the full-chroma format at the source's own depth, so
    # 8/10/12/16-bit and the odd API4 depths all keep working.
    out_fmt = src_fmt.replace(subsampling_w=0, subsampling_h=0).id
else:
    out_fmt = src_fmt.id

# Stay at the inference resolution. mpv upscales with --scale=lanczos on the
# GPU; a full-resolution Lanczos pass inside VapourSynth costs about 7 ms/frame
# and would drop playback below the target. (The resize is only a colour-space
# conversion now, no dimension change.)
if src_fmt.color_family == vs.RGB:
    out = core.resize.Bicubic(out, format=out_fmt, range_in_s="full", range_s="{range}")
else:
    out = core.resize.Bicubic(out, format=out_fmt, matrix_s="{matrix}", range_in_s="full", range_s="{range}")

out.set_output()
""";
    }

    /// <summary>
    /// The same colour path as the Vulkan script, with the compute pack's
    /// PyTorch interpolator in place of the ncnn plugin.
    ///
    /// Different in three ways that matter: the pack is inserted on
    /// <c>sys.path</c> here, inside the filter, so the player's own runtime is
    /// untouched; the clip is converted to <c>RGBH</c> because vsrife runs fp16
    /// weights in half precision and <c>RGBS</c> would double the cost; and
    /// <c>auto_download</c> is off, because a zero-byte model placeholder in a
    /// trimmed interpreter crashes instead of downloading (the reason the pack
    /// ships the 4.25 weights).
    ///
    /// Scene cuts are marked by the player's own detector (<see cref="BuildScript"/>'s
    /// <c>_SceneChangeNext</c> block, same thresholds) and vsrife is told to use
    /// those properties (<c>sc_threshold=None</c>) instead of calling
    /// <c>misc.SCDetect</c>, which needs the miscfilters plugin the portable
    /// runtime does not ship. That plugin would add a binary plus a licence to
    /// every install to compute a property this script already sets from core
    /// filters, so it is not bundled.
    ///
    /// The presentation rate is passed as an exact rational (<c>fps_num</c>/
    /// <c>fps_den</c>), which vsrife multiplies into a whole factor from its own
    /// clip rate - the same grid rule as the Vulkan path, so real frames pass
    /// through untouched.
    /// </summary>
    public static string BuildTorchScript(
        RifeTuning tuning,
        double targetFps,
        double sourceFps,
        string? colorMatrix,
        string? colorRange,
        int sourceMultiple,
        string packRoot,
        VulkanDeviceInfo? device = null)
    {
        var (factorNum, factorDen) = sourceMultiple >= 2
            ? (Math.Min(sourceMultiple, FrameGenerationPlanner.MaxFactor), 1)
            : TorchFactor(targetFps, sourceFps);
        var (sourceNum, sourceDen) = RationalizeSourceFps(sourceFps);
        var matrix = MapMatrix(colorMatrix);
        var range = string.Equals(colorRange, "full", StringComparison.OrdinalIgnoreCase)
            ? "full"
            : "limited";
        var internalScaleText = RifeTuningService.ClampScale(tuning.Scale)
            .ToString("0.####", CultureInfo.InvariantCulture);
        var packPath = packRoot.Replace('\\', '/');
        // The plan pins the plugin to a Vulkan device by ordinal; PyTorch has its
        // own list. Hand over the identifiers so the script can resolve the same
        // silicon instead of assuming device 0: the PCI address and the PCI IDs
        // identify the card, the name only identifies the model.
        var planDeviceIndex = tuning.DeviceIndex;
        if (planDeviceIndex >= 0)
            device ??= VulkanProbe.Selected;
        var planDeviceName = PythonLiteral(device?.Name ?? string.Empty);
        var vendorIdText = (device?.VendorId ?? 0).ToString(CultureInfo.InvariantCulture);
        var deviceIdText = (device?.DeviceId ?? 0).ToString(CultureInfo.InvariantCulture);
        var pciDomainText = (device?.PciDomain ?? -1).ToString(CultureInfo.InvariantCulture);
        var pciBusText = (device?.PciBus ?? -1).ToString(CultureInfo.InvariantCulture);
        var pciDeviceText = (device?.PciDevice ?? -1).ToString(CultureInfo.InvariantCulture);
        var planIsDiscreteText = device?.DeviceType == 2 ? "True" : "False";

        return $"""
import sys
import vapoursynth as vs

core = vs.core
clip = video_in

# The compute pack is a plain folder of packages. It goes on sys.path here,
# inside the filter, so nothing about the player's own runtime changes.
PACK = r"{packPath}"
if PACK not in sys.path:
    sys.path.insert(0, PACK)

from vsrife import rife

try:
    src_num = int(clip.fps_num)
    src_den = int(clip.fps_den)
except Exception:
    src_num, src_den = 0, 1
if src_num <= 0 or src_den <= 0:
    src_num = {sourceNum.ToString(CultureInfo.InvariantCulture)}
    src_den = {sourceDen.ToString(CultureInfo.InvariantCulture)}

# Cut protection, the same detector the Vulkan script uses. vsrife needs one
# thing from a scene-change clip - the _SceneChangeNext property - and its own
# source of it is misc.SCDetect, which lives in the miscfilters plugin this
# runtime does not ship. Setting the property here needs no plugin at all:
# a real cut is an isolated spike in the frame difference, fast motion is a
# sustained plateau, and a duplicate output frame at a cut is cheaper than one
# blended frame across it.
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
    out.props["_SceneChangeNext"] = 1 if (cur > CUT_ALWAYS or (cur > CUT_FLOOR and isolated)) else 0
    return out

marked = core.std.ModifyFrame(clip=diff, clips=[diff, prev_diff, next_diff], selector=mark_scene)
# diff is one frame shorter than the source, so its last result is repeated to
# keep the properties aligned with the RGB clip frame for frame.
marked = core.std.Splice([marked, core.std.Trim(marked, first=marked.num_frames - 1, length=1)])

internal_scale = {internalScaleText}
int_w = max(64, int(round(clip.width * internal_scale / 2)) * 2)
int_h = max(64, int(round(clip.height * internal_scale / 2)) * 2)

# RGBH: vsrife runs its fp16 weights in half precision. Resizing and
# converting in one pass avoids a full-resolution float frame pair.
if clip.format.color_family == vs.RGB:
    rgb = core.resize.Bicubic(clip, int_w, int_h, format=vs.RGBH, range_in_s="{range}", range_s="full")
else:
    rgb = core.resize.Bicubic(clip, int_w, int_h, format=vs.RGBH, matrix_in_s="{matrix}", range_in_s="{range}", range_s="full")

rgb = core.std.CopyFrameProps(rgb, marked)
rgb = core.std.AssumeFPS(rgb, fpsnum=src_num, fpsden=src_den)

# The factor is a simple fraction by construction: vsrife builds its output by
# interleaving factor_num copies, so an exact ratio like 60/23.976 (501/200)
# would ask for 501 copies per frame and be refused. The player's Rate control
# already snaps to the nearest simple factor for this engine.
# The plan pins the Vulkan plugin to one physical device, but PyTorch numbers
# devices in its own list and on a two-GPU machine the two orders disagree - the
# pack would run on a card the engine row never named. Names are not an identity:
# an AMD APU and an AMD dGPU are both "AMD Radeon ...", and token matching is a
# guess. The PCI address is the identity both enumerations really expose, so it is
# tried first; the name is a last resort, and an integrated device is never taken
# for the discrete one the plan pinned.
VENDOR_ID = {vendorIdText}
DEVICE_ID = {deviceIdText}
PCI_DOMAIN = {pciDomainText}
PCI_BUS = {pciBusText}
PCI_DEVICE = {pciDeviceText}
PLAN_DEVICE_INDEX = {planDeviceIndex}
PLAN_DEVICE_NAME = "{planDeviceName}"
PLAN_IS_DISCRETE = {planIsDiscreteText}

# Imported once, at module level: the helpers below are plain functions and a
# `torch` imported inside _pick_device is local to it - every property read
# raised NameError and the match silently fell back to the ordinal.
import torch

_NAMED_ERROR = [""]

def _describable(i):
    # "Can torch answer for this device at all?" - the bare properties query,
    # before any attribute is asked for, because a missing gcnArchName on CUDA is
    # not the same thing as a device torch refuses to describe.
    try:
        torch.cuda.get_device_properties(i)
        return True
    except Exception:
        try:
            torch.cuda.init()
            torch.cuda.get_device_properties(i)
            return True
        except Exception as exc:
            _NAMED_ERROR[0] = "%s: %s" % (type(exc).__name__, exc)
            return False

def _props(i, attr, default=None):
    # get_device_properties raises until the CUDA/HIP context exists, and inside
    # a VapourSynth filter it does not exist yet - every attribute read as absent
    # and the match fell through to the ordinal. Initialise, then try again, and
    # keep the reason so a machine that cannot be asked says so in the log.
    try:
        return getattr(torch.cuda.get_device_properties(i), attr)
    except Exception as first:
        try:
            torch.cuda.init()
            return getattr(torch.cuda.get_device_properties(i), attr)
        except Exception as second:
            _NAMED_ERROR[0] = "%s: %s (after %s)" % (type(second).__name__, second, first)
            return default

def _name_of(i):
    name = _props(i, "name", "")
    if name:
        return name
    try:
        return torch.cuda.get_device_name(i)
    except Exception:
        return "device %d" % i

def _pci_of(i):
    # torch exposes the PCI address on both backends (HIP and CUDA). A missing
    # attribute is "unknown", not "0000:00:00.0".
    domain = _props(i, "pci_domain_id", None)
    bus = _props(i, "pci_bus_id", None)
    device = _props(i, "pci_device_id", None)
    if bus is None or device is None:
        return None
    return (0 if domain is None else int(domain), int(bus), int(device))

def _is_integrated(i):
    value = _props(i, "is_integrated", None)
    return None if value is None else bool(value)

def _describe(i):
    name = _name_of(i)
    pci = _pci_of(i)
    where = "no pci address" if pci is None else "pci %04x:%02x:%02x" % pci
    arch = _props(i, "gcnArchName", "")
    return "%d: %s · %s · integrated %s%s" % (
        i, name, where, _is_integrated(i), (" · " + arch) if arch else "")

def _norm_device(name):
    # Vulkan says "AMD Radeon RX 7900 XTX (RADV NAVI31)"; torch says the bare
    # marketing name. Drop the driver suffix - the trailing parenthetical ONLY,
    # because an integrated card is called "AMD Radeon(TM) Graphics" and cutting
    # at the first "(" leaves "AMD Radeon", a prefix of every AMD discrete card.
    # Then fold case and punctuation.
    text = name.lower().replace("\u2122", " ").replace("(tm)", " ").replace("(r)", " ")
    head, paren, tail = text.rpartition("(")
    if paren and "(" not in tail:
        text = head
    kept = []
    for ch in text:
        kept.append(ch if ch.isalnum() else " ")
    return " ".join("".join(kept).split())

def _same_device(a, b):
    # Exact, then the same name with the spaces the drivers disagree about
    # removed (RX9070XT vs RX 9070 XT), then a token subset - but only for two or
    # more tokens, so a codename like "gfx1100" never matches by luck.
    if not a or not b:
        return False
    if a == b or a.replace(" ", "") == b.replace(" ", ""):
        return True
    at = a.split(" ")
    bt = b.split(" ")
    if len(at) > len(bt):
        at, bt = bt, at
    if len(at) < 2:
        return False
    for token in at:
        if token not in bt:
            return False
    return True

def _plan_pci():
    if PCI_BUS < 0 or PCI_DEVICE < 0:
        return None
    return (max(PCI_DOMAIN, 0), PCI_BUS, PCI_DEVICE)

def _pick_device():
    # The pack loaded, so torch is importable and its wheel matches this machine -
    # if it still cannot name a single device, running on device 0 is a guess that
    # looks like success: the filter produces frames, the log says nothing, and
    # the picture comes from a card nobody chose. Refuse instead, loudly enough
    # that mpv reports the filter as failed and the player can say why.
    try:
        count = int(torch.cuda.device_count())
    except Exception as exc:
        print("rife torch: cannot list devices (%s); refusing to run on device 0" % exc)
        raise RuntimeError("rife torch: device list unavailable - %s" % exc)
    if count <= 0:
        print("rife torch: the pack loaded but torch lists %d device(s); refusing to run on device 0" % count)
        raise RuntimeError("rife torch: no CUDA/HIP device to run on")

    print("rife torch: plan %s · %04x:%04x · pci %s"
          % (PLAN_DEVICE_NAME or "?", VENDOR_ID, DEVICE_ID,
             "unknown" if _plan_pci() is None
             else "%04x:%02x:%02x" % _plan_pci()))
    answered = []
    for i in range(count):
        answered.append(_describable(i))
        print("rife torch: candidate " + (_describe(i) if answered[-1] else "%d: not described by torch" % i))
    if not any(answered):
        print("rife torch: torch lists %d device(s) and describes none of them (%s); refusing to run on device 0"
              % (count, _NAMED_ERROR[0] or "no reason given"))
        raise RuntimeError("rife torch: no device could be identified")
    if _NAMED_ERROR[0]:
        print("rife torch: device properties unavailable - " + _NAMED_ERROR[0])

    # 1. PCI address: the same card, whatever either side calls it.
    plan_pci = _plan_pci()
    if plan_pci is not None:
        for i in range(count):
            if _pci_of(i) == plan_pci:
                print("rife torch: device %d is at the plan's pci address %04x:%02x:%02x"
                      % ((i,) + plan_pci))
                return i

    # 2. Name, but never an integrated GPU for a discrete plan - that single
    #    guard is what keeps an APU that shares the dGPU's marketing name out.
    wanted = _norm_device(PLAN_DEVICE_NAME)
    if wanted:
        for i in range(count):
            if PLAN_IS_DISCRETE and _is_integrated(i) is True:
                continue
            if _same_device(wanted, _norm_device(_name_of(i))):
                print("rife torch: device %d matches the plan's name %s"
                      % (i, PLAN_DEVICE_NAME))
                return i

    # 3. The ordinal, then 0.
    if 0 <= PLAN_DEVICE_INDEX < count:
        print("rife torch: no pci or name match; using the plan's ordinal %d of %d"
              % (PLAN_DEVICE_INDEX, count))
        return PLAN_DEVICE_INDEX
    if PLAN_DEVICE_INDEX >= 0:
        print("rife torch: the plan asked for device %d but torch has %d; using 0"
              % (PLAN_DEVICE_INDEX, count))
    return 0

_rife_device_index = _pick_device()

out = rife(
    rgb,
    device_index=_rife_device_index,
    model="4.25",
    factor_num={factorNum.ToString(CultureInfo.InvariantCulture)},
    factor_den={factorDen.ToString(CultureInfo.InvariantCulture)},
    ensemble=False,
    # sc_threshold=None keeps vsrife from calling misc.SCDetect; it uses the
    # _SceneChangeNext property this script already set.
    sc=True,
    sc_threshold=None,
    auto_download=False,
    trt=False,
)

# Same output rule as the Vulkan script: 4:4:4 for YUV, at the inference size,
# so mpv's GPU scaler does the rest.
src_fmt = clip.format
if src_fmt.color_family == vs.YUV and (src_fmt.subsampling_w or src_fmt.subsampling_h):
    out_fmt = src_fmt.replace(subsampling_w=0, subsampling_h=0).id
else:
    out_fmt = src_fmt.id

out = core.std.SetFrameProps(out, _Matrix=vs.MATRIX_RGB, _ColorRange=vs.RANGE_FULL)
if src_fmt.color_family == vs.RGB:
    out = core.resize.Bicubic(out, format=out_fmt, range_in_s="full", range_s="{range}")
else:
    out = core.resize.Bicubic(out, format=out_fmt, matrix_s="{matrix}", range_in_s="full", range_s="{range}")

out.set_output()
""";
    }

    /// <summary>
    /// A string as a Python literal for the generated script. Device names come
    /// from the driver, so they can carry quotes, backslashes or newlines.
    /// </summary>
    private static string PythonLiteral(string value)
        => value
            .Replace("\\", "\\\\")
            .Replace("\"", "\\\"")
            .Replace("\r", string.Empty)
            .Replace("\n", " ");

    /// <summary>
    /// The frame-count multiplier the PyTorch engine can actually build.
    ///
    /// vsrife generates its output by interleaving the interpolated clip
    /// <c>factor_num</c> times, so the factor has to be a small fraction: an
    /// exact rational target such as the panel's 60 Hz from 23.976 fps is
    /// 501/200 and is rejected outright. The nearest fraction with a
    /// denominator of at most 8 and no more than 16 pieces wins - 23.976 → 60
    /// becomes 5/2 (59.94 fps, 0.1 % off), 25 → 60 becomes 12/5 exactly - and a
    /// ratio no simple fraction gets within 1 % of keeps the whole-number
    /// doubling rather than inventing a rate the content does not have.
    /// </summary>
    public static (int Num, int Den) TorchFactor(double targetFps, double sourceFps)
    {
        if (!(targetFps > 0) || !(sourceFps > 0))
            return (2, 1);

        var ratio = targetFps / sourceFps;
        var best = (Num: 2, Den: 1);
        var bestError = Math.Abs(ratio - 2) / ratio;
        for (var den = 1; den <= 8; den++)
        {
            for (var num = den * 2; num <= 16; num++)
            {
                var error = Math.Abs(ratio - (double)num / den) / ratio;
                if (error < bestError)
                {
                    bestError = error;
                    best = (num, den);
                }
            }
        }

        if (bestError > 0.01)
            best = (Math.Clamp((int)Math.Round(ratio), 2, FrameGenerationPlanner.MaxFactor), 1);
        return best;
    }

    public static string QuoteForMpvOption(string value)
        => "%" + Encoding.UTF8.GetByteCount(value).ToString(CultureInfo.InvariantCulture) + "%" + value;

    /// <summary>
    /// Frames the VapourSynth filter wrapper buffers ahead before the first one
    /// is presented. More lookahead rides out short stalls but delays the first
    /// picture; buffered frames keep their media timestamps, so this is latency,
    /// not a permanent audio offset.
    /// </summary>
    public static int BufferedFrames(FrameGenerationMode mode) => mode switch
    {
        FrameGenerationMode.Advanced =>
            GetTuningOverride("SAVITAR_RIFE_BUFFERED_FRAMES", 24, 2, 48),
        FrameGenerationMode.SvpFlow =>
            GetTuningOverride("SAVITAR_SVPFLOW_BUFFERED_FRAMES", 4, 2, 32),
        _ => 0
    };

    /// <summary>The count this build used before the card was consulted.</summary>
    public const int DefaultConcurrentFrames = 12;

    /// <summary>
    /// Concurrent frames for Advanced, taken from the card instead of one number
    /// for every machine. Twelve was chosen on a 24 GB card; on the tester's
    /// 7.8 GB RTX 3070 Ti the pack hung mpv for twenty seconds and then died with
    /// an access violation while twelve VapourSynth workers sat inside one CUDA
    /// module (crash-20261127-133034), and the same card had already lost its
    /// device under the Vulkan plugin. A card nobody has measured keeps 12, so
    /// this changes nothing where there is no evidence.
    /// </summary>
    public static int ConcurrentFramesFor(VulkanDeviceInfo? device)
    {
        if (device is null || device.DeviceLocalBytes == 0)
            return DefaultConcurrentFrames;

        var gb = device.DeviceLocalGb;
        if (gb >= 16)
            return DefaultConcurrentFrames;
        return gb >= 10 ? 8 : 4;
    }

    /// <summary>
    /// Reads a hidden tuning override from the environment so RIFE can be
    /// benchmarked without rebuilding. Values are clamped to a safe range and
    /// ignored when malformed.
    /// </summary>
    public static int GetTuningOverride(string name, int fallback, int min, int max)
        => TryGetTuningOverride(name, min, max) ?? fallback;

    /// <summary>
    /// Same as <see cref="GetTuningOverride"/> but returns null when the
    /// variable is unset, so a caller can tell "no opinion" apart from a real
    /// value that happens to equal the fallback.
    /// </summary>
    public static int? TryGetTuningOverride(string name, int min, int max)
    {
        var raw = ReadTuningValue(name);
        if (!string.IsNullOrWhiteSpace(raw) &&
            int.TryParse(raw.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
        {
            return Math.Clamp(parsed, min, max);
        }

        return null;
    }

    public static bool GetTuningBool(string name, bool fallback)
    {
        var raw = ReadTuningValue(name);
        if (string.IsNullOrWhiteSpace(raw))
            return fallback;

        return raw.Trim() switch
        {
            "1" or "true" or "True" or "yes" or "on" => true,
            "0" or "false" or "False" or "no" or "off" => false,
            _ => fallback
        };
    }

    /// <summary>
    /// Reads the current SAVITAR_RIFE_* variable, falling back to the
    /// pre-rename VIVID_RIFE_* name so existing tuning scripts keep working.
    /// </summary>
    private static string? ReadTuningValue(string name)
    {
        var raw = Environment.GetEnvironmentVariable(name);
        if (!string.IsNullOrWhiteSpace(raw))
            return raw;

        var legacy = name.Replace("SAVITAR_", "VIVID_", StringComparison.Ordinal);
        return Environment.GetEnvironmentVariable(legacy);
    }

    private static string PythonBool(bool value) => value ? "True" : "False";

    /// <summary>
    /// Exact rational for the common film and video rates, so an integer
    /// multiple of it lands on whole output timestamps. Falls back to a
    /// whole-thousandth rational for anything unusual.
    /// </summary>
    private static (int Num, int Den) RationalizeSourceFps(double fps)
    {
        if (fps > 0.01)
        {
            foreach (var (value, num, den) in KnownRates)
            {
                if (Math.Abs(fps - value) <= 0.02)
                    return (num, den);
            }
        }

        if (fps <= 0.01)
            fps = 24000.0 / 1001.0;

        return (Math.Max(1, (int)Math.Round(fps * 1000)), 1000);
    }

    private static readonly (double Value, int Num, int Den)[] KnownRates =
    [
        (24000.0 / 1001.0, 24000, 1001),
        (30000.0 / 1001.0, 30000, 1001),
        (60000.0 / 1001.0, 60000, 1001),
        (120000.0 / 1001.0, 120000, 1001),
        (24.0, 24, 1),
        (25.0, 25, 1),
        (30.0, 30, 1),
        (48.0, 48, 1),
        (50.0, 50, 1),
        (60.0, 60, 1),
        (72.0, 72, 1),
        (96.0, 96, 1),
        (100.0, 100, 1),
        (120.0, 120, 1)
    ];

    private static string MapMatrix(string? matrix)
        => matrix?.Trim().ToLowerInvariant() switch
        {
            "bt709" or "bt.709" => "709",
            "smpte170m" or "bt601" or "bt.601" => "170m",
            "bt470bg" or "bt.470bg" => "470bg",
            "smpte240m" or "smpte-240m" or "bt.240m" => "240m",
            "fcc" => "fcc",
            "bt2020nc" or "bt2020" or "bt.2020" => "2020ncl",
            "bt2020c" or "bt2020cl" or "bt.2020-cl" => "2020cl",
            "gbr" or "rgb" => "rgb",
            _ => "709"
        };
}
