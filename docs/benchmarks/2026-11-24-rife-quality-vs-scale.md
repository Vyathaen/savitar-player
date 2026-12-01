# RIFE interpolation quality against render scale, measured

**Measured:** 2026-11-24, on the user's desktop.
**Round:** measurement only, no version. Ships as documentation with the next
product release.
**Harness:** `bench/rife-scale.py`, scoring with `bench/metrics.py`.

> **Correction, 2026-11-25:** the alignment proof written in this entry was
> vacuous. The script scored `even_dir` against `even_dir` — one folder twice —
> so it printed PSNR `inf` / MAE 0.00 by construction and could never fail. The
> check now compares the generated even frames against a separate reference
> folder, and with that fix **alignment is not proven**: 3 of 3 even frames differ
> from the reference at 1.0× and at 0.65×, because the filtered path hands mpv
> `YUV444P8` tagged `2020ncl` while the reference dump is decoded with mpv's own
> default, making generated frames ~10 % brighter (mean 49.59 vs 44.96). A
> 6×6 generated-vs-reference PSNR matrix has no sharp match at any offset, so
> this is a colour/transfer difference and not a time shift — but the odd-frame
> numbers below therefore mix interpolation error with it, and the **relative**
> reading (full scale ≈ +0.15 dB) stands only inside this pipeline. Details:
> `docs/benchmarks/2026-11-25-rife-fp16-arithmetic.md`. The throughput half of
> the entry is unaffected.

## How the ground truth works

The source's even frames are decimated to half the rate and RIFE doubles them
back, so every synthesized frame lands exactly on a source frame that was
dropped. Two mpv runs share the seek and the window: the RIFE run dumps its
output at the doubled rate, the reference run dumps the untouched source.

That makes the test self-validating: output frame 2k is a passthrough of source
frame 2k, and it must equal reference frame 2k. **It did, bit for bit, in every
run** (PSNR `inf`, MAE 0.00, SSIM 1.000000), so the odd frames really were scored
against their own source frames rather than a neighbouring one. This is the
alignment guarantee the earlier PNG path could not offer, and it is the check
that the failed in-graph harness lacked.

Source `2715412-uhd_3840_2160_30fps.mp4` (3840×2160, 30 fps, 8-bit SDR), from
5 s, 12 source-frame pairs (24 output frames), `rife-v4.25_ensembleFalse`,
`sc=False`, `uhd=False`, `gpu_thread=8` (see the memory note at the end for the
1.0× row).

## The answer: render scale barely moves interpolation quality

| Render scale | PSNR | MAE | SSIM | Throughput (ms/frame) | vs 0.65× |
|---|---|---|---|---|---|
| 0.65 (2496×1404) | 25.09 dB | 7.35 | 0.892388 | 30.5–34.5 | — |
| 0.80 (3072×1728) | 25.15 dB | 7.33 | 0.892736 | 44.1–44.4 | +40 % time |
| 1.00 (3840×2160) | 25.24 dB | 7.27 | 0.893339 | 66.6–67.0 | +2.1× time |

Full render scale is worth **+0.15 dB, 1.1 % of MAE and 0.00095 of SSIM** over the
shipped 0.65×, for more than double the frame time. Going 0.65 → 0.8 buys
+0.06 dB for 40 % more time.

Why so flat: the error in these frames is not a resolution problem. RIFE's
mistakes are where the flow is wrong — occlusion, fast motion, motion blur,
compression texture — and a sharper input does not give it a better flow. It
only makes the wrong flow resample sharper detail. This is the same conclusion
`docs/history/149-0.50.19.md` reached when the bigger model at the same scale
delivered more than a higher scale does.

So the shipped 0.65× internal scale is the right point, and the Resolution slider
stays what it is: a knob for machines that cannot afford the frame time, not a
quality dial. Anything above ~26 dB here is a soft ceiling imposed by the
material, not by the setting; the 4K30 clip is handheld drone footage with
camera motion.

## `uhd` is inert in this build — it is not a quality or speed trade-off

`uhd=True` produced **byte-identical** output frames to `uhd=False`, twice over:

| Frames compared | md5 of the dumped sequence |
|---|---|
| 0.65×, 8 frames, `uhd=False` | `063aa6c86aa5bb570cbe48693895d45c` |
| 0.65×, 8 frames, `uhd=True` | `063aa6c86aa5bb570cbe48693895d45c` |
| 1.00×, 8 frames, `uhd=False` | `c45b26317180e8210a33c9447d5e763a` |
| 1.00×, 8 frames, `uhd=True` | `c45b26317180e8210a33c9447d5e763a` |

The metrics agree to every printed digit (25.09 dB / 7.35 / 0.892388 at both
settings). This matters twice over:

1. **It retracts half of the previous throughput round.** That round measured
   `uhd` on and off and found them equal, and the write-up explained it as the
   resize passes costing what they save. The real explanation is that the flag
   never engaged, so the same path was measured twice. The throughput numbers
   stand, but they say nothing about `uhd`.
2. **`SAVITAR_RIFE_UHD` and `bench/rife-bench.ps1 -Uhd` do nothing with the
   shipped model.** The engine's uhd path (`src/rife.cpp`) is real — bilinear 0.5
   downscale of both inputs, flow net on the half-size pair, flow upscaled ×2,
   magnitudes doubled, warp and fusion at full resolution — so the plugin is
   dropping the argument, not lacking the code. Nothing in the app depends on it
   (`uhd=False` is the shipped default), but it should not be documented as a
   lever until a build is shown to honour it.

## Harness note: Vulkan memory at full-resolution 4K

At 1.0× the 8-thread configuration failed with `vkAllocateMemory -2` before any
frame was written; 2 threads completed the same run. RIFE only accepts constant
RGB 32-bit float input, so a 4K frame in flight is ~132 MB before padding, and
this harness holds the dumped frame plus VapourSynth's queue on top of it. The
1.0× row above was therefore measured at 2 threads. Thread count changes how the
work is scheduled, not the arithmetic, and the alignment probe still returned
bit-identical passthrough frames, so the row is comparable to the others.

The throughput harness reaches 66.6–67.0 ms/frame at 1.0×, which means the same
full-resolution 4K case does run at 8 threads when it is not also feeding an
image dump — the limit is this harness, not the shipped path.
