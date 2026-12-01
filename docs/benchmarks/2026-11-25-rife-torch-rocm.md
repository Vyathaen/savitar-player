# A ROCm/CUDA RIFE pack, investigated and rejected

**Investigated:** 2026-11-25, on the user's desktop (RX 7900 XTX, gfx1100,
driver 32.0.32029.2010).

> **Superseded, same day.** Two claims below are wrong: 7.2.1 was *not* "the
> newest published" (ROCm 10.2.0 shipped 2026-11-18 with
> `torch 2.15.0+rocm10.2.0` on Windows), and the "segfault" was the model
> auto-download crashing inside the trimmed interpreter, not the filter. On that
> stack the pack is **42 % faster than the shipped plugin** with no quality
> loss - see `docs/benchmarks/2026-11-25-rife-rocm-10.2.md`. The wheel sizes, the
> shim story and the traps below remain an accurate record of the 7.2.1 attempt.
**Round:** measurement only, no version, and **no feature**. The gate for this
round was "only if measurements hold"; they did not.
**Harness:** `bench/rife-torch.py` (new).

## The question

Can the player offer a downloadable compute pack that runs RIFE on ROCm (AMD),
CUDA/TensorRT (NVIDIA) or XPU (Intel) instead of the shipped ncnn + Vulkan
plugin, plus a button in the Quality card to fetch it?

It cannot be done by rebuilding the plugin: `librife.dll` is ncnn, and ncnn has
no CUDA/HIP/SYCL backend. The only route to any vendor backend is the PyTorch
implementation, `vsrife` — so the pack is a PyTorch install, not an engine build.

## What was actually got running

On this machine, and it is worth recording because "ROCm on Windows is
unsupported" turns out to be too strong:

| Step | Result |
|---|---|
| AMD Windows wheel index | `repo.radeon.com/rocm/windows/rocm-rel-7.2.1/`, torch **2.9.1+rocm7.2.1** (the newest published) |
| torch install | 783 MiB wheel, 1.2 GB on disk |
| `rocm-sdk-core` + `rocm-sdk-libraries-custom` | 615 MB + 467 MB wheels |
| `import torch` | fails: `ModuleNotFoundError: rocm_sdk` — AMD publishes no such wheel for Windows, and torch calls `rocm_sdk.initialize_process()` at import. Had to write the shim by hand (preload the HIP DLLs). |
| the bundled VapourSynth interpreter | also fails: it is a trimmed embeddable build with no `_socket`, `_multiprocessing`, `_overlapped` or `_ssl`, all of which torch imports. Needed 30 extension modules copied from a full CPython 3.12 install. |
| finally | `torch 2.9.1+rocm7.2.1`, HIP 7.2, `cuda.is_available() True`, device `AMD Radeon RX 7900 XTX`, fp16 matmul correct |
| `vsrife` 5.6.0 (5.7.0 needs torch ≥ 2.10) | imports |

## Why it still does not ship

1. **It crashes the player.** With every piece in place, the player's own filter
   script through `vsrife` **segfaults mpv** (exit 139, no filter error printed).
   The ncnn plugin runs the identical script fine. No throughput number could be
   taken at all — worth knowing that the first timing pass reported
   `0.0 ms/frame`, which was mpv dying instantly rather than a fast engine.
2. **Size.** 783 + 615 + 467 MiB of wheels: **1.87 GB to download, ~2.9 GB on
   disk** before any model, against a 213 MB player. That is not a "several
   hundred MB" pack, and it is the smallest configuration that can work.
3. **It needs to patch the shipped interpreter.** Torch will not import inside
   the bundled VapourSynth python without extra stdlib extension modules — the
   pack would have to write into `dist/vapoursynth`, not just sit in a folder.
4. **The fast path is NVIDIA-only.** Upstream's 40–50 %-over-ncnn claim is
   TensorRT (`trt=True`). On AMD that path does not exist, so the AMD case is
   plain eager HIP — unproven against ncnn and, here, not even runnable.

## Intel

Yes, Intel has an equivalent, and it is the cleanest of the three: PyTorch's
**native XPU backend**, supported on Windows 11 for Arc A/B-series and Core
Ultra with Arc graphics since PyTorch 2.5, installed with
`pip install torch torchvision torchaudio --index-url https://download.pytorch.org/whl/xpu`.
The separate Intel Extension for PyTorch is retired (upstreamed, archived March
2026). One catch for this use: `vsrife` 5.6.0 hardcodes
`torch.device("cuda", device_index)`, so an Intel pack needs a patched device
layer, and it is untested here (no Intel GPU). Intel GPUs already run the shipped
ncnn Vulkan plugin, so the upside is unproven rather than obvious.

## Decision

**No compute pack, no download button, no engine switch.** `librife.dll` stays
the only RIFE engine in the box, RIFE stays at 0.65× with `uhd` off and 8 threads,
and the Quality card is unchanged. The measured levers that remain are the
product-level ones in
`docs/benchmarks/2026-11-25-rife-cost-attribution.md` (target rate, render scale),
not a vendor backend.

The rebuild toolchain installed for the fp16 round (BuildTools, CMake, Vulkan SDK)
was removed afterwards: nothing in the plan needs to compile the plugin again.

## Traps worth keeping

* ROCm pretends to be CUDA: `torch.version.hip` is set, yet the device is
  `torch.device("cuda")`. `cuda.is_available() == True` on an AMD card.
* A filter that **segfaults** prints nothing and exits instantly, so a timing
  harness that only greps for `Disabling filter` sees a 0 ms miracle. Check the
  process exit code.
* `--vf=vapoursynth=file=` wants the `.vpy` extension, or it reports a script
  error that reads like a Python traceback.
