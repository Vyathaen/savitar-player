# Per-title sharpening strength — 2026-11-24

Question: should the sharpening slider mean a different strength per title, the
way deband now picks its tier from bit depth?

Answer: no for every metadata signal that was tested (upscale ratio, bit depth of
the encode, compression), and yes for one: whether ArtCNN is in the chain. That
is what Auto compensates, at 0.75.

Harnesses: `bench/sharpen-auto.py` (real frame, sweep of slider positions, with
`--crf` for a re-encode round trip and `--ratios` for a downscale/upscale round
trip) and `bench/sharpen-artcnn.py` (the same frame rendered through the bundled
mpv with and without `ArtCNN_C4F16.glsl`). Both score with
`bench/adaptive-sharpen-sim.py`, the numpy port of the shipped shader, checked
against gpu-next at mean |sim − gpu| 0.109 codes.

Metrics, all on 8-bit codes:

- **acut** — edge-gradient energy gain against the unsharpened frame, in %.
- **halo** — overshoot past the source's own local range (9 px window) within
  6 px of a strong edge, 99th percentile. A value inside the range is a
  legitimate steeper edge, not a halo; the first version of this metric measured
  the max |sharpened − source| beside an edge and reported 26–47 codes at every
  slider, which was the pass steepening edges, not ringing.
- **noise** — high-pass sigma over the flattest quarter of 32 px blocks.
- **block** — energy on the 8-px coding grid against the rows either side.

## The upscale ratio does not change the trade

Avatar UHD master, 960×540 crop, at 3000 s.

| upscale | slider 25 | 50 | 100 | halo at 25 / 100 |
| --- | --- | --- | --- | --- |
| 1× | +28.2 % | +44.2 % | +65.7 % | 7.26 / 17.03 |
| 1.5× | +27.4 % | +43.0 % | +63.8 % | 6.83 / 16.98 |
| 2× | +25.2 % | +39.9 % | +59.3 % | 7.03 / 16.61 |

A softer picture gains *less* from the pass, not more: sharpening cannot invent
detail a downscale removed, and the halo it costs stays level. Gain per code of
halo is 3.9 % at 1× and 3.7 % at 2× — the same line. So "upscaled titles need
more sharpening" is not supported, and there is no per-title slope to fit.

## Nor does compression

Same frame re-encoded with x265 before scoring.

| encode | slider 25 | 50 | 100 | block at 100 |
| --- | --- | --- | --- | --- |
| clean (lossless round trip) | +28.2 % | +44.2 % | +65.7 % | 1.030 |
| crf 18 | +26.8 % | +42.1 % | +62.5 % | 1.029 |
| crf 32 | +23.5 % | +37.7 % | +56.8 % | 1.012 |

A thin encode gains less and its coding lattice is amplified *less* than a clean
frame's genuine detail (1.012 against 1.030), so a low-bitrate title is not a
reason to back the slider off either.

## ArtCNN is a real per-title term

2× upscale, rendered by the bundled mpv (`gpu-next`, `d3d11`, `ewa_lanczos`
0.981251) at 960×540 with and without the shipped shader:

| chain | slider 0 | 40 | 60 | 80 | 100 |
| --- | --- | --- | --- | --- | --- |
| adaptive sharpen only | +0.3 % / 0.09 | +32.7 % / 9.41 | +42.1 % / 12.00 | +49.7 % / 14.18 | +56.2 % / 16.24 |
| ArtCNN + adaptive sharpen | +7.6 % / 2.86 | +41.2 % / 12.51 | +50.8 % / 15.31 | +58.7 % / 17.46 | +65.5 % / 19.56 |

(acutance / halo; ArtCNN alone reads +7.3 % / 2.86.)

Slider 60 on top of ArtCNN measures **+50.8 %** against **+49.7 %** for slider 80
alone — the same total edge enhancement, one code more halo. So the mapping is
`slider × 0.75` while ArtCNN runs, and the two passes stay on the same
gain-per-halo line at every strength measured (+41.2 vs +42.1 at 40,
+58.7 vs +56.2 at 80, +65.5 vs +62.5 at 100 after compensation).

## ArtCNN or adaptive sharpen: against the truth

`bench/sharpen-artcnn.py --truth` adds the one comparison that is not a taste
question. The real 4K frame, cropped and reduced to 960×540, is the truth; a
480×270 copy of it is upscaled back, so every row is judged against the picture
that actually exists. `hf corr` correlates the detail each chain adds with the
truth's own detail (1 = the same detail), `acut err` is its edge energy against
the truth's (1.0 = exactly as crisp).

| chain | psnr dB | hf corr | acut err | halo |
| --- | --- | --- | --- | --- |
| plain upscale | 46.81 | 0.6485 | 0.971 | 0.00 |
| sharpen 40 | 41.19 | 0.6108 | 1.288 | 9.41 |
| sharpen 60 | 39.36 | 0.5832 | 1.380 | 12.00 |
| sharpen 100 | 37.03 | 0.5466 | 1.516 | 16.24 |
| ArtCNN | 46.52 | 0.6470 | 1.042 | 2.78 |
| ArtCNN + sharpen 40 | 39.55 | 0.5612 | 1.371 | 12.51 |
| ArtCNN + sharpen 60 | 37.90 | 0.5357 | 1.464 | 15.31 |
| ArtCNN + sharpen 100 | 35.78 | 0.5055 | 1.607 | 19.56 |

ArtCNN barely moves away from the truth (46.52 against 46.81 dB, detail
correlation 0.6470 against 0.6485) while adding 4 % acutance and 2.8 codes of
overshoot: it is reconstruction, and it is nearly free. Adaptive sharpen is not
reconstruction — even at 40 it costs 5.6 dB and pushes edge energy 29 % past the
real picture, rising to 9.8 dB and 52 % at 100. It is an exaggeration control,
which is what a sharpness slider should be: on a 4K display at normal viewing
distance the eye loses acutance, and the slider is how the user buys it back.

The two answer different questions. ArtCNN is the better *refiner* (more detail
for almost no error); adaptive sharpen is the better *sharpener* (3.5 % acutance
per code of halo against ArtCNN's 2.6 %, and it is the one the slider can move).
Neither replaces the other, which is why the chain runs both.

## Forcing ArtCNN at 1:1 (where it is skipped)

`bench/sharpen-artcnn.py --native` deletes the shader's `//!WHEN` guard and shows
the real frame at 1:1. Its hook still declares a 2x output, so at native size the
pass runs as a supersample: refine at double size, let the output bring it back.

| chain at 1:1 | psnr dB | hf corr | acut | halo |
| --- | --- | --- | --- | --- |
| plain (capture floor) | 49.77 | 0.7764 | 0.999 | 0.00 |
| ArtCNN forced | **49.83** | **0.8011** | 1.018 | 0.79 |
| sharpen 40 | 40.57 | 0.6997 | 1.360 | 7.98 |
| sharpen 60 | 38.61 | 0.6736 | 1.465 | 10.44 |
| sharpen 100 | 36.21 | 0.6430 | 1.628 | 14.62 |
| ArtCNN + sharpen 60 | 38.38 | 0.6873 | 1.491 | 11.23 |

At 1:1 ArtCNN is not a sharpener: +1.8 % acutance with under a code of
overshoot, against +36 % at slider 40. What it does do is *improve* the match to
the real picture — PSNR 49.83 against 49.77 and detail correlation 0.8011 against
0.7764 — so the refinement it performs is worthwhile even with no upscale, at a
small fraction of the sharpening pass's cost in fidelity. It still cannot replace
the slider, which is there to exaggerate.

The open question is not quality but price: at 1:1 the pass runs as a 2x
supersample, which is roughly 4x the pixels a 1:1 frame costs, on all five of its
passes. Whether that fits a 4K 60 Hz picture has not been measured, which is why
the 1.3x guard stays.

## The price of forcing it at 1:1 (the "4K to 8K" idea)

`bench/artcnn-8k.py`. On a 4K panel an 8K intermediate *is* a 2x supersample, so
"make the 4K movie 8K" and "run ArtCNN at 1:1" are the same experiment: the pass
declares a 2x output, refines at 7680x4320, and the video output brings it back.

The cost is measured as throughput, because `estimated-vf-fps` reports the source
rate and cannot show headroom. mpv renders 240 frames of the film at 4K with
`--untimed`, and the wall clock gives the rate:

| chain at 4K | 240 frames | rate |
| --- | --- | --- |
| shipped (ArtCNN skipped at 1:1) | 2 098 ms | **114.4 fps** |
| ArtCNN forced (8K supersample) | 16 863 ms | **14.2 fps** |

8x the time, and 14.2 fps is below the film's own 23.976, so the picture would
drop more than two frames in five. Playback at film rate held 23.98 fps with no
drops in both configurations — that measurement proves nothing either way,
because the source rate caps it; throughput is what separates them.

The quality gain does not pay for that: at 4K the supersample reads 41.89 dB and
detail correlation 0.6357 against 41.93 / 0.6067 for the shipped path — a real
but small gain in detail match, for 0.04 dB of fidelity. On the 960x540 spot
check the same trade was +0.06 dB and +0.025 correlation.

So the 1.3x guard stays: above it ArtCNN is the upscaler the picture needs; at
1:1 it would be a 4x-pixel refinement that costs eight times the frame time for
detail the eye cannot separate. Nothing ships from this, and the guard's comment
in the shader keeps that reason.

## What ships

`SharpenTuning`: `Ratio = min(outputW/sourceW, outputH/sourceH)` (the axes
ArtCNN's own guard needs, both above 1.3), `UpscaledFactor = 0.75`,
`Resolve(manual, ratio, auto)`. Auto is off by default — sharpening strength is
taste — and when it is on the slider stays the target; only the term ArtCNN adds
is taken back out.

The frame sizes come from `MediaInfo.Width/Height` against the video surface in
device pixels, so the decision is made from what the player already knows when it
builds the shader chain: no extra decode, no extra process, and the log line
`upscale chain: … auto=60 (auto: 80 x 0.75, 2x upscale)` states what it did.
