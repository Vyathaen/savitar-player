# 2026-11-22 — RIFE 4.25 Lite vs 4.26, and HDR presentation

Machine: Windows 11, AMD Radeon RX 7900 XTX, Gigabyte M32UC at 3840×2160/144 Hz
(display reports 465-nit peak, SDR white 360 nit), Ryzen-class CPU.
Commands: `bench/rife-bench.ps1`, `bench/hdr-probe.ps1`, `bench/metrics.py`.

## Why this file exists

Release 0.43.0 switched Quality to RIFE 4.25 Lite on the strength of a
comparison that was **not like-for-like**: the 4.26 runs passed `uhd=True`
while the shipped player and the Lite runs pass `uhd=False`. The 240-frame
"1.09 s vs 4.04 s" (~3.7×) result is not reproducible by any path and is
withdrawn. Two further facts matter:

- `flownet_uhd.param` in the 4.26 folder is byte-identical to `flownet.param`
  (md5 `668857b87c8751a1a0ff4e77ece476ad`), so `uhd=True` selects the plugin's
  internal 0.5× resize path, not separate trained weights.
- Lite is kept because upstream has no 4.26 Lite build and Practical-RIFE
  recommends 4.25 — **not** because of a measured speed or quality win.

## Quality against real intermediate frames

Source `2715412-uhd_3840_2160_30fps.mp4` (3840×2160, 30 fps, 8-bit SDR). 121
consecutive frames decoded to raw RGB; the 60 **even** frames were fed to RIFE
and the generated odd frames were compared with the original odd frames.
Settings for every run: `scale=0.65`, `gpu_thread=8`, `sc=True`, 4:4:4 output.

| Model | PSNR | SSIM (8×8 luma) | MAE |
|---|---|---|---|
| 4.25 Lite, `uhd=False` | 31.10 dB | 0.979247 | 1.26 |
| 4.26, `uhd=False` | **31.47 dB** | **0.979894** | **1.21** |
| 4.26, `uhd=True` | 31.47 dB | 0.979894 | 1.21 |

No generated frame was bit-identical to its reference in any run, so both
models genuinely interpolate.

## Throughput — mpv path, 240 output frames, 0.65×, 8 threads, 4 concurrent

Source `2715412-uhd_3840_2160_30fps.mp4`, 30 fps → 60 fps, start 5 s.

| Run | Wall | Steady | ms/frame |
|---|---|---|---|
| 4.25 Lite, `uhd=False` | 9.49 s | 30.0 fps | 33.3 |
| 4.25 Lite, `uhd=True` | 9.07 s | 31.7 fps | 31.5 |
| 4.26, `uhd=False` | **8.57 s** | **34.0 fps** | **29.4** |
| 4.26, `uhd=True` | 9.81 s | 28.9 fps | 34.6 |

Direct filter graph, 2496×1404, 240 frames, no output resize: Lite 3.734 s
(64.3 fps), 4.26 3.441 s (69.8 fps). The mpv number is the one that matters for
the player, and it is the calibration behind
`RifeTuningService.EstimateThroughputFps` (9.5 ms per output frame per
megapixel).

Consequence for the product: on this card a 4K30 source at 0.85× render scale
estimates **18 fps**, so a 2× target of 60 fps is unreachable and will drop
frames. The plan line and app log now say so instead of letting the drop
counter be the only signal:

```
plan: source=30 display=60 sync=2 mode=Advanced est=18
note=target 60 fps is above the measured 18 fps ceiling · frames will drop
```

## HDR presentation

Source `2020 LG OLED l  The Black 4K HDR 60fps.mp4`: VP9 profile 2,
`yuv420p10le`, `bt2020nc/bt2020/smpte2084`, 1920×1080 at 59.94 fps. Desktop
switched into HDR mode by hand.

Display confirmation from mpv's D3D11 output query:

```
Queried output: \\.\DISPLAY1, 3840x2160 @ 10 bits, colorspace: RGB_FULL_G2084_NONE_P2020
Dynamic tone map target: 475 nits (display 465 nits, exposure 0.981x, scene avg 0.0 nits)
```

Each mode validated through the app's own setting and read back over mpv IPC
at 19.894 s:

| Mode | tone-mapping | compute-peak | target | colorspace-hint | sharpen | HDR shader |
|---|---|---|---|---|---|---|
| Auto (HDR display on) | `auto` | `auto` | `auto` | `True` | off | none |
| Dynamic | `bt.2446a` / `default` | `True` | 300 / gamma2.2 / bt.709 | auto | on | loaded |
| Static | `mobius` / `0.300` | `False` | 300 / gamma2.2 / bt.709 | auto | on | loaded |
| Passthrough | `auto` | `auto` | `auto` | `True` | off | none |

Peak detection adapts with the scene (same file, same settings):

```
start 5s : Dynamic tone map target: 308 nits (display 300 nits, exposure 0.973x, scene avg 1.5 nits)
start 32s: Dynamic tone map target: 312 nits (display 300 nits, exposure 0.961x, scene avg 15.8 nits)
```

Frame mean luma of the same paused frame, captured from the screen:
**65.4** dynamic, **48.6** static, **113.7** passthrough.

## Known gaps

- The CCD advanced-colour query (`DisplayConfigGetDeviceInfo` types 2/9/11)
  returned `ERROR_GEN_FAILURE` from an external PowerShell session on this
  machine. The app's own probe succeeded and reported
  `HDR on · 10-bit · SDR white 360 nit | monitor=M32UC`, so the in-app path is
  the one that is exercised; `bench/hdr-probe.ps1` falls back to mpv's log.
- The 1080p comparative figures quoted in 0.43.0 were never reproduced and
  have been removed rather than restated.
