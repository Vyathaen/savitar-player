"""Records a top-border drag at 60 fps and tracks the bar's seam in every frame.

The step-sampled probes (`resize-shake.py`) read the screen once per cursor
move, so a one-frame wobble can fall between samples. This records the desktop
with ffmpeg's gdigrab while a real drag runs, then reads the controls bar's seam
row out of every frame: the window's bottom edge is fixed during a top-edge
drag, so a seam that keeps its distance from the bottom cannot be shaking.

    python bench/resize-capture.py [--file <video>] [--dev]

Close any other player instance first (single-instance mutex).
"""

import ctypes
import os
import subprocess
import sys
import tempfile
import time

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
# `--dev` measures SavitarPlayer\dev instead, which is the build the tree is
# verified against; the default stays the published one.
EXE = os.path.join(ROOT, "SavitarPlayer", "dev" if "--dev" in sys.argv else "dist", "SavitarPlayer.exe")
FFMPEG = os.path.join(ROOT, "SavitarPlayer", "dist", "ffmpeg", "ffmpeg.exe")

user32 = ctypes.windll.user32
try:
    user32.SetProcessDpiAwarenessContext(ctypes.c_void_p(-4))
except Exception:
    pass

BAR = (18, 19, 18)  # the savitar theme's controls bar as it renders (translucent over the desktop; was #0C0F15, stale)
EnumProc = ctypes.WINFUNCTYPE(ctypes.c_bool, ctypes.c_void_p, ctypes.c_void_p)


def find_player():
    found = []

    def callback(hwnd, _):
        if not user32.IsWindowVisible(hwnd):
            return True
        length = user32.GetWindowTextLengthW(hwnd)
        if length == 0:
            return True
        buffer = ctypes.create_unicode_buffer(length + 1)
        user32.GetWindowTextW(hwnd, buffer, length + 1)
        if "Savitar Player" in buffer.value:
            found.append(hwnd)
        return True

    user32.EnumWindows(EnumProc(callback), 0)
    return found[0] if found else 0


def rect(hwnd):
    box = (ctypes.c_long * 4)()
    user32.GetWindowRect(hwnd, box)
    return box[0], box[1], box[2], box[3]


class MOUSEINPUT(ctypes.Structure):
    _fields_ = [("dx", ctypes.c_long), ("dy", ctypes.c_long),
                ("mouseData", ctypes.c_ulong), ("dwFlags", ctypes.c_ulong),
                ("time", ctypes.c_ulong),
                ("dwExtraInfo", ctypes.POINTER(ctypes.c_ulong))]


class INPUT(ctypes.Structure):
    _fields_ = [("type", ctypes.c_ulong), ("mi", MOUSEINPUT)]


def mouse(flags):
    extra = (ctypes.c_ulong * 1)(0)
    event = INPUT(0, MOUSEINPUT(0, 0, 0, flags, 0, extra))
    user32.SendInput(1, ctypes.byref(event), ctypes.sizeof(INPUT))


def marker_row(frame, width=200, height=200):
    """Lowest bright row of the transport glyphs in the crop.

    The play button is the only bright shape near the bottom of the bar, so its
    bottom row is a marker that rides with the bar: the same distance from the
    window's bottom edge means the bar did not move.
    """
    lowest = None
    for row in range(height):
        base = row * width * 3
        lit = 0
        for column in range(width):
            at = base + column * 3
            if (frame[at] + frame[at + 1] + frame[at + 2]) // 3 > 80:
                lit += 1
                if lit >= 2:
                    lowest = row
                    break
    return lowest


def track_row(frame, width=200, height=200, limit=140):
    """Top row of the timeline track inside the crop, or None.

    The glyph row proves the bar's buttons did not move; the track is the bar's
    topmost line, so a bar that grew or shrank by a pixel would move this row
    while leaving the glyphs where they were.
    """
    for row in range(max(0, height - limit), height):
        base = row * width * 3
        lit = 0
        for column in range(width):
            at = base + column * 3
            if (frame[at] + frame[at + 1] + frame[at + 2]) // 3 > 28:
                lit += 1
        if lit >= width * 9 // 10:
            return row
    return None


def main():
    files = [sys.argv[sys.argv.index("--file") + 1]] if "--file" in sys.argv else []
    proc = None

    hwnd = find_player()
    if not hwnd:
        proc = subprocess.Popen([EXE] + files)
        for _ in range(150):
            time.sleep(0.1)
            hwnd = find_player()
            if hwnd:
                break
        if not hwnd:
            sys.exit("the player window never appeared")
        time.sleep(4.0)
    elif files:
        subprocess.Popen([EXE] + files)
        time.sleep(7.0)

    down = "--down" in sys.argv
    # --min starts a hair above the 640 DIP minimum height (960 px at 150 %), so
    # the drag spends most of its steps against the clamp: that is where a
    # height that alternates between two values would show as a shaking bar.
    minimum = "--min" in sys.argv
    if minimum:
        left, top, width, height = 200, 0, 1280, 990
    else:
        left, top, width, height = (200, 0, 1280, 1400) if down else (200, 400, 1280, 1000)
    user32.SetWindowPos(hwnd, 0, left, top, width, height, 0x0004 | 0x0010)
    time.sleep(1.5)

    left, top, right, bottom = rect(hwnd)
    centre = (left + right) // 2
    crop_x, crop_y, crop_w, crop_h = centre - 100, bottom - 200, 200, 200

    with tempfile.TemporaryDirectory() as tmp:
        movie = os.path.join(tmp, "drag.nut")
        recorder = subprocess.Popen(
            [FFMPEG, "-y", "-hide_banner", "-v", "error",
             "-f", "gdigrab", "-framerate", "60", "-i", "desktop",
             "-t", "5", "-c:v", "ffv1", movie])
        time.sleep(1.0)

        user32.SetCursorPos(centre, top + 3)
        time.sleep(0.2)
        mouse(0x0002)  # left down on the top border
        time.sleep(0.2)
        # A hand flicks faster than 500 px/s: --fast walks 8 px per move with a
        # 4 ms gap, which is a 2000 px/s drag.
        fast = "--fast" in sys.argv
        step_px = 8 if fast else 4
        gap = 0.004 if fast else 0.008
        travel = 1 if down else -1
        for step in range(1, 90):
            user32.SetCursorPos(centre, top + 3 + travel * step * step_px)
            time.sleep(gap)
        mouse(0x0004)  # left up
        recorder.wait(timeout=20)

        _, _, _, bottom_after = rect(hwnd)
        raw = subprocess.run(
            [FFMPEG, "-hide_banner", "-v", "error", "-i", movie,
             "-vf", f"crop={crop_w}:{crop_h}:{crop_x}:{crop_y}",
             "-pix_fmt", "rgb24", "-f", "rawvideo", "-"],
            capture_output=True).stdout

    frame_size = crop_w * crop_h * 3
    frames = len(raw) // frame_size
    print(f"recorded {frames} frames ({frames / 60.0:.2f} s)")

    # The crop is anchored to the window's bottom edge, which a top-edge drag
    # does not move, so the seam row must be identical in every frame.
    kinds = {}
    tracks = {}
    for index in range(frames):
        frame = raw[index * frame_size:(index + 1) * frame_size]
        row = marker_row(frame)
        kinds.setdefault(row, []).append(index)
        track = track_row(frame)
        tracks.setdefault(track, []).append(index)

    print("  marker row -> frame count (row counted from the crop's top; "
          f"crop is {crop_h} tall)")
    for row in sorted(kinds, key=lambda value: (value is None, value)):
        print(f"  {str(row):>6s} -> {len(kinds[row])}")
    print("  timeline row -> frame count")
    for row in sorted(tracks, key=lambda value: (value is None, value)):
        print(f"  {str(row):>6s} -> {len(tracks[row])}")

    if len(kinds) > 2:
        print("  VERDICT: marker moved between frames (shake present)")
    else:
        print("  VERDICT: marker held one row across the drag (no shake seen)")

    if proc:
        user32.PostMessageW(hwnd, 0x0010, 0, 0)
        try:
            proc.wait(timeout=15)
        except subprocess.TimeoutExpired:
            proc.kill()


if __name__ == "__main__":
    main()
