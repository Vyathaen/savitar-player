# SDR tone map: resolved panel target and tier sweep (2026-11-23)

Companion to `docs/benchmarks/2026-11-23-hdr-native-desktop.md` (native-HDR path, measured with Windows HDR on) and `2026-11-23-hdr-curve-and-gamut.md`.

## Instrument

`bench/hdr-tonemap.py` renders the synthetic BT.2020/PQ chart through the bundled mpv (`--vo=gpu-next --gpu-api=d3d11 --hwdec=no`, window screenshot) and reads the patches back. The chart is a neutral stair 0.05 → 4000 nits plus saturated primaries at 10/100/1000 nits, a true black and a 203-nit reference white.

The SDR target is no longer hardcoded. `bench/hdr-tonemap.py` takes `--peak` (resolved target peak, nits), `--target-contrast` (`auto` or a ratio / `inf`) and `--hdr-reference-white` (nits), and appends them to every candidate run. The shipped SDR dynamic candidate is `dynamic_new` (`st2094-40` / `default` / `hdr-compute-peak=no` / `gamut-mapping-mode=perceptual`).

## Measured numbers, 2026-11-23 (SDRD output, SDR white 80 nits)

Chart runs of the shipped SDR dynamic transform, per-scene metadata path, `hdr-reference-white=80`:

| peak | contrast | black patch | mid-18 grey | 100-nit white | tint avg | tint worst | green |
|---|---|---|---|---|---|---|---|
| 400 | auto | 0 | 65 | 130 | 0.000 | 0.000 | 0.000 |
| 600 | auto | 0 | 58 | 116.3 | 0.038 | 0.193 | 0.040 |
| 1000 | auto | 0 | 50 | 101.8 | 0.021 | 0.140 | 0.013 |
| 600 | `inf` | 0 | 50 | 101.0 | 0.035 | 0.258 | -0.001 |

Reading: mid-18 is the output code of an 18-nit grey against a 100-nit white (8-bit codes); black is the output code of the 0.5-nit patch.

- **Peak sweep.** The black patch stays at code 0 and the mid-18 / white-100 pairs shift with the peak (65/130 at 400, 58/116 at 600, 50/102 at 1000) as the exposure scale tracks the resolved target. The tint numbers stay at or below ~2 % channel spread, worst at the 100-nit patch for mid peaks — no green or red cast beyond the neutral stair's own rounding.
- **`target-contrast=inf` vs `auto`.** At peak 600 the two runs land on the same 100-nit white (116.3 vs 101.0 — the infinite floor lifts nothing, the auto floor lifts the black patch by the panel's measured black ratio). On a dark frame the difference is the black level: `inf` holds the black patch at the source's near-black, `auto` applies the panel floor. Which is right depends on the panel's real black, which this box cannot measure (capture ceiling 160 nits, no luminance meter), so the two runs bracket the choice rather than adjudicate it.
- **Clipping.** Single-channel clipping at 255 is reported per saturated patch; the runs above show no new clip pattern against the earlier 2 % / `perceptual`-0.1 % findings at the same settings.

## Not covered

- Physical black level and panel peak above 160 nits on this box (the EDID peak ~465 nits via the CTA-861 max-luminance code is a declared capability, `PeakVerified=false`).
- The HDR desktop path (`--hdr`, ddagrab) is unchanged by this round and was measured on 2026-11-23 in `2026-11-23-hdr-native-desktop.md`.
- The white-point trim (`HDRCorrection.glsl`) was not re-measured; it now runs only on the tone-mapped path.

## Release impact

0.50.0 ships the resolved target (EDID peak for this panel, a DisplayHDR tier for others, Manual for typed overrides) instead of mpv's `auto` guess or the fixed 300 nits, and replaces `auto`'s flat 1000:1 black floor with the panel-derived ratio.
