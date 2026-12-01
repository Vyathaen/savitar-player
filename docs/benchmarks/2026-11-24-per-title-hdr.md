# Per-title HDR tuning, measured: it is not better than one setting

2026-11-24. Harness: `python bench/hdr-tonemap.py --titles --peak 400
--target-contrast 800000 --hdr-reference-white 80`. Display: Gigabyte M32UC,
Windows HDR **off** (SDR desktop, 80-nit SDR white), 3840×2160, 144 Hz, mpv from
`SavitarPlayer/dist` with `--vo=gpu-next --gpu-api=d3d11`. Everything below is an
8-bit output code read back from mpv's own window screenshot, which is the
surface an SDR desktop is handed.

## The question

The player resolves the HDR transform once, from the mode, the panel capability
and "is this file HDR". The proposal was to also let **each title's own mastering
metadata** choose the map, at open time, for a few milliseconds. Three claims
were testable:

1. A title whose master peaks near the panel needs a gentler curve than a
   4000-nit master, so the curve should follow the master.
2. A title that carries no mastering metadata should have its peak detected
   instead of guessed.
3. Peak detection is harmless on a title that does carry its metadata.

## Method

Three charts, each tagged like a real release of its class: `max-cll` 400/40,
1000/100 and 4000/400, `master-display` at the same peak, `bt2020/smpte2084`,
x265 10-bit. The neutral stair is scaled to the class (…/18/100, then six tenths
of the class peak and the class peak itself) because a 400-nit master cannot
carry a 4000-nit patch. Each class gets five curves with the shipped rest of the
flags (`perceptual`, `compute-peak=no`), a row where detection is turned on for
the correctly tagged chart, and two rows on the same pixels with the mastering
metadata stripped.

`distance` is the mean absolute difference, in output codes, over the eight
neutral stair patches against the correctly tagged ST 2094-40 render — i.e. "how
far from the picture this title would have had if its numbers were present".

## Master 400 nits

| curve | 0.5 | 18 | 100 | 248 | 400 | top gap | tint % |
|---|---|---|---|---|---|---|---|
| st2094-40 | 15.0 | 70.0 | 143.0 | 209.0 | 255.0 | 46 | 0.02 |
| spline 0.5 | 15.0 | 69.5 | 143.0 | 209.0 | 255.0 | 46 | 0.02 |
| mobius 0.3 | 14.9 | 69.0 | 143.0 | 209.0 | 255.0 | 46 | 0.00 |
| bt.2390 | 15.0 | 69.0 | 143.0 | 209.0 | 255.0 | 46 | 0.02 |
| clip | 14.9 | 69.0 | 143.0 | 209.0 | 255.0 | 46 | 0.00 |
| *tagged + detect* | 13.0 | 61.0 | 124.0 | 176.0 | **208.0** | 32 | — |
| *no master, `compute-peak=no`* | 12.0 | 54.0 | 109.0 | 154.0 | **181.0** | 27 | distance 25.29 |
| *no master, detect* | 13.5 | 61.2 | 124.5 | 177.0 | **209.1** | 32 | distance 14.63 |

Every curve is the same picture, within one code on every patch. When the
master's peak is at or below the panel's capability there is nothing to roll
off, so there is no curve decision to make.

## Master 1000 nits

| curve | 0.5 | 18 | 100 | 620 | 1000 | top gap | tint % |
|---|---|---|---|---|---|---|---|
| st2094-40 | 14.0 | 64.0 | 129.0 | 240.0 | 255.0 | 15 | 0.02 |
| spline 0.5 | 13.0 | 64.0 | 123.0 | 222.0 | 255.0 | 33 | 0.11 |
| mobius 0.3 | 14.9 | 69.0 | 143.0 | 240.0 | 255.0 | 15 | 0.00 |
| bt.2390 | 15.0 | 69.0 | 143.0 | 249.0 | 255.0 | 6 | 0.01 |
| clip | 14.9 | 69.0 | 143.0 | **255.0** | 255.0 | **0** | 0.00 |
| *tagged + detect* | 11.9 | 54.0 | 110.0 | 211.0 | 236.5 | 26 | distance 11.45 |
| *no master, `compute-peak=no`* | 12.0 | 54.0 | 109.0 | 205.0 | 229.1 | 24 | distance 13.24 |
| *no master, detect* | 12.0 | 55.0 | 111.0 | 212.0 | 237.0 | 25 | distance 10.75 |

## Master 4000 nits

| curve | 0.5 | 18 | 100 | 2480 | 4000 | top gap | tint % |
|---|---|---|---|---|---|---|---|
| st2094-40 | 12.0 | 57.0 | 115.3 | **255.0** | 255.0 | **0** | 0.02 |
| spline 0.5 | 12.0 | 57.0 | 108.9 | 235.0 | 255.0 | 20 | 0.00 |
| mobius 0.3 | 14.9 | 69.0 | 143.0 | 252.0 | 255.0 | 3 | 0.00 |
| bt.2390 | 15.0 | 69.2 | 136.0 | 253.0 | 255.0 | 2 | 0.00 |
| clip | 14.9 | 69.0 | 143.0 | 255.0 | 255.0 | 0 | 0.00 |
| *tagged + detect* | 11.0 | 50.0 | 102.0 | 253.0 | 255.0 | 2 | distance 4.03 |
| *no master, `compute-peak=no`* | 12.0 | 54.0 | 109.0 | 253.0 | 255.0 | 2 | distance 1.94 |
| *no master, detect* | 11.0 | 50.0 | 102.6 | 253.0 | 255.0 | 2 | distance 3.87 |

## What the numbers say

**The curve should not follow the master.** At 400 nits every curve is
identical; at 1000 and 4000 the gentler ones hold the below-peak patches at
exactly the 400-class levels (69 / 143) and then pin the top step, while ST
2094-40 spends 5–13 codes of mid-tone to keep the 620/2480 step off 255. That is
a preference for shadow brightness against highlight separation, not a
correction, and the real-frame sweep already decided it: on the glass frame
mobius 0.3 read p99.5 luma 70.4 and spline 0.5 read 169.1 against ST 2094-40's
204.9 (`2026-11-23-hdr-curve-and-gamut.md`). The chart's 20-code gap is a
synthetic stair, not a film.

**Detection must not run on a title that has its numbers.** The row that turns
it on for the correctly tagged chart is the clearest result here: the 400-nit
patch falls from 255 to 208 (−18 %), the 18-nit patch from 70 to 61, the whole
picture darkens — distance 15.21 / 11.45 / 4.03 from the map the file asked for.
That is the same mechanism that lifted a dark clip's shadows 36 % when the SDR
path used `compute-peak=yes`, and it is why the shipped SDR path is
`compute-peak=no`.

**Detecting a missing master is not a win either.** A metadata-free title is the
one place a per-title decision would earn its keep, and mpv's fallback guess is
badly wrong for the near-SDR case: on the 400-nit chart the top step lands at
181 instead of 255 and the whole stair is 12–25 % dark (distance 25.29). Peak
detection recovers a little of it (209.1, distance 14.63) but still misses the
shadows and the top by 45 codes, and on the 4000-nit chart it is *worse* than
the guess (distance 3.87 against 1.94, mid-tones 7 codes dark). Applying it only
when the master is missing is a coin flip that also brings back per-frame
pumping on unknown content.

## Verdict

No per-title HDR behaviour ships. The tone map is one measured setting for every
title, and the file's own metadata reaches it through libplacebo rather than
through a decision in the player. The one real defect the tables expose — a PQ
title with no mastering metadata is mapped against a guessed peak and comes out
dark — has no fix available to the player: mpv exposes no source-peak override,
and neither curve substitution nor peak detection lands the picture where the
missing numbers would have put it.

## What was not tried

- **HLG without metadata.** HLG normally carries no `max-cll`, so it is the
  common metadata-free case; there was no HLG source on this machine and it is
  not measured here.
- **HDR10+ dynamic metadata.** The charts are static HDR10, so ST 2094-40 is
  fed one scene for the whole file. A title with real per-scene metadata is
  already handled by the shipped curve and was not part of this comparison.
