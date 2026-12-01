# The bottom bar in the 2026-11-28 recording: what the clip contains

Measured 2026-11-28 against `SavitarPlayer\dev` (ALPHA 0.60.80) and against the
user's clip, `Screen Recording 2026-11-28 114236.mp4` (2142x1242, 30 fps, 4.50 s,
135 frames, 6.4 MB, silent audio track - `rms 0.0`, nothing to transcribe).
No player change came out of it; this is a measurement, not a fix.

## What the user did in the clip

`%LOCALAPPDATA%\SavitarPlayer\app.log` at 11:41:04 carries the answer: the window
was dragged by its title bar, not resized.

```
11:41:04.833 manual-drag begin: left=708 top=8 grab=(1067,15) captured=True
11:41:04.833 manual-drag move: cursor=(2129,27) -> (1062,12)
...
11:41:05.xxx manual-drag end
```

That is `TitleBar_MouseMove`'s manual path: a maximized window is restored, and
then every WPF mouse move repositions it with `SetWindowPos(cursor - grabOffset)`.
No `mpv child resize`, no film, and no sidebar activity appears in that window of
the log - the player is showing its empty state.

## What the clip shows, per frame

Two markers were read out of every frame with the bundled ffmpeg (raw rgb24) and
numpy, in the bar's own band:

| marker | found how | frames |
|---|---|---|
| window bottom edge | last flat row before the textured desktop | 1084 in 114/135, 1078-1083 in the other 21 |
| seek track row | brightest row of the timeline at x=900 | 990 in 107/135, 982-996 in the other 28 |
| transport row | busiest bright row 150 px above the bottom edge | 40 px above the edge in 123/135 |

So the bar's contents are not moving inside the window: the transport row holds
its 40 px distance from the bottom edge in 123 of 135 frames, and the excursions
in the other 12 are single frames at the same moments the edge itself moved. The
timeline row's wider spread (982-996) is a thin, soft-edged line read out of a
dark-on-dark h264 frame; it is not a 12 px journey of the track, because the
track's own distance to the transport row would have had to change by that much
and the pixel dump of frames 0/21/79 shows the same profile shifted by 1-2 px, not
6.

## The two harnesses, on the same build

`bench/resize-capture.py --dev` (60 fps gdigrab, lossless ffv1, crop anchored to
the window's bottom edge, top-edge drag):

| run | marker row | timeline row |
|---|---|---|
| `--down` | 169 in 299/299 frames | 103 in 299/299 |
| `--down --fast` | 169 in 299/299 | 103 in 299/299 |
| `--min` (against the 640 DIP floor) | **169 in 127, 138 in 171** | 103 in 127, none in 171 |
| `--fast` (up) | ran off the crop | - |

The `--min` run is the only one that moved, and it is the only run that spends
most of its steps against the minimum height: the marker sat 31 px higher in the
crop for 171 of 298 frames. The script's own verdict calls that "held one row"
because it tolerates two rows, so the line is a finding the harness does not
report; the crop is anchored to a bottom edge read once before the drag, so a
window whose bottom moves (which is what a floor does: the height stops, the
edges keep following the pointer) reads as the bar moving.

and a temporary log line in `Window_SizeChanged` (removed again) read the layout
itself during the `--down` drag: `bar 75.3 top height-75.3` for every sample, i.e.
the bar keeps its 75.3 DIP height and its top is always exactly the window height
minus that, to a tenth of a DIP.

`bench/drag-probe.py --dev` (new; samples `GetWindowRect` at 500 Hz through a
maximized-window drag, the path the clip shows): top edge 0 -> 313 in 595
samples, step sizes exactly `{4, 8, 12}` = the pointer's own 4 px steps coalesced,
and **one** sample that went backwards (293 -> 9), which is the restore placing
the window under the pointer at the start of the drag.

## Conclusion

A top-edge drag away from the floor holds the bar: 300/300 captured frames keep
the seam row, the bar keeps its 75.3 DIP height, and its top is exactly the window
height minus that height. A title-bar drag moves the window one way only (repeat
run: 0 -> 429 in 598 samples, step sizes `{4, 8, 12}`, the single backwards sample
being the restore). So the bar is not moving inside the window in either path on
this build.

Two things in the clip still are not explained, and both point the same way. Its
window is 974 px tall from the title bar to the bottom edge - 13 px above the
640 DIP (960 px) minimum this display gives - and the `--min` run is the only
harness run that moved the marker (31 px, 171 of 298 frames). At the floor the
height stops changing while the edges keep following the pointer, so whatever
sits below the bar redraws against a height that alternates between the pointer's
and the floor's. That is the one path that needs a capture of its own: a drag that
sits on the minimum for most of its travel, with the window's rectangle sampled
beside the frames.

A shake that is not a move or a resize - while a film plays, in fullscreen, or
with the sidebar open - is unmeasured; none of the harnesses covers it.
