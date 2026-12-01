# Deband by bit depth, measured

2026-11-24. Harness: `python bench/deband-tiers.py` (synthetic) and
`python bench/deband-tiers.py --real <clip> --seek <s>`. Renderer: the bundled
ffmpeg's `libplacebo` filter — the same deband implementation mpv's `gpu-next`
runs — with `dithering=none` and a `gbrpf32le` output, so the numbers are the
debanner's and not its output dither's. Machine: RX 7900 XTX, 4K 144 Hz, Windows
HDR off.

Two traps cost a pass each and are worth keeping: the filter's default blue
dither added ~3 codes of per-pixel noise (a flat patch read 0.22 σ with ±5-code
spikes, and every texture number was meaningless until it was turned off), and an
8-bit output round trip hides exactly the difference between an 8-bit and a
10-bit source. Patches are read from their interiors, because a debander's reach
is its `range`.

Numbers are 8-bit code units (1/219 of the signal range).

## Synthetic ramp, same pixels at two depths

The ramp spans ~26 codes over 640 px, so an 8-bit source shows 26 visible bands
and a 10-bit one shows ~105 steps — the case the tier exists for.

**8-bit source** (source step 0.339)

| tier | step | tone | flat | tex | corr | edge |
|---|---|---|---|---|---|---|
| off | 0.339 | 0.120 | 0.000 | 1.00 | 1.0000 | 0.59 |
| shipped i4 t48 r16 | **0.069** | 0.191 | 0.004 | 2.91 | 0.5415 | 0.59 |
| i2 t48 r16 | 0.070 | 0.187 | 0.004 | 2.91 | 0.5758 | 0.59 |
| i1 t48 r16 | 0.089 | 0.185 | 0.004 | 2.88 | 0.6564 | 0.59 |
| i2 t40 r12 | 0.071 | 0.147 | 0.004 | 2.86 | 0.7630 | 0.59 |
| i4 t48 r24 | 0.083 | 0.256 | 0.049 | 2.93 | 0.5135 | 0.59 |

**10-bit source** (source step 0.089)

| tier | step | tone | flat | tex | corr | edge |
|---|---|---|---|---|---|---|
| off | 0.089 | 0.049 | 0.000 | 1.00 | 1.0000 | 0.59 |
| shipped i4 t48 r16 | 0.081 | 0.160 | 0.004 | 3.00 | 0.5333 | 0.59 |
| i2 t48 r16 | 0.074 | 0.156 | 0.004 | 3.00 | 0.5645 | 0.59 |
| i1 t48 r16 | **0.060** | 0.154 | 0.004 | 2.97 | 0.6447 | 0.59 |
| i2 t40 r12 | 0.054 | 0.110 | 0.004 | 2.95 | 0.7567 | 0.59 |
| i4 t48 r24 | 0.095 | 0.228 | 0.048 | 3.01 | 0.4997 | 0.59 |

The four-iteration tier is right for 8-bit: it removes 80 % of the contour
(0.339 → 0.069) where one iteration removes 74 %. On the 10-bit source the same
four iterations remove **9 %** of a contour that is already invisible (0.089 →
0.081) and still cut texture correlation to 0.53; one iteration removes 33 % and
holds 0.64. The pass's benefit is depth-dependent by an order of magnitude; its
cost is not.

`tex` above 1 is the reconstruction adding energy, not a defect: 0.19's real
frames measured the same (texture ratio 1.489 for this tier) and `corr` is the
number that reads as smearing.

## Real frames

One frame per source, scored against the source itself: `noise` is the median
block σ of the darkest quiet blocks, `hp` is whole-frame high-pass energy against
the source (below 1 = detail removed), `corr` is blur-3 correlation. The 10-bit
row is a real 10-bit VP9/PQ clip; the 8-bit row is a real 8-bit HEVC film.

| source | tier | noise | hp | corr |
|---|---|---|---|---|
| `The Black` 1920×1080 10-bit @25 s (source noise 1.034) | off | 1.034 | 1.000 | 1.0000 |
| | i4 t48 r16 | 0.770 | 1.667 | 0.9902 |
| | i1 t48 r16 | 0.698 | 1.583 | 0.9921 |
| | i2 t40 r12 | 0.690 | 1.525 | 0.9941 |
| `Avatar Fire and Ash` 3840×2160 8-bit @3000 s (source noise 1.848) | off | 1.848 | 1.000 | 1.0000 |
| | i4 t48 r16 | 2.050 | 4.463 | 0.9956 |
| | i1 t48 r16 | 1.588 | 3.514 | 0.9974 |
| | i2 t40 r12 | 1.620 | 3.332 | 0.9977 |

Same direction on real material: one iteration disturbs the 10-bit frame less
(correlation 0.9921 against 0.9902, high-pass 1.58 against 1.67) and on the
8-bit film the four iterations are what 0.19 chose them for.

## Shipped

`DebandTuning.Resolve(bitDepth, enabled)` — 8-bit (and an unknown depth, which
is what a share viewer or a photo path reports) keeps iterations 4; 10-bit and
deeper get 1. Range and threshold are one value for every title and were
retuned to 12 / 40 below; grain stays 0. 0.19's bound still holds the shape:
range 24+ and threshold 56+ smear fine texture and range 32 breaks the
reconstruction. The launch options and the live toggle both read the same
resolved value, so they cannot disagree.

Verified end to end on the running player: `mpv.exe`'s command line carries
`--deband-iterations=1` for the 10-bit VP9 clip and `--deband-iterations=4` for
the 8-bit HEVC film, with range/threshold unchanged in both.

## Open

## Retune, 0.50.29: range 12 / threshold 40

0.50.28 stopped at "keep 16 / 48, because 0.19 chose it". The comparison that
was missing is a real frame with *known* bands — posterise it to 4-code steps and
the original becomes ground truth — and once that existed the answer changed.

**Synthetic ramps at the new settings**

| source | tier | step | tone | corr |
|---|---|---|---|---|
| 8-bit (source 0.339) | i4 t48 r16 (shipped in 0.50.28) | 0.069 | 0.191 | 0.542 |
| | i4 t40 r12 | **0.058** | 0.149 | 0.740 |
| | i2 t40 r12 | 0.071 | 0.147 | 0.763 |
| | i1 t40 r12 | 0.108 | 0.147 | 0.799 |
| 10-bit (source 0.089) | i4 t48 r16 | 0.081 | 0.160 | 0.533 |
| | i4 t40 r12 | **0.053** | 0.112 | 0.734 |
| | i2 t40 r12 | 0.054 | 0.110 | 0.757 |
| | i1 t40 r12 | 0.055 | 0.109 | 0.792 |

**Real frames posterised to 4-code bands** (`--banded`; band = contour ratio
against the banded source, drift = mean error against the original frame, which
is the floor the pass should approach)

| frame | tier | band | drift |
|---|---|---|---|
| Avatar 8-bit @5814 s | off | 1.000 | 0.983 |
| | i4 t48 r16 | 0.928 | 2.251 |
| | i2 t40 r12 | 0.890 | 1.609 |
| | i4 t40 r12 | 0.902 | 1.789 |
| | i1 t40 r12 | **0.883** | **1.260** |
| Avatar 8-bit @6840 s | off | 1.000 | 0.977 |
| | i4 t48 r16 | 0.933 | 1.744 |
| | i2 t40 r12 | 0.917 | 1.325 |
| | i4 t40 r12 | 0.924 | 1.440 |
| | i1 t40 r12 | **0.912** | **1.170** |
| The Black 10-bit @25 s | off | 1.000 | 0.973 |
| | i4 t48 r16 | **0.814** | 3.479 |
| | i1 t40 r12 | 0.844 | **2.746** |

Read: the shipped setting was adding reconstruction error faster than it removed
contour (drift 2.25 on a banding error of 0.98), and the narrower, lower pass
both drifts less and removes at least as much contour. The exception is the
10-bit frame's contour ratio (0.844 against 0.814), where 4 iterations still
scrape 3 % more — but that frame is exactly where the tier already chooses 1.

**One iteration does not replace four on 8-bit**, which is why the depth tiers
stay: on fine (1-code) banding, the common case, `i4 t40 r12` removes far more
than `i1 t40 r12` (0.058 against 0.108). One iteration only wins on the harsher
4-code bands above.

## Open

The remaining question is whether threshold 32–36 buys anything on a *genuinely*
banded 8-bit transfer rather than a synthetic one. Nothing here suggests it: at
range 12 the 36–48 band already measures the same step on the ramp, and 0.19
measured the texture cost rising as the threshold falls.
