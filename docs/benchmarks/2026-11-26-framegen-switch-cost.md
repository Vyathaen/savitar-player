# What a live frame-generation switch costs, and why reuse is not the lever

**Measured:** 2026-11-26, on the user's desktop (RX 7900 XTX, ROCm 10.2 compute
pack), `dev` build of the tree, *A.Working.Man.2025.2160p* (4K, 23.976 fps).
**Round:** measurement only, no version. Ships as documentation with the next
product release.
**Instrumentation:** `framegen apply: <mode> vf written in N ms` (new log line in
`TryReloadFrameGenerationAsync`, after `ApplyFrameGenerationAsync` returns) beside
the existing `framegen resume: <mode> ready after N ms`.

## Why this exists

Switching Frame Generation from Off to Quality freezes the picture for a couple of
seconds. The card now shows a bar for it, but the question was whether the wait
could be removed — by keeping the VapourSynth host warm across switches. That
needs an attribution first: how much of the wait is per switch, and how much is
per player process.

## The numbers

Every switch on the same film, scale 0.65× (2496×1040), target 47.95 fps, live
`vf` swap with playback held (0.60.72):

| Process | Switch | `vf` write | Until picture runs |
|---|---|---|---|
| 1 (fresh launch) | Quality, 1st | **1562 ms** | 2186 ms |
| 1 | Off | 250 ms | 297 ms |
| 1 | Quality, 2nd | **1 ms** | 510 ms |
| 1 | Off | 172 ms | 280 ms |
| 1 | Quality, 3rd | **2 ms** | 549 ms |
| 1 | Off | 159 ms | 188 ms |
| 2 (fresh launch, machine caches warm) | Quality, 1st | **1501 ms** | 2188 ms |
| 2 | Off | 284 ms | 329 ms |

Add the 250 ms debounce and the click-to-picture cost of the first Quality build
is ~2.4 s. Off is a fifth of a second either way.

## What it says

* **The cost is per player process, not per switch.** torch and the ROCm runtime
  are loaded into the player process on the first Quality build; every build
  after that writes `vf` in 1–2 ms, because the modules are already mapped there.
* **It is not a disk-cache effect.** Process 2 started minutes after process 1
  had done three Quality builds, with every file warm in the page cache, and
  still paid 1501 ms.
* **The rest is queue fill.** The 500–550 ms that remain on a warm build are the
  generator producing its first frames before mpv can present them — consistent
  with the 20.1 ms per output frame at this scale (`2026-11-25-rife-cost-attribution.md`).

## Where the 1.5 s goes: `import torch`, not ROCm

The pack's own interpreter (`vapoursynth\python.exe`, with
`packages\compute-pack` on `sys.path`), fresh process, twice:

| Step | Time |
|---|---|
| `import torch` (2.15.0+rocm10.2.0, hip 7.17.26434) | **1.09 s / 1.06 s** |
| `torch.cuda.is_available()` — HIP context | 0.02 s |
| first `cuda` tensor | 0.08 s |

The GPU runtime costs a tenth of a second. The 1.5 s is PyTorch's Python
package being imported — thousands of modules checked for their `.pyc` — and it
is paid again in every new process no matter how warm the disk cache is. That is
also the reason a second build in the same player is 1 ms: the modules are already
in the process.

So ROCm is not what is slow here, and keeping it does not require paying this.
Apart from the ~0.4 s in mpv beyond the import (numpy, `vsrife`, the 4.25 weights),
a native ROCm consumer — ONNX Runtime's ROCm execution provider, MIGraphX, or a
HIP-compiled engine — would run the same model on the same GPU without the Python
framework in the path. That is an engine binding, not a switch tweak, and it is


### DirectML: tried, blocked at the graph

`bench/rife-onnx-export.py` exports the pack's own IFNet 4.25 (weights read from
`vsrife/models/flownet_v4.25.pkl`, `module.` prefix stripped) at the size the card
uses — 2496×1088, i.e. 2496×1040 padded to the pack's modulo 64 — as a 22.8 MB
ONNX graph, and it matches the torch forward it was traced from.

Neither provider can run it:

- **DirectML**: `[ONNXRuntimeError] 1 : FAIL : TransformerMemcpyImpl::IsNodeCompatibleWithProvider
  !node_provider_type.empty() was false. Provider type for GridSample node with name
  '/net/GridSample' is not set.` Disabling the memcpy optimizer does not help.
- **CPU**: `NOT_IMPLEMENTED : Could not find an implementation for GridSample(16) node`.

RIFE warps features and frames with `GridSample` (opset 16) four times per block, so
the whole model fails to load: ONNX Runtime 1.32 has a kernel for neither provider.
A DirectML route therefore needs the warp rewritten as bilinear gather arithmetic
(and then every other DML operator in the graph validated), not just an export — no
frame time was measured, and none is claimed.

What did come out of it: the export itself works and is reproducible, so if a
provider with GridSample support appears (or the warp is rewritten), the model is
ready for it.

## What is obtainable on Windows today: none of them

Probed on the user's machine (Windows 26H2, build 26300.10075, RX 7900 XTX):

| Candidate | State |
|---|---|
| ONNX Runtime **ROCm EP** | Removed from ORT in 1.23; AMD supported it only up to ROCm 7.0, and the install matrix is Ubuntu-only. Dead on Windows. |
| ONNX Runtime **MIGraphX EP** | AMD's ROCm 10.2 matrix lists MIGraphX and ONNX Runtime for **Linux**. On Windows it is reachable only through the Windows ML catalog, which is not present here (no `*MachineLearning*` / `Windows.AI*` package), and ORT 1.32.0 enumerates `CPUExecutionProvider` and `AzureExecutionProvider` only — `get_ep_devices()` returns the CPU alone. The pip name `onnxruntime-ep-migraphx` resolves and installs a **0.0.0 stub**, so a successful install is not evidence of a Windows EP. |
| **HIP-compiled** engine | No HIP SDK for Windows on the machine (no `C:\Program Files\AMD\ROCm`). The pack carries the ROCm DLLs that torch's wheel ships, not a compiler toolchain; porting RIFE to HIP is an SDK install plus a kernel-level port. |

The only torch-free GPU runtime that installs here today is **DirectML**
(`onnxruntime-directml`, same GPU through D3D12) — not ROCm, but it is the one
experiment that can answer whether a native runtime reaches ROCm-class frame
time. It needs RIFE 4.25 exported to ONNX first, and it is unmeasured.

## Consequences for the two ideas that were on the table

* **Keeping a warm VapourSynth host across switches** saves at most the queue-fill
  share (~0.5 s), and only in the case that is already cheap — a second switch in
  the same session. Inside one process there is nothing left to warm: 1 ms of
  write. Not worth an architecture that streams frames out of the player.
* **Pre-warming at open** moves the 1501 ms, it does not remove it, and for a
  player whose remembered mode *is* Quality it is redundant: that player's first
  build already happens inside the open, which is a loading moment anyway. It
  would put 1.5 s of GPU work and several hundred MB of VRAM on every open for
  users who never pick Quality.

The honest lever left is the front-end, not the GPU: `import torch` measured
1.06–1.09 s per process while the HIP context and the first GPU tensor cost
0.10 s together, so a native ROCm consumer would keep the pack's 11.8 ms/frame
(`2026-11-25-rife-rocm-10.2.md`) and drop the load cost to tens of milliseconds — but no ROCm consumer ships
for Windows (table above), so the only testable native runtime here is DirectML,
whose frame time is unknown. Swapping ROCm for the bundled ncnn/Vulkan engine
would also remove it, but it trades 20.4 ms/frame for 11.8 — a different product
decision. Both are engine work, not switch work, and neither is measured.

## Correction: 135 ms was a switch, not a frame

The first version of the two paragraphs above read the 135 ms and 170 ms rows of
`docs/history/271-0.60.73.md` as per-frame times. They are the durations of
*switching* Performance -> Quality (135 ms to apply) and Quality -> Vulkan
(170 ms). Frame throughput is the other table entirely: the ROCm pack is
**11.8 ms/frame** and the shipped plugin **20.4 ms** at the same settings
(`2026-11-25-rife-rocm-10.2.md`). Nothing else in this entry depends on those
two numbers - the load-time finding, the switch table and the DirectML result
stand exactly as recorded - but the sentence now says what was measured.

## Traps this round recorded

1. **A second switch is not a measurement of the switch.** It reads 1 ms instead
   of 1562 ms on the write and makes the problem look solved; only a fresh
   process shows what a user sees.
2. **`framegen resume` is not the filter's creation time.** It includes the
   unpause and the wait for the picture to move, which is why the `apply` line
   was added: without it the 1.5 s and the 0.5 s look like one number.
3. **A resumed picture is not a settled one.** The viewer sees the queue-fill as
   part of the freeze, so the busy bar in the card stays up until the resume
   line, not until the filter exists.
4. **An installable pip name is not a provider.** `uv pip install
   onnxruntime-ep-migraphx` succeeds on Windows and leaves a 0.0.0 stub; the
   question is what `get_available_providers()` lists afterwards.
