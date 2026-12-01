# Offline subtitle translation: NLLB-200 int8 through CTranslate2

Measured 2026-11-25 on the same machine as the speech benchmarks (Ryzen 7 7700X,
8C/16T, 31.6 GB, Radeon RX 7900 XTX, Windows 11). Translation runs on the **CPU
only** — CTranslate2 as shipped here has no GPU path enabled, and nothing here
uses one.

## What is running

| piece | size | where |
|---|---:|---|
| `translate-pack-nllb200-int8.zip` (model + SentencePiece + vocabulary) | 589,597,284 B | downloaded into `packages\translate\model` |
| `translate-pack-nllb200-int8.zip` SHA-256 | `06effbdc1fc8108146d19aa65423857964e1b6467bb327e3584740c6712015d9` | pinned in `TranslationService` |
| CTranslate2 4.9.1 + SentencePiece 0.2.3 runtime | 69 MB | shipped in `translate\site` |
| driver | `translate\translate_worker.py` through the bundled `vapoursynth\python.exe` (3.12.10) | shipped |

The model is NLLB-200 distilled 600M, int8, converted to CTranslate2 by a
community release and pinned by size and hash. 202 language tokens are in its
vocabulary — the player's picker lists exactly those 202, and the code list is
the model card's own (`zho_Hans`, `arb_Arab`, …).

## The run

```
uv run python bench/translate/check-translate.py \
    --worker bench/translate/translate_worker.py \
    --model <model dir> --python <python.exe> --threads 7
```

Five film lines per language, one batch per language, model loaded once:

```
load 0.53 s
deu_Latn · 0.42 s for 5 cues (0.083 s per cue)
fra_Latn · 0.39 s (0.078)   spa_Latn · 0.39 s (0.078)   ita_Latn · 0.42 s (0.084)
pol_Latn · 0.38 s (0.076)   jpn_Jpan · 0.31 s (0.062)   zho_Hans · 0.30 s (0.060)
arb_Arab · 0.34 s (0.067)   rus_Cyrl · 0.33 s (0.066)   tur_Latn · 0.39 s (0.078)
kor_Hang · 0.28 s (0.057)   hin_Deva · 0.34 s (0.068)
```

**0.057–0.084 s per cue at 7 threads**, model load 0.53 s. A 40-minute episode
of about 600 cues is roughly 40 s of CPU translation; the player runs it on half
the physical cores, in the same pass that recognizes the speech.

Sample output (English → German/French/Japanese, verbatim from the run):

```
deu: Niemand in der Taverne konnte sich darüber einig sein, ob der Sturm vor dem Morgen ankommen würde.
fra: Personne dans la taverne ne pouvait se mettre d'accord sur le fait que la tempête arriverait avant le matin.
jpn: 酒屋の誰も嵐が朝までに来るかどうか一致できなかった.
```

## Two failures worth recording

1. **Without a source EOS the decoder runs away.** Passing `[src_lang] + tokens`
   with no `</s>` produced `"- - - - - - …"` for every line and took **2.4 s per
   cue** instead of 0.08 s — the model kept generating punctuation until the
   length cap. Appending `</s>` to the source and setting `end_token="</s>"`
   fixed both the text and the speed (a 30× difference in wall time).
2. **The target language is a FLORES-200 code, not a language name.**
   `cmn_Hans` / `ara_Arab` are not in this model; `zho_Hans` / `arb_Arab` are.
   Feeding the wrong token produced `"eng_Latn️️️…"` — the model echoing a token
   it could not use.

Two packaging facts, both measured while wiring it:

- **The bundled Python ignores `PYTHONPATH`.** `vapoursynth\python.exe` ships a
  `python312._pth`, and a `._pth` runtime skips environment paths entirely, so
  `import ctranslate2` failed until the worker was started through
  `-c "sys.path.insert(0, <translate\site>); runpy.run_path(worker)"`.
- **`sentencepiece` needs its `.libs` folder.** The wheel keeps `msvcp140*` and
  `vcomp140*` beside the package; copying only `sentencepiece\` gave
  `DLL load failed while importing _sentencepiece`.

## What this does not cover

- **No BLEU/COMET score.** The check above is a readability check with known
  source lines, not a corpus metric. Nobody should quote a number for quality
  from it; the numbers here are time and size.
- **Cues are translated alone.** Each subtitle line is a separate request, so
  pronouns and names can drift across a scene where a cloud translator reading
  the whole paragraph would keep them consistent. Sending two or three
  neighbouring cues as context is the obvious next lever and is unmeasured.
- **No comparison against a commercial translator.** No side-by-side quality
  claim is made anywhere in the product or the docs.
- **No GPU path.** The runtime shipped is CPU-only; `ctranslate2` can use CUDA,
  which would need a different build and a CUDA-capable card.
- **No live UI pass.** The card, the picker and the download were unit-checked
  (234 checks) and the worker was driven end to end from the shipped runtime, but
  no FlaUI run has turned the card on and watched a film come out translated.

## Licence note

NLLB-200 weights are **CC-BY-NC-4.0**: free for non-commercial use with
attribution. The player is free and sells nothing, so it fits, and the model is
downloaded by the user rather than redistributed inside the zip. `NOTICE.txt`
carries the attribution and a link to the licence.
