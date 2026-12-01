# Share buffer 0.05 s at 4K: host without a generator, Performance viewer

Measured 2026-11-25, Alpha 0.60.28, two copies of the player on one PC (`--instance viewer` for the
second). This answers the open question from 0.60.28: does the new **Low latency · 0.05 s** floor hold
at 4K, where the old 0.10 s default could not (35 % dropped frames, a seek every 4.2 s, 0.60.26).

## Setup

| Side | Setting | Value |
| --- | --- | --- |
| Host | File | `C:\temp\droptest\long4k.mp4`, 3840×2160, 30 fps, 5:00, 89 Mb/s, no audio |
| Host | Frame generation | **off** - `SmoothMotion = Off`; the mpv start line carries no `--vf` |
| Host | Hardware decoding | `--hwdec=no` (CPU decode) |
| Viewer | Frame generation | **Performance** - `mode=SvpFlow`, `--vf=vapoursynth … buffered-frames=4 concurrent-frames=8` |
| Viewer | Hardware decoding | `--hwdec=auto-safe` |
| Viewer | Buffer | **Low latency · 0.05 s** (`settings.json` held the old 0.10 and snapped to 0.05) |
| Viewer | Use my player's settings | checked, so the share runs through its own chain |
| Network | Path | loopback/LAN on the same machine (round trip ~0.02 s) |

## Numbers

| Measure | Value |
| --- | --- |
| Negotiated delay | `delay=0.07s` (`share client: joined IMPHEATUS at 28.728s delay=0.07s mode=SvpFlow`) |
| Host audio delay applied | `share: host audio delay 0.07s` |
| Resyncs in the session | **2**, both in the first 6 s of the open (`28.728 -> 29.973`, `30.517 -> 35.09`) |
| Resyncs afterwards | **0** over the next ~2 minutes |
| Catch-up nudges | 8, `0.922x` down to `0.957x`, back to `1x` 12 s after the join |
| Dropped frames (2:00 watched) | **No dropped frames**, box reads *Playback is smooth* |
| CPU / memory | 32 % (player 20 %) / 43 % |
| GPU | Video Codec 34 %, 3D 15 %, Copy 4 %, Other 1 % |

The clip reached 01:57 of 05:00 while the numbers were read; the drop box and the status line still
read *No dropped frames* / *Playback is smooth*.

## Verdict

- **0.05 s holds for a Performance viewer at 4K.** The behaviour matches the 0.12 s session before it
  (`delay=0.12s`, three startup resyncs, then settled) with one fewer startup seek and no drops.
- Both startup seeks are the open itself, not drift: the viewer seeks to catch the host clock after
  building its chain, and the second lands 1.67 s past the clock on purpose (`SeekDestination`).
- **Not measured here:** the same 0.05 s buffer with the viewer in **Quality** (RIFE/VapourSynth at
  4K), which is the chain that measured 35 % drops at 0.10 s. The two-instance 4K Quality storm
  remains open in `AGENTS.md`; this document only closes the Performance half.
