"""Samples a window's rectangle at 500 Hz while dragging it by the title bar.

`resize-capture.py` covers a resize. The other half of "the UI moves" is a move:
the title bar of a maximized window is pressed, the window is restored, and every
subsequent WPF mouse move repositions it with `SetWindowPos`. A drag down must
move the window down, and only down; a sample that goes back up is the bar
following a pointer that is not moving that way.

    python bench/drag-probe.py [--dev] [--hold]

The window is maximized first, because that is the path the manual drag exists
for. `--hold` leaves the player running afterwards.
"""

import ctypes
import os
import subprocess
import sys
import threading
import time

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
EXE = os.path.join(ROOT, "SavitarPlayer", "dev" if "--dev" in sys.argv else "dist", "SavitarPlayer.exe")
INSTANCE = "drag-probe"

user32 = ctypes.windll.user32
try:
    user32.SetProcessDpiAwarenessContext(ctypes.c_void_p(-4))
except Exception:
    pass

EnumProc = ctypes.WINFUNCTYPE(ctypes.c_bool, ctypes.c_void_p, ctypes.c_void_p)


class MOUSEINPUT(ctypes.Structure):
    _fields_ = [("dx", ctypes.c_long), ("dy", ctypes.c_long), ("mouseData", ctypes.c_ulong),
                ("dwFlags", ctypes.c_ulong), ("time", ctypes.c_ulong),
                ("dwExtraInfo", ctypes.POINTER(ctypes.c_ulong))]


class INPUT(ctypes.Structure):
    _fields_ = [("type", ctypes.c_ulong), ("mi", MOUSEINPUT)]


def mouse(flags):
    extra = (ctypes.c_ulong * 1)(0)
    user32.SendInput(1, ctypes.byref(INPUT(0, MOUSEINPUT(0, 0, 0, flags, 0, extra))), ctypes.sizeof(INPUT))


def find_player():
    found = []

    def callback(hwnd, _):
        if user32.IsWindowVisible(hwnd):
            length = user32.GetWindowTextLengthW(hwnd)
            if length:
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


def main():
    proc = subprocess.Popen([EXE, "--instance", INSTANCE])
    hwnd = 0
    for _ in range(150):
        time.sleep(0.1)
        hwnd = find_player()
        if hwnd:
            break
    if not hwnd:
        sys.exit("the player window never appeared")
    time.sleep(5.0)

    user32.ShowWindow(hwnd, 3)  # SW_MAXIMIZE: the restore is what the manual drag covers
    time.sleep(1.2)
    left, top, right, bottom = rect(hwnd)
    print(f"maximized window: {left},{top} {right - left}x{bottom - top}")

    samples = []
    stop = threading.Event()

    def sample():
        while not stop.is_set():
            samples.append(rect(hwnd))
            time.sleep(0.002)

    threading.Thread(target=sample, daemon=True).start()

    centre = (left + right) // 2
    grab = top + 15  # the caption band the app's own drag answers to
    user32.SetCursorPos(centre, grab)
    time.sleep(0.2)
    mouse(0x0002)
    time.sleep(0.25)
    for step in range(1, 80):
        user32.SetCursorPos(centre, grab + step * 4)
        time.sleep(0.006)
    mouse(0x0004)
    time.sleep(0.3)
    stop.set()
    time.sleep(0.1)

    tops = [s[1] for s in samples]
    bottoms = [s[3] for s in samples]
    print(f"{len(samples)} samples over the drag")
    print(f"  top edge:    {min(tops)}..{max(tops)}")
    print(f"  bottom edge: {min(bottoms)}..{max(bottoms)}")

    back = [(i, tops[i - 1], tops[i]) for i in range(1, len(tops)) if tops[i] < tops[i - 1]]
    steps = sorted({b - a for a, b in zip(tops, tops[1:]) if b != a})
    print(f"  step sizes:  {steps}")
    print(f"  samples that moved the window back up: {len(back)}")
    for index, before, after in back[:12]:
        print(f"    sample {index}: {before} -> {after}")
    if not steps:
        print("  VERDICT: the drag never started (the press did not land on the caption) - run again")
    elif len(back) > 1:
        print("  VERDICT: the drag moved the window back and forth")
    else:
        print("  VERDICT: the drag only ever moved the window one way")

    if "--hold" not in sys.argv:
        user32.PostMessageW(hwnd, 0x0010, 0, 0)
        try:
            proc.wait(timeout=10)
        except subprocess.TimeoutExpired:
            proc.kill()


if __name__ == "__main__":
    main()
