# Native HDR desktop — instrument and numbers (2026-11-23)

Measured on the M32UC desktop with **Windows HDR on**: `enabled=True supported=True bits=10 sdrWhiteNits=360` (`bench/display-hdr.ps1`).

## Instrument

`bench/hdr-tonemap.py --hdr` runs mpv windowed (`--geometry=1280x720+80+80`, title `HDR Probe`), finds that window's rect through `EnumWindows`/`GetWindowRect` with the process DPI-aware, and grabs it with Desktop Duplication:

```
ffmpeg -f lavfi -i ddagrab=output_idx=0:framerate=30:draw_mouse=0:output_fmt=10bit:offset_x=..:offset_y=..:video_size=1280x720 \
       -frames:v 3 -vf hwdownload,format=x2bgr10le -pix_fmt gbrp10le -f rawvideo desktop.raw
```

Why not mpv's screenshot: `screenshot-to-file` renders its own target, so the PNG carries mpv's screenshot transfer rather than the PQ the display is handed. A transfer fitted from those captures put the 18-nit patch at 246 "nits"; the old `--hdr` path was rewritten after that.

Path selection matters: `output_fmt=rgbaf16` saturates at scRGB 1.0 (80 nits, `max` exactly 1.0 in a full-desktop capture) and `format=bgra` yields an SDR composite. Only the 10-bit path carries the HDR surface.

Scale is measured, not assumed: the buffer is scRGB linear where **512 = 80 nits**, from the chart's own patches — 18/10/2 nit read 115.2/65.2/14.1 codes → 17.97/10.19/2.19 nits. Ceiling: **160 nits** (1023 = 2.0).

## Resolved peak

`target-peak=auto` via a sweep of explicit values through `st2094-40` (bt.2390 renders identically for 350–4000, so it cannot read a peak back):

| peak | 2 nit | 10 nit | 18 nit | 100 nit | distance to auto |
|---|---|---|---|---|---|
| 400 | 3.12 | 14.10 | 24.67 | 126.02 | 3.90 |
| **450** | **3.13** | **14.37** | **25.37** | **129.92** | **0.00** |
| 500 | 3.24 | 14.80 | 25.92 | 133.27 | 3.35 |

Windows reports **450 nits** for this HDR desktop.

## Chart, before the fix

18 / 100 / 203 / 1000 / 4000 nit patches, absolute nits (160 = ceiling):

| mode | 18 | 100 | 203 | 1000 | 4000 |
|---|---|---|---|---|---|
| Off | 18.0 | 93.0 | 159.8 | 159.8 | 159.8 |
| Passthrough | 18.0 | 93.0 | 159.8 | 159.8 | 159.8 |
| Static (bt.2390, compute-peak=no) | 36.8 | 159.8 | 159.8 | 159.8 | 159.8 |
| Dynamic (st2094-40, compute-peak=no) | 25.4 | 129.9 | 159.8 | 159.8 | 159.8 |

Ablation, one flag at a time (`--target-colorspace-hint=yes --target-peak=auto --gamut-mapping-mode=perceptual`):

| flags | 2 nit | 10 nit | 18 nit | 100 nit |
|---|---|---|---|---|
| untouched | 2.20 | 10.19 | 18.00 | 93.02 |
| `auto` curve + `hdr-compute-peak=no` | 2.82 | 13.28 | 23.81 | 110.21 |
| bt.2390 | 3.79 | 17.80 | 31.68 | 157.52 |
| bt.2390 + `hdr-compute-peak=no` | 4.37 | 20.73 | 36.83 | 159.84 |
| bt.2390 + `target-peak=450` | 3.79 | 17.80 | 31.68 | 157.52 |
| bt.2390 + `target-trc=pq` | 3.79 | 17.80 | 31.68 | 159.84 |
| bt.2390 + `target-contrast=450` | 9.19 | 26.15 | 41.20 | 159.84 |
| st2094-40 | 2.41 | 10.90 | 19.06 | 99.72 |
| st2094-40 + `hdr-compute-peak=no` | 3.13 | 14.37 | 25.37 | 129.92 |

bt.2390 is insensitive to the destination peak on a PQ target and lands on st2094-40's *2000–4000-nit* ladder, i.e. it maps the content's 4000-nit range onto 10000. `--hdr-compute-peak=no` alone lifts every curve because it maps against the container peak.

## Chart, after the fix (shipped 0.48.8)

| mode | 18 | 100 |
|---|---|---|
| Off | 18.0 | 93.0 |
| Passthrough | 18.0 | 93.0 |
| Static (peak-aware default, no curve) | 18.0 | 93.0 |
| Dynamic (st2094-40, peak detection auto) | 19.1 | 99.7 |

## Real frames

`D:\Downloads\2020 LG OLED l  The Black 4K HDR 60fps.mp4` — 25 s kettle, 45 s oil/glass. Mean / p99.5 nits, dark-pixel share, green and red excess in PQ codes:

| mode | 25 s | 45 s |
|---|---|---|
| Off | 6.5 / 129.1 / 45.4 % / +6.93 / +1.71 | 19.7 / ≥160 / 65.1 % / −1.20 / +4.55 |
| Passthrough | 6.5 / 129.1 / 45.4 % / +6.93 / +1.71 | 19.7 / ≥160 / 65.1 % / −1.20 / +4.55 |
| Static | 6.5 / 129.1 / 45.4 % / +6.93 / +1.71 | 19.7 / ≥160 / 65.1 % / −1.20 / +4.55 |
| Dynamic | 7.0 / 129.1 / 43.5 % / +7.03 / +2.70 | 21.2 / ≥160 / 64.5 % / −1.18 / +4.43 |

## Not covered

- The panel's physical peak: 450 is what Windows reports, and the capture cannot show above 160 nits.
- HDR calibration (the Windows calibration app) does not enter the video path — the swapchain is written directly — but it does set the reported SDR white level used for SDR-in-HDR compositing, so `sdrWhiteNits` is configuration-specific.
- Adaptive sharpen and the HDR card's warning were not measured (shader and UI, orthogonal to tone mapping).
