"""Measures whether the bottom bar moves relative to the window during a resize.

`resize-trace` style logging showed the WPF layout is exactly stable in DIPs
(bar top = client height - 90 DIP, always), so a visible "shake" has to be the
*rendered* result lagging the window frame. The player's empty state has no
film, so the probe is the play button: it is the only accent-coloured thing in
the middle of the controls bar, and its screen row is where the bar is drawn.

The window is resized the way a real user does it - a WM_NCLBUTTONDOWN with
HTCAPTION's sibling HTTOP, which puts Windows' own sizing loop in charge, then
the cursor moves. After each step the script grabs a strip around the play
button and records the button's top row next to GetWindowRect. The bottom edge
does not move during a top-edge drag, so `windowBottom - buttonTop` must be
constant; any variation is the bar moving on screen.

    python bench/resize-shake.py            # real drag, 40 one-pixel steps
    python bench/resize-shake.py --setpos   # same steps via SetWindowPos

Close any other player instance first (single-instance mutex).
"""

import ctypes
import os
import subprocess
import sys
import time

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
EXE = os.path.join(ROOT, "SavitarPlayer", "dist", "SavitarPlayer.exe")

user32 = ctypes.windll.user32
gdi32 = ctypes.windll.gdi32

# Per-monitor v2 before anything else, so the coordinates below are the same
# physical pixels the sizing loop uses.
try:
    user32.SetProcessDpiAwarenessContext(ctypes.c_void_p(-4))
except Exception:
    pass

SWP_NOZORDER = 0x0004
SWP_NOACTIVATE = 0x0010
SRCCOPY = 0x00CC0020
CAPTUREBLT = 0x40000000
WM_CLOSE = 0x0010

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


class BITMAPINFOHEADER(ctypes.Structure):
    _fields_ = [("biSize", ctypes.c_uint32), ("biWidth", ctypes.c_int32),
                ("biHeight", ctypes.c_int32), ("biPlanes", ctypes.c_uint16),
                ("biBitCount", ctypes.c_uint16), ("biCompression", ctypes.c_uint32),
                ("biSizeImage", ctypes.c_uint32), ("biXPelsPerMeter", ctypes.c_int32),
                ("biYPelsPerMeter", ctypes.c_int32), ("biClrUsed", ctypes.c_uint32),
                ("biClrImportant", ctypes.c_uint32)]


def grab(x, y, width, height):
    screen = user32.GetDC(0)
    memory = gdi32.CreateCompatibleDC(screen)
    bitmap = gdi32.CreateCompatibleBitmap(screen, width, height)
    gdi32.SelectObject(memory, bitmap)
    gdi32.BitBlt(memory, 0, 0, width, height, screen, x, y, SRCCOPY | CAPTUREBLT)
    header = BITMAPINFOHEADER(ctypes.sizeof(BITMAPINFOHEADER), width, -height, 1, 32, 0,
                              width * height * 4, 0, 0, 0, 0)
    buffer = ctypes.create_string_buffer(width * height * 4)
    gdi32.GetDIBits(memory, bitmap, 0, height, buffer, ctypes.byref(header), 0)
    gdi32.DeleteObject(bitmap)
    gdi32.DeleteDC(memory)
    user32.ReleaseDC(0, screen)
    return buffer.raw


def button_top(hwnd):
    """Screen row of the play button's top edge, or None."""
    x0, y0, x1, y1 = rect(hwnd)
    centre = (x0 + x1) // 2
    width, height = 120, 220
    left, top = centre - width // 2, max(0, y1 - height)
    pixels = grab(left, top, width, height)

    for row in range(height):
        hits = 0
        base = row * width * 4
        for column in range(width):
            blue = pixels[base + column * 4]
            green = pixels[base + column * 4 + 1]
            red = pixels[base + column * 4 + 2]
            if blue > 120 and blue - red > 40 and blue - green > 40:
                hits += 1
                if hits >= 12:
                    return top + row
    return None


BAR_COLOUR = (12, 15, 21)  # #0C0F15, the controls bar's own background


def bar_top(hwnd):
    """Screen row where the controls bar's background starts.

    Scanned up from the window's bottom edge in the bar's left margin, where the
    background is unbroken; the first row that is not bar colour is the seam
    against the video. A one-pixel wobble of that seam is exactly the reported
    "bottom bar shakes" and the play button cannot show it.
    """
    x0, y0, x1, y1 = rect(hwnd)
    column = x0 + 8
    height = 260
    top = max(0, y1 - height)
    pixels = grab(column, top, 1, height)

    seen_bar = False
    for row in range(height - 1, -1, -1):
        base = row * 4
        red, green, blue = pixels[base + 2], pixels[base + 1], pixels[base]
        is_bar = (abs(red - BAR_COLOUR[0]) <= 2 and abs(green - BAR_COLOUR[1]) <= 2
                  and abs(blue - BAR_COLOUR[2]) <= 2)
        if is_bar:
            seen_bar = True
        elif seen_bar:
            return top + row + 1
    return None


def sample(hwnd):
    """Window rect, bar seam and button row, taken at the same instant."""
    x0, y0, x1, y1 = rect(hwnd)
    return (y0, y1, bar_top(hwnd), button_top(hwnd))


def probe(samples, label):
    print(label)
    print("  step | windowTop | windowBottom | barSeam | bottom-bar | buttonTop | bottom-button")
    seam_offsets = []
    button_offsets = []
    for index, (top, bottom, seam, surface) in enumerate(samples):
        if seam is None and surface is None:
            print(f"  {index:4d} | nothing found")
            continue
        if seam is not None:
            seam_offsets.append(bottom - seam)
        if surface is not None:
            button_offsets.append(bottom - surface)
        if index % 8 == 0 or index == len(samples) - 1:
            print(f"  {index:4d} | {top:9d} | {bottom:12d} | {str(seam):>7s} | "
                  f"{str(bottom - seam if seam else None):>10s} | {str(surface):>9s} | "
                  f"{str(bottom - surface if surface else None):>13s}")

    if seam_offsets:
        changes = sum(1 for a, b in zip(seam_offsets, seam_offsets[1:]) if a != b)
        print(f"  bottom-bar:: min={min(seam_offsets)} max={max(seam_offsets)} "
              f"spread={max(seam_offsets) - min(seam_offsets)} px, changed on "
              f"{changes} of {len(seam_offsets) - 1} steps, distinct="
              f"{sorted(set(seam_offsets))[:8]}")
    offsets = button_offsets
    if not offsets:
        print("  no button samples")
        return
    distinct = sorted(set(offsets))
    changes = sum(1 for a, b in zip(offsets, offsets[1:]) if a != b)
    print(f"  bottom-button: min={min(offsets)} max={max(offsets)} "
          f"spread={max(offsets) - min(offsets)} px, changed on {changes} of "
          f"{len(offsets) - 1} steps, distinct={distinct[:6]}")


class MOUSEINPUT(ctypes.Structure):
    _fields_ = [("dx", ctypes.c_long), ("dy", ctypes.c_long),
                ("mouseData", ctypes.c_ulong), ("dwFlags", ctypes.c_ulong),
                ("time", ctypes.c_ulong),
                ("dwExtraInfo", ctypes.POINTER(ctypes.c_ulong))]


class INPUT(ctypes.Structure):
    _fields_ = [("type", ctypes.c_ulong), ("mi", MOUSEINPUT)]


LEFTDOWN = 0x0002
LEFTUP = 0x0004


def mouse_input(flags):
    extra = (ctypes.c_ulong * 1)(0)
    event = INPUT(0, MOUSEINPUT(0, 0, 0, flags, 0, extra))
    user32.SendInput(1, ctypes.byref(event), ctypes.sizeof(INPUT))


def real_drag(hwnd, steps=40, step_px=1, delay=0.02, per_step=1, direction=1):
    """Press the top border with real mouse input and walk the cursor.

    direction=1 grows the window (top edge up), -1 shrinks it (top edge down).
    """
    x0, y0, x1, y1 = rect(hwnd)
    centre = (x0 + x1) // 2
    start_top = y0
    bottom = y1

    user32.SetCursorPos(centre, start_top + 3)
    time.sleep(0.3)
    mouse_input(LEFTDOWN)
    time.sleep(0.25)

    samples = []
    for step in range(1, steps + 1):
        user32.SetCursorPos(centre, start_top + 3 + direction * step * step_px)
        for take in range(per_step):
            if take:
                time.sleep(delay)
            samples.append(sample(hwnd))

    mouse_input(LEFTUP)
    time.sleep(0.5)
    return samples, bottom


def setpos_steps(hwnd, steps=40):
    x0, y0, x1, y1 = rect(hwnd)
    left, width, bottom = x0, x1 - x0, y1
    height = y1 - y0
    samples = []
    for step in range(1, steps + 1):
        user32.SetWindowPos(hwnd, 0, left, bottom - (height + step), width, height + step,
                            SWP_NOZORDER | SWP_NOACTIVATE)
        time.sleep(0.03)
        samples.append(sample(hwnd))
    return samples, bottom


def main():
    if not os.path.exists(EXE):
        sys.exit("publish the player first: " + EXE)

    use_setpos = "--setpos" in sys.argv
    proc = None

    # --file <path> loads media (the player is single-instance, so a second
    # launch forwards the path to the running window).
    files = [sys.argv[sys.argv.index("--file") + 1:]] if "--file" in sys.argv else []
    files = files[0] if files else []

    hwnd = find_player()
    if not hwnd:
        proc = subprocess.Popen([EXE] + files)
        for _ in range(150):
            time.sleep(0.1)
            hwnd = find_player()
            if hwnd:
                break
        if not hwnd:
            if proc:
                proc.kill()
            sys.exit("the player window never appeared")
        time.sleep(3.5)
    elif files:
        subprocess.Popen([EXE] + files)
        time.sleep(7.0)

    # Room to move the top edge in the tested direction and stay above the
    # 640 DIP minimum height (960 px at 150 %).
    shrinking = "--down" in sys.argv
    if shrinking:
        user32.SetWindowPos(hwnd, 0, 200, 0, 1280, 1400, SWP_NOZORDER | SWP_NOACTIVATE)
    else:
        user32.SetWindowPos(hwnd, 0, 200, 400, 1280, 1000, SWP_NOZORDER | SWP_NOACTIVATE)
    time.sleep(1.2)

    if use_setpos:
        samples, _ = setpos_steps(hwnd)
        probe(samples, "SetWindowPos, 1 px steps on the top edge")
    elif "--fast" in sys.argv:
        # A hand moves 6 px or more per mouse event and does not wait for WPF:
        # sample immediately after each move and again 10 ms later.
        direction = 1 if shrinking else -1  # +1 walks the cursor down
        samples, _ = real_drag(hwnd, steps=30, step_px=6, delay=0.01, per_step=2,
                               direction=direction)
        probe(samples, "fast top-border drag, " + ("shrinking" if shrinking else "growing"))
    else:
        direction = 1 if shrinking else -1
        samples, _ = real_drag(hwnd, direction=direction)
        probe(samples, "slow top-border drag, " +
              ("shrinking" if shrinking else "growing"))

    if proc:
        user32.PostMessageW(hwnd, WM_CLOSE, 0, 0)
        try:
            proc.wait(timeout=15)
        except subprocess.TimeoutExpired:
            proc.kill()


if __name__ == "__main__":
    main()
