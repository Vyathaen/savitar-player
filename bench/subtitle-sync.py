"""How far are automatic subtitles from the film's own track, and why?

The recogniser writes cues with its own segment boundaries, and a segment can
start seconds before the words it holds. This matches a transcript against a
reference SRT by word overlap and reports the distribution of start errors, so a
change to the cue rules or to the recogniser's flags can be scored instead of
eyeballed.

    uv run python bench/subtitle-sync.py --cues out.srt --reference film-en.srt

With --silence (ffmpeg's `silencedetect` output) it also answers the question a
fix depends on: do the segments that start early begin in silence? If they do, an
onset check on the audio can move the start to the speech; if they begin on
music, no energy test can tell speech from score.

    ffmpeg -i slice.wav -af silencedetect=noise=-35dB:d=0.4 -f null - 2> sil.txt
    uv run python bench/subtitle-sync.py --cues out.srt --reference ref.srt \\
        --silence sil.txt --offset 570

--offset is where the slice starts in the film, so both files are compared in the
film's own clock.
"""

from __future__ import annotations

import argparse
import re
import statistics

ANNOTATION = re.compile(r"^(?:\([^)]*\)|\[[^\]]*\]|♪[^♪]*♪)$")
WORDS = re.compile(r"[a-z']+")


def seconds(stamp: str) -> float:
    stamp = stamp.replace(".", ",")
    hours, minutes, rest = stamp.split(":")
    secs, millis = rest.split(",")
    return int(hours) * 3600 + int(minutes) * 60 + int(secs) + int(millis) / 1000


def parse(path: str, offset: float = 0.0) -> list[tuple[float, float, str]]:
    raw = open(path, encoding="utf-8-sig").read()
    cues = []
    for block in [b for b in re.split(r"\n\s*\n", raw.strip()) if b.strip()]:
        lines = block.split("\n")
        match = re.match(r"(\S+)\s*-->\s*(\S+)", lines[1]) if len(lines) > 2 else None
        if match:
            cues.append((seconds(match.group(1)) + offset,
                         seconds(match.group(2)) + offset,
                         " ".join(lines[2:])))
    return cues


def words(text: str) -> set[str]:
    return {w for w in WORDS.findall(text.lower()) if len(w) > 2}


def match(auto, reference) -> list[tuple[tuple, tuple, float]]:
    """Pairs each cue with the reference cue sharing the most words near it."""
    by_second: dict[int, list[tuple[float, float, str]]] = {}
    for cue in reference:
        for second in range(int(cue[0]) - 25, int(cue[1]) + 26):
            by_second.setdefault(second, []).append(cue)

    pairs = []
    for start, end, text in auto:
        mine = words(text)
        if len(mine) < 2:
            continue
        best, best_score = None, 0.0
        for cue in {id(c): c for c in by_second.get(int(start), [])}.values():
            theirs = words(cue[2])
            if not theirs:
                continue
            score = len(mine & theirs) / len(mine | theirs)
            if score > best_score:
                best, best_score = cue, score
        if best is not None and best_score >= 0.34:
            pairs.append(((start, end, text), best, best_score))
    return pairs


def silences(path: str, offset: float) -> list[list[float | None]]:
    found: list[list[float | None]] = []
    for line in open(path, encoding="utf-8", errors="replace"):
        start = re.search(r"silence_start: ([\d.]+)", line)
        end = re.search(r"silence_end: ([\d.]+)", line)
        if start:
            found.append([float(start.group(1)) + offset, None])
        if end and found:
            found[-1][1] = float(end.group(1)) + offset
    return found


def covered(a: float, b: float, spans: list[list[float | None]]) -> float:
    if b - a <= 0.0:
        return 0.0
    total = 0.0
    for start, end in spans:
        end = end if end is not None else a + 3600.0
        total += max(0.0, min(end, b) - max(start, a))
    return total / (b - a)


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--cues", required=True, help="the transcript to score")
    parser.add_argument("--reference", required=True, help="the film's own track")
    parser.add_argument("--offset", type=float, default=0.0,
                        help="where a slice starts in the film")
    parser.add_argument("--silence", help="ffmpeg silencedetect output for the same audio")
    args = parser.parse_args()

    auto = parse(args.cues, args.offset)
    reference = parse(args.reference)
    annotations = sum(1 for cue in auto if ANNOTATION.match(cue[2].strip()))
    pairs = match(auto, reference)

    deltas = [start - ref[0] for (start, _, _), ref, _ in pairs]
    absolute = sorted(abs(d) for d in deltas)
    print(f"cues {len(auto)} · annotation-only {annotations} "
          f"({annotations / max(1, len(auto)):.0%}) · matched {len(pairs)}")
    if absolute:
        print(f"|delta| median {statistics.median(absolute):.2f}s  "
              f"p90 {absolute[int(len(absolute) * 0.9)]:.2f}s  "
              f"p99 {absolute[int(len(absolute) * 0.99)]:.2f}s  "
              f"max {absolute[-1]:.2f}s")
        print(f"over 1s {sum(1 for d in absolute if d > 1)}  "
              f"over 3s {sum(1 for d in absolute if d > 3)}  "
              f"mean signed {statistics.fmean(deltas):+.2f}s (positive = late)")

    if args.silence:
        spans = silences(args.silence, args.offset)
        early = [p for p in pairs if p[1][0] - p[0][0] > 1.0]
        on_time = [p for p in pairs if abs(p[1][0] - p[0][0]) <= 0.35]
        heads = sum(1 for (start, _, _), ref, _ in early if covered(start, ref[0], spans) >= 0.8)
        print(f"early (>1s) {len(early)}, head covered by silence {heads} "
              f"({heads / max(1, len(early)):.0%})")
        print(f"on time {len(on_time)}, preceding 1.5s silent "
              f"{sum(1 for (start, _, _), _, _ in on_time if covered(start - 1.5, start, spans) >= 0.8)}")


main()
