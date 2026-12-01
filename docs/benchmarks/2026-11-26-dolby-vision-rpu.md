# Dolby Vision: the RPU is reshaped by the renderer, on both output paths

2026-11-26 · measured on the M32UC desktop (3840×2160, 150 %, SDR white 360 nit), AMD RX 7900 XTX,
bundled `mpv v0.41.0-1434` / `libplacebo v7.387.0`, `--vo=gpu-next --gpu-api=d3d11 --hwdec=no`.

## What the files report

Three Dolby Vision titles in `D:\Downloads`, one frame each, read with
`mpv --no-config --no-audio --frames=1 --vo=null -v` and then from the running player over IPC:

| File | `Decoder format` | `video-params/colormatrix` | `video-params/gamma` |
|---|---|---|---|
| Jurassic World Rebirth … DV-HDR x265-TBMovies | `yuv420p10 dolbyvision/bt.2020/pq` | `dolbyvision` | `pq` |
| Final Destination Bloodlines … 4K HDR DV | `yuv420p10 dolbyvision/bt.2020/pq` | `dolbyvision` | `pq` |
| The Accountant² … [DV HDR10Plus] | `yuv420p10 dolbyvision/bt.2020/pq` | `dolbyvision` | `pq` |

So a DV stream reaches the player as the **`dolbyvision` matrix over a PQ transfer**, not as a
transfer function of its own. `HdrCorrectionService.IsHdrTransfer` matches on the transfer, sees `pq`,
and the normal HDR path runs — which is why a DV film never shows the "SDR file" warning:

```text
dynamic · Dolby Vision · 465 nit (EDID) · black 0.2011 (EDID)      # SDR desktop, before this round it said HDR10+ aware
dynamic · Dolby Vision · 465 nit (EDID) · black 0.0006 (nominal)   # HDR desktop switched on (HDR on · 10-bit · SDR white 360 nit)
```

## The RPU is applied, and it is switchable

The renderer's shader list at `--msg-level=vo/gpu-next=debug` carries libplacebo's reshaping pass for
a DV frame and nothing of the kind for a PQ-only one:

| Input | `pl_shader_reshape` in the shader list |
|---|---|
| Jurassic World Rebirth (DV) | present |
| Jurassic World Rebirth with `--vf=format:dolbyvision=no` | absent |
| 2020 LG OLED … HDR 60fps (HDR10, VP9 profile 2) | absent |

`format`'s `dolbyvision` flag is documented as `Flag (default: yes)` in this build
(`mpv --vf=format=help`), and the player never writes it, never sets `--vo=gpu`, and never inserts a
`format` filter of its own — so the reshape runs by default in every mode the player offers. That
pass is the Dolby Vision reshaping (per-frame RPU trims into PQ) applied **before** the player's own
ST 2094-40 map on an SDR desktop, or before the PQ signal leaves for the panel on an HDR one.

## Frame generation keeps the signal

With both interpolators the VapourSynth chain is inserted as `--vf=vapoursynth` and the DV tag
survives it:

| Mode | `vf` | `video-params/colormatrix` |
|---|---|---|
| Performance (SvpFlow) | `vapoursynth frame-generation.vpy buffered-frames=4` | `dolbyvision` |
| Quality (RIFE, torch pack) | `vapoursynth frame-generation.vpy buffered-frames=24` | `dolbyvision` |

## Limits

- **No pixel measurement.** The screenshot A/B (same frame, `format:dolbyvision=yes` vs `no`, diffed)
  did not run: driving `screenshot-to-file` over a second mpv's IPC pipe timed out on this machine.
  The shader-pass evidence above is what stands; a pixel delta is still owed.
- **No DV fidelity claim.** The panel is SDR (and HDR10-only when switched on), so nothing here shows
  the DV grade is faithful — only that the reshaping pass is present and the signal is consumed.
- **No DV output.** Windows gives a desktop app no Dolby Vision surface to a display; the panel
  receives PQ at most, as on any HDR path here.
- **Frame generation is unproven past the tag.** `colormatrix=dolbyvision` survives the VapourSynth
  bridge, but whether the per-frame RPU buffer reaches libplacebo through it is not observable from
  mpv's properties, so the card names the signal ("Dolby Vision") rather than claiming the trims run
  in that mode.
