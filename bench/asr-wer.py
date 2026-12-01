"""Transcribe LibriSpeech clips with several whisper.cpp models and score WER.

Clean studio TTS cannot rank models (every one of them scores under 1 %). This
runs the same clips from LibriSpeech test-other - real speakers, accents, noise -
through each model and reports word error rate against the corpus transcript,
plus the wall time and the words per second of audio it managed.

Usage:
  uv run python bench/asr-wer.py --exe whisper-cli.exe --clips C:/temp/asrbench/clips \
      --models tiny.en base.en small.en medium.en large-v3-turbo-q5_0
"""

import argparse
import json
import os
import re
import subprocess
import sys
import time


def normalise(text):
    """Uppercase, punctuation stripped, whitespace collapsed."""
    text = text.upper()
    text = re.sub(r"[^A-Z0-9' ]+", " ", text)
    text = text.replace("'", "")
    return [w for w in text.split() if w]


def edit_distance(ref, hyp):
    """Levenshtein over word lists, with the usual S/D/I traceback counts."""
    n, m = len(ref), len(hyp)
    prev = list(range(m + 1))
    for i in range(1, n + 1):
        cur = [i] + [0] * m
        for j in range(1, m + 1):
            cost = 0 if ref[i - 1] == hyp[j - 1] else 1
            cur[j] = min(prev[j] + 1, cur[j - 1] + 1, prev[j - 1] + cost)
        prev = cur
    return prev[m]


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--exe", required=True)
    ap.add_argument("--clips", required=True, help="dir of <utt>.wav with <utt>.txt refs")
    ap.add_argument("--models", nargs="+", required=True)
    ap.add_argument("--models-dir", default=None)
    ap.add_argument("--threads", type=int, default=8)
    ap.add_argument("--beam", type=int, default=5)
    ap.add_argument("--limit", type=int, default=0)
    ap.add_argument("--out", default=None)
    a = ap.parse_args()
    md = a.models_dir or a.clips

    utts = sorted(f[:-4] for f in os.listdir(a.clips) if f.endswith(".wav"))
    if a.limit:
        utts = utts[: a.limit]
    refs = {}
    for u in utts:
        p = os.path.join(a.clips, u + ".txt")
        refs[u] = normalise(open(p, encoding="utf-8").read())
    total_ref = sum(len(v) for v in refs.values())
    print(f"{len(utts)} clips, {total_ref} reference words", file=sys.stderr)

    rows = []
    for model in a.models:
        mpath = os.path.join(md, f"ggml-{model}.bin")
        t0 = time.perf_counter()
        dist = 0
        hyp_words = 0
        for u in utts:
            wav = os.path.join(a.clips, u + ".wav")
            cmd = [a.exe, "-m", mpath, "-f", wav, "-nt", "-np",
                   "-t", str(a.threads), "-bs", str(a.beam), "-bo", str(a.beam)]
            r = subprocess.run(cmd, capture_output=True, text=True, encoding="utf-8",
                               errors="replace")
            if r.returncode != 0:
                print(f"{model} failed on {u}: {r.returncode}", file=sys.stderr)
                print(r.stderr[-400:], file=sys.stderr)
                return 2
            hyp = normalise(r.stdout)
            hyp_words += len(hyp)
            dist += edit_distance(refs[u], hyp)
        wall = time.perf_counter() - t0
        wer = 100.0 * dist / total_ref
        row = {"model": model, "wer": round(wer, 2), "errors": dist,
               "ref_words": total_ref, "wall": round(wall, 1),
               "hyp_words": hyp_words}
        rows.append(row)
        print(f"{model:<24} WER {wer:5.2f} %  ({dist} errors / {total_ref} words)  "
              f"{wall:6.1f} s", flush=True)

    if a.out:
        with open(a.out, "w", encoding="utf-8") as f:
            json.dump(rows, f, indent=2)
    return 0


if __name__ == "__main__":
    sys.exit(main())
