# ArtCNN's compile: d3d11 against vulkan

Measured 2026-11-27. Harness: `bench/shadercache-backend.py`. Question: opening a
1080p film and then maximising it freezes the picture for 14 s (8 shader passes,
mpv at exactly 1.00 core) because libplacebo compiles ArtCNN's user shader through
`D3DCompile` on the d3d11 backend. Does the vulkan backend compile the same passes
cheaper, and is its cache as effective?

## Method

`bench/shadercache-backend.py` drives the bundled `dist/mpv/mpv.com` directly — no
player, no window management — with `--vo=gpu-next`, ArtCNN passed as
`--glsl-shaders`, the 1080p film rendered at **3840x2160**, a screenshot as soon as
the first frame is up and then quit. Each backend gets a fresh cache directory and
runs twice (cold, warm); the same run without the shader gives the start-up floor.
The in-app half ran the `dev` build on the same film, counting cache objects and
sampling mpv's `TotalProcessorTime` every 250 ms.

## First frame, bundled mpv, 1080p film at 4K

| backend | ArtCNN | run | seconds | cache objects | cache size |
| --- | --- | --- | --- | --- | --- |
| d3d11 | off | cold | 1.92 | 10 | 0.04 MB |
| d3d11 | off | warm | 1.80 | 10 | 0.04 MB |
| d3d11 | **on** | cold | **15.86** | 18 | 0.24 MB |
| d3d11 | on | warm | 1.82 | 18 | 0.24 MB |
| vulkan | off | cold | 1.95 | 27 | 0.11 MB |
| vulkan | off | warm | 1.93 | 27 | 0.11 MB |
| vulkan | **on** | cold | **2.47** | 43 | 0.56 MB |
| vulkan | on | warm | 1.94 | 43 | 0.56 MB |

Against its own floor ArtCNN costs **13.9 s on d3d11 and 0.5 s on vulkan** — a 25x
reduction. `D3DCompile` is CPU, one pass at a time, one core; libplacebo's vulkan
path caches the compiled SPIR-V, so the driver's own compile is the only part left
and it is cheap here.

## In the player

| event | backend | cache objects | mpv CPU |
| --- | --- | --- | --- |
| first maximise, 1080p film | d3d11 | 31 → 39 (+8) | **1.00 core flat for 14 s**, 5 frames dropped |
| first maximise, same film | vulkan | 68 → 84 (+16) | 0.94 + 0.94 + 0.44 core over 750 ms, then idle; `drops=0` |
| cold cache, open | vulkan | 0 → 28 | first frame at 877 ms, `drops=0` |
| first maximise, cold cache | vulkan | 28 → 44 | ~0.5 s of core, `drops=0`, settle unaffected |

The `shader compile finished` line lands 4 s after the last cache growth because the
watcher waits 8 x 500 ms of quiet, so its window is the timeout, not the compile:
compiles are measured here by cache growth and mpv CPU, not by that line.

## Regressions checked with the vulkan backend

- **Hardware decode**: `hwdec-current = d3d11va-copy` on both the 1080p h264 film and
  the 4K VP9 HDR one — the copy path, not software decode.
- **4K HDR 60 fps**: `vf-fps=59.94`, `avsync=0s`, `drops=0` over 15 s.
- **Frame generation (Advanced)**: `sync report: mode=Advanced fps=59.94 avsync=0s
  drops=0`, perf line `GPU Compute 23% · Video Codec 6%`.
- **Embedded window**: the window settle runs and finishes normally; no ui stalls.

## The fallback, because mpv does not have one

With no vulkan device mpv does not fall back: it exits with **"Error opening/
initializing the selected video_out (--vo) device"** (measured with `VK_DRIVER_FILES`
pointed at a missing file), which on an old machine would leave the player with no
picture. So the backend is the device probe's answer, not a constant:
`VulkanProbe.Available` (the same enumeration that pins RIFE's device) decides
between vulkan and d3d11 once at startup, before any window starts an mpv.

Both paths measured on this machine:

| run | probe | `--gpu-api` | log | playback |
| --- | --- | --- | --- | --- |
| normal | device present | vulkan | `gpu: mpv backend vulkan (a device is present)` | `drops=0`, `vf-fps=29.97` |
| `VK_DRIVER_FILES` missing | loader returned -9 | d3d11 | `gpu: mpv backend d3d11 (no vulkan device)` | `drops=0`, `vf-fps=29.97` |

## The watchdog

The probe cannot tell a working device from one mpv cannot present on, and the two
failures look different: with no ICD mpv usually exits with the vo-init error, but in
one run here it **kept playing audio with `vo-configured` false** and every
diagnostics field reading n/a - a player with no picture that looks alive. Both are
covered once per session:

- mpv's last output contains `Error opening/initializing the selected video_out` →
  switch the backend and replay;
- `vo-configured` is still false **8 s** after the file reports loaded → retry the
  same open on d3d11 (`paused` state preserved, because a restart carried over the
  paused state of a playback that never began), or throw if d3d11 has already been
tried.

Verified by forcing the backend with the loader present and the ICD missing
(`VK_DRIVER_FILES` → absent file, `SAVITAR_GPU_API=vulkan`): `gpu: falling back to
d3d11 (no video output within 8 s)` at 8.5 s, then a d3d11 mpv playing at
`vf-fps=59.94`, `avsync=0s`, `drops=0`. `SAVITAR_GPU_API` is a diagnostics hook for
exercising exactly this path; the normal run never sets it.

## Native HDR: measured against d3d11 on the same chart

Desktop in HDR (M32UC, 10-bit advanced colour) **before the player started**,
`bench/out/chart-hdr-1000.mkv` fullscreen, `HdrMode Dynamic` / `HdrDisplay Auto`, so
both runs used the same plan (`--target-colorspace-hint=yes`, `--target-trc=auto`,
`--target-peak=465`, `--target-contrast=800000`, `--hdr-reference-white=360`). Levels
read off the composited desktop with the harness's surface grab (`ddagrab`, 16-bit
unity fitted per run at 159.88 nit); the d3d11 run forced with `SAVITAR_GPU_API=d3d11`
in the same session.

| patch | d3d11 | vulkan | delta |
| --- | --- | --- | --- |
| 10 nit | 11.2 | 11.2 | 0 |
| 100 nit | 106.9 | 107.2 | +0.3 % |
| R1000 | 584.9 | 584.9 | 0 |
| G1000 | 738.2 | 738.8 | +0.1 % |
| B1000 | 361.6 | 361.6 | 0 |
| C1000 | 532.1 | 532.4 | +0.1 % |
| peak | 2153.4 | 2173.4 | +0.9 % |

Vulkan's native-HDR tone map is the same as d3d11's to within 1 % on every patch, and
the 2480/4000-nit patches compress to 405/546 nit under the dynamic map exactly as the
SDR-path measurements already documented. The 4K HDR film also plays native HDR here
at `vf-fps=59.94`, `avsync=0s`, `drops=0`.

## Unmeasured

- Other GPUs and drivers: one AMD machine. The watchdog covers what this one can
  simulate; a driver that presents *wrongly* (not not-at-all) is not covered.
- The share viewer on a second PC, and long sessions.

## Verdict

`--gpu-api=vulkan` in `MpvClient`, kept in the tree and in `dev`. It removes the
multi-second freeze that was reported on a first maximise; the cache still holds
across restarts, and no playback regression was measured on this machine.
