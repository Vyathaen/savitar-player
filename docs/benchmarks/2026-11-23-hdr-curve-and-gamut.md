# HDR tone-mapping curve, peak detection and gamut mapping, measured

2026-11-23. Harness: `bench/hdr-tonemap.py`. Display: Gigabyte M32UC, Windows HDR **off** (SDR desktop, Windows reporting SDR white 80 nits), 3840×2160 10-bit, 144 Hz. mpv 0.41 with `--vo=gpu-next --gpu-api=d3d11`.

Content: `D:\Downloads\2020 LG OLED l  The Black 4K HDR 60fps.mp4` (HDR10, `bt2020nc/bt2020/smpte2084`), frames at 25 s (dark tea kettle on dark stone) and 45 s (oil and glass with speculars). Plus a synthetic 1280×720 chart: x265 10-bit, `bt2020/smpte2084`, `master-display` 4000 nits, `max-cll 4000,400`, neutral stair 0.05 → 4000 nits in eight steps, 24 saturated BT.2020 patches at 10/100/1000 nits, black patch.

## Capture method matters

mpv's `screenshot-to-file … video` grabs the frame **before** the VO's colour management. With that mode every curve and every `target-peak` measured identically, because the returned image was the raw PQ code values: a 1000-nit patch landed at code 191 (PQ 0.751 × 255) for `target-peak` 100, 300 and 1000 alike. After switching to the `window` mode the same patches separated by more than 30 codes per stop of target peak, and `--target-peak=auto` resolved to the same table as `--target-peak=200`, i.e. mpv reads ~200 nits from this panel.

The window screenshot arrives at the display's pixel size, not the video's, so the harness resamples to 1280×720 with nearest-neighbour before reading patch centres.

## Neutral stair, chart, SDR target

`target-peak=300`, `gamut-mapping-mode=perceptual` unless stated:

| patch | bt.2390 | bt.2446a | st2094-40 | mobius 0.3 | clip |
|---|---|---|---|---|---|
| 0.05 nit | 10.0 | — | — | — | 6.0 |
| 0.5 nit | 19.0 | — | — | 12.0 | 6.0 |
| 18 nit | 69.0 | — | — | 63.1 | 63.0 |
| 100 nit | 128.0 | — | — | 138.0 | 138.0 |
| 1000 nit | 223.0 | — | — | 238.0 | **255.0** |
| 4000 nit | 253.0 | — | — | 253.0 | **255.0** |

`clip` is the only operator that drives 1000-nit white into a flat 255: everything above the target peak is lost, and because it works per channel, saturated colours lose one channel before the others and shift hue on the way.

Target-peak sweep with `bt.2390` on the same chart:

| target | 0.5 nit | 18 nit | 100 nit | 4000 nit |
|---|---|---|---|---|
| 80 | 22.2 | 80.0 | 139.0 | 254.0 |
| 150 | 21.9 | 78.0 | 137.0 | 253.7 |
| auto (=200) | 21.0 | 75.0 | 134.0 | 253.3 |
| 300 | 19.0 | 69.0 | 128.0 | 253.0 |

The shipping build used 300 for every display; `auto` is what mpv resolves here, and it sits 6 codes below the fixed 300 at reference white and 6 above at 18-nit grey — a consistent mid-tone lift of about 6 %.

## Real frames

Dark frame (25 s), `perceptual`, `target-peak=auto`, `hdr-compute-peak=no` unless stated. "dark" is mean luma of pixels below 40; "green" is `G − (R+B)/2` over those pixels, in 8-bit codes.

| curve / flags | mean | dark | p99.5 | green |
|---|---|---|---|---|
| old Dynamic: bt.2446a, compute-peak=yes, clip, 300 | 32.1 | 19.6 | 89.7 | **3.11** |
| old Static: mobius 0.3, clip, 300 | 20.6 | 14.4 | 70.4 | 1.23 |
| bt.2390, compute-peak=no, auto (shipped Static) | 29.6 | 18.4 | 86.6 | 2.45 |
| st2094-40, compute-peak=no, auto (shipped Dynamic) | 32.0 | 19.5 | 88.1 | 2.89 |

Glass frame (45 s).

| curve / flags | mean | dark | p99.5 | fringe % | green |
|---|---|---|---|---|---|
| old Dynamic (bt.2446a, peak, clip, 300) | 26.7 | 5.3 | 165.2 | **2.0** | −1.40 |
| old Static (mobius, clip, 300) | 29.0 | 4.5 | 190.9 | 1.7 | −1.16 |
| bt.2390, no peak, perceptual, auto | 34.7 | 4.7 | 204.6 | 0.1 | −1.54 |
| st2094-40, no peak, perceptual, auto | 34.7 | 4.8 | 204.9 | 0.2 | −1.63 |

"fringe %" counts bright pixels (luma > 170) where one or two channels are pinned at 255 but not all three — the hue-shifting clip. The old Dynamic's red halo around the glass is that 2.0 %.

## Curve sweep with the shipped rest of the flags

Same harness, `perceptual`, `auto`, `hdr-compute-peak=no`:

| curve | 25 s mean/dark/p99.5/green | 45 s mean/dark/p99.5/green |
|---|---|---|
| bt.2390 | 29.6/18.4/86.6/2.45 | 34.7/4.7/204.6/−1.54 |
| bt.2446a | 27.3/19.9/69.1/2.48 | 27.2/5.3/163.7/−1.48 |
| st2094-40 | 32.0/19.5/88.1/2.89 | 34.7/4.8/204.9/−1.63 |
| st2094-10 | 23.5/15.0/78.5/1.16 | 30.6/4.4/186.1/−1.33 |
| spline 0.5 | 26.7/18.5/77.5/2.19 | 29.5/4.9/169.1/−1.44 |

BT.2446a is the only curve that loses more than a couple of codes of highlight (p99.5 163.7 against 204.6). ST 2094-10 keeps the darkest shadows and the smallest green excess, but sits 6 codes below BT.2390 in mean luma on the dark frame, which is the "flat and dark" reading the Off mode already had. ST 2094-40 matches BT.2390's highlights while following HDR10+ metadata when a file has it, so it is the Dynamic curve.

## What is not covered

Windows HDR was off for every measurement here, so the `NativeHdr` path (HDR desktop: `target-colorspace-hint=yes`, `target-trc`/`target-prim` left on `auto`) is reasoned from mpv's swapchain behaviour and the earlier 0.46.0 HDR-session logs, not re-measured in this session.
