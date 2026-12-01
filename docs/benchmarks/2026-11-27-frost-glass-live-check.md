# The frost look, watched live: no flicker, no stale frames, and a capture-side flash

Measured 2026-11-27 in `SavitarPlayer/dev` (0.60.80 + the tree's glass switch fix),
instance `--instance vischeck`, static desktop behind the window, idle (no film).
Screen is 3840x2160 at 125 %; the player window 1920x1230 at (960, 429), the
frost look on. The sampled patch is 300x250 inside the window, 10 % in from its
left and top edge - the glass itself, not a bar.

## What the window renders (PrintWindow, PW_RENDERFULLCONTENT)

| run | frames in 6 s | mean | min | max | frames above 15.5 |
|---|---|---|---|---|---|
| window's own render | 91 | 13.54 | 0.00 | 14.00 | **0** |

The 0.00 frames are `PrintWindow` returning an empty bitmap, which it does
intermittently for a DWM-composited WPF window; every frame it did render sat at
13.5-14.0, with no bright frame in between. **No flicker in the picture.**

## What a BitBlt of the screen sees (CopyFromScreen)

| run | frames | mean | sd | min | max | jumps > 4 |
|---|---|---|---|---|---|---|
| 5 s, 20 ms sampling | 157 | 14.26 | 1.19 | 14.00 | 19.77 | 14 |
| 5 s, second site | 94 | 17.58 | 19.74 | 14.00 | 126.33 | 6 |
| 8 s, bright-frame timings | - | - | - | - | 28.1 | 10 |

The bright frames are periodic and land on the refresh:

```
292ms 777ms 1290ms 2297ms 2784ms 3790ms 4283ms 4794ms 6783ms 7283ms
   (485)  (513) (1007)  (487) (1006)  (493) (511) (1989) (500)   <- gaps, ms
```

Every interval is a multiple of the 500 ms refresh (`GlassRefreshMs`), including
the 1007 ms and 1989 ms gaps, which are the sampler skipping one and three
flashes. The 126.33 reading in the second run is a probe's own console window
being spawned into the sample, not the player.

## Why: the capture exclusion, not the picture

`GlassBackdrop.CaptureAsync` sets `WDA_EXCLUDEFROMCAPTURE` for the length of one
grab and takes it back before the image is used, so the player is missing from
every BitBlt-based capture for ~15 ms twice a second. A screen grab that falls in
that window sees the desktop instead of the player - here 14.0 in the glass
becomes 28.1 - which is exactly what the 2 Hz "flicker" was.

The eye never sees it: the window is still drawn on the monitor the whole time,
and `PrintWindow` above shows the render itself never misses a beat. **What does
see it is anything that films the screen** - a screen recording or a screen share
of the frosted player will show the desktop through it about twice a second, and
a screenshot taken at the wrong moment will too.

## Freshness

- Desktop under the window (`CopyFromScreen` with the player minimized): 22.9.
- Glass after restoring, and again 0.7 s later: 14.6, 14.6 - the snapshot and its
  55 % veil are there (0.64 of the desktop), and it was re-taken on the restore,
  not carried over.
- The log across the whole session, while the look was on:

```
theme glass: 20 captures in 10.0 s (2.0/s) · 14.8 ms each on the pool, worst 18.3 ms · 0.0 ms on the UI thread · 0.01 % of one core
theme glass: 20 captures in 10.0 s (2.0/s) · 14.9 ms each on the pool, worst 19.1 ms · 0.0 ms on the UI thread · 0.01 % of one core
```

with no 10 s window short of 20, no `capture threw`, and the only `no capture` a
single minimized frame on the way down:

```
18:15:25.540 theme glass: 5 captures in 2.3 s (2.2/s) · 15.3 ms each on the pool, worst 18.2 ms · 0.0 ms on the UI thread · 0.01 % of one core
18:15:26.504 theme glass: no capture (visible=True, state=Minimized, work 0.0 ms)
18:15:36.505 theme glass: 22 captures in 10.0 s (2.2/s) · 15.6 ms each on the pool, worst 25.9 ms · 0.0 ms on the UI thread · 0.01 % of one core
```

The timer stops on minimize and starts again on restore on its own. A stale frame
would have to come from a capture that did not run, and none is missing: the glass
tracks the desktop to within one 500 ms refresh, which is what the design asks for.

## Verdict

- Flicker on the display: none. 91 rendered frames, 13.5-14.0, zero bright ones.
- Flicker in a *capture of the screen*: 2 Hz, from the exclusion toggle, not from
  the snapshot.
- Stale frames: none observed; freshness is bounded by the 500 ms refresh, and the
  restore path re-captures instead of showing the minimized-time picture.

## Correction: the glass was captured, never drawn

Everything above measured a window that was flat black for a reason nobody had
looked for. `CreateBitmapSourceFromHBitmap` over a screen-compatible bitmap copies
the alpha byte as the blit left it, and a DDB's alpha is undefined - it came back
**0**. WPF honours it, so the snapshot reached the `Image` as a fully transparent
picture with bright RGB under it: `pixel=121,124,129 alpha=0` in the log while the
same rectangle on screen read 14.0, which is exactly the 55 % veil over the
window's own background (0.45 x 17 + 0.55 x 14).

| measurement | before | after forcing alpha to 255 |
| --- | --- | --- |
| body centre, window over a bright wallpaper | 14.0 | 93.4 |
| snapshot mean (unchanged by the fix) | 75.7 | 75.7 |
| alpha of the created bitmap | 0 | 255 |

The fix copies the 80x51 sample to Bgra32 once and writes 255 into every fourth
byte - 4 080 pixels, under a millisecond on the pool thread. The timer,
exclusion and restore measurements above still stand; the "no flicker" verdict was
true of a flat window, so the look itself went unverified until this fix and a
fresh capture, which shows the wallpaper as a blurred wash with its structure
gone.
