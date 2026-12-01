# Benchmarks

Everything in `docs/benchmarks/` must be reproducible from this folder. The
rule that matters: **a comparison records the exact non-default flags for both
sides.** The RIFE 4.25 Lite switch was once justified by a "3.7× faster" number
that compared 4.26 with `uhd=True` against Lite with `uhd=False`, i.e. a UHD
resize pipeline against a base-model run. The claim survived three releases
because the flags were not written down. Never again.

## Checks and the UI smoke run

```powershell
# The rules as executable checks (no test framework, no restore):
dotnet run --project tests/SavitarPlayer.Tests -c Release

# Builds the real player UI, checks its lists and the calibration card, exits 0 on pass:
./bench/smoke-test.ps1 -Exe SavitarPlayer/dist/SavitarPlayer.exe
```

`smoke-test.ps1` prints `%LOCALAPPDATA%\SavitarPlayer\smoke-test.txt` and throws on
a failed check. Close a running player first: a second instance forwards to the
first and exits without testing. Both gates run on every release.

## The store site

The contract pages in `docs/store/` are built, never hand-edited:

```powershell
uv run python bench/build-store-site.py --origin https://savitar.example
```

That writes `site/terms/<version>/`, `site/withdrawal/<version>/`,
`site/requirements/<version>/`, `site/archive/` and a redirect at `site/index.html`,
with one stylesheet and no JavaScript. It exits 1 and writes nothing if a named
token from the `Placeholders` table would reach a page, or if a price is still in
brackets - both are answers only the merchant of record can give. The four URL
tokens are the only ones it fills, from `--origin`. For a dry run before those
answers exist, point `--store` at a copy of the folder with the tokens filled in:

```powershell
uv run python bench/build-store-site.py --origin https://savitar.example `
    --store $env:TEMP/store-dry --out $env:TEMP/store-site
```

## Throughput

```powershell
# 240 output frames of a 4K30 clip at 0.65x, base model, through mpv:
./bench/rife-bench.ps1 -Media "D:/clip.mp4" -SourceFps 30 -TargetNum 60 `
    -Scale 0.65 -GpuThreads 8 -Model rife-v4.25_ensembleFalse -Uhd False
```

It prints one line: wall time, steady fps, ms/frame, and `failed=` — a non-zero
`failed` means mpv logged a filter error, and the run must be thrown away
rather than reported. The script defaults `-Root` to the repository's
`SavitarPlayer/dist`; pass `-Root` to measure another build.

Rules for a number worth writing down:

- Both sides get **identical** `-Scale`, `-GpuThreads`, `-Concurrent`, `-Uhd`,
  source file and seek point.
- Run the same configuration twice. A spread over ~10% means the machine was
  busy and the number is not usable.
- `Uhd True` is not "better weights". In the 4.26 folder `flownet_uhd.param` is
  byte-identical to `flownet.param` (md5 `668857b87c8751a1a0ff4e77ece476ad`);
  the flag only enables the plugin's internal 0.5× resize path.

## The language packs

```powershell
uv run python bench/pack-languages.py                 # bench/out/packs/manifest.json
uv run python bench/pack-languages.py --check <repo>/packs/manifest.json --packs <repo>/packs
pwsh -NoProfile bench/upload-language-packs.ps1 -Repo C:\src\savitar-language-packs
```

The script is the publish step: it copies `SavitarPlayer/Languages/*.json` (not
`en.json`) into the clone, regenerates `packs/manifest.json` from those copies,
then refuses to commit unless `--check` passes **and** git stores each file
byte-for-byte - `core.autocrlf` rewrites CRLF to LF in the blob, and a hash over
the normalised bytes describes a file nobody downloads (that happened once, on
2026-11-29, and every language would have been discarded as a mismatch). It
commits to a dated branch (`packs/<yyyy-MM-dd>`, or `-Branch`) and pushes **that**,
never `main` - then prints the compare link to open the pull request, where the
`manifest` check runs; merge when it is green. `main` is protected and refuses a
direct push, which is the point: a pack must not reach the served bytes without
its manifest. `-NoPush` stops after the commit, on the branch, and prints the push
line to use later. It refuses a clone whose `origin` is not the pack repo, since
nothing of the player may be uploaded.

`Vyathaen/savitar-language-packs` serves `packs/<id>.json` and, beside them,
`packs/manifest.json` as raw files. The player hashes a downloaded pack against
that manifest before it parses it (`LocalizationService.PublishedHashAsync`), so
the manifest is regenerated with the packs whenever one is pushed: a stale entry
fails that language's download (`language: es arrived as …, but the repository
publishes … - discarded`) and the button reports it. The format is
`{"packs": {"<id>": "<sha256 of the file>"}}`; any other key belongs outside
`packs`, because the reader ignores a `packs` entry that is not a string.
`--check` names every pack whose bytes or presence disagree and exits 1, which is what a
pre-push hook wants; English is skipped because no pack ships for it.

The repo now enforces that on its own side too, because the generator lives here and
the repo is public: `check-manifest.py` is the same rule in the form that needs no
player code (raw bytes, lowercase hex, both directions, plus `id` matching the file
name and `.gitattributes` still carrying `*.json -text`). CI runs it on every push and
every pull request (`.github/workflows/manifest.yml`), twice: the checked-out tree,
and then **every commit the push delivers** (`--range BASE..TIP`, each commit's tree
read straight out of the object database). The second is the one that matters for
history: a clean tip pushed over a drifted commit used to pass CI, leaving that
commit in place for a bisect or a checkout to fail on. A `/bin/sh`
pre-push hook under `.githooks/` runs it before a push leaves the machine - installed
per clone with `git config core.hooksPath .githooks`. The hook checks **the commits
the push delivers**, not the files on disk: every commit in the pushed range that
touches `packs/` or `.gitattributes` is read out of the object database with
`check-manifest.py --commit <sha>` - no checkout, no `git archive`, no temporary
directory - because a working-tree check answers a
different question - a clean tree waved an earlier broken commit through, and a
dirty tree blocked a good one. Exercised on 2026-11-29: A drifted commit is refused
with the commit and the pack named; a clean tip on top of that commit is still
refused, so it is not merely checking the tip; a consistent commit pushes while an
unrelated pack is dirty in the working tree; a delete-only push passes. The gate is
only a gate once branch protection requires the `check` job; without it a
force-push still lands.

## The compute packs (PyTorch engine)

```powershell
pwsh -NoProfile bench/setup-cuda-pack.ps1            # NVIDIA venv, 1.86 GB wheel, once
uv run python bench/pack-compute.py --engine cuda    # zip + manifest
uv run python bench/pack-compute.py --engine rocm
pwsh -NoProfile bench/upload-compute-pack.ps1        # needs an authenticated gh
```

Two archives, **one asset per vendor** (no parts - GitHub caps an asset at 2 GiB
and the player downloads a single file):

| archive | from | contents | status |
|---|---|---|---|
| `compute-pack-rocm10.2.zip` | `bench/_build/rocm` | ROCm 10.2 / torch 2.15.0+rocm10.2.0 / vsrife 5.7.0 | measured, -42 % |
| `compute-pack-cuda13.zip` | `bench/_build/cuda` | CUDA 13.0 / torch 2.14.1+cu130 / vsrife 5.7.0 | **unmeasured** |

Both zips are one `compute-pack/` folder of the venv's `site-packages` (torch,
numpy, vsrife with its 4.25 weights, the vendor runtime) written at deflate 6:
4.8 GB of files become ~1.7 GB (ROCm) and ~1.9 GB (CUDA). Sizes and sha256 are in the matching
`*.manifest.json`. `vapoursynth` is excluded on purpose (the player ships its
own, version-matched, and a second copy would shadow it on `sys.path`); the ~30
stdlib extension modules and `libcrypto`/`libssl` the trimmed bundled interpreter
lacks sit at the root of that `site-packages`, listed in `_build/<engine>/added.txt`,
and the build fails if any of them is missing. The player inserts
`<extract dir>\compute-pack` on `sys.path` and imports `vsrife`, which is the
layout the 11.8 ms measurement used. Zero-byte model placeholders are dropped:
with `auto_download=True` in the trimmed interpreter they crash instead of
downloading.

**Why cu130, not a newer CUDA index:** the cp312 Windows torch wheels measure
2.53 GB (cu124), 2.58 (cu126), 3.06 (cu129) and **1.86 GB (cu130)** against a
2 GiB asset cap, so cu130 is the only CUDA build that can ship as one file.
CUDA 13 needs a 580-series or newer driver and Turing (sm=75) or newer silicon.
vsrife 5.7 declares `torch>=2.10.0`, which no CUDA Windows wheel reaches, so the
CUDA pack pins vsrife **5.6.0** (`torch>=2.6.0`); `vsrife/IFNet_HDv3_v4_25.py`
is byte-identical between the two, so the ROCm venv's 24.6 MB 4.25 checkpoint
loads into it with all 158 parameters present (the 40 unused keys are the
checkpoint's training-only teacher/caltime blocks). That import and weight check
is all the CUDA pack can pass here - there is no NVIDIA GPU to run a frame on.

**Licensing travels with the download.** Each archive carries
`THIRD-PARTY-NOTICES.txt` (component table, runtime, measured-or-not status) and
`LICENSES/` (every licence file pip installed, plus the NVIDIA CUDA Toolkit EULA
and cuDNN SLA kept in `bench/_build/legal/`). The NVIDIA DLLs are redistributed
under the CUDA EULA's Attachment A and the cuDNN SLA, which permit shipping the
runtime DLLs with an application that adds material functionality; the AMD half
carries the ROCm wheels' own texts. `bench/pack-compute.py` refuses to build an
asset over 2 GiB rather than splitting it.

The host is the **public** repo `Vyathaen/rife-torch-pack`, which carries
third-party binaries and nothing else - never player code, see the rule in
`AGENTS.md`. Because it is public, a tester or the player's future download
button needs no token: a plain HTTPS GET plus the manifest's sha256. `gh` does
the upload because it streams multi-GB files instead of buffering them.

## Quality against real intermediate frames

Ground truth is the video's own frames, never a recursive RIFE output:

1. Decode `N` consecutive frames to raw RGB (121 frames = 60 references):
   `ffmpeg -ss 5 -i clip -frames:v 121 -pix_fmt rgb24 -f rawvideo source.rgb`
2. Feed the **even** frames to RIFE and write PNGs of the generated frames.
   The `.vpy` must use `fps_num`/`fps_den` for the doubled rate, `gpu_thread=8`,
   `uhd=False` and `sc=True`; the harness that produced
   `docs/benchmarks/2026-11-22-rife-and-hdr.md` rendered through mpv with
   `--vo=image`-equivalent PNG output.
3. Score generated odd frames against the original odd frames:
   `python bench/metrics.py refs/ out/`

`metrics.py` reports PSNR, SSIM over 8×8 luma blocks and MAE, and warns when a
generated frame is **bit-identical** to its reference — that would mean a
passthrough/fallback path, not interpolation.

Packing trap that produced invalid 10 dB scores once: raw RGB is **interleaved**.
Index it `src[off : off+W*3 : 3]`, not `src[off : off+W]`.

## HDR

```powershell
./bench/hdr-probe.ps1              # display state + mpv HDR properties
./bench/hdr-probe.ps1 -QueryOnly   # Windows display state only
```

The display half uses the CCD API (`DISPLAYCONFIG_GET_ADVANCED_COLOR_INFO`).
It can fail with `ERROR_GEN_FAILURE` from a non-interactive shell; when that
happens, confirm HDR mode from mpv's own log instead:

```
mpv --vo=gpu-next --target-colorspace-hint=yes ... --log-file=hdr.log
grep "Queried output" hdr.log
# colorspace: RGB_FULL_G2084_NONE_P2020  => the desktop is in HDR mode
grep "Dynamic tone map target" hdr.log     # scene peak + display peak
```

`Dynamic tone map target: ... scene avg X nits` in two different shots is the
proof that peak detection is adapting, and it is a number, not an impression.

## A PQ signal, and what the shaders do to it

mpv's own screenshots cannot measure the HDR path: `screenshot-to-file` renders
its own target, so a `window` capture is an SDR re-render (a transfer built from
mpv's captures put an 18-nit chart patch at 246 "nits"), and `vo=image` writes
8-bit regardless of `--dither-depth=10`. The composite is measurable instead,
through Desktop Duplication:

```powershell
python bench/hdr-tonemap.py --hdr                              # four modes, nits
python bench/hdr-tonemap.py --hdr --peak                       # the resolved peak
python bench/hdr-tonemap.py --hdr --tiers --hdr-reference-white 360   # capability tiers
python bench/hdr-tonemap.py --titles --peak 400 --target-contrast 800000 --hdr-reference-white 80   # per-title classes, with and without metadata (docs/benchmarks/2026-11-24-per-title-hdr.md)
python bench/deband-tiers.py                       # deband tiers on an 8-bit and a 10-bit ramp (docs/benchmarks/2026-11-24-deband-tiers.md)
python bench/deband-tiers.py --real "D:/clip.mp4" --seek 25   # the same tiers on one real frame
python bench/hdr-tonemap.py --hdr --clip "D:/clip.mp4" --seek 25
powershell -File bench/display-hdr.ps1   # HDR on/off, bit depth, SDR white
```

`--hdr` finds the mpv window by title and grabs its rect with ddagrab twice: a
`16bit` (RGBAF16) composite for the picture and a `10bit` one for the scale.
The 10-bit buffer is scRGB linear scaled so **512 = 80 nits**, measured from the
chart's own 18/10/2-nit patches (115.2/65.2/14.1 codes → 17.97/10.19/2.19), and
therefore stops dead at 160 nits. The 16-bit buffer carries the whole composite
(14.4 on the chart's 4000-nit patch, ≈2300 nits) and two traps had hidden that:
`-pix_fmt gbrpf32le` clamps float RGB to 1.0 on the way out of swscale, and the
16-bit unit is not the 10-bit unit (**1.0 = 159.8 nit** here). So the harness
writes raw `rgbaf16le` and fits nits-per-unit per run against the pixels the
10-bit surface can still see (median over 1–140 nit), and the 10-bit grab stays
as the fallback when the wide one fails. `--tiers` sweeps the capability tiers
with the shipped target (nominal 800,000:1 and the OS reference white), which is
what makes the highlight roll-off above the panel peak measurable. `--peak` reads
`target-peak=auto` by sweeping explicit values through `st2094-40` until the
chart matches (bt.2390 renders identically for every peak from 350 to 4000, so
it cannot be used for this).

Anything about PQ **codes** in a filter still has to be measured inside
VapourSynth or by porting the pass.

```powershell
# shader-port comparison: PQ vs SDR at the same curve_height
# (--size is the frame's true size; the default is 1920x1080)
python bench/pq-sharpen.py frame.yuv --size 3840x2160 25 50

# the shipped PQ normalisation (scale the correction below the 1-nit knee)
python bench/pq-sharpen.py frame.yuv --size 3840x2160 --match-pq 100

# ArtCNN's flat-field (DC) response from its own weights, optionally on a frame
python bench/artcnn-dc.py
python bench/artcnn-dc.py frame.yuv 3840 2160

# RIFE + PQ round trip, diffed in 10-bit planes (RT_MODE=rife|none)
$env:RT_MODE="rife"
mpv ... --vf="vapoursynth=file=bench/rife-pq-roundtrip.vpy" --start=32 --frames=3
```

`pq-sharpen.py` needs a raw `yuv444p10le` frame (`ffmpeg -ss 300 -i clip
-frames:v 1 -pix_fmt yuv444p10le -f rawvideo frame.yuv`). Its numbers come from
`adaptive-sharpen-sim.py`, a port of `Assets/AdaptiveSharpen.glsl` checked
against real gpu-next output at mean |sim - gpu| 0.109 codes while the pass
itself moved 0.168. Decoding trap: BT.2020 non-constant-luminance applies the
matrix to the PQ **codes**, not to linear light; decoding chroma as PQ light
returns a flat ~45 nits in every band.

`artcnn-dc.py` collapses ArtCNN's six convolutions to a per-code gain for a
constant field, so reading 10-bit values is enough: no spatial pass is run. It
answers "does the upscaler shift PQ levels", not "does it ring at edges".

`seekbench.ps1` forwards to `seekbench.py`, which times `seek` →
`playback-restart` for exact vs keyframe-first at 4K. `--reps` repeats every
target and prints median/min/max; the no-filter exact time is bimodal with
keyframe distance, so one sample is not a result. Under the app's RIFE chain
keyframe-first shows a wrong picture at ~0.75 s but reaches the correct frame
0.9–1.0 s later than exact-only, so `SeekAsync` stays exact-only.

```powershell
./bench/seekbench.ps1 -Media "D:/clip4k.mkv" -Times 30,60,90 -Reps 5 -NoFilter
```

## Audio processors

`audio-dsp.py` measures the two processors `Services/AudioDsp.cs` builds: the
Night Mode compressor transfer (1 kHz tones at -6/-20/-34 dBFS peak, overall
RMS read back with `astats`) and the per-speaker EQ (a 5.1 fixture with the same
tone on every channel, per-channel RMS before and after a centre-only curve).
Run `python bench/audio-dsp.py`; it uses the bundled ffmpeg.

## RIFE quality vs render scale

`rife-scale.py` scores synthesized frames against the video's own frames at a
chosen render scale. It decimates every other source frame and lets RIFE rebuild
them, so each synthesized frame lands exactly on a frame that was dropped, and it
dumps that window twice: once through the filter at the doubled rate, once
untouched. Frame 2k of the filtered dump should then equal frame 2k of the untouched one,
which is the alignment proof, and frame 2k+1 is the one scored with `metrics.py`.
The script compares those even frames against a separate reference folder and
prints `alignment proven` or `WARNING alignment NOT proven`; a run that is not
proven still prints the odd-frame scores, but they are not a clean measure of
interpolation error. (Until 2026-11-25 it scored `even_dir` against itself and
reported `inf` forever - see
`docs/benchmarks/2026-11-25-rife-fp16-arithmetic.md`.)

```powershell
uv run python bench/rife-scale.py --media "D:/clip4k.mp4" --scale 0.65 --pairs 20
```

Two traps are recorded in `docs/benchmarks/2026-11-24-rife-quality-vs-scale.md`:
`uhd` is **inert** in the shipped plugin build (`uhd=True` dumps byte-identical
frames, so `-Uhd` on `rife-bench.ps1` proves nothing), and full-resolution 4K
needs few enough GPU threads to leave room for the image dump or Vulkan returns
`vkAllocateMemory -2`.

## Rebuilding the RIFE plugin

`librife.dll` ships prebuilt, so any question about the engine itself (a flag, a
kernel, a model) needs a build. The recipe, with the traps that cost the most
time:

```
git clone https://github.com/styler00dollar/VapourSynth-RIFE-ncnn-Vulkan
# meson, not cmake; and ncnn must be its PINNED submodule commit, not master,
# including ncnn's own pinned glslang submodule - without it cmake stops at
# "The submodules were not downloaded!"
meson setup build --buildtype=release --prefix=out
ninja -C build && ninja -C build install
```

Needs MSVC (BuildTools) with the Windows SDK, CMake, Ninja, meson and the Vulkan
SDK; the VapourSynth headers ship in `RIFE/`, so no VapourSynth SDK is needed for
the MSVC path. Built DLLs are named `rife.dll` - copy one over
`dist/vapoursynth/Lib/site-packages/vapoursynth/plugins/librife.dll` to test it.

`_build/ab.ps1` and `_build/ab-interleave.ps1` A/B two DLLs by swapping only
that file. **Use the interleaved one:** running all reps of one build and then
all of the other produced a fake 3.7 % "win" in
`docs/benchmarks/2026-11-25-rife-fp16-arithmetic.md` that vanished when the two
builds alternated run by run.

## Where the frame time goes

`rife-overhead.py` splits a playback window into its parts: decode alone, the
colour wrapper alone (YUV to RGBS at the render scale and back), the shipped
script, and the throughput harness's script. It exists because every engine knob
has now measured flat, which only makes sense if the net is not what is being
measured.

```powershell
uv run python bench/rife-overhead.py --media "D:/clip4k.mp4" --scale 0.65 --reps 2
```

At 0.65x of 4K30 it reads decode 2.1, wrapper 4.4, shipped script 40.3 and the
bench script 44.6 ms per source frame: the network is 89 % of the path, the
bench's extra full-resolution Lanczos is 10 % of its own number, and cost scales
at a near-constant ~6 ms per inference megapixel. Numbers and the ranked list of
remaining levers: `docs/benchmarks/2026-11-25-rife-cost-attribution.md`.

**Startup is measured, not assumed.** `rife-bench.ps1` used to subtract a fixed
1.5 s, but a warmed RIFE run here spends 3.3-3.9 s before its first frame, so
every published absolute from 2026-11-24 onward was ~9 ms/frame (~35 %) too high.
Both harnesses now time a two-frame run and subtract that. Comparisons were never
affected - both sides carried the same constant - but do not average an old
ms/frame with a new one.

## A PyTorch (ROCm/CUDA/XPU) RIFE engine

`rife-torch.py` times `vsrife` - the only implementation that can reach a vendor
GPU backend, since ncnn has none - against the shipped ncnn plugin in the same
pipeline. Both harnesses take the pack the same way a downloaded compute pack
would be wired: its `site-packages` inserted on `sys.path` inside the filter.

```powershell
uv run python bench/rife-torch.py --media "D:/clip4k.mp4" `
    --pack "C:/.../pack/site-packages" --scale 0.65 --reps 2
uv run python bench/rife-scale.py --media "D:/clip4k.mp4" --scale 0.65 --pairs 20 `
    --engine torch --pack "C:/.../pack/site-packages"
```

On ROCm 10.2 / torch 2.15 the pack is **-42 % frame time** with no quality loss
(`docs/benchmarks/2026-11-25-rife-rocm-10.2.md`); on ROCm 7.2.1 it looked
unmeasurable (`docs/benchmarks/2026-11-25-rife-torch-rocm.md`). Both notes matter:
the first is the number, the second is why the same stack appeared to crash.

Traps that cost time here:

* A crashed filter prints nothing and exits instantly, so check the process exit
  code; a harness that only greps for `Disabling filter` reads the crash as a
  0 ms miracle. `rife-torch.py` now prints `exit=` and fails the run on a
  non-zero code (a segfault is `139` under bash, `3221225477` natively).
* Zero-byte model placeholders plus `auto_download=True` **crash** the bundled
  interpreter instead of erroring - fetch `flownet_v4.25.pkl` with a normal
  Python first.
* A relative `--pack` path never imports: mpv runs with the player's directory as
  cwd, so both harnesses resolve it to an absolute path.
* `rife-scale.py` no longer treats MIOpen's `LGBM metadata load failed` warning
  as a failed run.

## Scene-cut detection on the pack engine

`rife-scene-cuts.py` tests the cut detector **inside a generated
`frame-generation.vpy`** rather than a copy of it: it extracts the block, runs it
against synthetic 1080p clips (a hard cut must be flagged on exactly the boundary
frame; a brightness drift and a static clip must be silent) and times the block
against a bare clip for its marginal cost. It needs the player's own interpreter,
because a system Python has no `vapoursynth` module:

```powershell
# Play something with Quality on the pack engine first, so the script exists.
"SavitarPlayer/dist/vapoursynth/python.exe" bench/rife-scene-cuts.py `
    --script "SavitarPlayer/dist/mpv/frame-generation.vpy"
```

The pack engine marks cuts itself because `vsrife` only consumes the
`_SceneChangeNext` property; `misc.SCDetect` (the `miscfilters` plugin) is one way
to produce it and is deliberately not bundled - see
`docs/history/171-0.50.41.md`. The block is byte-for-byte the Vulkan script's, so
both engines behave the same at a cut.

## The community server

The Discord server is built from `SavitarBot`, not from anyone's account: the
token is `DISCORD_TOKEN` in `.env` beside `DISCORD_GUILD_ID`, and no output ever
prints either.

```powershell
uv run python bench/discord-server.py --dry                 # the plan, no writes
uv run python bench/discord-server.py --community           # apply, incl. onboarding
uv run python bench/discord-moderation.py --dry             # hardening, screening + AutoMod rules
uv run python bench/discord-moderation.py
uv run python bench/discord-content.py --dry                 # the cards, shown not posted
uv run python bench/discord-content.py                       # welcome, rules, per-channel cards
uv run python bench/discord-release.py docs/changelog/0.60.83.md --dry
uv run python bench/discord-release.py docs/changelog/0.60.83.md
```

`discord-server.py` is idempotent - every category, channel and role is found by
name, only what is missing is created, an existing channel is moved into its
category, and nothing is deleted. It writes `.discord/guild.json` (ids),
gitignored. `discord-release.py` turns one **public** note (`docs/changelog/<version>.md`, never a
`docs/history/` entry - those are private) into the `#changelog` post labelled `· BETA` (opening
paragraph, `What changed` bullets, file names and sha256 from `SHA256SUMS.txt`) and posts it as the
bot; a webhook would be the obvious
choice, but its embeds are stripped in a channel where `@everyone` cannot send,
which is exactly what `#changelog` is. It reads the channel's last 100 messages
first and skips a version whose title is already there, so running a release
round twice prints `already there: Savitar Player <version>` instead of a second
post.

`discord-moderation.py` needs no third-party bot: it removes `MENTION_EVERYONE` and
`CREATE_INSTANT_INVITE` from `@everyone`, sets a slowmode on the chat channels, and adds five
AutoMod rules (spam, mention spam, slurs, profanity, invite links) that alert into `#mod-log`.
The route is `/guilds/{id}/auto-moderation/rules`; `/automod/rules` is not a route and 404s, which once read as "AutoMod is not provisioned here" and sent the owner to a client page that changed nothing. Discord also allows one rule per preset trigger, refuses a timeout on some triggers, and will not let its own mention-spam rule be edited - the script shares one preset rule between slurs and profanity, retries without the refused timeout, and adds its mention rule beside the system one.

It also writes **Membership Screening**, the front door: the gate `MEMBER_VERIFICATION_GATE_ENABLED`
(a new member stays `pending` - cannot read or post - until they accept the form), a one-line
description of the server, and one required `TERMS` field carrying the `#start-here` rule. A second
run prints `already there`, so the three parts are compared field by field, not assumed.
**A question such as "how did you find the player?" cannot go on that form yet**: Discord accepts no
field type other than `TERMS` unless the guild has `MEMBER_VERIFICATION_MANUAL_APPROVAL`, and that
feature turns every join into an application somebody approves by hand - the opposite of a front
door. The script prints that and writes the terms field alone; the question belongs in the
*Channels & Roles* prompts, where it is the last of the four onboarding questions instead - *How did you find the player?*, single-select, optional, with the five answers the form was written for, and each option granting `#general` because Discord refuses an option that grants nothing (`ROLE_OR_CHANNEL_REQUIRED`). Note that a question is not a bot
gate in any case: a self-bot taps a multiple-choice answer as fast as a person, and a bot account
joins by OAuth and never sees the form. The gate that costs a spammer something is the verification
level, then AutoMod.

`discord-content.py` is the words rather than the rooms: `#start-here` carries the welcome and
the six rules as two embeds, `#support` a before-you-post checklist, and every other channel one
card saying what belongs there; the reference ones are pinned. It also enables the guild's Welcome
screen and fills its description. It posts only where the bot has not posted, except the three
channels whose copy was replaced (it deletes its own old message, never anyone else's).

Three API behaviours are why the server script is not a dozen bare calls: a bot cannot
move a role above its own, so it lifts `SavitarBot` over the block before
ordering; onboarding refuses a prompt without an `id`, so new prompts and options
are sent as `"0"` for Discord to replace; and the read-only channels allow
`EMBED_LINKS` while denying `SEND_MESSAGES` and all three thread permissions, so
nothing can be posted there but a post that is already rendered keeps its embed.

## The changelog page

The site's `/changelog/` is generated, not written by hand, so a release entry reaches it by existing:

```powershell
uv run python bench/build-changelog.py --dry    # count the pages, write nothing
uv run python bench/build-changelog.py          # rewrite site/changelog/
```

It reads `docs/changelog/*.md` - one note per build that went out as a beta, with `Date:` and
`Stage:` and the version as the file name - and renders the subset of Markdown the notes use
(paragraphs, `##`/`###` headings, bullets, numbered lists, quotes, tables and fenced code) into one
static page per release plus an index that lists all of them newest first. Each page carries a Files table: the setup and the zip with the
date, the byte count parsed from the note where it states one, and the sha256 from
`SHA256SUMS.txt` (root or `site/files/`, plus any `docs/releases/<version>-SHA256SUMS.txt`). Only the
releases whose checksums were kept print a hash; the others say so rather than inventing one, which
is why a new round that wants its hashes on the site leaves a checksum file behind.

The directory is deleted and rewritten on every run, so a page for a note that was renamed cannot
survive. **`docs/history/` is not an input**: a dev build that was never published has no public
note and therefore no page. It is part of the release round after the zip and setup are hashed,
beside `discord-release.py`, and it writes no JavaScript and needs no server.
