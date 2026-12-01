"""The player's translation worker: NLLB-200 through CTranslate2.

One process, one model load, then one JSON object per line on stdin and one per
line on stdout. The player starts it when a transcript needs translating and
stops it when the subtitles card is turned off, so the weights are resident only
while they are being used.

    {"src": "eng_Latn", "tgt": "deu_Latn", "texts": ["one", "two"]}
 -> {"ok": true, "texts": ["eins", "zwei"]}

Every reply carries the same "id" the request carried, if it had one, so the
caller can pair them; an error is reported as {"ok": false, "error": "..."} and
never takes the process down.

Usage: translate_worker.py <model_dir> [threads]
"""

import json
import os
import sys


def load(model_dir, threads):
    import ctranslate2
    import sentencepiece

    translator = ctranslate2.Translator(
        model_dir,
        device="cpu",
        compute_type="int8",
        inter_threads=1,
        intra_threads=max(1, threads),
    )
    sp = sentencepiece.SentencePieceProcessor(
        model_file=os.path.join(model_dir, "sentencepiece.bpe.model")
    )
    return translator, sp


def translate(translator, sp, src, tgt, texts):
    pieces = []
    for text in texts:
        tokens = sp.encode(text, out_type=str)
        # NLLB is told the source language by a leading token, exactly as the
        # model was trained, and the source ends with its EOS. Without that EOS
        # the decoder runs away into repeated punctuation instead of translating
        # (measured: "- - - -" for every line, 2.4 s per cue instead of 0.06 s).
        pieces.append([src] + tokens + ["</s>"])

    results = translator.translate_batch(
        pieces,
        target_prefix=[[tgt]] * len(pieces),
        end_token="</s>",
        beam_size=1,
        max_batch_size=16,
        max_decoding_length=256,
        replace_unknowns=True,
    )

    out = []
    for result in results:
        hypothesis = result.hypotheses[0] if result.hypotheses else []
        if hypothesis and hypothesis[0] == tgt:
            hypothesis = hypothesis[1:]
        out.append(sp.decode(hypothesis).strip())
    return out


def main():
    if len(sys.argv) < 2:
        print(json.dumps({"ok": False, "error": "model directory is required"}), flush=True)
        return 2

    model_dir = sys.argv[1]
    threads = int(sys.argv[2]) if len(sys.argv) > 2 else 4

    try:
        translator, sp = load(model_dir, threads)
    except Exception as error:  # noqa: BLE001 - reported to the player, not raised
        print(json.dumps({"ok": False, "error": f"{type(error).__name__}: {error}"}), flush=True)
        return 1

    print(json.dumps({"ok": True, "ready": True}), flush=True)

    for line in sys.stdin:
        line = line.strip()
        if not line:
            continue
        request_id = None
        try:
            request = json.loads(line)
            request_id = request.get("id")
            texts = [str(text) for text in request.get("texts", [])]
            if not texts:
                reply = {"ok": True, "texts": []}
            else:
                reply = {
                    "ok": True,
                    "texts": translate(
                        translator,
                        sp,
                        request.get("src") or "eng_Latn",
                        request.get("tgt") or "eng_Latn",
                        texts,
                    ),
                }
        except Exception as error:  # noqa: BLE001
            reply = {"ok": False, "error": f"{type(error).__name__}: {error}"}

        if request_id is not None:
            reply["id"] = request_id
        print(json.dumps(reply, ensure_ascii=False), flush=True)

    return 0


if __name__ == "__main__":
    sys.exit(main())
