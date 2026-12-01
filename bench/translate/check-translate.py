"""Score and time the translation worker on real subtitle-sized lines.

    uv run python bench/translate/check-translate.py \
        --worker bench/translate/translate_worker.py \
        --model C:/temp/asrbench/nllb-int8 --python C:/temp/tr/Scripts/python.exe

Reports, per target language, the translations of a handful of film lines and
the seconds spent per cue, which is what decides whether translation can keep up
with the same rules as the recogniser (one core left to the player).
"""

import argparse
import json
import subprocess
import sys
import time

LINES = [
    "Nobody in the tavern could agree on whether the storm would arrive before morning.",
    "The harbor lights came on one by one along the eastern pier.",
    "Down the coast road, the bus was late again, and the driver blamed the bridge repairs.",
    "Are you sure this is the right way?",
    "I never said that.",
]

TARGETS = ["deu_Latn", "fra_Latn", "spa_Latn", "ita_Latn", "pol_Latn", "jpn_Jpan",
           "zho_Hans", "arb_Arab", "rus_Cyrl", "tur_Latn", "kor_Hang", "hin_Deva"]


def main() -> int:
    try:
        sys.stdout.reconfigure(encoding="utf-8")
    except Exception:  # noqa: BLE001 - a console that cannot be reconfigured still prints
        pass

    parser = argparse.ArgumentParser()
    parser.add_argument("--worker", required=True)
    parser.add_argument("--model", required=True)
    parser.add_argument("--python", required=True)
    parser.add_argument("--threads", type=int, default=4)
    parser.add_argument("--src", default="eng_Latn")
    args = parser.parse_args()

    started = time.time()
    process = subprocess.Popen(
        [args.python, args.worker, args.model, str(args.threads)],
        stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.PIPE,
        text=True, encoding="utf-8", bufsize=1,
    )
    ready = process.stdout.readline()
    print(f"load {time.time() - started:0.2f} s · {ready.strip()}")
    if not json.loads(ready).get("ok"):
        print(process.stderr.read()[:2000])
        return 1

    rows = []
    for target in TARGETS:
        begin = time.time()
        process.stdin.write(json.dumps({"src": args.src, "tgt": target, "texts": LINES}) + "\n")
        process.stdin.flush()
        reply = json.loads(process.stdout.readline())
        elapsed = time.time() - begin
        if not reply.get("ok"):
            print(f"{target}: FAILED {reply.get('error')}")
            continue
        rows.append((target, elapsed, reply["texts"]))
        print(f"\n{target} · {elapsed:0.2f} s for {len(LINES)} cues "
              f"({elapsed / len(LINES):0.3f} s per cue)")
        for source, translated in zip(LINES, reply["texts"]):
            print(f"   {translated}")

    process.stdin.close()
    process.wait(timeout=30)

    if rows:
        total = sum(row[1] for row in rows)
        cues = sum(len(LINES) for row in rows)
        print(f"\n{len(rows)} languages · {total:0.1f} s · {total / cues:0.3f} s per cue")
    return 0


if __name__ == "__main__":
    sys.exit(main())
