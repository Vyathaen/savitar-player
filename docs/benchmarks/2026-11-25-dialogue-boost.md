# Dialogue Boost: what the downmix actually does

**Measured:** 2026-11-25, shipped in 0.50.52.

## Question

mpv's own 5.1 → stereo downmix puts the centre channel at 0.707 (a −3 dB
weighting), which is where film dialogue almost always lives. "Dialogue
Boost" ends the audio chain in an ffmpeg `pan` that puts FC at 1.0 — but a
claim about dB has to be measured, not read off the coefficients.

## Method

Sources are synthesised with the bundled ffmpeg (`SavitPlayer/dist/ffmpeg`):
a 5 s 1 kHz sine (`sine=frequency=1000:duration=5:sample_rate=48000`) panned
into one channel of a 5.1 layout with everything else silent, so what comes out
of a stereo downmix is that one speaker and nothing else.

Each source is played through the **bundled mpv** with `--no-config --no-video
--ao=pcm --ao-pcm-file=<out>.wav --audio-channels=stereo`; that writes mpv's own
stereo output, so the matrix measured is the one that plays. The result is then
read with `astats=measure_overall=RMS_level:measure_perchannel=none`.

Two runs per source: default (no `--af`) and with
`--af=lavfi=[pan=stereo|c0=c0+0.707*c4+1*c2|c1=c1+0.707*c5+1*c2]`, which is the
filter `AudioDsp.DialogueBoostFilter(6)` returns.

## Results

| source (5.1, one speaker driven) | mpv default downmix | with Dialogue Boost | difference |
|---|---|---|---|
| FC only, 1 kHz | −24.08 dB | −21.07 dB | **+3.01 dB** |
| BL only, 700 Hz | −27.09 dB | −27.10 dB | −0.01 dB |
| LFE only, 60 Hz | silent | silent | none |
| raw FC in the 5.1 source | −21.07 dB | — | — |

## Reading

- **Centre is 3.0 dB louder**, which is exactly 0.707 → 1.0 (20·log10(1/0.707) = 3.01).
  Against the raw centre channel the boost is a pass-through: no gain is applied
  that could clip a mix already at full scale.
- **Surrounds are untouched**: 0.707 → 0.707, measured as 0.01 dB of difference,
  inside the noise of the resample to s16.
- **LFE is dropped by both**, so nothing is lost that mpv was keeping.
- Front left/right pass at 1.0 in the pan, as they do in mpv's matrix; they were
  not re-measured because the coefficient is the whole path.
- 7.1 uses the same matrix plus SL/SR at 0.707 (`DialogueBoostFilter(8)`); not
  measured here, and no claim beyond "same coefficients" is made for it.
