# 2026-11-22 — adaptive-sharpen on a PQ signal, ArtCNN, RIFE, and 4K seek timing

Three questions were opened on the HDR and frame-generation path. All three now
have measured answers; no product code was changed in this round, because the
measurements say to keep the current behaviour. This file is the evidence.

Machine: Windows 11, AMD Radeon RX 7900 XTX, Gigabyte M32UC in HDR mode
(`Queried output: … 3840x2160 @ 10 bits, colorspace: RGB_FULL_G2084_NONE_P2020`).
Sources:

- `2020 LG OLED l  The Black 4K HDR 60fps.mp4` (VP9 profile 2, `yuv420p10le`,
  `bt2020nc/bt2020/smpte2084`, 1920×1080 at 59.94 fps) — the dark demo.
- `the.killer.2024.hdr.2160p.web.h265-accomplishedyak.mkv` (HEVC Main 10,
  `yuv420p10le`, `bt2020nc/bt2020/smpte2084`, 3840×2160 at 23.976 fps,
  MaxCLL 819) — the brighter film.

## 1. adaptive-sharpen in the PQ domain — keep it skipped, a lower slider is not a fix

### Why a port instead of a capture

mpv cannot hand back an HDR framebuffer on this machine. `screenshot-to-file`
in `video` mode returns 1920×1080 **8-bit** RGBA even with
`--screenshot-high-bit-depth=yes`, `--screenshot-tag-colorspace=yes` and
`--target-trc=pq`; `window` mode writes a 0-byte file. `vo=image` (`--o=`)
writes 8-bit RGB and ignores `--dither-depth=10`. So the pass was ported to
numpy (`bench/adaptive-sharpen-sim.py`, a line-by-line translation of
`Assets/AdaptiveSharpen.glsl`) and applied to **real PQ frames**.

Port check against real gpu-next output (`--glsl-shaders=sharpen-100.glsl`,
curve 3.0, same 8-bit capture both sides): mean |sim − gpu| **0.109** codes
while sharpening itself moved 0.168, p99 |sim − gpu| 2.83 codes, correlation
of the two deltas **0.786**. Good enough to rank the effect, not exact —
`dxdy()` uses central differences where the GPU uses `fwidth` quad
derivatives.

The frame is decoded to PQ R'G'B' the way libplacebo does it: Y'CbCr codes →
BT.2020 non-constant-luminance matrix → **then** SMPTE ST 2084 to nits. That
matters: applying the matrix to PQ codes and PNQ-decoding chroma gives
nonsense, which is how the first run produced a flat 45.8 nits in every band.

### Dark demo, 1080p

Frame at 32 s (the 5 s frame is essentially black: mean 0.13 nits). Letterbox
cropped. "Local contrast" is the mean 5×5 standard deviation over flat areas
inside each nits band — i.e. how much texture and noise the pass adds — in
10-bit PQ codes for the HDR side and 8-bit codes for the SDR side:

| Slider | Band (nits) | PQ +noise | SDR gamma2.2/300 +noise |
|---|---|---|---|
| 25 (curve 0.75) | 0–1 | **+82.2 %** | +17.5 % |
| | 1–5 | +21.8 % | +21.4 % |
| | 5–20 | +19.2 % | +20.9 % |
| | 20–100 | +22.0 % | +25.5 % |
| 50 (curve 1.5) | 0–1 | **+89.9 %** | +21.6 % |
| | 1–5 | +29.4 % | +29.1 % |
| | 5–20 | +25.9 % | +28.3 % |
| | 20–100 | +29.4 % | +34.2 % |
| 100 (curve 3.0) | 0–1 | **+111.6 %** | +33.9 % |
| | 1–5 | +51.4 % | +51.3 % |
| | 5–20 | +45.4 % | +49.4 % |
| | 20–100 | +50.8 % | +58.4 % |

Mean brightness of each band, PQ vs the same content tone-mapped to SDR:

| Slider | PQ 5–20 | PQ 20–100 | PQ 100–300 | PQ 300+ | SDR 100–300 |
|---|---|---|---|---|---|
| 25 | +1.7 % | +4.3 % | +17.6 % | +28.5 % | +6.5 % |
| 50 | +3.8 % | +7.8 % | +29.8 % | +50.9 % | +8.9 % |
| 100 | +8.1 % | +14.0 % | +52.6 % | +103.3 % | +11.8 % |

At slider 50, 2.7 % of pixels change, mean |Δ| **10.3** codes over those
pixels, p99.9 53.5, max 157 (of 1023).

### Brighter film, native 4K

Frame at 300 s, 3840×2131 after letterbox cropping, PQ mean 18.21 nits,
p95 80.2, peak 555. This is the second source the earlier round lacked. Full
band table from `python bench/pq-sharpen.py frame.yuv --size 3840x2160 25 50`:

| Slider | Band (nits) | PQ nits | PQ code \|Δ\| | PQ local contrast | SDR local contrast |
|---|---|---|---|---|---|
| 25 | 0–1 | 0.35→0.34 (−1.8 %) | 1.48 | **+13.3 %** | +5.3 % |
| | 1–5 | 2.69→2.67 (−0.4 %) | 2.07 | +16.9 % | +16.0 % |
| | 5–20 | 11.31→11.31 (−0.0 %) | 1.93 | +16.4 % | +21.2 % |
| | 20–100 | 40.65→40.88 (+0.6 %) | 1.80 | +14.3 % | +22.5 % |
| | 100–300 | 142.25→143.55 (+0.9 %) | 1.24 | — | — |
| | 300+ | 431.99→442.89 (+2.5 %) | 3.10 | — | — |
| 50 | 0–1 | 0.35→0.34 (−3.0 %) | 2.54 | **+25.3 %** | +11.9 % |
| | 1–5 | 2.69→2.67 (−0.7 %) | 3.65 | +30.9 % | +29.9 % |
| | 5–20 | 11.31→11.31 (−0.0 %) | 3.40 | +30.0 % | +38.1 % |
| | 20–100 | 40.65→41.06 (+1.0 %) | 3.18 | +26.0 % | +40.0 % |
| | 100–300 | 142.25→144.31 (+1.4 %) | 2.02 | — | — |
| | 300+ | 431.99→451.25 (+4.5 %) | 5.41 | — | — |

The SDR side has no 300+ band: the 300-nit tone map clips there.

### Reading of the numbers

- **Mid-tones are not worse in PQ.** 1–100 nits local contrast rises by about
  the same amount as in SDR at the same slider, slightly less at 50 and 100.
  The blanket claim "the same gain lifts shadows far more than highlights"
  does not survive: PQ is roughly perceptually uniform, about 1 % per code
  across the range, while gamma 2.2 is ~2.2/value.
- **Near-black is worse, and the slider is not the lever.** On the dark demo
  the 0–1 nit band already gains **+82.2 %** at slider 25, against +89.9 % at
  50 and +111.6 % at 100. Almost all of the defect is present at the lowest
  useful setting. On the bright film the same band gains +13.3 % at 25 and
  +25.3 % at 50, still above SDR's +5.3 %/+11.9 % but far milder in absolute
  terms. Part of the mechanism is in the shader: `neg_laplace` weights
  neighbours by `luma²`, and 0.04 nits is PQ code 0.042 versus gamma-2.2 code
  0.017, so the kernel weight there is `(0.042/0.017)² ≈ 6×` the SDR weight.
  `lowthr` and the local min/max clamp also bound the correction differently in
  PQ, which is why raising `curve_height` changes the result less than linear
  scaling suggests.
- **Speculars are content-specific, not a general defect.** The dark demo's
  handful of 300+ nit pixels rise +28.5 %/+50.9 % at 25/50 (the band is tiny
  and its mean is dominated by a few values), but the bright film's 300+ band
  rises only +2.5 %/+4.5 % at the same settings. The earlier "speculars get
  pushed hard" is withdrawn as a general claim; the stable failure is
  near-black.

### Verdict

> **Superseded (2026-11-24):** the pass has shipped under HDR passthrough since
> 0.48.7, and 0.50.15 normalises its strength on the PQ signal instead of
> skipping it. See `2026-11-24-pq-sharpen-parity.md`.

**Keep adaptive-sharpen skipped under HDR passthrough.** "Turn it on at a
lower slider" does not achieve what it promises: in the band that motivated
the rule, slider 25 is already within 8 percentage points of slider 50
(+82.2 % vs +89.9 % on the dark demo), so there is no setting that keeps the
sharpening and removes the near-black doubling. ArtCNN upscaling stays on.

The UI still reports `adaptive sharpen — curve X` under passthrough because
`UpdateUpscaleStatus` reads `_settings.FsrSharpness` while `ApplyUpscaleAsync`
passes 0. That is a status-line bug, not a playback bug; it should say that
sharpening is skipped in HDR passthrough. Not changed in this measurement
round.

**Follow-up (2026-11-22, history 117):** the status line was fixed — `UpdateUpscaleStatus`
now returns the `sharpness skipped in HDR passthrough` text when the resolved HDR
plan is passthrough, instead of describing the pass the chain no longer contains.
Build green (0 warnings, 0 errors). No version bump, no `dist` change.

## 2. RIFE + 10-bit PQ round trip — clean

`bench/rife-pq-roundtrip.vpy` runs the player's own chain inside VapourSynth
and diffs it with `std.PlaneStats`, so nothing leaves 10-bit integer planes.
One still frame is looped, so RIFE interpolates **identical** pairs and every
difference is colour conversion plus the model's level bias — never motion
error. Chain: `Bicubic → RGBS` (`2020ncl`, limited→full), RIFE
`rife-v4.25-lite_ensembleFalse`, `uhd=False`, `gpu_thread=8`,
`fps_num=120000/1001`, back to `YUV444P10` (full→limited), at **scale 1.0**
so no resampling enters the measurement. Source of truth: the same frame
converted straight to `YUV444P10`, no RGB detour.

| Run | Frames | Mean \|Δ\| (Y, 10-bit) | Max \|Δ\| |
|---|---|---|---|
| chain without RIFE | all | 0.000 | **0** |
| RIFE, source frames | 0, 2 | 0.000 | 0 |
| RIFE, interpolated frames | 1, 3 | **0.002** | **3** (of 1023) |

Read: the RGB round trip itself is **exact**, and the model adds at most 3
codes (0.3 %) on synthesized frames, mean 0.002. There is no level shift to
fix on the passthrough path. `skip=True` (RIFE's copy mode) could not be run:
the plugin requires a VMAF plugin for it, which this build does not ship.

### ArtCNN — measured, no PQ level shift

`bench/artcnn-dc.py` reads the six convolution layers out of
`Assets/ArtCNN_C4F16.glsl`. For a constant input every 3×3 tap is the same, so
the network collapses to an exact per-code gain curve without running the
spatial pass. `//!HOOK LUMA` is a raw source plane per mpv's shader manual,
not a pre-encode stage: ArtCNN reads and writes the already-PQ-encoded Y'
plane, which is exactly the signal under test.

| Test | Mean \|Δ\| | Max \|Δ\| |
|---|---|---|
| all 1024 PQ codes, worst subpixel | 0.032 codes | 0.112 codes (at 1023) |
| four subpixels' spread, any code | — | 0.067 codes |
| real 4K frame (Killer, 300 s) | **0.013 codes** | 0.033 codes |

Per band on the real frame, mean Δ (codes / nits): 0–1 −0.004 / −0.0000,
1–5 −0.010 / −0.0004, 5–20 −0.015 / −0.0022, 20–100 −0.020 / −0.0082,
100–300 −0.027 / −0.0354, 300+ −0.032 / −0.0977. The network's DC response is
identity to a tenth of a code; it does not shift PQ levels. Caveat: this is
the flat-field response, not edge ringing or local contrast — but ArtCNN is a
2× CNN, not the sharpening pass, and it already stays on under HDR.

## 3. 4K seek timing — exact-only stays

`bench/seekbench.py` launches one paused mpv on the IPC pipe and times
`seek` → `playback-restart`, i.e. the first new picture handed to the VO.
Each target is approached from 8 s away so the filter state is cold. `--reps`
repeats every target in the same process and reports median/min/max; that
matters because the no-filter exact time is bimodal with keyframe distance.

No filter, 5 repetitions per target (ms):

| Target | exact median (min–max) | key (first picture) | then | key+exact median (min–max) |
|---|---|---|---|---|
| 30 s | 311.9 (219.3–314.1) | 8.8 | 233.9 | 242.8 (172.0–338.2) |
| 60 s | 224.6 (151.0–324.5) | 8.3 | 239.1 | 247.2 (174.5–348.3) |
| 90 s | 220.5 (147.2–318.2) | 8.4 | 226.5 | 234.9 (169.9–341.4) |

With the app's RIFE chain (`bench/seekbench-rife.vpy`: scale 0.65, 8 threads,
24 buffered / 12 concurrent frames), 3 repetitions per target (ms):

| Target | exact median (min–max) | key (first picture) | then | key+exact median (min–max) |
|---|---|---|---|---|
| 30 s | 2916.6 (2883.4–3183.1) | 748.2 | 3162.9 | 3922.8 (3911.1–4100.1) |
| 60 s | 2969.9 (2857.2–2995.2) | 746.9 | 3046.3 | 3802.9 (3719.5–4052.1) |
| 90 s | 2845.1 (2802.1–2853.7) | 758.7 | 3086.8 | 3845.5 (3804.5–3899.3) |

Read: keyframe-first does show **a** picture at ~0.75 s under RIFE, but it is
the wrong one; the correct frame arrives 0.90–1.01 s later than exact-only
every time (3.80–3.92 s vs 2.85–2.97 s). Without the filter the difference is
inside the run-to-run spread: key+exact is slightly slower at 60/90 s and
faster only at 30 s, where the exact run happened to be slow. There is no
repeatable win, so `SeekAsync` stays exact-only. A second seek would also
double the filter rebuilds, exactly the cost the RIFE numbers show.

## Reproduce

```powershell
# PQ frame to raw 10-bit 4:4:4 and the SDR/PQ sharpening comparison
SavitarPlayer\dist\ffmpeg\ffmpeg.exe -ss 300 -i "<hdr file>" -frames:v 1 `
    -pix_fmt yuv444p10le -f rawvideo frame.yuv
python bench/pq-sharpen.py frame.yuv --size 3840x2160 25 50

# ArtCNN DC response from its own weights, and on the frame
python bench/artcnn-dc.py
python bench/artcnn-dc.py frame.yuv 3840 2160

# RIFE + PQ round trip (prints PlaneStats lines)
$env:VSSCRIPT_PATH="$PWD\SavitarPlayer\dist\vapoursynth\Lib\site-packages\vapoursynth\vsscript.dll"
$env:PATH="$PWD\SavitarPlayer\dist\vapoursynth;$env:PATH"
$env:RT_MODE="rife"   # or "none" for the colour-conversion control
SavitarPlayer\dist\mpv\mpv.com --no-config --vo=null --vf="vapoursynth=file=bench\rife-pq-roundtrip.vpy" `
    --start=32 --frames=3 --audio=no --hwdec=no --untimed=yes "<hdr file>"

# 4K seek latency, exact vs keyframe-first, 5 no-filter / 3 RIFE reps
python bench/seekbench.py --media "<4k hdr file>" --times 30,60,90 --reps 5 --no-filter
python bench/seekbench.py --media "<4k hdr file>" --times 30,60,90 --reps 3 `
    --vpy bench\seekbench-rife.vpy
```

Traps worth remembering: mpv 0.41 no longer exposes `frame-count`, and a
player started paused emits no start-up `playback-restart`, so the harness
warms up with a real seek and times that event. mpv asks the filter for frames
past the end when the filter changes the frame count, so the RIFE probe loops
its short result and each `resize` needs an explicit `matrix_in_s` —
`video_in` does not forward the frame's `_Matrix`, and YUV→YUV without it fails
with `Resize error 3074: no path between colorspaces`. With the VapourSynth
folder on `PATH`, plain `python` resolves to the **bundled** interpreter, which
has no numpy or Pillow: run the python probes with the system interpreter's
full path (or call them before adding that folder to `PATH`).

## Gaps

- A real HDR framebuffer capture path is still missing; the sharpening table is
  a validated port, not a capture.
- ArtCNN's spatial response (edge ringing, local contrast) is not measured;
  only its flat-field level response is.
- A synthetic PQ ladder with known levels would replace the two real frames as
  the per-band reference.
- RIFE Advanced still crashes mpv (`0xC0000005`); untouched here.
