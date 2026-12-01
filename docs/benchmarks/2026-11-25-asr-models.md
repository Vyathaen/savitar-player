# ASR model cost sheet (whisper.cpp, this machine)

Measured 2026-11-25, before any ASR feature exists in the player. Everything below is a
measurement on the development machine except where marked *(estimate)* or *(published)*.

- CPU: Ryzen 7 7700X, 8 cores / 16 threads, AVX-512, 31.6 GB RAM, Windows 11.
- GPU: Radeon RX 7900 XTX (24 GB), driver 32.0.32029.2010, Vulkan 1.4.363. No CUDA. It
  started with no C++ toolchain; MSYS2 + Vulkan headers were installed for the Vulkan build
  below, which is why the GPU rows further down are measured on this machine.
- Build: whisper.cpp `b5907`, `whisper-bin-x64.zip` (CPU, runtime ISA dispatch).
- Audio: `speech.wav`, SAPI TTS, 124.25 s, 22.05 kHz mono, 352 reference words.
- Settings: `-t 8`, beam search 5 (`-bs 5`) unless the row says greedy.

## Runtime payload to ship (measured, MiB)

| item | size |
|---|---|
| `whisper-cli.exe` + `whisper.dll` + `ggml.dll` + `ggml-base.dll` | 2.49 |
| 9 `ggml-cpu-*.dll` ISA variants (needed for dispatch) | 8.65 |
| **minimum shippable set** | **11.14** |
| single ISA variant instead of all nine | 1.02 |

Current release zip is 230,121,601 B (219.5 MiB), so the runtime alone is **+11.1 MB / +5.1 %**.

## Models: size, speed, memory, latency

`RTF` = processing seconds per second of audio; `×` = realtime multiple.

| model | MiB | wall (s) | RTF | × realtime | peak RSS | load | first 30 s of cues |
|---|---:|---:|---:|---:|---:|---:|---:|
| tiny.en | 74.1 | 2.37 | 0.019 | 52.4× | 306 MB | 56 ms | 0.76 s |
| base.en | 141.1 | 3.83 | 0.031 | 32.4× | 419 MB | 90 ms | 1.21 s |
| small.en | 465.0 | 10.17 | 0.082 | 12.2× | 885 MB | 253 ms | 3.23 s |
| medium.en | 1462.7 | 28.19 | 0.227 | 4.4× | 2208 MB | 753 ms | 9.40 s |
| large-v3-turbo q5_0 | 547.4 | 39.11 | 0.315 | 3.2× | 943 MB | 298 ms | 12.83 s |
| large-v3 (f16, from HF listing) | 2951.7 | – | – | – | – | – | – |
| large-v3 q5_0 (from HF listing) | 1031.1 | – | – | – | – | – | – |

All five measured models finish faster than realtime on this CPU. `first 30 s of cues` is
the wall time of `-d 30000`: the delay before the first subtitle could be shown if the
model were started at playback time.

Greedy decoding (`-bo 1 -bs 0`) instead of beam 5:

| model | wall (s) | RTF | naive speedup |
|---|---:|---:|---:|
| tiny.en | 1.31 | 0.011 | 1.81× |
| base.en | 2.47 | 0.020 | 1.55× |
| small.en | 8.01 | 0.064 | 1.27× |
| medium.en | 23.97 | 0.193 | 1.18× |
| large-v3-turbo q5_0 | 42.29 | 0.340 | 0.93× (slower: more fallbacks) |

Thread scaling, base.en beam 5: `-t 4` 5.14 s (0.041), `-t 8` 3.83 s, `-t 16` 3.84 s —
no gain past the 8 physical cores.

## CPU load while it runs

The table above says how long a model holds the CPU. This says how much of it it takes,
measured with `bench/asr-load.py` (200 ms sampling of the process tree's CPU time, psutil).
Clip: 135.3 s of speech, `-t 8`, beam 5, 8 cores / 16 threads.

| model | wall | core-seconds | avg cores | peak | % of 8 physical | cores over the clip | RSS |
|---|---:|---:|---:|---:|---:|---:|---:|
| tiny.en | 3.89 s | 29.9 | 7.71 | 9.62 | 96 % | 0.22 | 313 MB |
| base.en | 6.95 s | 54.5 | 7.84 | 9.38 | 98 % | 0.40 | 420 MB |
| small.en | 19.62 s | 151.7 | 7.73 | 9.69 | 97 % | 1.12 | 889 MB |
| medium.en | 53.54 s | 416.5 | 7.78 | 8.64 | 97 % | 3.08 | 2212 MB |
| large-v3-turbo q5_0 | 70.32 s | 555.3 | 7.90 | 8.58 | 99 % | 4.11 | 935 MB |

- **Every model takes the whole CPU while it runs** — 7.7-7.9 of 8 physical cores, 48-49 %
  of the 16 logical threads, peaks of 8.6-9.7 cores as SMT overshoots. There is no "light"
  model in load terms; the models differ only in *how long* they hold it. `tiny.en` pins the
  same 8 cores for 4 s that `turbo` pins for 70 s.
- Averaged over the audio being transcribed (last column), tiny is 3 % of the machine,
  base 5 %, small 14 %, medium 39 %, turbo 51 % of the 8 physical cores — the number that
  decides whether playback next to it will stutter.
- Wall times here are 1.5-1.9x the earlier sheet (RTF 0.029 / 0.051 / 0.145 / 0.396 /
  0.520): this run used a freshly synthesised 135.3 s clip with less silence to skip, so
  compare the two within themselves, not across.
- The lever is `-t`. Halving threads costs about a third more wall time (base.en 5.14 s at
  `-t 4` vs 3.83 s at `-t 8`) and hands back half the cores — the setting to use when a
  4K upscaling chain is already saturating the machine.

### CPU versus GPU load

Not measured here (no CUDA card, no MSVC/CMake/Vulkan SDK on this machine). What the shares
above imply *(estimate)*: a GPU build moves the 86-92 % matrix-multiply work to the card and
leaves sampling, prompt handling and audio decoding on the CPU. That residual is 4-13 % of
the work depending on model — small.en 13.5 %, medium 8.4 %, turbo 4.3 % — so the CPU side
falls from a saturated 8-core burst to roughly **0.15-0.25 cores for `small.en`** and well
under one core for turbo, while the GPU is busy only in short dense bursts (its share of a
single run is a fraction of a second). GPU load is therefore bursty and cheap, CPU load is
sustained and total: on a machine whose CPU is already feeding RIFE, the GPU path is not
just faster, it is the only one that leaves the CPU alone.

## Where the time goes

Share of total, beam 5:

| model | encode | batch/decoder matmuls | sampling | prompt |
|---|---:|---:|---:|---:|
| small.en | 37.7 % | 44.3 % | 7.5 % | 6.0 % |
| medium.en | 44.6 % | 42.8 % | 2.7 % | 5.7 % |
| large-v3-turbo q5_0 | 86.4 % | 8.0 % | 1.9 % | 2.4 % |

86–92 % of the work is matrix multiplication in the encoder and batch decoder — the part a
GPU accelerates well. The larger the model, the more encoder-dominated it becomes.

## Accuracy

WER against the known transcript (352 words, normalised, Levenshtein):

| model | WER |
|---|---:|
| tiny.en | 0.85 % |
| base.en | 0.85 % |
| small.en | 0.57 % |
| medium.en | 0.85 % |
| large-v3-turbo q5_0 | 0.57 % |

**This does not rank the models.** Clean studio TTS at 22 kHz is an easy case; every model
handles it. Differences appear over music, accents, overlapping speech and noise, none of
which this clip contains. Treat the column as a pipeline sanity check only.

## Accuracy on real speech (LibriSpeech test-other)

Same five models, scored on 99 clips from **LibriSpeech `test-other`** - the deliberately
hard half of the corpus: 33 speakers, one to three clips each, all 33 speakers in the set,
781 s of audio, 2119 reference words. Real human recordings with accents, room noise and
hesitation; read audiobook prose rather than studio TTS.

WER is computed by `bench/asr-wer.py` (Levenshtein over words after uppercasing and
stripping punctuation, so case and punctuation are not scored). No external language model
and no rescoring: this is what `whisper-cli` prints.

| model | WER | errors / 2119 words | wall over 781 s |
|---|---:|---:|---:|
| tiny.en | 12.79 % | 271 | 46.6 s |
| base.en | 10.48 % | 222 | 89.0 s |
| small.en | 6.47 % | 137 | 259.5 s |
| medium.en | 5.29 % | 112 | 742.7 s |
| large-v3-turbo q5_0 | 3.40 % | 72 | 1103.0 s |

This *does* rank them, and the ranking is not the one the clean TTS sheet suggested:

- **tiny -> base is small**: 2.3 points for twice the model. `base.en` is the cheapest
  available model that is not audibly guessing.
- **base -> small is the big step**: 4.0 points, the largest single jump in the ladder.
  If a subtitle line is going to be wrong, `small.en` is where most of that stops.
- **small -> medium is expensive**: 1.2 points for 4.5x the model, 7x the memory and 6x the
  CPU. Medium is not worth shipping as a default.
- **turbo is the most accurate** (3.40 %), 1.9 points under medium, at 1.5x medium's wall
  time here and about a third of its memory - but still 4.3x slower than `small.en`.

Per-clip wall times above are **inflated by the 30 s padding**: whisper encodes every
input as a full 30 s window, so an 8 s clip costs a 30 s pass. Real continuous audio pays
that once per window: the long-clip RTFs in the speed table (0.019-0.315) are the numbers
to use for a film, and these per-clip runs read RTF 0.06 (tiny) to 0.58 (turbo) because of
it. Accuracy is unaffected.

### How that compares with YouTube's generated captions

There is no way to score YouTube's own model from this machine, so the comparison is
published work on the same kind of material:

- **Whisper against human captions on real YouTube videos** *(published)*: Mi-Go, 124
  videos across 13 categories, medians tiny.en 12.2 %, base.en 10.2 %, small.en 8.0 %,
  medium.en 7.9 %, large 8.1 % (arXiv 2309.00329, Table 3).
- **YouTube auto-captions against human captions** *(published)*: median WER 9.9 % over 264
  English videos / 997 k words, with 30 % of videos under 5 % and 8 % over 35 %.

Read together: on ordinary YouTube-style content, **`small.en` and up are roughly at
YouTube's own level of word accuracy, and `base.en` is a couple of points behind it**. The
difference is not the words. YouTube's pipeline also does what a bare `whisper-cli` run does
not: punctuation and capitalisation restored, sentence-shaped caption blocks, speaker
labels, and forced alignment to the audio so each word is timed rather than each 4-6 s
chunk. Those are post-processing we would have to write, and they change how a subtitle
reads far more than 1-2 points of WER does.

### What this measurement does not cover

- Music beds, singing, crosstalk and heavy compression - the categories where the published
  YouTube figures blow up (Music median 45.8 %, Pets & Animals 95.2 % for large).
- Long-form material: per-clip scoring hides the repetition and hallucination loops whisper
  is known for on silence and music, which is what a 2 h film actually hits.
- Non-English audio, and any model above q5_0 for turbo.
- Speaker labels, punctuation accuracy, and alignment: not measured at all.

## Cue shape as emitted by `whisper-cli -osrt`

```
1
00:00:00,000 --> 00:00:05,200
 The harbor lights came on one by one along the eastern pier, and the fishermen began to argue
2
00:00:05,200 --> 00:00:10,240
 about the weather. Nobody in the tavern could agree on whether the storm would arrive before
```

Default segmentation gives 4–6 s cues that break mid-sentence. Playable, but it reads worse
than the timing error suggests; re-segmentation (word timestamps, `-ml`, merge/split rules)
is required for subtitles that feel authored.

## Cost

Local inference has no per-minute price. What it costs:

- Disk: 11.1 MB runtime, plus the model. Release zip by bundle choice *(estimate, no
  compression applied to the model)*: tiny 304 MB, base 371 MB, small 695 MB,
  turbo-q5 777 MB, medium 1.69 GB, large-v3 3.18 GB.
- RAM while running: 306 MB (tiny) to 2.21 GB (medium), on top of the player.
- Electricity *(estimate: 100 W package sustained, $0.18/kWh)*: one hour of video costs
  4.9 min of CPU with small.en ≈ 8 Wh ≈ $0.0015; 18.9 min with turbo ≈ 31 Wh ≈ $0.0057.

Cloud alternatives *(published list prices, Nov 2026)*: Groq whisper-large-v3-turbo
$0.04/hr, AssemblyAI $0.21/hr, Deepgram Nova-3 $0.258/hr, OpenAI gpt-transcribe $0.27/hr,
OpenAI whisper-1 $0.36/hr; streaming tiers $0.30–$1.02/hr. A 2 h film is therefore ~$0.001
in electricity locally versus $0.08–$0.72 in the cloud.

## GPU: measured on the 7900 XTX (Vulkan)

There is no prebuilt Vulkan binary in the whisper.cpp release (assets are x64, BLAS, two
cuBLAS builds, an xcframework), and this machine had no C++ toolchain. It has one now,
installed for this measurement: MSYS2 UCRT64 with `gcc`, `cmake`, `ninja`,
`vulkan-headers`, `vulkan-loader`, `spirv-headers`, `shaderc` (glslc), then

```
cmake -B build -G Ninja -DCMAKE_BUILD_TYPE=Release -DGGML_VULKAN=ON \
      -DWHISPER_BUILD_TESTS=OFF -DWHISPER_BUILD_EXAMPLES=ON
cmake --build build -j 12
```

Device line from the run: `AMD Radeon RX 7900 XTX (AMD proprietary driver) | uma: 0 |
rebar: 1 | fp16: 1 | bf16: 1 | int dot: 1 | matrix cores: KHR_coopmat`.

Same 135.3 s clip, `-t 8`, beam 5:

| run | wall | encode | batch matmul | CPU while running | VRAM |
|---|---:|---:|---:|---:|---:|
| base.en, GPU, first process | 4.51 s | 897 ms | 2616 ms | – | 147 MB |
| base.en, GPU, warm | **1.75 s** | 64 ms | 1007 ms | 1.19 cores (15 % of 8) | 147 MB |
| base.en, CPU (official AVX-512 build) | 6.95 s | – | – | 7.84 cores (98 % of 8) | 420 MB host |
| small.en, GPU, warm | **2.64 s** | – | – | 1.14 cores (14 % of 8) | – |
| small.en, CPU (official AVX-512 build) | 19.62 s | – | – | 7.73 cores (97 % of 8) | 889 MB host |

- **base.en on the GPU is 3.4x the CPU build** (6.95 s -> 2.03 s including process start,
  RTF 0.051 -> 0.015, about 66x realtime); **small.en is 7.4x** (19.62 -> 2.64 s). The gain
  grows with the model because the matmul share grows: base is mostly decoder work, small
  starts paying for encoder passes.
- **The CPU drops from a saturated 8 cores to about 1.2** (15 % of the 8 physical cores,
  7 % of 16 threads) - the residual is sampling, prompt handling and audio decoding, exactly
  as the work-share split predicted. Peak was 1.9 cores. This is the number that matters
  next to a RIFE chain: the GPU run leaves the CPU nearly free.
- **The first process in a boot pays ~2.7 s more** (4.51 s vs 1.75 s) building Vulkan
  pipelines and compiling shaders for the device; every later run in the same process is
  warm. For a player that starts whisper once, that is a one-off delay on the first cue.
- Encode is where the GPU wins hardest: 10.7 ms per encoder pass against 1870 ms for the
  CPU backend in this same build (175x), while decoder matmuls are only ~10x faster
  (0.39 vs 3.91 ms per pass) because each pass is small enough that dispatch dominates.
- Careful with that 1870 ms figure: the MinGW build only produces a **generic** CPU backend
  (`-DGGML_CPU_GENERIC`, no AVX-512), and its `-ng` CPU run takes 24.4 s against the official
  build's 6.95 s. All CPU/GPU ratios above use the official AVX-512 binary; the per-stage
  numbers come from the generic one and are only useful as a shape, not a magnitude.

Published figures *(not this machine)*, for the record:

- RX 7700 XT, Vulkan, large-v3-turbo q5_0, 5 s clip: 0.99 s versus 11.1 s CPU on that
  machine — about 11×.
- RTX 2060 CUDA vs Ryzen 9 5950X, encoder only, large-v3-turbo: 143 ms vs 5303 ms — 37×,
  encoder only, different settings.
- Vulkan vs CUDA on the same RTX 2060: Vulkan encoder 705–840 ms vs CUDA 143–163 ms, so
  Vulkan is 4–6× behind CUDA on that card.

Extrapolating from the encoder shares above, a 7900 XTX under Vulkan should turn turbo from
RTF 0.315 into roughly 0.03–0.06 *(estimate, unmeasured)*. The measured rows above land in
that band and slightly under it for the small models: base.en 0.015, small.en 0.019. For the
player the practical read is: GPU matters for large models, not for keeping up — every model
already outruns playback on this class of CPU, so GPU is about the first-cue delay, the CPU
it frees, and battery, not about whether sync is possible.

## Commands

```
whisper-cli -m ggml-small.en.bin -f speech.wav -t 8 -bs 5
whisper-cli -m ggml-small.en.bin -f speech.wav -t 8 -d 30000        # first-cue delay
whisper-cli -m ggml-tiny.en.bin  -f speech.wav -t 8 -bo 1 -bs 0     # greedy
whisper-cli -m ggml-small.en.bin -f speech.wav -t 8 -osrt -of out   # cue shape

# accuracy ladder on LibriSpeech test-other (bench/asr-wer.py, stdlib only)
python bench/asr-wer.py --exe whisper-cli.exe --clips clips --models-dir models \
    --models tiny.en base.en small.en medium.en large-v3-turbo-q5_0 --threads 8
```
