# Alpha unversioned — 2026-11-22 (status line fix)

Follow-up to 116: the last stated gap of the PQ round was closed.

**Status line.** `MainWindow.UpdateUpscaleStatus` described
`ArtCNN 2× + adaptive sharpen · curve X` while `ApplyUpscaleAsync` had already
passed sharpness 0 for HDR passthrough, so the UI claimed a pass that was not in
the chain. The method now checks `ResolveHdr().Passthrough` (after the explicit
`FsrSharpness <= 0` bypass) and reports
`ArtCNN 2× · adaptive sharpen skipped in HDR passthrough`.

The text cites the measured reason: the pass runs on PQ-encoded codes, where it
doubles near-black local contrast even at slider 25 (+82 % on the dark demo vs
+90 % at 50, vs +5.3 % in SDR at the same slider).

Build: `dotnet build` green, 0 warnings / 0 errors. No product behaviour changed
(playback already skipped the pass; only the status text was wrong). No version
bump, no `dist` republish.
