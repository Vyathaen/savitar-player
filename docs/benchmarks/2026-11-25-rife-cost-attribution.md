# Where RIFE's frame time goes, and what is left to gain

**Measured:** 2026-11-25, on the user's desktop (RX 7900 XTX).
**Round:** measurement only, no version. Ships as documentation with the next
product release.
**Harness:** `bench/rife-overhead.py` (new), `bench/rife-bench.ps1`.

## Why this exists

Every engine-side knob has now measured flat — `uhd` does nothing, `gpu_thread`
is flat 8 → 16, fp16 arithmetic is free of charge and free of benefit
(`docs/benchmarks/2026-11-25-rife-fp16-arithmetic.md`), and the lite model
measured the same throughput as the standard one when it was swapped in 0.50.19.
That pattern only makes sense if the knobs are not pointing at the bottleneck.
So this asks the cheaper question first: how much of a frame's time is the
network at all?

The answer also exposed two things the bench had been hiding.

## The attribution, 4K30 → 60, 0.65×, `gpu_thread=8`

Four variants over the same 4 s window from 5 s, all through `--vo=null`:

| Variant | What it does | ms per source frame | ms per output frame |
|---|---|---|---|
| `decode` | no filter at all | 2.1 | 2.1 |
| `wrapper` | YUV → RGBS at 2496×1404, back to YUV 4:4:4 | 4.4 | 4.4 |
| `rife` | the **shipped** script: wrapper + RIFE + colour back | 40.3 | 20.1 |
| `bench` | `rife-bench.ps1`'s script: the above + full-res Lanczos | 44.6 | 22.3 |

Subtracting:

* **the network is 35.9 ms per source frame — 89 % of the shipped path**;
* the colour wrapper is 2.3 ms (6 %);
* mpv's decode is 2.1 ms (5 %);
* the bench's extra full-resolution Lanczos pass, which the player does not run,
  is 4.3 ms/source frame — 10 % of the number the throughput harness reports.

One source frame becomes two output frames, so the shipped path needs **20.1 ms
to produce each 60 fps frame** against a 16.7 ms budget: 4K30 → 60 fps is ~20 %
over real time at 0.65×, which matches what playback has always shown.

## Cost scales with pixels, not with anything else

Combining this with the render-scale throughput points (each measured on the old
harness, so ~9 ms of assumed startup removed here): 0.65× 20.5 ms over 3.5 Mpx of
inference, 0.8× 35.2 over 5.3 Mpx, 1.0× 57.8 over 8.3 Mpx — **5.9 / 6.6 / 7.0 ms
per megapixel**. A near-constant per-pixel cost with no large fixed term means
there is no per-frame overhead worth attacking on the host side: the money is in
pixels processed and frames invented.

That also explains the flat knobs. fp16 arithmetic, packed math and `uhd` change
*how* each pixel is computed, not how many bytes move or how many pixels there
are; the network is bound by the traffic through its ~50 layers, which is why a
lite model with fewer of them also failed to help.

## What is left, ranked by gain per unit of work

| Lever | Expected | Cost | Status |
|---|---|---|---|
| Interpolate to a lower target rate (30 → 48 instead of 30 → 60) | -40 % net time | a product decision; `RifeFrameGenerator` already takes an arbitrary target multiple | unmeasured |
| 30 → 45 (every other source frame interpolated) | -50 % net time | same, slightly coarser | unmeasured |
| Drop the internal scale 0.65 → 0.5 | -41 % net time (pixels) | quality cost needs the fixed quality harness | unmeasured |
| Move the colour wrapper to the GPU (libplacebo / vs-placebo) | ≤6 % of the path | new bundled dependency, big change for a small share | not worth it |
| Static-pair gating (skip near-identical pairs, reuse the frame) | content-dependent, ~0 on a moving film | needs a cheap similarity probe; the plugin's own `skip` needs VMAF | not worth it for film |
| int8 storage on Vulkan | potentially large (halves traffic again) | quantised weights per model, ncnn Vulkan int8 is limited, accuracy risk — the one *deep* engine experiment left | unmeasured, uncertain |
| A PyTorch/TensorRT engine instead of ncnn | 40–50 % faster than ncnn Vulkan fp16 claimed upstream | GBs of runtime, NVIDIA-only for the fast path; ROCm on Windows is preview-grade | the ROCm question, still open |
| fp16 arithmetic, `uhd`, `gpu_thread`, lite model | **0 %** | — | measured, closed |

So the answer to "is it already optimised to the max": **no, but the remaining
headroom is not in the engine.** The three real levers — how many frames we ask
RIFE to invent, how many pixels we give it, and (a distant third) moving the
wrapper off the CPU — are product and pipeline decisions, and the first two are
worth 1.7× and 1.5× respectively for a quality/smoothness trade the panel can
already express. Every knob inside `librife.dll` has been measured and is spent.

## Traps this round recorded

1. **`rife-bench.ps1` assumed 1.5 s of startup.** Real warm-up is 3.3–3.9 s, so
   every absolute in `docs/benchmarks/` from 2026-11-24 onward overstated by
   ~9 ms/frame; the harness now measures a two-frame run and subtracts it.
   Comparisons are unaffected, absolutes are now honest.
2. **The bench script is not the shipped script.** `rife-bench.ps1` upscales to
   full resolution with Lanczos (and to 4:2:0, the slower conversion), while
   `RifeFrameGenerator.BuildScript` deliberately leaves the frame at the
   inference resolution for mpv's GPU scaler. That alone was 4.3 ms/source frame.
3. `--vf=vapoursynth=file=` wants the file name **with** `.vpy`; leaving the
   extension off reports `Script evaluation failed` / `No such file or directory`
   and reads like a script error.
