# RIFE throughput levers, measured: `uhd`, `gpu_thread`, and the two that were not measured

**Measured:** 2026-11-24, on the user's desktop.
**Round:** measurement only, no version. Ships as documentation with the next
product release.

Source `2715412-uhd_3840_2160_30fps.mp4` (3840×2160, 30 fps, 8-bit SDR), 5 s in,
`rife-v4.25_ensembleFalse`, `sc` off in the bench script, 4 concurrent / 6
buffered, 240 output frames (`bench/rife-bench.ps1`), two runs per configuration.
30 → 60 fps means the target is 60 fps, i.e. 16.7 ms/frame is the bar.

## `uhd` — the flag is inert in this build, so this table measured one path twice

> **Corrected the same day**, in
> [`2026-11-24-rife-quality-vs-scale.md`](2026-11-24-rife-quality-vs-scale.md):
> `uhd=True` and `uhd=False` dump **byte-identical** frames (same md5) and score
> identically to every printed digit. The plugin drops the argument with the
> shipped model, so nothing below is a comparison of two paths — it is the same
> path measured twice, and the throughput figures say nothing about uhd. Kept
> for the record because the code facts and the raw spread are still right.

| Render scale | `uhd=False` ms/frame | `uhd=True` ms/frame | fps False / True |
|---|---|---|---|
| 0.65 (2496×1404) | 30.5, 34.5 | 32.0, 31.9 | 32.8/28.9 · 31.2/31.3 |
| 0.80 (3072×1728) | 44.4, 44.1 | 44.4, 44.4 | 22.5/22.7 · 22.5/22.5 |
| 1.00 (3840×2160) | 67.0, 66.6 | 72.3, 65.6 | 14.9/15.0 · 13.8/15.2 |

Every pair overlaps inside the ±7 % run-to-run spread, and at 1.0× the two runs
of `uhd=True` straddle the `uhd=False` pair. `failed=False` on all twelve runs.
A later byte-for-byte comparison showed why they are so close: the flag is not
reaching the engine at all, so both columns are the same configuration.

**What `uhd` actually does** (`src/rife.cpp`, nihui's engine the VS plugin wraps):
an `Interp` layer with factor 0.5 downscales both inputs bilinearly, the flow
network runs on those half-size frames, a second `Interp` layer brings the flow
back ×2, a third layer doubles the flow magnitudes to compensate, and the warp
and fusion passes run at full resolution. So the flow net sees **half of the
render resolution, not half of the source**: at 0.8× the flow runs at 0.4× of the
source, at 0.65× at 0.325×. That answers the "is it only useful at 1.0×"
question — it is a relative ÷2, so it does something at every scale — but it is
also why it buys nothing here: the flow net was never the bottleneck, and the
two extra resize passes cost about what they save.

## `gpu_thread` — flat from 8 to 16

0.65×, `uhd=False`, same clip:

| `gpu_thread` | ms/frame | fps |
|---|---|---|
| 8 | 33.5, 32.2 | 29.9, 31.0 |
| 12 | 32.5, 30.8 | 30.8, 32.4 |
| 16 | 32.5, 30.9 | 30.8, 32.3 |

Within noise. The shipped default of 8 is not leaving anything on the table, and
`SAVITAR_RIFE_GPU_THREADS` has no tuning value to offer.

## Render scale is the only real lever, and it is not affordable

Same clip, `uhd=False`, 8 threads:

| Render scale | ms/frame | vs 0.65 | Meets 2× (16.7 ms)? |
|---|---|---|---|
| 0.65 | 30.5–34.5 | — | no (0.48–0.55× realtime) |
| 0.80 | 44.1–44.4 | +40 % | no |
| 1.00 | 66.6–67.0 | +2.1× | no |

The default 0.65 is already 1.8× over the 2× budget on this 4K30 source before
any quality is spent.

## Two corrections to what was claimed in the previous answer

**"Lite model is 1.6–2× faster."** Wrong twice. 0.50.19 already moved Quality
from 4.25 Lite to 4.25 standard, and that round measured the *same* throughput
within noise (32.3–33.5 ms/frame standard against 32.6–35.1 Lite, 0.65×) for
+0.255 dB PSNR and 3.7 % lower MAE. Larger model, same speed. Going back to Lite
would be a quality loss with no throughput to show for it.

**"fp16 arithmetic is worth 1.2–1.5×."** Never measured. The plugin's build
enables `use_fp16_packed` and `use_fp16_storage` but not
`use_fp16_arithmetic`; whether turning the third on is faster, and by how much,
is unknown — that number was an estimate, and it does not belong in a ranked list
as if it were data. It is also not runnable on this machine as it stands: a
rebuild needs MSVC, CMake, the ncnn and vs-rife sources and a Vulkan SDK, and
none of the four is installed (`cmake`, `vswhere` and the rife/ncnn trees are all
absent). It stays an open item until a toolchain exists.

## What the throughput could buy, against what ArtCNN already buys

The question was whether spending extra throughput on RIFE quality beats what
ArtCNN gives the picture. There is no extra throughput to spend: of the three
levers named, two are measured flat and the third is unbuilt. On the one axis
that does cost time — render scale — 0.65 → 1.0 costs 2.1× and does not fit
inside a 2× budget even at 0.65.

ArtCNN's price and payoff, from the rounds that measured it: forced on at 1:1 it
is +1.8 % acutance for 0.79 codes of halo and a *better* match to the real frame
(49.83 vs 49.77 dB), and above the 1.3× delivery ratio it costs 8× the frame time
(114.4 → 14.2 fps at 4K, `docs/benchmarks/`). So the cheap quality in this chain
is already the shader, not the interpolator: the shader's work is paid once per
displayed pixel at a fixed cost, and the interpolator's is paid per synthesized
frame — which is exactly the budget that is already exceeded.

## Harness note (a trap worth not repeating)

An in-graph quality harness (decimate → RIFE → score synthesized frames against
the source's own odd frames, inside mpv's VSSCRIPT) was attempted and produced
**identical** numbers for 0.65× and 1.0×, `uhd` on and off, and every frame:
`PlaneStats` through this VapourSynth build reported the same value per frame
whichever clip pair it was given, including a comparison that had to be large
(frame *n* against frame *n+1*). Its keys are `PlaneStatsAverage` /
`PlaneStatsDiff` (not `PlaneAvg`, and a custom `prop=` prefix is ignored), and a
`prop="qa"` prefix silently yields no keys at all. The numbers were discarded.
Quality for this chain still comes from `bench/README.md`'s PNG path
(`metrics.py` against decoded reference frames) until an in-graph scorer is
shown to vary with the input.
