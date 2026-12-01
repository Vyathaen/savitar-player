# What subtitles cost: 3D engine or CPU (2026-11-25)

The drop box offered **Turn subtitles off** as a suspect for a busy 3D engine,
justified in code and docs by "mpv draws every cue over the finished frame, so it
is 3D work at the output size". No counter had ever shown that. This measures it.

## Method

`bench/subtitle-cost.ps1`. The same file plays twice with the bundled mpv,
`--vo=gpu-next --gpu-api=d3d11 --hwdec=auto-safe --scale/cscale/dscale=lanczos
--tscale=mitchell --framedrop=vo --video-sync=audio`, looping so the window is
steady state:

- **off**: no subtitle file (`--sub-visibility=no` on the second confirmation runs);
- **on**: a 3840x2160 ASS, `PlayResX/Y` 4K, Arial 110, two lines, outline 4,
  shadow 3, timed over the whole clip, `--sub-file=... --sub-visibility=yes`.

Each run samples once per iteration (GPU counters plus `Get-Counter` cost about a
second, so the spacing is 1.5-2 s) the process's GPU engine instances
(`\GPU Engine(*)\Utilization Percentage`, filtered by `pid_`, split by `engtype`)
and the mpv process's own CPU time. The median of the last 10 samples per run is
compared. Fixture: `C:/temp/droptest/4k60a.mp4` (3840x2160, 60 fps, 30 s, AAC),
RX 7900 XTX, Ryzen 7 7700X.

The ASS really is drawn: an mpv `window` screenshot of a flat 4K image with and
without the cue reads **PSNR 21.5 dB** (a `video`-mode screenshot is identical,
because that mode excludes subtitles - the first attempt measured nothing for
exactly that reason).

## Results

| Run | 3D engine off → on | Player CPU (% of one core) |
|---|---|---|
| static two-line cue | 5.10 → 5.20 | 4.3 → 6.6 (+2.3) |
| static, repeat | 5.10 → 5.10 | 3.3 → 2.2 (-1.1) |
| static, repeat | 5.20 → 5.20 | 5.5 → 4.3 (-1.2) |
| static, repeat | 5.20 → 5.20 | +3.2 |
| karaoke + `\move` (re-rasterised every frame) | 6.60 → 6.60 | +4.3 |

Codec engine and copy engine: unchanged in every run (60-63 % codec, 0 % copy).

## Verdict

- **No 3D load.** Across five runs the 3D engine moved by 0.0-0.1 pp - the same
  as noise. Subtitle blending is not what fills that queue.
- **The cost is CPU, and it is small**: 1-4 % of one core, noisy at this sampling
  resolution, with the re-rasterised karaoke cue at the top of that range. On a
  32-thread machine that is 0.03-0.13 % of the whole CPU.
- So the 3D subtitle candidate was wrong and is gone (0.60.5). Subtitles are
  named where their cost lands: in the CPU branch's advice, `Turn subtitles off
  - the CPU is the limit` when the player's own CPU is the busy one.

## Limits

The load was not resolvable better than ±3 pp per sample, so this rules out a
*3D* cost (which would have to be tens of pp to explain a busy engine) and bounds
the CPU cost to a few percent of one core; it does not pin it more precisely. A
frame-generation mode was not measured: the blend count would double at 120 fps,
which at 0.1 pp per 60 fps cannot become meaningful.
