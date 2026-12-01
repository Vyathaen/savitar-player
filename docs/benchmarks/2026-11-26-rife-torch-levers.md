# Can PyTorch itself be made faster? The levers, measured

**Measured:** 2026-11-26, on the user's desktop (RX 7900 XTX, gfx1100, ROCm
10.2 / `torch 2.15.0+rocm10.2.0`, HIP 7.17.26434).
**Round:** measurement only, no version, no code change. Findings ride into the
next shipped release entry.
**Question** (from the user): the 1.5 s `import torch` is a first-time cost;
instead of replacing the runtime, can the runtime be made faster?

## Method

The pack's own network, loaded from `vsrife/models/flownet_v4.25.pkl`
(`module.` prefix stripped), by direct file import so no VapourSynth is involved.
Input 2496x1088 - a 4K film's 2496x1040 padded to the pack's modulo 64, i.e. the
render scale 0.65 the player ships. 20 iterations, `torch.cuda.synchronize()`
after each, 3 warm-up iterations. Features (`Head`) are computed once and reused,
which is what the player does per interpolated frame.

## Levers

| Variant | ms/frame | vs baseline |
|---|---|---|
| fp32, baseline | **20.8** | - |
| fp16 weights + activations | **16.5** | **-21 %** |
| HIP graph capture (`torch.cuda.CUDAGraph`) | 19.6 | -6 % |
| `MIOPEN_FIND_MODE=FAST` | 20.8 | flat |
| `MIOPEN_FIND_ENFORCE=3` (benchmark all kernels at load) | 20.9 | flat |
| `PYTORCH_HIP_ALLOC_CONF=expandable_segments:True` | 20.7 | flat |
| `channels_last` (layout + weights) | 20.8 | flat |
| internal scale 0.65 -> 0.50, fp32 | **6.8** | -67 % |
| internal scale 0.65 -> 0.50, fp16 | 5.9 | -72 % |

Per-frame plumbing, same run: `Head` on one 2496x1088 frame **1.4 ms**, three
YUV420 uint16 planes host -> device **0.6 ms**, device -> host plus `np.copyto`
**0.6 ms**, uint16 -> float on device **0.1 ms**. So the torch side of an
interpolated frame is the network plus about 2.6 ms.

## What this means

**The pack already runs fp16.** `RifeFrameGenerator` feeds it `RGBH` and
`vsrife` picks `torch.half` from the frame's bit depth, which is why the measured
throughput is 11.8 ms/frame (`2026-11-25-rife-rocm-10.2.md`) against the fp32
20.8 above. The -21 % fp16 lever is therefore already banked, and the remaining
torch-side levers are worth about 1 ms: HIP graph capture is the only one that
moves (-6 % at fp32), and MiOpen find modes, the allocator and memory layout are
flat within noise.

**PyTorch is not the frame-rate limit.** 11.8 ms against the 16.7 ms budget a
30 -> 60 fps feature has to hit leaves ~5 ms; the packed path is not what makes
the picture heavy. The levers with real headroom are the ones already recorded
as open: internal scale (0.65 -> 0.50 is a third of the network time, with the
quality trade in `2026-11-24-rife-quality-vs-scale.md`) and target rate
(30 -> 48 removes 40 % of the frames to synthesise). Neither is a PyTorch
change.

**Caveat on the fp16 delta.** It was measured on random-noise frame pairs, where
RIFE's flow estimate is degenerate and the two precisions diverge wildly
(max |fp16 - fp32| 0.98, mean 0.24). That is not a quality verdict and must not
be read as one; the shipped pack's quality was scored on real frames instead
(ncnn 22.15 dB / SSIM 0.849 against torch 25.23 dB / 0.875, same pipeline).


## The cost the user actually pays: 3.2 s per film open, and it is per film

Same day, the shipped app (`dev`, 0.60.74) driven from `app.log`, one film each
way: `A.Working.Man.2025.2160p...mkv` (HEVC 2160p), instance settings
`{"SmoothMotion": "Advanced"}` - `Advanced` is the settings value behind the
Quality chip.

| Path | open requested -> file loaded | -> playback started | total |
|---|---|---|---|
| Quality, fresh process | 27.328 - 27.496 | 31.099 | **4.40 s** |
| Quality, second film, same app process | 48.887 - 49.017 | 52.355 | **3.98 s** |
| Off, same film, fresh process | 45.741 | 45.787 | **0.80 s** |

So Quality costs about **3.2 s per open**, and the second open in the same
session pays it again: the log shows `mpv exited with code 0 (stopping=True)`
immediately before each `mpv start`, i.e. the player stops and relaunches mpv per
open, so the import, the model load and the MIOpen warm-up all happen again per
film. That is the whole problem - not the 1.5 s switch, which was a symptom.

**A warm interpreter would not be paid twice.** The same-process `vf` rewrite in
a running Quality process measured 1 ms in `2026-11-26-framegen-switch-cost.md`,
which is what a reused mpv process would cost instead of 3.2 s.

## Trimming the import: 0.19 s of the 3.2, and it means patching a vendor wheel

`torch/__init__.py` imports `torch.export`, `torch.func`, `torch._meta_registrations`,
`torch.fx.experimental.sym_node` and `torch.compiler`/`torch.fx` eagerly.
Experiment, on the pack's own file, restored afterwards (sha256 verified):

| Variant | `import torch` | RIFE output |
|---|---|---|
| shipped | 1.04-1.06 s | mean 0.506312, sum 4124894.937 |
| `export` deferred only | 1.03-1.04 s | identical |
| `export` + `_meta_registrations` deferred | **0.85-0.88 s** | identical |
| `sym_node` deferred too | import fails | `cannot import name 'py_sym_types' ... circular import` |

`torch.export`'s 181 ms in the importtime profile is shared modules that
`_meta_registrations` pulls anyway, which is why only deferring both moves the
clock. And `_C`, the actual DLL load, is just **49 ms** - the cost is the
package's Python structure, not the binaries. 0.19 s of 3.2 s is not worth
shipping a patched wheel in the pack.

## Where the 3.2 s actually goes: the first convolution, per process

Phases of one fresh pack process, 2496x1088, the same code the vpy runs:

| Phase | Time |
|---|---|
| `import torch` | 1.04-1.09 s |
| `torch.load` of `flownet_v4.25.pkl` | 0.02 s |
| build net + `.to("cuda")` | 0.14 s |
| allocate inputs | 0.03 s |
| **first forward** | **2.57-2.95 s** |
| warm frames after that | 0.02 s |

Narrowing it: a fresh process that only does one `conv2d` (192 channels, 3x3,
68x156 input) spends **1.86-2.51 s** on that single call and 0.4-0.7 ms on every
one after it. A first `grid_sample` costs 0.03 s. So the cost is not the network,
not the model load and not the import: it is MIOpen/HIP initialising for the
first convolution in the process, and it is flat regardless of how small that
convolution is.

## Nothing on disk caches it

| Attempt | First forward |
|---|---|
| shipped defaults (MIOpen db already at `%USERPROFILE%\.cache`) | 2.57-2.61 s |
| cold MIOpen db (`MIOPEN_USER_DB_PATH` to an empty dir), first run | 3.07 s |
| same db, second run | 2.63 s |
| `MIOPEN_CUSTOM_CACHE_DIR` to an empty dir, first/second/third run | 2.95 / 2.57 / 2.57 s (cache held 1 file, 92 KB) |
| `MIOPEN_FIND_MODE=FAST` | 1.87-2.05 s, inside the run-to-run spread |

The find database is worth ~0.45 s on a cold machine and nothing once it exists;
the compile cache directory stays empty. A disk cache can hold *data* the library
already knows how to read - it cannot hold a loaded HIP code object, and this cost
is paid before any of the pack's own code runs a second time.

**So "caching" it means keeping the process.** Either the mpv process survives an
open (the 1 ms same-process `vf` rebuild), or a first convolution is touched in
the process that will play, during the launch the user already waits through.

**A rejected variant, already measured: apply the filter while the picture runs.**
That was the behaviour before 0.60.72, and `TryReloadFrameGenerationAsync`'s own
comment records why it was dropped: with the clock running, mpv discarded the
frames it had fallen behind while the new chain filled (183 at the Torch switch)
and the picture stuttered to catch up. Pausing instead means sound and picture
stop and restart together, with nothing dropped. So "keep the film playing and
let it get smoother when the generator is ready" is not a new idea here - it is
the case 0.60.72 removed, because the init blocks frame production in the same
process rather than running beside it.

## What that leaves

1. **Reuse the mpv process across opens** when the new film's playback profile
   matches the running one (HDR class, audio config, frame-generation plan).
   The player already has `loadfile` on `MpvClient`, and a rebuild in a live
   process is 1 ms, so a matched open would cost the Off path's 0.8 s instead of
   4 s. This is a feature with a regression surface - the restart exists because
   `--hwdec`, the vo/HDR choice, `--audio-delay`, `--vf` and the sub paths are
   per-file - so it needs a profile comparison, not a blanket `loadfile`.
2. **Move the pack out of mpv's process** (a frame host that survives opens). The
   only way to remove it entirely while keeping ROCm, and a much bigger change.
3. **Run the remembered path on the bundled Vulkan engine** - no import at all,
   at 20.4 ms/frame instead of 11.8 and a different look.

## Traps (this section)

1. **The Quality chip is `Advanced` in `settings.json`.** `"Quality"` is silently
   ignored and the open then looks cheap - the first attempt at this measurement
   reported no `--vf` and no `rife script` line for exactly that reason.
2. **The single-instance pipe forwards the open but does not keep mpv.** A second
   `SavitarPlayer.exe --instance q3 <other film>` reaches the running app and
   still restarts the player process.

## Traps

1. **A timing harness that skips the sync measures the queue.** Every number
   above syncs after each call; without it the first iterations look free.
2. **Random inputs flatter the network and ruin the picture comparison.** They
   are fine for throughput (conv cost does not depend on values) and useless for
   a quality delta.
3. **The two 271-0.60.73 rows are switch durations.** Reading 135 ms and 170 ms
   as per-frame times understates the pack by 11x; the correction is in
   `2026-11-26-framegen-switch-cost.md`.
