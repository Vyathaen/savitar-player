# The bottom bar does not move in a top-border drag (2026-11-28)

The user reported the controls bar shaking up and down while the top border is dragged fast, on
`ALPHA 0.60.80`. The question is narrow: does the rendered bar keep its distance from the window's
bottom edge while the window is resized from the top?

## The instrument had been dead

`bench/resize-capture.py` found the bar by its background colour, `BAR = (12, 15, 21)` (`#0C0F15`).
The current theme renders the bar as `#0F0F0F`, and the empty state above it is the same colour at
the left margin, so `seam_row` returned `None` for every frame. The script still printed
`VERDICT: seam held one row across the drag (no shake seen)` - from **zero samples**. Every run of
it since the theme changed has said "no shake" without looking at anything. `bench/resize-shake.py`
had the same problem with its button probe (it looked for a blue accent; the play button is purple).

## What it measures now

Two structural markers, both independent of theme colours, read out of a 200x200 crop anchored to
the window's bottom edge (which a top-edge drag does not move):

- `marker_row` - the lowest row of the 200 px strip at the window's centre that carries a bright
  pixel: the play button's bottom edge, i.e. the bar's buttons.
- `track_row` - the top row of the timeline track inside the bottom 140 px: the bar's topmost line,
  so a bar that grew or shrank by one pixel would move this row while the glyphs stayed put.

New options: `--fast` (8 px per move, 4 ms apart, a 2000 px/s flick), `--down` (shrink from the top),
`--min` (start just above the 640 DIP minimum height, so most of the drag runs against the clamp).

## Results, `dist` 0.60.80, 150 % scale, 60 fps gdigrab

| run | frames with the bar | glyph row | timeline row |
|---|---|---|---|
| grow, 4 px / 8 ms | 299 of 299 | 169 in 299 | 103 in 299 |
| grow, 8 px / 4 ms (`--fast`) | 107 of 299 | 169 in 107 | 103 in 107 |
| shrink, 4 px / 8 ms (`--down`) | 83 of 300 | 169 in 83 | 103 in 83 |
| shrink, 8 px / 4 ms | 300 of 300 | 169 in 300 | 103 in 300 |
| shrink against the 640 DIP clamp (`--down --min`) | 82 of 299 | 169 in 82 | 103 in 82 |

No frame puts either marker on a second row: the bar neither moves relative to the window nor
changes height. The frames without a bar are the ones where the crop's upper part fell outside the
window once Windows clamped the height - a crop artefact, and they still reported one single
timeline row, never two.

## Verdict

No fix is made: nothing measured moves, and restyling on a report that does not reproduce would be
a guess (the rule for UI motion is "measured, not restyled"). What is worth having from the
reporting machine: the display scale (150 % here), and a screen recording of the drag - a 60 fps
capture of the bar would settle it the same way this one does. If the shake is the *picture* under
the bar rather than the bar, `app.log` gains `mpv child resize: N ms` whenever a resize crosses
2 ms, which separates a stalled mpv from a moving bar.
