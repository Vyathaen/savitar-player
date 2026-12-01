# RIFE on fp16 arithmetic, built and measured: no win

**Measured:** 2026-11-25, on the user's desktop (RX 7900 XTX, driver
32.0.32029.2010).
**Round:** measurement only, no version. Ships as documentation with the next
product release.
**Harness:** `bench/_build/ab.ps1` (A/B), `bench/_build/ab-interleave.ps1`
(order-balanced A/B), `bench/rife-bench.ps1` (frames), `bench/rife-scale.py`
(frames, quality).

## The question

The handoff has said since the throughput round that `use_fp16_arithmetic` was
**never measured** — the "1.2–1.5×" attached to it was an estimate. It is one
line in the plugin's `load()`:

```c++
opt.use_fp16_packed     = vkdev ? true : false;   // already on
opt.use_fp16_storage    = vkdev ? true : false;   // already on
opt.use_fp16_arithmetic = false;                  // <- the only lever left
```

So the plugin already runs fp16 *storage* and fp16 *packed*; the flag controls
the shaders' arithmetic. This round built the plugin twice from source, one line
apart, and A/B'd the two DLLs.

## The build

| Piece | Version / pin |
|---|---|
| Plugin source | `styler00dollar/VapourSynth-RIFE-ncnn-Vulkan` @ `3488617` (meson, not cmake) |
| ncnn | pinned by the plugin submodule: `305837f` (`fix vulkan driver blacklist`) |
| glslang | pinned by ncnn: `a9ac7d5` (nihui/glslang) |
| Compiler | MSVC 14.44.35207 (BuildTools 17.14.45) + Windows SDK 10.0.26100 |
| CMake / Ninja / meson | 4.4.4 / 1.13.2 / 1.12.1 |
| Vulkan SDK | 1.4.363.0 |
| Build | `meson setup --buildtype=release` (`b_lto=true` per `meson.build`), `ninja`, `ninja install` |

The tree builds with MSVC without a VapourSynth SDK (the headers ship in
`RIFE/`), and ncnn needs its **pinned glslang submodule**: without it cmake stops
at `The submodules were not downloaded!` This is the trap that makes the build
look impossible; `subprojects/ncnn` must be the submodule commit, not master.

Two DLLs, identical in size, differing only by that flag:

| Build | Size | md5 |
|---|---|---|
| shipped in 0.50.37 | 5,244,416 | `b55cb21f038fe82af25cd53f72028336` |
| ours, `use_fp16_arithmetic = false` | 5,263,872 | `008c14837c68622d93d805d9d74d223d` |
| ours, `use_fp16_arithmetic = true` | 5,263,872 | `b5acbe845149ad77d626ccae56080eb3` |

Our fp32 rebuild is 0.4 % larger than the shipped DLL — the expected size of a
different compiler patch release, and the two are indistinguishable in timing
(below).

## Proof the flag actually reaches the GPU

ncnn silently turns the flag back off when the device does not report support
(`net.cpp:1617`), so a "no difference" result could mean the flag never took.
The frames settle it. Same script, same model, 3 source pairs at 0.65×, PNG
dump compared by md5:

* the **interpolated** frames differ between the two builds (`00000001`,
  `00000002`, `00000004`, `00000005`, `00000006` all change);
* the **passthrough** frame `00000003` is byte-identical.

So fp16 arithmetic is live in the interpolation path and correctly absent from
a copied frame.

## Throughput: no change once the ordering bias is removed

`2715412-uhd_3840_2160_30fps.mp4`, 4 s from 5 s, 30 → 60 fps, 240 output frames,
`rife-v4.25_ensembleFalse`, `sc=False`, `uhd=False`, `gpu_thread=8`.

| Ordering | Build | ms/frame (mean, n) | Range |
|---|---|---|---|
| variant-major, 4 reps | fp16 off | 32.07 (4) | 30.2–34.3 |
| variant-major, 4 reps | fp16 **on** | 30.88 (4) | 29.5–31.5 |
| **interleaved, 4 reps** | fp16 off | **32.65** (4) | 31.6–35.1 |
| **interleaved, 4 reps** | fp16 **on** | **32.55** (4) | 31.8–33.4 |
| **interleaved, 4 reps, harness fixed** | fp16 off | **23.5** (4) | 22.0–24.9 |
| **interleaved, 4 reps, harness fixed** | fp16 **on** | **22.5** (4) | 20.8–25.1 |

Variant-major ordering shows a 3.7 % "win"; that is an artifact. Running the two
builds alternately, flipping the pair order every rep, leaves **-0.3 %**.

**The absolute number in the first four rows is too high.** `rife-bench.ps1`
subtracted a fixed 1.5 s of startup, but a warmed RIFE run on this desktop spends
~3.3–3.9 s before its first frame (Vulkan device, decoder, filter init), so every
published absolute overstated by ~9 ms/frame — about 35 %. The harness now times
a two-frame run and subtracts that instead; re-running the interleaved comparison
under it gives **23.5 vs 22.5 ms/frame (-4 %)**, still inside the 22.0–25.1 ms
spread between individual runs of one build. The ratio between the two builds is
what this round measured, and it is unchanged by the bias — both sides carried
the same constant. `docs/benchmarks/2026-11-24-rife-throughput-levers.md` inherits
the same overstatement (its 30.5–34.5 / 44.1–44.4 / 66.6–67.0 read ≈ 21.5–25.5 /
35.1–35.4 / 57.6–58.0 once the real startup is removed), and so does every
"ms/frame" in the 2026-11-24 scale entry; their comparisons stand.

At full render scale the same story, in the same order-biased arrangement:
shipped 65.85, fp16 off 68.75, fp16 **on** 67.80 ms/frame — the two builds again
within the spread, i.e. flat (each ≈ 9 ms less once the startup is measured
rather than assumed).

Why nothing moves: the plugin already runs fp16 storage and packed math, so the
flag only changes shader ALU precision, and RIFE at these sizes is not ALU-bound
— the same reason `uhd` and `gpu_thread` are flat
(`docs/benchmarks/2026-11-24-rife-throughput-levers.md`).

## Quality: the two builds are indistinguishable

`bench/rife-scale.py`, 3 pairs, 0.65×, from 5 s:

| Build | PSNR | MAE | SSIM |
|---|---|---|---|
| fp16 off | 23.62 dB | 10.52 | 0.835981 |
| fp16 on | 23.61 dB | 10.55 | 0.835402 |

0.01 dB, 0.03 MAE, 0.0006 SSIM — below the metric's ability to resolve, while the
frames themselves are measurably different. fp16 arithmetic is therefore
numerically invisible to the eye and free of any precision cost worth listing.

**Caveat, and it is a real one:** these absolute numbers are not interpolation
quality. See the next section.

## Two harness defects this round exposed

1. **`rife-scale.py` scored the alignment check against itself.**
   It printed `score(even_dir, even_dir)`, which is the same folder twice, so it
   returned PSNR `inf` / MAE 0.00 on every run at every scale. That is where the
   2026-11-24 "passthrough frames came back bit-identical, which is the alignment
   proof" claim came from: the check could not fail. It now links a separate
   reference folder and compares the generated even frames against it, and it
   says `WARNING alignment NOT proven` when they differ.
2. **With the fixed check, alignment is not proven** — 3 of 3 even frames differ
   from the reference at both 1.0× and 0.65×. The cause is upstream of RIFE: the
   filtered path returns `YUV444P8` tagged `matrix_s=2020ncl` and mpv's dump
   decodes it with its own default, so generated frames are ~10 % brighter than
   the reference dump (mean 49.59 vs 44.96 on the same frame). A full cross
   matrix of 6 generated × 6 reference frames shows no sharp match anywhere,
   which is the signature of a colour/transfer difference rather than a time
   offset — but until the two dumps share a colour pipeline, the odd-frame scores
   mix interpolation error with that difference.

Consequence for what is published: the 2026-11-24 scale table's **relative**
reading (full scale buys ~0.15 dB) stands only within its own pipeline, and its
alignment proof is withdrawn. The fp16 verdict above does not depend on it —
frame md5s and paired timings carry that.

## Verdict

**Do not ship fp16 arithmetic.** It is numerically free and geometrically free:
-0.3 % once ordering is balanced, -4 % under the corrected harness, both inside
the ±8 % spread this machine shows between runs of a single build. `opt.use_fp16_arithmetic` stays `false` in the shipped build, and the
handoff's "1.2–1.5×" estimate is retracted for good — it was never true.

What this round does buy: the rebuild toolchain now exists and is documented, so
the next engine question (a different model build, a patched kernel) costs an
hour instead of an install.
