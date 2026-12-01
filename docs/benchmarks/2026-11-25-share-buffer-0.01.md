# Share buffer 0.01 s at 4K: host without a generator, Performance viewer

Measured 2026-11-25, Alpha 0.60.29, two copies of the player on one PC (`--instance viewer`). This is
the follow-up to `2026-11-25-share-buffer-0.05.md`: the same setup, the low-latency entry moved to the
bottom of the range (0.01 s, the new `ShareRules.MinDelaySeconds`), asking whether the cushion can go
lower at all.

## Setup

| Side | Setting | Value |
| --- | --- | --- |
| Host | File | `C:\temp\droptest\long4k.mp4`, 3840×2160, 30 fps, 5:00, 89 Mb/s, no audio |
| Host | Frame generation | **off** - `SmoothMotion = Off`; the mpv start line carries no `--vf` |
| Host | Hardware decoding | `--hwdec=no` (CPU decode) |
| Viewer | Frame generation | **Performance** - `mode=SvpFlow`, `buffered-frames=4 concurrent-frames=8` |
| Viewer | Hardware decoding | `--hwdec=auto-safe` |
| Viewer | Buffer | **Low latency · 0.01 s** |
| Viewer | Use my player's settings | checked |
| Network | Path | loopback/LAN on one machine, round trip ~0.02 s |

## Numbers

| Measure | Value |
| --- | --- |
| Negotiated delay | **`delay=0.03s`** (`share client: joined IMPHEATUS at 47.586s delay=0.03s mode=SvpFlow`) |
| Host audio delay | `share: host audio delay 0.03s` |
| Resyncs | **6**, all inside the first 8 s (`23:04:33.513` → `23:04:40.986`), leads 0.47-1.88 s |
| Resyncs afterwards | **0** for 92 s (`23:04:41` → `23:06:24`), and none at 02:53 of the clip |
| Catch-up nudges | 6, `0.949x` → `1x` by `23:04:51.9` (last drift 0.005 s) |
| Dropped frames | **No dropped frames**, box reads *Playback is smooth* at 2:53 |
| Load | CPU 29 % (player 18 %), memory 43 %, GPU Video Codec 34 %, 3D 15 % |

## Verdict

- **0.03 s holds for a Performance viewer at 4K.** Two minutes and fifty-three seconds of a 89 Mb/s
  4K30 stream through the viewer's own generator, with zero dropped frames and no seek after the open.
- **The open costs more seeks the smaller the cushion gets**: 6 startup seeks at 0.01 s against 2 at
  0.05 s and 3 at 0.12 s. They are the join catching the host's clock while the chain builds, they all
  land inside the first eight seconds, and the catch-up nudges carry the rest (6.5 s of ≤5 % speed).
  Nothing downstream of the join needed a seek.
- The 0.01 entry now ships as **Low latency · 0.01 s**; Smooth stays at 0.60 s. The floor is the
  clamp's, so this is as close to the host's clock as the player can aim.
- **Still unmeasured:** a **Quality** viewer at 4K with either 0.01 or 0.05 - the drops in the 0.60.26
  run came from that chain's GPU cost, not from the buffer, and it is the one case where the smaller
  cushion could bite.
