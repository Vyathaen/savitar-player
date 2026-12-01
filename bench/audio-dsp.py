"""Measures the two audio processors the player builds itself.

The graph strings below are the ones Services/AudioDsp.cs emits, so a change in
the DSP code is meant to be mirrored here and re-measured rather than argued
about. Uses the bundled ffmpeg (SavitarPlayer/dist/ffmpeg/ffmpeg.exe).

    python bench/audio-dsp.py

Two measurements:

1. Night Mode static transfer. 1 kHz tones at -6, -20 and -34 dBFS peak are run
   through the compressor and read back with astats' overall RMS. Night Mode is
   peak-only: the loud tone has to come down, the dialogue-level tone must stay
   where it is, and the quiet tone must not move at all. The 0.48.4 curve is
   measured alongside because it did the opposite - it added +17.1 dB of make-up
   gain, which lifted everything instead of holding dialogue.
2. The per-speaker EQ. Fixtures with the same tone on every channel are run
   through a single-speaker curve and read back per channel, which shows the
   other channels untouched.
"""

import os
import re
import subprocess
import sys
import tempfile

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
FFMPEG = os.path.join(ROOT, "SavitarPlayer", "dist", "ffmpeg", "ffmpeg.exe")

# 0.48.4's curve: threshold -30 dB, 3.5:1 and +17.1 dB of make-up gain.
LOUDER_048_4 = (
    "acompressor=threshold=-30dB:ratio=3.5:attack=20:release=300:knee=6:makeup=7.16"
    ",alimiter=limit=0.891:level=false:latency=true"
)
# Current curve: peak-only, no make-up gain.
NEW_NIGHT = "acompressor=threshold=-20dB:ratio=6:attack=10:release=300:knee=4"
# One 1 kHz band of +6 dB, addressed to a single channel index.
ONE_SPEAKER = "anequalizer='c{channel} f=1000 w=709 g=6'"

RMS = re.compile(r"RMS level dB:\s*(-?\d+(?:\.\d+)?)")


def run(args):
    return subprocess.run(args, capture_output=True, text=True).stderr


def tone(path, peak_db, seconds=4, layout=None, frequency=1000):
    graph = f"volume={peak_db}dB"
    if layout:
        graph += "," + layout
    subprocess.run(
        [FFMPEG, "-y", "-hide_banner", "-v", "error",
         "-f", "lavfi", "-i", f"aevalsrc=sin(2*PI*{frequency}*t):s=48000:d={seconds}",
         "-af", graph, "-c:a", "pcm_s16le", path],
        check=True, capture_output=True)


def rms(path, graph):
    out = run([FFMPEG, "-hide_banner", "-v", "info", "-i", path,
               "-af", f"{graph},astats=measure_perchannel=none:measure_overall=RMS_level",
               "-f", "null", "-"])
    values = RMS.findall(out)
    return float(values[-1]) if values else float("nan")


def per_channel(path, graph):
    out = run([FFMPEG, "-hide_banner", "-v", "info", "-i", path,
               "-af", f"{graph},astats=measure_perchannel=RMS_level:measure_overall=0",
               "-f", "null", "-"])
    return [float(v) for v in RMS.findall(out)]


def speaker_table(path, labels, curve):
    before = per_channel(path, "anull")[:len(labels)]
    after = per_channel(path, curve)[:len(labels)]
    for label, start, end in zip(labels, before, after):
        print(f"  {label:7s} | {start:6.2f} | {end:6.2f} | {end - start:+5.2f}")


def main():
    if not os.path.exists(FFMPEG):
        sys.exit("bundled ffmpeg not found: " + FFMPEG)

    with tempfile.TemporaryDirectory() as tmp:
        peaks = [-6, -20, -34]
        files = {}
        for peak in peaks:
            files[peak] = os.path.join(tmp, f"t{peak}.wav")
            tone(files[peak], peak)

        print("Night Mode static transfer (1 kHz tone, overall RMS dBFS)")
        print("  peak in | bypass | 0.48.4 make-up | new peak-only")
        for peak in peaks:
            bypass = rms(files[peak], "anull")
            louder = rms(files[peak], LOUDER_048_4)
            new = rms(files[peak], NEW_NIGHT)
            print(f"  {peak:7d} | {bypass:6.2f} | {louder:15.2f} | {new:13.2f}")

        print("  deltas against bypass (negative = quieter):")
        for peak in peaks:
            bypass = rms(files[peak], "anull")
            print(f"  {peak:7d} | {0.0:+6.2f} | {rms(files[peak], LOUDER_048_4) - bypass:15.2f} "
                  f"| {rms(files[peak], NEW_NIGHT) - bypass:13.2f}")

        print()
        print("Per-speaker EQ, one speaker only (RMS dBFS)")
        print("  stereo, left channel +6 dB at 1 kHz")
        stereo = os.path.join(tmp, "stereo.wav")
        tone(stereo, -6, layout="pan=stereo|FL=c0|FR=c0")
        print("  channel | before |  after | delta")
        speaker_table(stereo, ["L", "R"], ONE_SPEAKER.format(channel=0))

        print("  5.1, centre channel +6 dB at 1 kHz")
        surround = os.path.join(tmp, "s51.wav")
        tone(surround, -6, layout="pan=5.1|FL=c0|FR=c0|FC=c0|LFE=c0|BL=c0|BR=c0")
        print("  channel | before |  after | delta")
        speaker_table(surround, ["FL", "FR", "FC", "LFE", "BL", "BR"],
                      ONE_SPEAKER.format(channel=2))


if __name__ == "__main__":
    main()
