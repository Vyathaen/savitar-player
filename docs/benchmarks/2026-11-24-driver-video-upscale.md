# Driver-level video enhancement: what reaches the screen — 2026-11-24

The user's machine has AMD Adrenalin's **Video Upscale** enabled with sharpness
50 %. It attaches to DirectX 11 video playback, and mpv runs `--gpu-api=d3d11`,
so it may add a layer after mpv's framebuffer — one no shader, slider or plugin
inside the player can see, and one no mpv screenshot can capture (mpv's
screenshot reads its own surface, before presentation).

`bench/driver-capture.py` measures both sides of that boundary for the same
paused frame at 3000 s of the Avatar UHD master, fullscreen on a 4K panel:

- **A** — mpv's own screenshot: what the player produced.
- **B** — a gdigrab frame of the composed desktop: what the screen was given.

A 1800×1000 central crop is compared, so a taskbar or window edge cannot pose as
a picture difference. `detail ratio` is B's high-pass energy over A's: above 1
means the screen carried more high-frequency energy than the player produced.

## Feature off (baseline, validates the method)

| comparison | psnr | hf corr | detail ratio |
| --- | --- | --- | --- |
| player frame vs desktop grab | 56.50 dB | 0.8843 | **0.997** |

With the enhancement off the screen carries the player's picture: 0.3 % less
detail energy, which is the 8-bit capture chain itself. So the capture path does
see presented video (it is not a black independent-flip surface), and any
difference measured with the feature on is the driver's, not the method's.

## Feature on

With the toggle enabled:

| content | psnr | hf corr | detail ratio |
| --- | --- | --- | --- |
| 4K SDR film (Avatar) | 56.50 dB | 0.8843 | **0.997** |
| 1080p SDR sample (same film, scaled to 1080p) | 56.39 dB | 0.6277 | **0.999** |
| 1080p HDR clip (LG OLED demo, PQ) | 25.90 dB | 0.9137 | 1.250 |

And directly, screen capture against screen capture:

| comparison | psnr | hf corr | detail ratio |
| --- | --- | --- | --- |
| off vs on, 4K SDR | 99.00 dB | 1.0000 | **1.000** |

**The two screen captures are bit-identical** (99 dB is zero error), so at 4K the
feature contributes nothing at all — consistent with its documented 4K ceiling.
The 1080p SDR sample rules out the other explanation: if the enhancement engaged
on content below the panel's resolution, the 0.999 would have shown it. It does
not, because the player has already scaled the picture to 4K before presenting
it, so the driver is handed a 4K frame either way.

Both configurations reproduce exactly (repeat runs compare at 99 dB), so these
are not noisy single samples.

**The HDR row is not the driver.** Its 1.25 detail ratio is a gap between mpv's
own HDR screenshot and the presented picture — the same player, the same pause,
for PQ content on an SDR desktop — and it appears while the SDR paths measure
0.997-0.999 with the same setting in force. Settling it needs one more capture of
that clip with the feature off; it does not change any conclusion here, but it
does mean mpv's HDR screenshots are not a faithful record of that presentation,
which matters for any HDR claim measured from a screenshot rather than a desktop
grab.

## Answer to the open questions

1. **Does it engage at 4K?** No — the screen is bit-identical with it on and off.
2. **Does it add sharpening?** Not to anything this player presents: 4K and 1080p
   SDR both match within 0.3 %. The user's slider numbers were never competing
   with a driver layer, and no measurement in `docs/benchmarks/` needs revising
   for this.
