"""Builds a 7.1 test set and measures the equalizer through the real graph.

A real 7.1 system is eight discrete channels. This PC has a stereo output, so
the closest thing is a file that *is* 7.1: eight channels, each speaker on its
own tone, so any change to a single speaker can be read back per channel
instead of argued about. Three files come out of here:

  savitar-7.1-speakers.flac   8 discrete tones, one per speaker, 24 s
  savitar-7.1-walkaround.flac same, but one speaker at a time in a circle
  ...-walkaround-binaural.flac  the walkaround rendered through the player's own
                              SOFA HRIR (MIT KEMAR), i.e. 7.1 on headphones -
                              this is the "virtual surround system" for this PC

Channel order is ffmpeg's, which is the order the EQ addresses: FL FR FC LFE
BL BR SL SR (index 0-7). Frequencies are far apart so astats' band levels can
say which speaker a sound came from.

    python bench/surround71.py

It also measures what the EQ does to those channels, with the graph strings
Services/AudioDsp.cs emits: a whole-mix curve reaching all eight, a speaker
curve reaching only its own channel, and the override - all speakers wins, so
the speaker curve is not stacked on top of it (2026-12-01).
"""

import os
import re
import subprocess

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
FFMPEG = os.path.join(ROOT, "SavitarPlayer", "dist", "ffmpeg", "ffmpeg.exe")
MPV_DIR = os.path.join(ROOT, "SavitarPlayer", "dev", "mpv")
MPV = os.path.join(MPV_DIR, "mpv.exe")
SOFA_DIR = os.path.join(ROOT, "SavitarPlayer", "dev", "Assets", "HRTF")
OUT = os.path.join(ROOT, "bench", "surround")

# ffmpeg's 7.1 order, with a tone per speaker that no other speaker shares.
SPEAKERS = [("FL", 0, 300), ("FR", 1, 400), ("FC", 2, 500), ("LFE", 3, 40),
            ("BL", 4, 600), ("BR", 5, 700), ("SL", 6, 800), ("SR", 7, 900)]

RMS = re.compile(r"RMS level dB:\s*(-?\d+(?:\.\d+)?)")

ALL_6 = "equalizer=f=1000:t=q:w=1.41:g=6"
ONE_SPEAKER_6 = "anequalizer='c3 f=1000 w=709 g=6'"


def sh(args, cwd=None):
    # mpv logs a byte that cp1252 cannot decode, so read as UTF-8 and shrug.
    return subprocess.run(args, capture_output=True, text=True, cwd=cwd,
                          encoding="utf-8", errors="replace").stderr


def build(path, seconds, gate):
    """Eight channels of aevalsrc: continuous, or one speaker at a time."""
    exprs = []
    for _, index, frequency in SPEAKERS:
        tone = f"0.25*sin(2*PI*{frequency}*t)"
        if gate:
            exprs.append(f"if(between(mod(t,8),{index},{index + 1}),{tone},0)")
        else:
            exprs.append(tone)
    source = (f"aevalsrc=exprs='{'|'.join(exprs)}':s=48000:d={seconds}:c=7.1")
    sh([FFMPEG, "-y", "-hide_banner", "-v", "error", "-f", "lavfi", "-i", source,
        "-c:a", "flac", "-sample_fmt", "s32", path])


def layout(path):
    out = sh([FFMPEG, "-hide_banner", "-i", path])
    for line in out.splitlines():
        if "Audio:" in line:
            return line.strip()
    return "(no audio line)"


def band(path, channel, frequency):
    out = sh([FFMPEG, "-hide_banner", "-v", "info", "-i", path,
              "-af", f"pan=mono|c0=c{channel},bandpass=f={frequency}:width_type=q:w=8,"
                     f"astats=measure_perchannel=none:measure_overall=RMS_level",
              "-f", "null", "-"])
    found = RMS.findall(out)
    return float(found[-1]) if found else float("nan")


def per_channel(path, graph):
    out = sh([FFMPEG, "-hide_banner", "-v", "info", "-i", path,
              "-af", f"{graph},astats=measure_perchannel=RMS_level:measure_overall=0",
              "-f", "null", "-"])
    return [float(v) for v in RMS.findall(out)][:len(SPEAKERS)]


def same_tone_fixture():
    """Same 1 kHz tone on all eight speakers, as the player's own bench does: a
    level change can then only come from the routing under test, not from the
    tone living in a different band."""
    fixture = os.path.join(OUT, "_fixture-1khz.flac")
    source = ("aevalsrc=exprs='0.25*sin(2*PI*1000*t)|0.25*sin(2*PI*1000*t)"
              "|0.25*sin(2*PI*1000*t)|0.25*sin(2*PI*1000*t)|0.25*sin(2*PI*1000*t)"
              "|0.25*sin(2*PI*1000*t)|0.25*sin(2*PI*1000*t)|0.25*sin(2*PI*1000*t)'"
              ":s=48000:d=3:c=7.1")
    sh([FFMPEG, "-y", "-hide_banner", "-v", "error", "-f", "lavfi", "-i", source,
        "-c:a", "flac", fixture])
    return fixture


def render_binaural(walkaround, out):
    """The player's own spatializer, off-line: mpv decodes 7.1, sofalizer folds
    it to two channels with the bundled HRIR, ao=pcm writes the result."""
    sh([MPV, "--no-config", "--ao=pcm", f"--ao-pcm-file={out}",
        "--audio-samplerate=48000", "--audio-format=float",
        "--af=sofalizer=sofa=MIT_KEMAR_normal_pinna.sofa:gain=6", walkaround],
       cwd=SOFA_DIR)


def main():
    for tool in (FFMPEG, MPV):
        if not os.path.exists(tool):
            raise SystemExit("missing: " + tool)
    os.makedirs(OUT, exist_ok=True)

    speakers = os.path.join(OUT, "savitar-7.1-speakers.flac")
    walkaround = os.path.join(OUT, "savitar-7.1-walkaround.flac")
    binaural = os.path.join(OUT, "savitar-7.1-walkaround-binaural.flac")

    build(speakers, 24, gate=False)
    build(walkaround, 24, gate=True)
    render_binaural(walkaround, binaural + ".wav")
    sh([FFMPEG, "-y", "-hide_banner", "-v", "error", "-i", binaural + ".wav",
        "-c:a", "flac", binaural])
    os.remove(binaural + ".wav")

    print("Files in bench/surround/")
    for path in (speakers, walkaround, binaural):
        print(f"  {os.path.basename(path):42s} {os.path.getsize(path) // 1024:6d} KiB")
    print("  " + layout(speakers))
    print("  " + layout(binaural))

    print()
    print("Does every speaker carry its own tone? (RMS dBFS in its own band, then 1.5x off)")
    print("  speaker | expected | in band | off band")
    for label, index, frequency in SPEAKERS:
        inside = band(speakers, index, frequency)
        outside = band(speakers, index, int(frequency * 1.5))
        print(f"  {label:7s} | {frequency:5d} Hz | {inside:7.2f} | {outside:7.2f}")

    fixture = same_tone_fixture()
    print()
    print("Equalizer through the 7.1 chain (same 1 kHz tone on all eight, RMS dBFS)")
    print("  speaker |    raw | all +6 | c3 +6 | all +6 with c3 +6 (the old stack)")
    before = per_channel(fixture, "anull")
    for_all = per_channel(fixture, ALL_6)
    one = per_channel(fixture, ONE_SPEAKER_6)
    stacked = per_channel(fixture, f"{ALL_6},{ONE_SPEAKER_6}")
    for (label, _, _), a, b, c, d in zip(SPEAKERS, before, for_all, one, stacked):
        print(f"  {label:7s} | {a:6.2f} | {b:6.2f} | {c:6.2f} | {d:6.2f}")

    print()
    print("How to listen:")
    print(f"  in Savitar: open {os.path.relpath(speakers, ROOT)} and set one speaker curve at a time")
    print(f"  on headphones: {os.path.relpath(binaural, ROOT)} - the walkaround, binaural, "
          "turn the Spatializer on for films")


if __name__ == "__main__":
    main()
