# Alpha unversioned — 2026-11-22

2026-11-22 (measurement round, no product code changed): three questions were
opened on the HDR and frame-generation path and the session ended before any of
them became a code change. **(1) adaptive-sharpen on a PQ signal.** mpv cannot
return an HDR framebuffer here — `screenshot-to-file` gives an 8-bit SDR
re-render in `video` mode and 0 bytes in `window` mode, `vo=image`/`--o=` writes
8-bit even with `--dither-depth=10` — so `Assets/AdaptiveSharpen.glsl` was
ported to numpy (`bench/adaptive-sharpen-sim.py`, validated at mean |sim − gpu|
0.109 codes against 0.168 of real movement, correlation 0.786) and applied to a
real PQ frame decoded the way libplacebo does it (BT.2020 non-constant-luminance
matrix on the **codes**, then ST 2084). Result: mid-tones are not worse in PQ —
flat-area local contrast rises +29.4 %/+25.9 %/+29.4 % in the 1–5/5–20/20–100
nit bands at slider 50 against +29.1 %/+28.3 %/+34.2 % for the same pass on an
SDR gamma-2.2 encode — while below 1 nit it rises **+90 % vs +21.6 %** (PQ
codes there are 0.15–0.3, so `lowthr`/`c_comp` read near-black as mid-grey),
and 300+ nit speculars gain +50.9 % at the band mean (slider 100: +103.3 %).
The blanket "the same gain lifts shadows far more than highlights" does not
survive PQ's near-uniform ~1 % per code; the real defect is the near-black
gating. **Not decided**: one dark demo frame and a port are not enough, so the
"never sharpen a PQ signal" rule stands for now. **(2) RIFE + 10-bit PQ round
trip.** `bench/rife-pq-roundtrip.vpy` diffs the player's own chain inside
VapourSynth at scale 1.0 with one still frame looped, so RIFE interpolates
identical pairs: colour conversion alone is **exactly 0**, source frames are
exactly 0, and synthesized frames differ by mean 0.002 / **max 3 of 1023**
codes. No level shift on the passthrough path. ArtCNN was not measured; it
hooks `LUMA` and doubles that plane, i.e. before the PQ encode. **(3) 4K seek
timing.** `bench/seekbench.ps1` (exact vs keyframe-first → first new frame via
`frame-count`) was written and **never run**, so `SeekAsync` was left alone.
Files: `bench/adaptive-sharpen-sim.py`, `bench/pq-sharpen.py`,
`bench/rife-pq-roundtrip.vpy`, `bench/seekbench.ps1`, `bench/README.md`,
`docs/benchmarks/2026-11-22-pq-sharpen-and-rife-roundtrip.md`, `AGENTS.md`.
Next: a second brighter HDR source (untested: `Reflections Japan  4K HDR
30Fps.mp4`), a synthetic PQ ladder, a working HDR capture path, then decide
whether passthrough keeps a capped sharpening slider; run `seekbench.ps1`
before any keyframe-first seek.
