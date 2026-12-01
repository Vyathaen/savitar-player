# The picture fits, it is not cropped - what that fixes about the sidebar push

2026-11-26. Measured on the published 0.60.45 build, window 3840x2088 at (0,0) on
a 3840x2160 display at 150 %, playing `C:/temp/droptest/long4k.mp4` (H.264,
3840x2160, SAR 1:1, DAR 16:9, 30 fps) in Performance.

## The question this settles

Two earlier desktop captures read as "the picture is edge-to-edge at a 1.84 area
aspect", which the default fit should not produce: the player passes no `panscan`,
no `keepaspect` override, no `video-zoom` and no `video-aspect-override` anywhere,
so mpv should letterbox or pillarbox. If mpv were cropping, the geometry of an
animated column push (option C) would be undefined - the film's edges would not be
where the layout says they are.

**It is not cropping.** 1.84 was the window (3840/2088), and 1.998 the video area
(3840/1921); neither is the film. The film keeps 16:9 in both states, with bars.

## Where the numbers come from

mpv's own properties over its IPC pipe, not pixels: `osd-dimensions` (video area
w/h and the four margins), `video-target-params` (fitted picture w/h), plus
`panscan`, `keepaspect`, `video-zoom`. Sampling those costs one round trip per
sample, so the rig in `bench/sidebar-watch.py` reads every repaint - 271 samples/s
against the 60 fps a capture rig can offer.

```
panscan 0.0   keepaspect true   video-zoom 0.0   video-out-params/aspect 1.777778
column closed   area 3840x1921   film 3415x1921   pillar 212/213   letter 0/0
column open     area 3360x1921   film 3360x1890   pillar 0/0      letter 15/16
```

Both states are a fit: closed, 16:9 at 1921 px tall is 3415 wide, so 212 px of
pillarbox each side; open (320 DIP = 480 px of column), the area is 3360 wide, so
the film is 3360x1890 with 15/16 px of letterbox. The 1-px asymmetry (212/213,
15/16) is mpv rounding an odd remainder, not a layout artefact.

**The rig agrees with the pixels.** A luma scan of a closed-state frame found the
film at columns 212 to 3624 - 3412 px against mpv's 3415 - and the film flush with
the top and bottom of the area.

## Today's build, read through the same rig

Three toggles at 271 samples/s, each a single rect change with nothing between:

```
burst 1  0.003 s  area 3840x1921  film 3415x1921  pillar 212/213  letter 0/0
burst 2  1.530 s  area 3360x1921  film 3360x1890  pillar 0/0      letter 15/16
burst 3  4.930 s  area 3840x1921  film 3415x1921  pillar 212/213  letter 0/0
verdict: snap - one rect, no intermediate geometry
```

So this is the baseline an animated push has to beat on smoothness without
regressing: one change per toggle today.

## The fit law C has to follow

The area is `(3840 - column)` x 1921, the film is 16:9, and mpv fits, so the film
rect is a piecewise function of the column width with a kink where the area becomes
narrower than the film:

- **column 0 to 424.9 px (283.3 DIP):** the film stays 3415x1921 and only slides
  right, at half the column's speed, because it is centred in a shrinking area:
  `left = (424.9 + column) / 2`.
- **column 424.9 to 480 px (283.3 to 320 DIP):** the film is as wide as the area,
  `left = column`, and it narrows - height 1921 -> 1890, letterbox 0 -> 15/16.

| column px | column DIP | area w | film w x h | film left | film top |
|---|---|---|---|---|---|
| 0 | 0 | 3840 | 3415.1 x 1921 | 212.4 | 0 |
| 96 | 64 | 3744 | 3415.1 x 1921 | 260.4 | 0 |
| 208 | 138.7 | 3632 | 3415.1 x 1921 | 316.4 | 0 |
| 320 | 213.3 | 3520 | 3415.1 x 1921 | 372.4 | 0 |
| 400 | 266.7 | 3440 | 3415.1 x 1921 | 412.4 | 0 |
| 424.9 | 283.3 | 3415.1 | 3415.1 x 1921 | 424.9 | 0 |
| 450 | 300 | 3390 | 3390 x 1906.9 | 450 | 7.1 |
| 480 | 320 | 3360 | 3360 x 1890 | 480 | 15.5 |

Two consequences for C, both of which follow from the fit and neither of which was
in the earlier option notes:

1. **The film is resampled for the whole second half of the push.** Any animation
   of the column that runs to the end changes the picture's width on every frame
   from 283.3 DIP onward, so a blocking mpv resize per frame is unavoidable there
   - the option that only translates the child window would have nothing to
   translate over that span.
2. **The first half is a pure slide at half speed**, so an animation that starts by
   moving only the column and the video area's left edge leaves the film visually
   lagging behind the column edge by up to 212 px before the kink.

## What can and cannot be re-verified before C exists

- **Settled invariants (re-checked today, 150 %).** With the column open the area
  starts at x = 480 and mpv's `ml` is 0, so the film's left edge is exactly the
  column's right edge, the column is 480 px = 320.00 DIP and no picture pixel
  lands inside it. Pass 8's 100 % and 125 % rows stand - no geometry code changed
  between 0.60.39 and 0.60.45.
- **The transition itself has no evidence yet.** It needs intermediate rects, and
  today's build has none: the rig reports a single change per toggle in both
  directions. C is measured by the same command - a run of distinct rects between
  the two end states above - and by nothing else, because a mid-animation frame has
  picture pixels where the column will be, by definition.
- **Pass 9's storm cannot be re-run "with the animation active" until the
  animation exists.** Its numbers (4.5 / 2.7 / 5.7 ms worst UI latency, 0 stalls
  >= 200 ms, 19 verified flips) are for the snapping build; repeating them now
  would only re-measure 0.60.45.

## Does a resize per frame cost anything? Measured, and no

The objection to options A/B was "a blocking resize per frame at exactly the
moment flips churn". That is now measured rather than assumed: the main window was
swept +/-40 px at 182 Hz for 3 s - three times the video's own frame rate - while a
4K30 file played at 3840x2088, which drives the same `ResizeMpvChild` path a column
animation would.

```
control   n=711  UI latency mean 0.04 ms  p95 0.09  max 0.36
sweep     n=546  UI latency mean 0.08 ms  p95 0.23  max 0.65   182 resizes/s
drops     0 before, 0 after     time-pos 61.03 s -> 67.65 s
```

The UI thread answered in under a millisecond throughout and mpv dropped no frame.
A blocking child resize per frame is affordable at 60 Hz on this machine at 4K; the
open question about C is smoothness and the two fit-law consequences above, not
cost. (The clock advanced 6.62 s over 7.6 s of wall, which includes the settle of
the exact seek this probe made to get back into the middle of the file - drops are
the figure that matters, and they did not move.)


## The push, measured on the shipped build (0.60.47)

Option C was chosen and implemented: one `UiFx.Ramp` drives the column width, the video
area's margin and the panel's clip, so the film follows the law above with no separate
mapping. Captured with Desktop Duplication (`ffmpeg -f lavfi -i ddagrab=0:framerate=60`,
3840x2088, 60 fps) across one open, with the ramp temporarily at 1200 ms so the steps are
individually visible:

```
film left edge   212 px -> 480 px in 54 distinct positions over 68 frames (1.13 s)
step size        4-8 px per frame
phase 1          212 -> 424.9  slide at half the column's speed (the measured kink)
phase 2          424.9 -> 480  the film narrows, letterbox grows
```

The first attempt slid the popup with `HorizontalOffset` and captured as a single
212 -> 480 jump in one frame even though the app applied 15-30 ramp steps and resized the
video child every step. Cause: a `Popup` moved to a negative offset is still drawn whole,
so the full 320 DIP of panel covered the film from the first frame. The panel is now
clipped to the column (`Sidebar.Root.Clip`), which is what turned the jump into the run
above - the same geometry, revealed rather than covered.

`bench/sidebar-watch.py` (mpv IPC) over a shipped 220 ms open still reports two or three
states, not the run: mpv publishes `video-out-params` after a reconfiguration, so a
220 ms burst of resizes is answered once at the end. The sampler measures the settled
rect and the absence of any geometry past it; the pixel capture measures the travel.
