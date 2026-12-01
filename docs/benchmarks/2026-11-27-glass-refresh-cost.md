# What the live glass costs

The Frost Glass look draws a snapshot of the desktop behind the window, softened
by sampling it 1/24 and letting WPF scale it back. In 0.60.80 that snapshot was
only refetched on activation, move and resize, so the glass was correct but
static. It now runs on a 500 ms `DispatcherTimer` while the look is on - stopped
when the look changes, the window is minimized or the app closes - and every
window of captures writes its price to `app.log`:

```
theme glass: 21 captures in 10.3 s (2.0/s) · 19.1 ms each, worst 32.3 ms · 3.89 % of one core
theme glass: 20 captures in 10.3 s (1.9/s) · 17.8 ms each, worst 26.7 ms · 3.45 % of one core
```

## After the blit went straight into the small surface

`GlassBackdrop.Capture` now `StretchBlt`s with `HALFTONE` from the screen into a
`CreateCompatibleBitmap` of 80x51 - the sample size itself - so the 1920x1230
surface, its copy into a `BitmapSource` and the separate `TransformedBitmap` are
all gone. HALFTONE averages each 24x24 block, which is the box filter the
down-scale was approximating. Same machine, same window, same look:

```
theme glass: 21 captures in 10.3 s (2.0/s) · 15.7 ms each, worst 23.8 ms · 3.23 % of one core
theme glass: 20 captures in 10.3 s (1.9/s) · 15.8 ms each, worst 24.7 ms · 3.08 % of one core
theme glass: 20 captures in 10.2 s (2.0/s) · 15.4 ms each, worst 19.8 ms · 3.02 % of one core
theme glass: 20 captures in 10.3 s (2.0/s) · 15.8 ms each, worst 22.4 ms · 3.08 % of one core
```

19.1 -> 15.7 ms mean (worst 32.3 -> 23.8), 3.89 -> 3.2 % of one core. An 18 %
cut, not the collapse the lever promised, which says the full-size surface was
only about 3.4 ms of the 19: the rest is per-shot setup - two DCs, two GDI
bitmaps, `SetWindowDisplayAffinity` on and off, and the WIC conversion behind
`Imaging.CreateBitmapSourceFromHBitmap` - and none of it shrinks with the
surface. The next lever is therefore the thread, not the pixels.

## After the blit moved to the pool

`GlassBackdrop.CaptureAsync` now keeps only the capture-exclusion toggle and the
`Image.Source` assignment on the window's thread; the two DCs, both bitmaps, the
`StretchBlt` and the WIC conversion run on a pool thread, and the single-flight
guard stops a slow shot from stacking under the next tick. The log line now
separates the two:

```
theme glass: 20 captures in 10.0 s (2.0/s) · 16.2 ms each on the pool, worst 20.3 ms · 0.1 ms on the UI thread · 0.01 % of one core
theme glass: 20 captures in 10.0 s (2.0/s) · 15.8 ms each on the pool, worst 17.0 ms · 0.0 ms on the UI thread · 0.01 % of one core
theme glass: 20 captures in 10.0 s (2.0/s) · 15.3 ms each on the pool, worst 17.7 ms · 0.0 ms on the UI thread · 0.01 % of one core
theme glass: 20 captures in 10.0 s (2.0/s) · 14.9 ms each on the pool, worst 17.0 ms · 0.0 ms on the UI thread · 0.01 % of one core
```

The window's thread pays 0.0-0.1 ms per shot instead of 19 ms, and the same run
wrote no `ui stall` line at all. The work itself is unchanged - 15-16 ms of pool
time and about 3 ms of a core averaged over the window - so the 500 ms rate is
now free as far as the frame is concerned. Everything logged after the first
`backdrop 80x51 captured behind the window` line was produced off the UI thread
and assigned frozen, which is what makes the cross-thread hand-off safe.

Measured on the RX 7900 XTX machine, 3840x2160 desktop, 1920x1230 player
window, Frost Glass at rest (nothing playing), `dev` build 0.60.80. The sample is
80x51 - the window rectangle over 24, as expected - and the startup line says
which look is live:

```
17:36:51.846 theme: look default, not glass
17:37:20.301 theme: look frost, glass
17:37:20.427 theme glass: backdrop 80x51 captured behind the window
```

With the look off, no capture line appears at all - the timer is never started,
which is the same reading as `look default, not glass` at startup.

## What the 19 ms is

The capture is on the UI thread and costs ~18-19 ms per shot, 3.5-3.9 % of one
core at 2 Hz. It is not the BitBlt: it is a full-size `CreateCompatibleBitmap`
(1920x1230) plus `Imaging.CreateBitmapSourceFromHBitmap` copying that whole
surface, and only then the 1/24 `TransformedBitmap`. Two levers if 2 Hz ever
needs to be cheaper, neither taken yet:

- Blit straight into a small DC with `StretchBlt` in `HALFTONE` mode, so the
  full-size surface and its copy never exist (the sampling is the blur anyway).
- Move the capture to a pool thread; `BitmapSource.Freeze()` already makes the
  result usable across threads, so only `SetWindowDisplayAffinity` and the
  assignment need the UI thread.

19 ms is below the watchdog's stall threshold and did not produce a `ui stall`
line in these runs, but it is 19 ms of UI thread twice a second, which is worth
knowing before the rate is raised.

## Not measured

- The cost with a film playing (the capture is behind the chrome, and the film
  never sits under it, so the work should be identical).
- The visual difference between 500 ms and 250 ms on a moving desktop, which is
  the reason to pick one over the other.
- Whether the sample is visibly stale at 500 ms when a window behind the player
  is dragged quickly.
- Whether the window is missing from a screenshot or a screen share taken inside
  the ~1 ms the exclusion is held per capture (it is held across the pool blit
  too, so the real window is the shot's duration, 15-20 ms, in 500).