# Savitar Player

A Windows video player: mpv for playback, a bundled VapourSynth runtime for the picture work on
top of it — frame generation, upscaling, debanding, HDR tone mapping, surround equalisation — and
every claim about that picture measured before it ships.

Free, no account, no telemetry. Windows 10 and 11, x64.

## Download

The installer and the portable zip are on the [Releases](../../releases) page, with their sizes and
SHA-256 values. The installer needs no administrator password and installs for the current user;
the zip unpacks anywhere and runs.

## What is in this repository

| Path | What it is |
| -- | -- |
| `SavitarPlayer/` | The player: WPF shell, mpv client, media pipeline, the picture and audio features |
| `tests/SavitarPlayer.Tests/` | The release gate — scene planning, HDR resolution, sharing rules, subtitle cueing, lexicon |
| `bench/` | The measurement harnesses and the scripts that build, pack and publish a release |
| `docs/` | Release history, benchmark records and the handoff notes |
| `site/` | The website, hand-written, no build step |
| `reporting/` | The Worker behind the player's Report a bug button |

`docs/history/` is the narrative of what each release changed and how it was checked;
`docs/benchmarks/` holds the numbers behind every picture claim.

## Building

The source needs three things that are not committed here, because they are third-party
redistributables rather than source: `SavitarPlayer/vendor/` (mpv and ffmpeg builds), and
`SavitarPlayer/vapoursynth/` (the Python-based VapourSynth runtime with the RIFE plugin). All three
ship inside the release zip — unpack it beside the source and the solution builds. The toolchain is
the .NET SDK and Inno Setup 6 for the installer.

`SavitarPlayer/NOTICE.txt` lists every bundled binary, model and shader with its licence, and the
full texts are in `SavitarPlayer/licenses/`.

## Licence

`SavitarPlayer/LICENSE.txt`, version 5: free use of every feature, nothing sold.
