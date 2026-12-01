# A tester's NVIDIA drops: 120 vs 165 Hz, thumbnails, focus, and the generator ceiling

2026-11-27. Measurements below are read from the tester's `app.log`, `mpv.log` and
`crash-20261125-213351-0xC0000005.txt` (RTX 3070 Ti, 7.8 GB device-local,
2560x1440, Windows; player 0.60.75/0.60.76), plus a local pass on this machine
(144 Hz, 4K SDR H.265 film, Off) for the two changes made from them.

Tester's report, verbatim in substance: 120 Hz and 165 Hz measured the same;
heavy drops while moving the cursor across the timeline when new thumbnails
generate; heavy drops when the window loses focus; frame generation barely
usable at Performance scale 1 (some drops, sometimes settling after a few
seconds) and unusable at Quality even at 0.5.

## 1. The refresh rate is not the cause

| run | refresh | mode | drops over the run |
| --- | --- | --- | --- |
| 12:05 | 165 Hz | SvpFlow 1x | 0 -> 141 -> **1331** (`drop warning: 1190`) -> 7127 -> 12692 |
| 12:16 | 165 Hz | SvpFlow 1x | 27 -> **214** (`drop warning: 187`) -> 693 -> 1676 -> 3338 -> 5716 -> 8336 -> 9903 |
| 12:20 | **120 Hz** | SvpFlow 1x | 0 -> 94 -> **593** (`drop warning: 593`) -> 57 -> 2 |

Same mode, same file, same shape of burst at both refresh rates, so whatever
presents the frames late is not the 165 Hz mode. The 12:20 run is the one the
tester switched the display to 120 Hz for; it drops with the rest.

`estimated-display-fps=n/a` in every run: mpv never measured this display, it is
running on `--display-fps-override`.

## 2. The player's own readers share the disk with mpv

Hover thumbnails were two concurrent `ffmpeg` processes at normal priority, each
seeking into the *same* file mpv is playing to make one 320-pixel JPEG
(`DecodeThumbnailAsync`, gate `new SemaphoreSlim(2, 2)`). The waveform pass reads
the whole soundtrack at open (`waveform sample: 96 windows x 4s in 4311 ms`).
Local playback carried mpv's default cache, i.e. about a second of readahead, so
a stall in that queue is a starved demuxer and a dropped frame - and the tester's
bursts sit next to timeline work every time (12:22:39, `seek ready after 1749 ms`
against 729 ms a minute earlier, while `waveform sample` was 5073 ms).

Changes:

- **mpv cache on every local playback**, not only a share: `--cache=yes`,
  `--demuxer-max-bytes=128MiB`, `--demuxer-max-back-bytes=32MiB`,
  `--cache-secs=60`, `--demuxer-readahead-secs=4`. A minute of the tester's
  1440p60 clip is ~50 MiB.
- **Hover thumbnails: one decoder at a time**, `BelowNormal` priority, and the
  place the pointer moved to while a decode ran is taken when it finishes
  (latest-wins) so a sweep still gets a frame per decode instead of every other
  one.
- **The waveform pass is `BelowNormal` too**, on both of its paths (three
  sampled windows at a time, or one full decode) - it was the other reader at
  normal priority - and each open now states its own cost, so the two readers
  are both measurable from `app.log`:

  ```
  waveform sample: 96 windows x 4s in 1169 ms (worst window 40 ms, 3 at a time, below normal) - 2000 buckets, nonzero=2000
  waveform: 2000 buckets in 1172 ms · max=0.993 nonzero=2000
  waveform pass: 1000_vs_2000ms.mp4 - samples=137552 max=0 exit=0 in 83 ms (below normal)
  ```

  The first two are the sampled path on the 4K film (1.17 s here against the
  tester's 4.3-5.1 s), the third is the full-decode path on a short clip. Every
  one of the 17 ffmpeg helpers seen while the film opened read `BelowNormal` in
  `Get-Process`.

Local result on the 4K film (`Avatar Fire and Ash`, Off, 144 Hz):

```
mpv start: ... --cache=yes --demuxer-max-bytes=128MiB --demuxer-max-back-bytes=32MiB --cache-secs=60 --demuxer-readahead-secs=4 ...
hover thumbs: 56 decode(s) in 10042 ms (worst 207 ms) · 57 cached
off diagnostics: ... drops=0 decoder-drops=0 time=...s vf-fps=23.976 ...
```

56 decodes in ten seconds of sweeping, one decoder at a time, 180 ms each, and
`drops=0`/`decoder-drops=0` for the whole session. Exact seeks still land on the
clicked time with the cache on (`seek -> 2963.807s`, diagnostics 120 ms later
read `time=2963.807s`, `avsync=0s`, `vf-fps=23.976`).

**This machine never dropped frames in Off**, so the cache's effect on the
tester's bursts is not proven - only the mechanism is addressed.

## 3. Focus loss had no record at all

`MainWindow_Deactivated` only closed the sidebar popup and restored the pointer.
Nothing in `app.log` named a focus change, so the report could not be timed or
confirmed. Every change now writes mpv's counters:

```
window focus: lost at 165.457s drops=0 decoder-drops=0
window focus: gained at 171.463s drops=0 decoder-drops=0
```

(verified live by minimizing and restoring the player). The next capture will say
whether the frames really go missing while another window is in front, and where
in the file.

## 4. Frame generation overshoots on that machine

Quality (RIFE 4.25 Vulkan), 1440p60 -> 120 fps target:

| internal scale | resyncs in the log | GPU 3D | CPU (player) |
| --- | --- | --- | --- |
| 0.65 | 18 in ~122 s | 51-70 % | 14-20 % (8-13 %) |
| 0.5 | 9 in ~62 s | 51-67 % | 15-17 % (9-11 %) |

`avsync` climbs to ~2 s, the player re-seeks, `avsync` climbs again - a
four-second hop every second and a half, which is the "unusable" the tester
described. Halving the internal scale does not remove it and barely moves the GPU
figure, so RIFE's own resolution is not the ceiling: the 120 fps chain around it
(ArtCNN upscale, 4-iteration deband, dither, lanczos) is what is saturated.

Performance (open-SVPflow) 1x is CPU-bound on the same machine: 55-80 % total
CPU with the player process alone at 30-56 %, GPU 3D 18-20 %, and scale 0.75
still accumulated drops (1101 -> 2464). Drops there are the whole machine being
busy, not the picture being late.

Next tests, in this order: the same clip with ArtCNN off, then deband off, then
the target rate at 60 -> 120 (1x) instead of 2x - one lever at a time, same
`off diagnostics`/`sync report` lines.

## 5. The 0xC0000005 is Vulkan out-of-device-memory

`crash-20261125-213351`: Advanced, RIFE scale 0.65, `--gpu-api=vulkan`, 4K input.
mpv's last 60 lines are six `vkAllocateMemory failed -2` (`-2` =
`VK_ERROR_OUT_OF_DEVICE_MEMORY`) and two `vkWaitForFences failed -4` before the
whole device init block (`queueC=2[8] ...`) repeats, five times, then the exit
code `-1073741819`. No WER mini dump was written, so the dump folder is empty.

The filter is launched with `concurrent-frames=12` for the Advanced path
(`RifeFrameGenerator`, override `SAVITAR_RIFE_CONCURRENT_FRAMES`), so up to
twelve RIFE invocations hold device buffers at once on a 7.8 GB card that is
also presenting a 4K Vulkan swapchain with ArtCNN resident. Unmeasured
mitigation, one line for a tester with the same card:

```
set SAVITAR_RIFE_CONCURRENT_FRAMES=4
```

and open the same 4K film in Quality. If the OOM disappears, the default is what
changed; if it does not, the leak is in the plugin, not the queue depth.

## 6. A wallpaper engine restarting, with Quality on

The tester adds: with **Quality only**, their wallpaper engine kept restarting.
That fits the section above rather than the display: the player never changes a
mode (`display mode:` is written before every mpv start and reads the same panel
rate), and Quality is the one path that opens a *second* Vulkan device on the
same card - the RIFE plugin, at 4K with `concurrent-frames=12` - while the same
capture shows the device running out of memory. An application rendering on a
GPU whose allocations fail loses its D3D device, and a wallpaper engine restarts
when it does.

Supporting detail from that log: the ncnn device banner (`queueC=2[8] …`,
`fp16-p/s/u/a=1/1/1/1`) repeats five times in the crash's last 60 lines, i.e. the
plugin rebuilt its device repeatedly, and no `vkAllocateMemory` line appears in
any of the SvpFlow runs (that path is OpenCL, and it ran the whole machine at
55-80 % CPU instead).

New attribution: `MpvClient` raises `DeviceMemoryExhausted` on the first
`vkAllocateMemory failed` line in a process, and the window writes

```
gpu: Vulkan device memory exhausted - vkAllocateMemory failed -2
gpu: other applications rendering on this GPU can lose their device and restart while it lasts
```

with the status line `GPU is out of memory · lower Frame Generation resolution`.
Verified only as "silent on a healthy run": this machine's Quality resolves to
the ROCm torch pack (`rife script: engine ROCm 10.2 · scale 0.65 … AMD Radeon RX
7900 XTX`), so nothing here produces the Vulkan allocation failure the tester's
capture is full of. The line will be in their next Quality log, which is what
turns the wallpaper restart from a coincidence into a measurement.

Order for that machine: `SAVITAR_RIFE_CONCURRENT_FRAMES=4` first (it is also the
test for the 0xC0000005), then Quality at a lower Resolution, then the same film
on Performance to confirm the restarts stop.
