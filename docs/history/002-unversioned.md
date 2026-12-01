# Alpha unversioned — 2026-11-22 (measurement round finished)

Follow-up to 115: the three open questions now have numbers, and two verdicts.

**(1) adaptive-sharpen on PQ — keep it skipped.** A second, brighter source
(`the.killer.2024.hdr.2160p.web.h265-accomplishedyak.mkv`, HEVC Main 10,
MaxCLL 819, frame at 300 s, 3840×2131 active, p95 80.2 nits, peak 555) was
measured with the validated port. At slider 25/50, flat-area PQ local contrast
rose +13.3/+25.3 % in 0–1 nits and +16.9/+30.9 % in 1–5, against
+5.3/+11.9 % and +16.0/+29.9 % for the SDR gamma-2.2 encode; the 300+ nit
specular band rose only +2.5/+4.5 %, so the earlier +50.9 %/+103.3 % specular
result was content-specific and is withdrawn as a general claim. The decisive
number is still the dark demo: 0–1 nits +82.2 % at slider 25 vs +89.9 % at 50.
A lower slider is not a fix, so the skip stands and ArtCNN stays on.

**(2) ArtCNN — no PQ level shift.** `bench/artcnn-dc.py` collapses the six
convolution layers to a per-code DC gain from the shader weights: all 1024
codes, mean |Δ| 0.032 / max 0.112 code (worst subpixel); on the real 4K frame
mean 0.013 / max 0.033 code, every band between −0.004 and −0.032 code.
`LUMA` is a raw source plane, i.e. already PQ-coded, so this is the signal
ArtCNN sees. Flat-field only; edge ringing is not measured.

**(3) 4K seek — exact-only stays.** `bench/seekbench.py` gained `--reps`. No
filter, 5 reps: exact medians 311.9/224.6/220.5 ms at 30/60/90 s;
keyframe-first key+exact 242.8/247.2/234.9 ms, inside the bimodal spread. With
the app's RIFE chain, 3 reps: exact 2916.6/2969.9/2845.1 ms; key shows a
picture at ~0.75 s but the correct frame at 3922.8/3802.9/3845.5 ms — 0.90–1.01 s
later every time. `SeekAsync` unchanged.

Files: `bench/artcnn-dc.py` (new), `bench/seekbench.py` (`--reps`, summary),
`bench/README.md`,
`docs/benchmarks/2026-11-22-pq-sharpen-and-rife-roundtrip.md`, `AGENTS.md`.
No product code, version or `dist` changed. Follow-up: the HDR-passthrough
status line still says `adaptive sharpen — curve X` while `ApplyUpscaleAsync`
passes 0; it should say that sharpening is skipped.
