"""Seek latency in the frame-generation chain: exact vs keyframe-first.

The PowerShell version of this harness could not launch mpv reliably from a
non-interactive host, and this mpv build no longer exposes `frame-count`. This
Python version launches mpv.exe and times mpv's `playback-restart` event, which
the player emits once a seek has decoded the first new frame and handed it to
the VO.

Method: one paused mpv on the IPC pipe. For each target it settles 8 s away
(cold filter state), then times `seek` -> `playback-restart` for three cases:
  exact     seek <t> absolute+exact      (what SeekAsync does today)
  key       seek <t> absolute+keyframes  (shows a picture sooner, wrong spot)
  key+exact key, then absolute+exact     (total time to be both)

Usage (bench/seekbench.ps1 forwards to this file):
  python bench/seekbench.py --media "D:/clip4k.mp4" --times 30,60,90 \
      --vpy "%LOCALAPPDATA%/SavitarPlayer/frame-generation.vpy"

--no-filter gives the baseline with no VapourSynth chain. With --vpy, the
app's default wrapper queue (24 buffered, 12 concurrent frames) is applied,
because that queue is part of the time until the first picture.
"""

import argparse
import json
import os
import subprocess
import sys
import tempfile
import time

REPO = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
DIST = os.path.join(REPO, "SavitarPlayer", "dist")
MPV = os.path.join(DIST, "mpv", "mpv.exe")
PIPE = r"\\.\pipe\savitar-seekbench"


def quote_mpv_option(value):
    """mpv's option parser treats ':' as a suboption separator; an absolute
    Windows path needs the fixed-length form. Mirrors
    RifeFrameGenerator.QuoteForMpvOption."""
    return "%%%d%%%s" % (len(value.encode("utf-8")), value)


class Mpv:
    def __init__(self, media, vpy, no_filter):
        self.log = os.path.join(tempfile.gettempdir(), "seekbench-mpv.log")
        args = [
            MPV, "--no-config", "--terminal=no", "--vo=null",
            "--input-ipc-server=" + PIPE, "--pause=yes", "--keep-open=yes",
            "--audio=no", "--hwdec=auto-safe", "--hr-seek=yes",
            "--hr-seek-framedrop=no", "--untimed=yes", "--msg-level=all=warn",
            "--log-file=" + self.log,
        ]
        self.filter = bool(vpy) and not no_filter
        if self.filter:
            args.append("--vf=vapoursynth=file=" + quote_mpv_option(vpy) +
                        ":buffered-frames=24:concurrent-frames=12")
        args.append(media)
        root = DIST
        os.environ["VSSCRIPT_PATH"] = os.path.join(
            root, "vapoursynth", "Lib", "site-packages", "vapoursynth", "vsscript.dll")
        os.environ["PATH"] = os.path.join(root, "vapoursynth") + os.pathsep + os.environ["PATH"]

        self.proc = subprocess.Popen(args, stdin=subprocess.DEVNULL)
        deadline = time.time() + 25
        while time.time() < deadline:
            try:
                self.f = open(PIPE, "r+b", buffering=0)
                break
            except OSError:
                time.sleep(0.1)
        else:
            self.proc.kill()
            raise RuntimeError("ipc never connected")

    def send(self, *command):
        self.f.write((json.dumps({"command": list(command)}) + "\n").encode())

    def _readline(self):
        try:
            line = self.f.readline()
        except OSError:
            return None
        if not line:
            return None
        try:
            return json.loads(line)
        except ValueError:
            return None

    def get_property(self, name):
        self.send("get_property", name)
        while True:
            message = self._readline()
            if message is None:
                return None
            if "event" in message:
                continue
            if message.get("error") != "success":
                return None
            data = message.get("data")
            return data if isinstance(data, (int, float)) else None

    def wait_restart(self):
        """Milliseconds from now until the next playback-restart event."""
        start = time.time()
        while True:
            message = self._readline()
            if message is None:
                return None
            if message.get("event") == "playback-restart":
                return (time.time() - start) * 1000.0

    def close(self):
        try:
            self.send("quit")
        except OSError:
            pass
        try:
            self.proc.wait(timeout=3)
        except subprocess.TimeoutExpired:
            self.proc.kill()


def seek(instance, target, mode):
    instance.send("seek", target, mode)
    return instance.wait_restart()


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--media", required=True)
    parser.add_argument("--times", default="30,60,90")
    parser.add_argument("--vpy", default="")
    parser.add_argument("--no-filter", action="store_true")
    parser.add_argument("--reps", type=int, default=1,
                        help="repeat every target; prints median/min/max")
    args = parser.parse_args()

    times = [float(t) for t in args.times.split(",") if t.strip()]
    instance = Mpv(args.media, args.vpy, args.no_filter)
    print("mpv connected (pid %d)" % instance.proc.pid, flush=True)
    try:
        # A player started paused emits no start-up playback-restart, so the
        # first event we can rely on is a real seek. It also creates the
        # decoder/filter chain, which the timed seeks must not pay for.
        if seek(instance, 1.0, "absolute+exact") is None:
            raise RuntimeError("warm-up seek produced no playback-restart")
        print("warm-up done", flush=True)

        rows = []
        for rep in range(args.reps):
            for target in times:
                settle = max(0.0, target - 8.0)

                seek(instance, settle, "absolute+exact")
                time.sleep(0.3)
                exact = seek(instance, target, "absolute+exact")

                seek(instance, settle, "absolute+exact")
                time.sleep(0.3)
                key = seek(instance, target, "absolute+keyframes")
                then = seek(instance, target, "absolute+exact")

                rows.append((rep, target, exact, key, then))
                print("rep=%d t=%g exact=%s key=%s then=%s key+exact=%s" % (
                    rep, target,
                    "timeout" if exact is None else "%.1f" % exact,
                    "timeout" if key is None else "%.1f" % key,
                    "timeout" if then is None else "%.1f" % then,
                    "timeout" if key is None or then is None else "%.1f" % (key + then),
                ), flush=True)
    finally:
        instance.close()

    def stats(values):
        values = [v for v in values if v is not None]
        if not values:
            return "timeout"
        ordered = sorted(values)
        mid = len(ordered) // 2
        median = (ordered[mid] if len(ordered) % 2
                  else (ordered[mid - 1] + ordered[mid]) / 2.0)
        return "median=%.1f min=%.1f max=%.1f n=%d" % (
            median, ordered[0], ordered[-1], len(ordered))

    tag = "nofilter" if args.no_filter else (os.path.basename(args.vpy) if args.vpy else "plain")
    print("summary[%s] reps=%d" % (tag, args.reps))
    compact = []
    for target in times:
        pairs = [row for row in rows if row[1] == target]
        exact = stats([row[2] for row in pairs])
        key = stats([row[3] for row in pairs])
        then = stats([row[4] for row in pairs])
        both = stats([None if row[3] is None or row[4] is None else row[3] + row[4]
                      for row in pairs])
        print("  t=%g exact[%s] key[%s] then[%s] key+exact[%s]" % (
            target, exact, key, then, both))
        compact.append("t=%g exact[%s] key[%s] then[%s] keythenexact[%s]" % (
            target, exact, key, then, both))
    print("SEEKBENCH[%s] reps=%d; " % (tag, args.reps) + "; ".join(compact))


if __name__ == "__main__":
    sys.exit(main())
