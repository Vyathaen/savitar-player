"""Measure the CPU load a whisper.cpp run puts on the machine.

Wall time says how long a transcription takes; this says how much of the CPU it
occupies while it takes it. Reports, for one run:

  core-seconds  total CPU time of the process tree
  avg cores     core-seconds / wall  (how much of the CPU it holds while running)
  peak cores    highest 200 ms sample
  clip spread   core-seconds / audio duration (load averaged over the whole clip,
                which is what a viewer feels when the model runs ahead of playback)

Usage:
  uv run --with psutil python bench/asr-load.py --exe whisper-cli.exe \
      --model models/ggml-base.en.bin --audio speech.wav --threads 8 --beam 5
"""

import argparse
import json
import subprocess
import sys
import time

import psutil


def tree_cpu(proc):
    """(core-seconds, rss bytes) summed over the process and its children."""
    total = 0.0
    rss = 0
    try:
        procs = [proc] + proc.children(recursive=True)
    except psutil.Error:
        procs = [proc]
    for p in procs:
        try:
            t = p.cpu_times()
            total += t.user + t.system
            rss = max(rss, p.memory_info().rss)
        except psutil.Error:
            continue
    return total, rss


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--exe", required=True)
    ap.add_argument("--model", required=True)
    ap.add_argument("--audio", required=True)
    ap.add_argument("--threads", type=int, default=8)
    ap.add_argument("--beam", type=int, default=5)
    ap.add_argument("--duration", type=float, default=None, help="audio seconds")
    ap.add_argument("--label", default="")
    ap.add_argument("--json", action="store_true")
    a = ap.parse_args()

    cmd = [a.exe, "-m", a.model, "-f", a.audio, "-t", str(a.threads),
           "-bs", str(a.beam), "-bo", str(a.beam)]
    t0 = time.perf_counter()
    out = subprocess.DEVNULL
    proc = subprocess.Popen(cmd, stdout=out, stderr=subprocess.DEVNULL)
    ps = psutil.Process(proc.pid)
    samples = []          # (t, core-seconds)
    peak = 0.0
    rss = 0
    last = (t0, 0.0)
    while proc.poll() is None:
        time.sleep(0.2)
        now = time.perf_counter()
        cpu, r = tree_cpu(ps)
        rss = max(rss, r)
        if cpu >= last[1]:
            cores = (cpu - last[1]) / max(now - last[0], 1e-6)
            peak = max(peak, cores)
            samples.append((now - t0, cpu))
            last = (now, cpu)
    wall = time.perf_counter() - t0
    # The last read can land after the process is gone (or lose access to it), so
    # the highest cumulative reading is the real total; taking the last one alone
    # reads 0 core-seconds for a run that has already exited.
    cpu = max((s[1] for s in samples), default=0.0)
    if proc.returncode != 0:
        print(f"whisper-cli failed: exit {proc.returncode}", file=sys.stderr)
        return 2

    logical = psutil.cpu_count(logical=True)
    physical = psutil.cpu_count(logical=False)
    avg = cpu / wall
    spread = cpu / a.duration if a.duration else None

    # Steady-state cores: ignore the first fifth of the run (model load, first
    # encoder pass is not representative of the bulk).
    steady = None
    if len(samples) > 6:
        cut = samples[-1][0] / 5
        idx = next((i for i, s in enumerate(samples) if s[0] >= cut), 0)
        if idx < len(samples) - 2:
            dt = samples[-1][0] - samples[idx][0]
            dc = samples[-1][1] - samples[idx][1]
            steady = dc / dt if dt > 0 else None

    res = {
        "label": a.label or a.model,
        "threads": a.threads,
        "beam": a.beam,
        "wall": round(wall, 2),
        "core_seconds": round(cpu, 2),
        "avg_cores": round(avg, 2),
        "steady_cores": round(steady, 2) if steady else None,
        "peak_cores": round(peak, 2),
        "pct_logical": round(100 * avg / logical, 1),
        "pct_physical": round(100 * avg / physical, 1),
        "clip_spread_cores": round(spread, 3) if spread else None,
        "rss_mb": round(rss / 2**20),
        "logical": logical,
        "physical": physical,
    }
    if a.json:
        print(json.dumps(res))
    else:
        print(f"{res['label']:<26} wall {res['wall']:>6.2f}s  "
              f"cpu {res['core_seconds']:>6.1f}s  "
              f"avg {res['avg_cores']:>4.2f} cores ({res['pct_logical']:>4.1f}% of "
              f"{logical}T / {res['pct_physical']:>5.1f}% of {physical}C)  "
              f"steady {res['steady_cores']}  peak {res['peak_cores']}  "
              f"clip {res['clip_spread_cores']} cores  rss {res['rss_mb']} MB")
    return 0


if __name__ == "__main__":
    sys.exit(main())
