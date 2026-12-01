# The tester's 0.60.77 capture: seeking clean, SVP settles, Quality resyncs every 6 s, and the torch pack hangs mpv

2026-11-27. Everything below is read from the tester's `app.log` and `mpv.log`
(RTX 3070 Ti, 7.8 GB device-local, 165 Hz, 0.60.77), played on
`C:\Games\clips\Doomsday Heist with LeoXop.mp4`, 2560x1440 60 fps, 4665 s.
Their report: seeking no longer drops frames; Performance (SVP) works but takes
a few seconds to settle; Quality still drops a lot; Wallpaper Engine now runs
fine beside Vulkan generation, but switching Quality to the torch (CUDA) pack
stops Wallpaper Engine and crashed mpv once.

## 1. Seeking is clean now

2141 seeks in two minutes (1368 at 13:20, 773 at 13:21), including a drag that
commits 22 seeks in 0.3 s at 13:22:05. Every sample across it reads `drops=0
decoder-drops=0 avsync=0s` (13:21:32, 13:21:37, 13:21:42, 13:21:47, 13:21:52,
13:21:58 …). The only drops in that stretch come from 4x playback, which is a
different event and is expected: `speed=4 … drops=158 -> 608 -> 984 -> 1434 ->
1795` (13:23:31-13:23:53) at 60 fps into a 165 Hz output.

The 0.60.77 readers (demuxer cache, BelowNormal thumbnails, BelowNormal
waveform) are what this confirms: a seek costs a seek, not a dropped frame.

## 2. Performance settles in under a second, then is clean

Every switch logs its own cost: `framegen resume: SvpFlow ready after 212 ms`
(12:08:11), `390 ms` (12:07:42), `447 ms` (12:07:57), `469 ms` (13:23:57),
`740 ms` (12:10:49), `984 ms` (13:14:09), `1001 ms` (13:14:56), `1146 ms`
(13:26:57). The visible "few seconds" is the first second after the resume, not
the resume: the one SVP resync burst on this capture is 12:12:26-12:12:40
(avsync 0.495 -> 0.839 -> 0.914 -> 0.856 s, four resyncs 5 s apart) and a single
12.2 s avsync at the 13:24:03 switch. After that: 13:23:57-13:25:10 runs with no
resync at all.

## 3. Quality does not hold real time, and that is what "dropping frames" is

The generator's resync guard (`avsync Xs -> resync at Ys`) fires against a
backlog that never clears. Counted by the engine that was live at the time:

| engine | resyncs | avsync median | min / max | median gap |
| --- | --- | --- | --- | --- |
| Vulkan (RIFE plugin) | 59 | 1.49 s | 0.81 / 2.58 | 6.5 s |
| CUDA 13 (torch pack) | 18 | 1.73 s | 1.28 / 2.16 | 6.3 s |
| open-SVPflow | 10 | 1.12 s | 0.41 / 12.24 | 4.6 s |

A ~1.5 s backlog rebuilt in 6.5 s is the chain delivering about **77 % of real
time**, and each resync is a seek, which is the hitching the tester sees. The
per-sample drop counter is usually 0 in the same runs (`drops=0` at 13:25:26,
13:25:56, 13:26:26, 13:27:28, 13:28:09), so Quality's damage is not
`framedrop=vo` counting frames: it is the guard pulling the picture back every
6.5 s. `expected=0.845s mpv-delay=0.845s` with `avsync=2.345s` (12:24:42) is the
same picture from the other end.

This is the 0.60.26 finding (the watcher cannot keep up at 4K) in its steady
state, on a card that clears every static gate: 3070 Ti, 1440p source, scale
0.5 (1280x720 internal), target 120 fps, deband + dither at 2560x1440, 165 Hz
panel with `--display-fps-override=165`.

What the log cannot say is whether the RIFE pass or the present path is the
77 %: nothing reports generated frames per second, only the 120 fps target
(`fps=120` in every `sync report`) and the source rate (`vf-fps=60`). A measured
output rate is the next lever, not another experiment.

## 4. The torch pack hangs mpv, and takes the rest of the GPU with it

Switching Quality to Torch at 13:29:40 on this capture:

```
13:29:40.931 frame engine: Torch
13:29:51.699 framegen apply: Advanced vf written in 10312 ms     <- 874 ms on Vulkan
13:30:11.698 unpause write failed (MpvException: Timed out waiting for mpv to respond.)
13:30:27.428 unpause write failed (MpvException: ... Timed out ...)
13:30:34.532 mpv child resize: 6095.6 ms
13:30:34.550 mpv exited with code -1073741819 (stopping=False)
13:30:34.554 mpv exited unexpectedly (0xC0000005) · report ...\dumps\crash-20261127-133034-0xC0000005.txt
13:30:34.985 framegen resume: Advanced ready after 53599 ms
```

mpv stops answering IPC for 20+ seconds, then dies with an access violation;
the UI blocked 6187 ms on the child resize. The first CUDA resume of the session
is worse still (`Advanced ready after 14172 ms`, 13:26:52), and the pack install
that precedes it took 46 s for 1.8 GB (13:25:52-13:26:38).

This is the event the tester reports as "enabling CUDA stops Wallpaper Engine":
a client whose GPU context has gone away blocks, and every other client on that
device - Wallpaper Engine's own renderer, D3D and Vulkan alike - loses its
device and restarts, which is why it happens with Torch and not with the Vulkan
plugin. It also supersedes the earlier attribution in
`2026-11-27-tester-drops-and-generator-ceiling.md` section 5: no
`vkAllocateMemory` line appears anywhere in this capture, and Wallpaper Engine
now survives Quality on Vulkan.

### The crash report (`crash-20261127-133034-0xC0000005.txt`, 7.2 KB)

It adds four things and withholds one:

- The settings it froze are the ones that were live: `smooth-motion: Advanced`,
  `rife: scale=0.50 rate=Double`, `hardware-decoding: True`, `hdr-mode: Dynamic`.
- mpv's last output after the torch plan lines is **nothing at all** - the tail
  ends at `rife torch: device 0 is at the plan's pci address 0000:2d:00`, so the
  fault is native code inside the pack (torch/CUDA), not a Python exception the
  script could have caught and printed.
- mpv itself had logged `Audio/Video desynchronisation detected! Possible reasons
  include too slow hardware ...` before the engine switch, which is the same
  shortfall section 3 measures, from mpv's own mouth.
- Device selection was clean: plan `10de:2482 · pci 0000:2d:00`, one candidate,
  `integrated False`, matched by PCI address. The pack ran on the right card, so
  a multi-GPU mix-up is not the cause.
- **No mini dump**: `--- dumps in this folder --- (none yet)`. The report is
  written the moment mpv exits, and Windows Error Reporting writes its dump a
  moment later, so either the dump never appeared or the report does not wait for
  it. Without it the faulting module is unknown.

The concurrency this runs at was `concurrent-frames=12` for Advanced
(`MpvClient.FrameGenerationSuffix`, `SAVITAR_RIFE_CONCURRENT_FRAMES`, clamp
1-16), which is a figure chosen on a 24 GB card: twelve VS worker threads
entering one torch module on 7.8 GB of VRAM is the first thing to move.

Two changes followed from this file (tree only, not in `dist`):

- Advanced now sizes its concurrency from the card's device-local memory -
  `RifeFrameGenerator.ConcurrentFramesFor`: 12 at 16 GB and above, 8 from 10 GB,
  4 below, and 12 when the probe named no card so nothing changes where no
  measurement exists. The environment override still wins. Verified live on this
  24 GB card: `rife script: engine ROCm 10.2 · scale 0.65 · threads 8 ·
  concurrent 12` with `concurrent-frames=12` in the `--vf` argument, and
  `concurrent 4` / `concurrent-frames=4` under `SAVITAR_RIFE_CONCURRENT_FRAMES=4`.
  The low branch is unit-checked only - no card under 10 GB exists here.
- `CrashDumpService.WatchForDump` now waits for the dump WER writes after mpv
  exits and names it in the report, so the faulting module is no longer lost to
  the race that produced this file's `(none yet)`. Verified by killing mpv.exe:
  the report opened with `(none yet - Windows Error Reporting writes it a moment
  after mpv exits)` and a second later carried `--- dump appeared ---` with the
  dump's name and size.

Not established here: whether the hang is allocation (VRAM) or a kernel stall in
the pack. Needed from the tester, in order:

1. The same switch with `SAVITAR_RIFE_CONCURRENT_FRAMES=4` set for the player - a
   supported override, 12 threads down to 4.
2. `nvidia-smi --query-gpu=memory.used,memory.total --format=csv` sampled before
   the switch, during the Torch run and after Wallpaper Engine stops.
3. The same film with the Torch pack at Quality Resolution 0.35, which is the
   other lever that changes activation memory without touching the model.
4. A look at `dumps\` afterwards for an `mpv.exe.*.dmp` that WER wrote late, and
   `reg query "HKLM\SOFTWARE\Microsoft\Windows\Windows Error Reporting\LocalDumps\mpv.exe"`
   if none appears - without a dump the faulting module stays unknown.

## 5. The URL probe failure in the attached `mpv.log` is expected

`13:36:09 --vo=null … [ytdl_hook] youtube-dl failed: not found` is the 0.60.77
probe for a pasted URL, and 0.60.77 bundles no resolver: the yt-dlp hook and the
`yt-dlp\` folder are in the tree and in `dev`, not in `dist`.
