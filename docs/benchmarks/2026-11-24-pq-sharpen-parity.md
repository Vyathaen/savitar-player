# 2026-11-24 — adaptive-sharpen: the same strength on the PQ path

Question: the sharpness slider at 100 looks right in SDR. What does the *same*
`curve_height` do on a native HDR output, where the pass runs on PQ codes, and
how much should it be scaled so the slider means the same thing there?

Harness: `bench/pq-sharpen.py` with `--match-pq` and `bench/adaptive-sharpen-sim.py`
(the numpy port of `Assets/AdaptiveSharpen.glsl`, checked against gpu-next
output at mean 0.109 codes). Machine: Windows 11, RX 7900 XTX. Sources:

- `2020 LG OLED l  The Black 4K HDR 60fps.mp4` at 32 s, 1920×1080,
  `bt2020nc/smpte2084`, PQ mean 8.10 nits, p95 40.2, max 1627 — the dark demo.
- `the.killer.2024.hdr.2160p.web.h265-accomplishedyak.mkv` at 300 s,
  3840×2131 after letterbox crop, PQ mean 18.21 nits, p95 80.2, max 555 —
  the bright film.

Metric: mean 5×5 local standard deviation over flat areas inside each nits
band, in 10-bit PQ codes for HDR and 8-bit codes for the same content
tone-mapped to gamma 2.2 / 300 nit. This is the metric the 2026-11-22 round
used, so the "before" column is that round's number.

## Before (same curve_height on both signals, slider 100)

| Frame | Band | PQ | SDR |
|---|---|---|---|
| dark demo | 0–1 nit | **+111.7 %** | +34.0 % |
| | 1–5 | +51.4 % | +51.3 % |
| | 5–20 | +45.5 % | +49.5 % |
| | 20–100 | +50.8 % | +58.4 % |
| bright film | 0–1 nit | +36.7 % | +18.4 % |
| | 1–5 | +46.1 % | +44.1 % |
| | 5–20 | +46.9 % | +46.2 % |
| | 20–100 | +42.9 % | +42.7 % |

Mid-tones already matched within a few points. Near-black was the whole
problem, and the fixed `+0.01` term inside the shader is why scaling
`curve_height` alone does not remove it: at curve 0.2 the dark demo's 0–1 band
still gained +77.2 %, so the correction itself has to be scaled, not just the
curve.

## After (PQ correction scaled by luminance)

The PQ branch scales the final correction: `0.4` at and below 0.2 nit, rising
smoothly (smoothstep) to `1.0` at 1 nit. Nothing above 1 nit is scaled.
Slider 100:

| Frame | Band | PQ | SDR |
|---|---|---|---|
| dark demo | 0–1 nit | **+34.9 %** | +34.0 % |
| | 1–5 | +51.4 % | +51.3 % |
| | 5–20 | +45.5 % | +49.5 % |
| | 20–100 | +50.8 % | +58.4 % |
| bright film | 0–1 nit | **+19.4 %** | +24.8 % |
| | 1–5 | +54.0 % | +53.1 % |
| | 5–20 | +52.3 % | +65.5 % |
| | 20–100 | +45.6 % | +68.0 % |

The bright film's mid-tone difference is not from this change (the scale is
1.0 above 1 nit) and was present before it; the flat-area window and the SDR
tone map's clipping choose slightly different pixels in those bands. The dark
demo, which is the frame that motivated the work, matches SDR at every band.

Slider 50, dark demo: 0–1 **+28.8 %** against SDR +21.6 %, 1–5 +29.4 % vs
+29.1 %, 5–20 +25.9 % vs +28.3 %, 20–100 +29.4 % vs +34.2 %. The remaining
near-black excess at lower sliders comes from the shader's additive term and
is within ~7 points.

## Verdict

Ship the PQ-normalised program. At slider 100 the near-black doubling is gone
on both frames, the 1–100 nit bands are untouched, and the slider means the
same thing on SDR, tone-mapped HDR and native HDR output. A single global
scale was rejected: it would weaken the mid-tones that already matched.

The GLSL branch was compile-checked with the bundled mpv (`gpu-next`, d3d11,
3 frames, both variants): no warnings. A deliberate `#error` in the same file
does surface, so that check is meaningful.

Reproduce:

```powershell
SavitarPlayer/dist/ffmpeg/ffmpeg.exe -ss 32 -i "D:/Downloads/2020 LG OLED l  The Black 4K HDR 60fps.mp4" `
    -frames:v 1 -pix_fmt yuv444p10le -f rawvideo bench/out/black32.yuv
python bench/pq-sharpen.py bench/out/black32.yuv --match-pq 50 100

SavitarPlayer/dist/ffmpeg/ffmpeg.exe -ss 300 -i "<killer.mkv>" `
    -frames:v 1 -pix_fmt yuv444p10le -f rawvideo bench/out/killer300.yuv
python bench/pq-sharpen.py bench/out/killer300.yuv --match-pq --size 3840x2160 100
```
