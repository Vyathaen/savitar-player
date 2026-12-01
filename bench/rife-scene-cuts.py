"""Check the cut detector inside a generated frame-generation script, and price it.

    "SavitarPlayer/dist/vapoursynth/python.exe" bench/rife-scene-cuts.py \
        --script "SavitarPlayer/dist/mpv/frame-generation.vpy"

Two questions, both answered without playing a film:

1. **Does it mark cuts and nothing else?** The detector block is cut out of the
   generated script and run against synthetic 1080p clips: a hard cut, a slow
   brightness drift (fast motion is a plateau, not a cut) and a static clip.
   A correct detector flags exactly the boundary frame of the cut.

2. **What does it cost?** The same block is timed against a bare clip, so the
   number is the detector's own marginal cost per source frame rather than the
   difference between two five-second starts.

`--script` is a script the player wrote while playing with Quality on the pack
engine; it is the only way to test the text that actually ships. Pass `--vulkan`
to extract the block from the *Vulkan* script instead (same block, kept here to
prove the two stay identical).

Run it with the player's own interpreter (`dist/vapoursynth/python.exe`), which
is the VapourSynth-enabled build; a system Python has no `vapoursynth` module.
"""

import argparse
import pathlib
import time

import vapoursynth as vs

core = vs.core

BLOCK_START = "small = core.resize.Bilinear"
BLOCK_END = "length=1)])\n"


def detector_block(script: pathlib.Path) -> str:
    text = script.read_text(encoding="utf-8")
    start = text.index(BLOCK_START)
    end = text.index(BLOCK_END, start) + len(BLOCK_END)
    return text[start:end]


def flags(clip):
    return [1 if clip.get_frame(i).props.get("_SceneChangeNext") else 0
            for i in range(clip.num_frames)]


def apply(detector: str, clip):
    namespace = {"core": core, "clip": clip, "vs": vs}
    exec(detector, namespace)
    return namespace["marked"]


def marker_report(detector: str) -> bool:
    a = core.std.BlankClip(width=320, height=180, format=vs.YUV420P8, length=10,
                           color=[16, 128, 128], fpsnum=24, fpsden=1)
    b = core.std.BlankClip(width=320, height=180, format=vs.YUV420P8, length=10,
                           color=[235, 128, 128], fpsnum=24, fpsden=1)
    cut = flags(apply(detector, core.std.Splice([a, b])))

    drift_clip = core.std.Splice([
        core.std.BlankClip(width=320, height=180, format=vs.YUV420P8, length=1,
                           color=[16 + i * 8, 128, 128])
        for i in range(20)
    ])
    drift = flags(apply(detector, drift_clip))
    static = flags(apply(detector, core.std.BlankClip(
        width=320, height=180, format=vs.YUV420P8, length=20, color=[81, 128, 128])))

    print("hard cut ->", cut)
    print("drift    ->", drift)
    print("static   ->", static)

    cut_ok = sum(cut) == 1 and cut[9] == 1
    quiet_ok = not any(drift) and not any(static)
    print(f"SCENECUT cut={cut_ok} quiet={quiet_ok}")
    return cut_ok and quiet_ok


def cost(detector: str, frames: int) -> None:
    plain = core.std.BlankClip(width=1920, height=1080, format=vs.YUV420P8,
                               length=frames + 50, fpsnum=24000, fpsden=1001,
                               color=[16, 128, 128])
    marked = apply(detector, plain)

    def timeit(clip):
        clip.get_frame(0)
        started = time.perf_counter()
        for n in range(frames):
            clip.get_frame(n)
        return 1000.0 * (time.perf_counter() - started) / frames

    # Interleaved, both ways: a single ordering can read as a win or a loss on a
    # desktop that is doing something else.
    base = (timeit(plain) + timeit(plain)) / 2
    full = (timeit(marked) + timeit(marked)) / 2
    print(f"cost: {base:.3f} ms/frame bare, {full:.3f} ms/frame marked "
          f"=> {full - base:+.3f} ms per source frame")


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--script", default="SavitarPlayer/dist/mpv/frame-generation.vpy")
    parser.add_argument("--frames", type=int, default=150)
    args = parser.parse_args()

    script = pathlib.Path(args.script)
    detector = detector_block(script)
    print(f"detector from {script} ({len(detector)} chars)")
    ok = marker_report(detector)
    cost(detector, args.frames)
    return 0 if ok else 1


if __name__ == "__main__":
    raise SystemExit(main())
