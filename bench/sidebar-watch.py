r"""Sample mpv's own geometry while the sidebar column moves.

Why this and not pixels: the film rect is what a push animation moves, and mpv
reports it exactly - `osd-dimensions` is the video area (w/h), with the four
letterbox margins; `video-target-params` is the fitted picture size. Polling
those over the mpv IPC pipe costs one round trip per sample, so a 60 fps capture
sees one change per frame at best while this sees every repaint.

    python bench/sidebar-watch.py --pipe '\\.\pipe\SavitarPlayer_<pid>_<guid>' --seconds 6

Prints each burst of changes with the film rect it passed through, then a
verdict per burst: how many distinct rects and how long the burst took. Today's
build snaps, so a burst is one change; an animated push is a run of distinct
rects between the same two settled states.

The two settled states, measured from mpv on this machine (150 %, window
3840x2088): column closed -> area 3840x1921, film 3415x1921, pillarbox 212/213,
no letterbox; column open (320 DIP = 480 px) -> area 3360x1921, film 3360x1890,
letterbox 15/16, no pillarbox. mpv fits, it never crops: panscan 0, keepaspect
yes, video-zoom 0.
"""

import argparse
import json
import sys
import time

PROPS = ("osd-dimensions/w", "osd-dimensions/h",
         "osd-dimensions/ml", "osd-dimensions/mr",
         "osd-dimensions/mt", "osd-dimensions/mb",
         "video-target-params/w", "video-target-params/h")
KEYS = ("aw", "ah", "ml", "mr", "mt", "mb", "pw", "ph")


def read_message(f, buffer):
    while b"\n" not in buffer:
        chunk = f.read(65536)
        if not chunk:
            time.sleep(0.001)
            continue
        buffer += chunk
    line, buffer = buffer.split(b"\n", 1)
    return json.loads(line), buffer


def sample(f, buffer, request):
    rect = {}
    for prop, key in zip(PROPS, KEYS):
        f.write(json.dumps({"command": ["get_property", prop],
                            "request_id": request}).encode() + b"\n")
        msg, buffer = read_message(f, buffer)
        while "request_id" not in msg:
            msg, buffer = read_message(f, buffer)
        request += 1
        rect[key] = msg.get("data")
    return rect, buffer, request


def describe(r):
    return (f"area {r['aw']}x{r['ah']}  film {r['pw']}x{r['ph']}  "
            f"pillar {r['ml']}/{r['mr']}  letter {r['mt']}/{r['mb']}")


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--pipe", required=True)
    parser.add_argument("--seconds", type=float, default=6.0)
    parser.add_argument("--settle-ms", type=float, default=500.0,
                        help="a rect held this long ends a burst")
    parser.add_argument("--csv")
    args = parser.parse_args()

    f = open(args.pipe, "r+b", buffering=0)
    buffer = b""
    request = 0
    start = time.perf_counter()
    rows = []
    changes = []
    last = None
    end = start + args.seconds
    while time.perf_counter() < end:
        rect, buffer, request = sample(f, buffer, request)
        now = time.perf_counter() - start
        rows.append((now, rect))
        key = tuple(rect[k] for k in KEYS)
        if key != last:
            changes.append((now, dict(rect)))
            last = key
        time.sleep(0.003)

    if args.csv:
        with open(args.csv, "w", encoding="utf-8") as out:
            out.write("t," + ",".join(KEYS) + "\n")
            for t, r in rows:
                out.write(f"{t:.4f}," + ",".join(str(r[k]) for k in KEYS) + "\n")

    span = rows[-1][0] if rows else 0.0
    print(f"samples {len(rows)} over {span:.2f} s "
          f"({len(rows) / max(span, 1e-6):.0f}/s)")

    # Bursts: consecutive changes with the settle window not exceeded between
    # them. A burst of one change is a snap; more are intermediate rects.
    settle = args.settle_ms / 1000.0
    bursts = []
    for t, r in changes:
        if bursts and t - bursts[-1][-1][0] <= settle:
            bursts[-1].append((t, r))
        else:
            bursts.append([(t, r)])

    for i, burst in enumerate(bursts, 1):
        print(f"burst {i}: {len(burst)} state change(s) over "
              f"{burst[-1][0] - burst[0][0]:.3f} s (at {burst[0][0]:.3f} s)")
        for t, r in burst:
            print(f"  {t:7.3f} s  {describe(r)}")
        if len(burst) == 1:
            print("  verdict: snap - one rect, no intermediate geometry")
        else:
            print(f"  verdict: run - {len(burst) - 1} intermediate rect(s)")

    closed = ("area", 3840, "film", 3415, 1921)
    for _, r in changes:
        if (r["aw"], r["pw"], r["ph"]) not in ((3840, 3415, 1921), (3360, 3360, 1890)):
            print(f"WARNING: unexpected settled rect {describe(r)}")
    return 0


if __name__ == "__main__":
    sys.exit(main())
