# Why automatic subtitles drift out of sync, and what does not fix it

**Measured:** 2026-12-01, on the user's desktop, `whisper-cli` from the
subtitles pack (`ggml-base.en.bin`, the player's own flags `-bs 5 -bo 5 -np`)
against `D:\Downloads\Avatar Fire and Ash 2025 2160p WEB-DL DDP5.1 Atmos
SDR H265-AOC.mkv`.
**Round:** measurement only, no version, no code change. Findings ride into the
next shipped release entry.
**Question** (from the user, after the annotation filter shipped): the subtitles
look out of sync. How far out are they, and is the transcript or the display
path to blame?

## Method

The film's own English track is the reference: `ffmpeg -map 0:s:0` extracts
2,489 cues. The transcript under test is the recogniser's, one cue per line of
the player's rules. `bench/subtitle-sync.py` matches each cue to the reference
cue that shares the most words within ±25 s (Jaccard ≥ 0.34, cues with fewer
than two words skipped) and reports the distribution of start errors.

```
uv run python bench/subtitle-sync.py --cues out.srt --reference ref-en.srt
```

A second mode takes `ffmpeg`'s `silencedetect` output and answers the question a
fix depends on: **do the cues that start early begin in silence?**

## The whole film: no drift, but a long tail

| Measure | Value |
|---|---|
| cues written | 3,239 |
| annotation-only cues (before the 0.60.85 filter) | 800 (25 %) |
| cues matched to the reference | 1,386 |
| median \|Δstart\| | **0.49 s** |
| mean signed Δ | **−0.09 s** (so no global drift) |
| p90 / p99 / max | 2.68 / 18.50 / **22.68 s** |
| cues over 1 s / over 3 s | 373 (27 %) / 121 (9 %) |

So the transcript is broadly in sync and the error is a tail, not an offset: a
cue every so often appears seconds before its line, and the worst are twenty
seconds early. Spot checks on the steady state agree - 606.70 vs 606.77,
611.06 vs 611.28, 615.46 vs 615.42, 619.86 vs 619.85 - while one segment's first
cue read 594.78 where the line is at 601.90.

The cause is the recogniser's segment boundary, which can start in the silence
or the music before its speech. `AsrCueRules.Split` then gives the first chunk
the whole segment window, so the error lands on the first cue of that segment.

## Candidate fixes, measured

A ten-minute slice (570-1,170 s of the film, 147 cues, 99 matched) is the
scoring set for each.

| Variant | cues | matched | median | p90 | max | over 1 s | over 3 s | mean signed |
|---|---|---|---|---|---|---|---|---|
| baseline | 147 | 99 | 0.70 | 3.42 | 8.62 | 39 | 12 | −0.77 |
| `--vad` (silero v5.1.2) | 107 | 71 | 0.59 | 2.70 | **19.25** | 24 | 7 | +0.80 |

**1. Push a loose cue to the tail of its window.** A cue whose window is more
than twice what its text needs is the suspect set (222 cues). Placed where it
is, the median error against the reference is **0.60 s** (p90 2.95, 76 over
1 s); pushed to the end of its window it is **1.33 s** (p90 3.68, 132 over 1 s).
The head is the better guess, so this is not the fix.

**2. Find the speech onset in the audio.** If an early segment began in silence,
an RMS onset would move its start to the speech. Measured with
`silencedetect=noise=-35dB:d=0.4`: of **27** segments that start more than a
second early, only **8 (30 %)** have their head covered by detected silence; the
other 19 begin on music, ambience or another speaker. An energy gate would move
those starts to the wrong place, and it cannot tell speech from score at all.

**3. Voice activity detection.** `--vad -vm ggml-silero-v5.1.2.bin` (885 KB) is
the one thing that could tell speech from music, and it does move the
distribution: median 0.59 s, p90 2.70 s, early segments 27 → 10. But it costs
40 cues (107 against 147) and it has a worse tail - one cue 19.25 s out - because
whisper.cpp butts VAD chunks together: segments come out contiguous
(`0.960→5.100`, `5.100→7.010`, `7.010→10.870`), and a line spoken in a second
and a half gets a nine-second window (`15.020→24.060`). It also needs an 885 KB
model in the pack, which is a release-asset change.

**4. Per-word timestamps: this one works, and it costs one flag.** Building the
cues from word times instead of splitting the segment proportionally needs word
times, and the engine already in the pack can produce them - but only with
**flash attention off** (`-nfa`). This build defaults `flash_attn = true`, and
flash attention never materialises the cross-attention weights DTW reads, so
with it on `t_dtw` is -1 on every token and nothing says so.

**Beam search is not the obstacle.** The first run of this measurement concluded
that DTW needs greedy decoding, because `-bs 5 -dtw` returned -1 on every token
and malformed offsets (`41.00 -> 39.20`, a negative duration). Both symptoms
were flash attention, not the beams: with `-nfa`, `-bs 5 -dtw base.en` returns
**1,074 real DTW times of 1,236 tokens**, and `-bs 3` returns 1,321 of 1,514.
Greedy is not needed at all.

`t_dtw` is absolute in centiseconds (1520 is 15.2 s), and the trailing `[_TT_n]`
timestamp tokens carry -1 (162 of 1,236 here), so a converter skips them.

### The words: flash attention costs 1.5 points, greedy costs 8

Word error rate against the film's own track, same ten minutes (837 reference
words), same normalisation and edit distance as `bench/asr-wer.py`:

| Run | WER | errors | hypothesis words |
|---|---|---|---|
| `-bs 5` (today's flags, flash attention on) | 24.85 % | 208 | 761 |
| `-bs 5 -nfa` | **23.30 %** | 195 | 771 |
| `-bs 5 -nfa -dtw base.en` | **23.30 %** | 195 | 771 |
| `-bs 1 -nfa -dtw base.en` (greedy) | 31.18 % | 261 | 713 |

Turning flash attention off is not a quality trade at all - it is 1.5 points
**better** on this film - and the alignment changes the words not at all. Greedy,
which the first round adopted to make DTW work, costs **7.9 points** and is off
the table. The absolute numbers are inflated by the reference (a film's subtitles
paraphrase, merge lines and drop filler), so only the differences mean anything.

### The timing: the early tail shrinks, the words stay

Cues built from the DTW word times and chunked to two lines of 42 characters,
breaking at sentence ends, as the player's own rules do:

| Run, 600 s slice | cues | median | p90 | over 1 s | over 3 s | early (>1 s) | WER |
|---|---|---|---|---|---|---|---|
| today: `-bs 5`, segment windows | 147 | 0.70 | 3.42 | 39 | 12 | 27 | 24.85 % |
| **`-bs 5 -nfa -dtw`, word times, chunked** | 178 | **0.51** | **2.14** | 25 | **7** | **7** | **23.30 %** |
| `-bs 1 -nfa -dtw`, word times, chunked | 168 | 0.54 | 1.87 | 23 | 3 | - | 31.18 % |

Early cues fall **27 -> 7** (74 % of the early tail gone), p90 3.42 -> 2.14 s,
and the words get 1.5 points better rather than worse. The greedy row buys a
little more timing for eight points of words, which is not a trade worth making.

**Wall clock**, same ten minutes: `-bs 5 -bo 5` 6.48 s, `-nfa` 6.59 s,
`-nfa -dtw` 7.76 s, `-bs 1 -nfa -dtw` 5.22 s. So the alignment costs about
**1.2 s per ten minutes** (+18 %), roughly 25 s on the 3 h 17 film. Single runs
of one configuration vary by 1.4 s on this machine (the app's flags read 5.20 s
earlier the same day), so read the deltas as order-of-magnitude.

### What is left in the tail

Seven cues still start more than a second early. The worst real one is a 12.84 s
segment holding a one-line utterance (`And you have me.`, its line at 745.88 s,
cue at 734.76 s): DTW put the first word at the head of the window, and a short
text over a long window cannot be split by reading length. The obvious answer is
a duration cap - place a cue no earlier than `end - reading time` - and it was
built and measured: it makes sync worse at every setting (below). The cue itself
is written at 745.72 s by the shipped path, 0.16 s early rather than eleven.

## What that leaves

**No new aligner is needed.** Word-level timing comes out of the engine already
in the pack, so the licence question an outside aligner raises (Apache-2.0 and
BSD-2 are fine; every multilingual checkpoint in that stack is CC-BY-NC-4.0 and
is not) does not have to be answered at all.

The work is a code change: pass `-nfa -dtw base.en -ojf`, read `t_dtw` out of the
JSON instead of the printed SRT, and time each cue from its own first and last
word. It keeps today's beam search and today's words, improves the timing, and
improves the words by dropping flash attention.

## Shipped, and measured on the whole film

The change is in the tree: any model with an alignment preset runs
`-bs 5 -bo 5 -nfa -dtw <preset> -ojf -of <temp>`, and the cues are built from
`t_dtw` - each one starting at the **previous** token's time, because a token's
`t_dtw` is its end. The engine only writes its word times when the pass ends, so
the track is no longer assembled from the stream: `-ojf` leaves about ten
segment lines on stdout, and the cues land in one piece when the pass finishes
(about 3 min of extraction and 3 min of recognition on this 3 h 17 film).

Whole film, same scorer, same reference track:

| Measure | Before (segment windows) | After (word times) |
|---|---|---|
| cues written | 3,239 | 2,643 |
| cues matched | 1,386 | 1,311 |
| median \|Δstart\| | 0.49 s | **0.43 s** |
| p90 / p99 | 2.68 / 18.50 s | **1.79** / 12.85 s |
| cues over 1 s / over 3 s | 373 / 121 | **276 / 71** |
| mean signed Δ | −0.09 s | +0.31 s |

The tail is what moved: over-3 s **121 → 71** (−41 %), over-1 s 373 → 276
(−26 %), p90 2.68 → 1.79 s. The mean shifts from slightly early to slightly
late by a third of a second, which is the reference track's lead-in rather than
drift.

The p99 and the 27.06 s max are matcher artifacts again, checked by hand: short
cues matched to a distant line on a Jaccard of 0.4-0.5 ("Here you go." against
"You", 21.5 s apart; "One of them!" 26.6 s out). The worst real residue is the
one described above.

Confirmed in the player, not just in the file: `sub-text` read over the mpv pipe
returned `- Come on, bro.` at 49.72 s with `sid` 2, so the generated track is
selected and rendering.

The honest statement is now: **median 0.43 s, no drift, and 2.7 % of cues more
than three seconds out.**

### The duration cap, built and rejected

The cap is one line in the cue builder - a cue starts no earlier than its end
minus the time its text takes to read, at 17 characters a second - and it was
measured on the transcripts this round already wrote, moving starts only, so
the words, the cue count and the matcher are identical across the rows:

| Cap, whole film (2,643 cues) | starts moved | median | p90 | over 1 s | over 3 s |
|---|---|---|---|---|---|
| **none** | 0 | **0.43 s** | **1.79 s** | **276** | **71** |
| reading time, always | 1,693 | 0.86 s | 2.80 s | 568 | 118 |
| reading time, only past 2x | 372 | 0.50 s | 2.61 s | 412 | 112 |
| reading time, only past 3x | 111 | 0.44 s | 2.24 s | 309 | 100 |
| reading time, only past 4x | 72 | 0.43 s | 2.04 s | 293 | 90 |
| reading time, only past 6x | 39 | 0.43 s | 1.92 s | 287 | 83 |
| 7 s duration | 52 | 0.43 s | 1.91 s | 286 | 80 |
| 6 s duration | 79 | 0.44 s | 1.92 s | 293 | 77 |
| 5 s duration | 118 | 0.44 s | 1.95 s | 300 | 81 |

The ten-minute slice agrees: 181 cues, median 0.52 s and 29 over a second with
no cap, **0.85 s and 43** with the cap always on, and every threshold between
back at 0.52-0.54 s with 28-30 - no better than doing nothing.

Why it cannot win: a word-timed cue already starts on its own first word, and
the reference track starts a few tenths of a second before the speech. Holding
the cue back to its reading time pushes it into the reference's lead-in, so the
mean signed error doubles (+0.54 -> +1.06 s on the slice, +0.31 -> +1.07 on the
film) and every moved start that was right becomes late. The cap only pays where
the first word is genuinely misplaced, and the shipped path no longer does that:
the case that motivated it now reads 745.72 s against a line at 745.88 s.

So the residue is accepted, not capped.

### The word-keyed cap, measured and rejected

The cap keyed on the words instead of the cue's duration: when the first word of
a cue sits more than N seconds before the second word of that same cue, the cue
starts on the second word. It needs the word times, so the film's audio was
recognised once more with the shipped flags and the JSON kept, and the cue
builder was mirrored in Python (`SplitAligned`, `Chunk`, `Lines`, `Speech`, the
proportional fallback and the overlap trim). The mirror is exact - 2,643 cues
against the app's own track, identical start and end on all 2,643 - so only the
rule differs between rows:

| Film (2,643 cues) | starts moved | median | p90 | over 1 s | over 3 s |
|---|---|---|---|---|---|
| **none** | 0 | 0.41 s | 1.49 s | 258 | 55 |
| first word > 0.8 s before the next | 48 | 0.42 s | 1.49 s | 255 | 55 |
| > 1.0 s | 34 | 0.41 s | 1.49 s | 255 | 55 |
| > 1.5 s | 18 | 0.41 s | 1.49 s | 258 | 55 |
| > 2.0 s | 15 | 0.41 s | 1.49 s | 258 | 55 |
| > 3.0 s | 11 | 0.41 s | 1.49 s | 258 | 55 |

The slice is flat at every threshold (157 cues of this transcript between 570
and 1,170 s): median 0.43 s, p90 1.72 s, 21 over a second, 3 over three,
unchanged by the rule. Three cues leave the over-1 s bucket at the tightest
settings and nothing else moves, which is inside the matcher's own noise, so
the rule is not shipped either.

**The base row is better than the shipped track's 0.43 / 1.79 / 71, with the
same times.** The difference is the words: the shipped file had been through the
translation pass, which was running en-to-en and rewrote 1,506 of the 2,643
lines (`- Okay.` became `- I'm going to go.`, `Let me have to go back.`), and
the rewritten words match the reference less well. The untouched transcript is
the better track, and skipping a translation whose source already is the target
is the lever here, not a cap.

## Traps

1. **`-dtw` on its own does nothing, and exits 0.** It sets the alignment-head
   preset but leaves `t_dtw` at -1 while flash attention is on, which is the
   build's default. The SRT it writes looks completely normal, so an SRT-only
   check says "DTW is fine" - and `offsets` is not the field to read either; it
   is `t_dtw` or nothing.
2. **The first reading of that was wrong, and the mistake is easy to repeat.**
   The run that returned -1 also used `-bs 5`, so beam search looked guilty and
   greedy was adopted as a requirement; it was flash attention all along. Vary
   one flag at a time.
3. **A short cue can match the wrong reference line.** The matcher accepts a
   Jaccard of 0.34, so a three-word cue shares enough with a line twenty seconds
   away to score as a 23 s error ("You used to be there." against "There you go.
   You're okay."). The worst real error is the one to quote, and p99/max need
   reading before they are reported.
4. **`-ml`/`-sow` look like they fix timing and do not.** They re-split a
   segment at word boundaries and distribute the parent's window across the
   pieces proportionally.
5. **`--suppress-nst` trades a bracket for a hallucination.** It removed
   `[INDISTINCT CHATTERING]` and produced "Every single man can be allowed." on
   a line nobody spoke.
6. **A VAD comparison is not a cue count comparison.** VAD merges and drops
   lines, so its better median comes with 40 fewer cues on the same ten minutes;
   score cue count and timing together.
7. **The reference is the film's own track, so a disagreement is not always the
   transcript's fault.** Matching is by word overlap, and a paraphrased line
   ("I don't know how to do it" against "I don't know how I did it") scores low
   and is skipped rather than counted.
8. **`-ojf` costs the live stream.** With it, the engine prints about ten
   segment lines instead of 147 on the same ten minutes, so cues cannot be shown
   while the pass runs - the track arrives when the JSON is complete. That is a
   behaviour change, not a bug in the reader.
9. **`-ml`/`-sow` with `-dtw` is not the way round the above.** On the slice it
   printed 15 lines for 147 segments, repeating the same three windows
   (`00:00:12.130 --> 00:00:18.320` three times), so its output is unusable.
10. **A duration cap is not free once the timing is word-level.** It reads as a
    safety rule and it makes every metric worse, because the cue it holds back
    was already in the right place - measure it against the track, not against
    how long a cue looks.
