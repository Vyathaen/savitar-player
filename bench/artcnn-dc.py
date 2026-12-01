"""ArtCNN's DC response on a PQ (HDR) signal, from its own weights.

ArtCNN is a subpixel CNN: it reads the LUMA plane at 1x, writes a 2x luma
plane, and runs six convolutions. Under HDR passthrough that LUMA plane is
still PQ-encoded, so a level shift in the network would shift the PQ signal
before libplacebo's colour management. mpv cannot hand back the HDR
framebuffer, so this evaluates the network's response to a **constant field**
from the weights in Assets/ArtCNN_C4F16.glsl. For a flat patch every 3x3 tap
is the same, which makes the six convolutions an exact per-code gain curve
without simulating the spatial pass.

What this measures: the network's level response f(L) for each of the four 2x
subpixels. f(L) == L means the upscaler preserves PQ levels. What it does not
measure: edge ringing or local contrast, which need the spatial pass.

    python bench/artcnn-dc.py
    python bench/artcnn-dc.py "$env:TEMP/killer-frame.yuv" 3840 2160
"""

import os
import re
import sys

import numpy as np

REPO = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
SHADER = os.path.join(REPO, "SavitarPlayer", "Assets", "ArtCNN_C4F16.glsl")

# PQ constants (SMPTE ST 2084).
M1 = 2610.0 / 16384.0
M2 = 2523.0 / 32.0
C1 = 3424.0 / 4096.0
C2 = 2413.0 / 128.0
C3 = 2392.0 / 128.0


def pq_to_nits(code):
    """10-bit code (0..1023) -> absolute nits."""
    e = np.clip(code / 1023.0, 0.0, 1.0) ** (1.0 / M2)
    y = np.maximum(e - C1, 0.0) / (C2 - C3 * e)
    return 10000.0 * y ** (1.0 / M1)


NUMBER = r"[-+]?(?:\d+\.?\d*|\.\d+)(?:[eE][-+]?\d+)?"


def _vals(text):
    return np.array([float(v) for v in re.findall(NUMBER, text)], dtype=np.float64)


def _mat(text):
    # GLSL mat4(a,b,c,d, e,f,g,h, ...) lists columns first.
    return _vals(text).reshape(4, 4).T


def parse_layers(path):
    text = open(path, encoding="utf-8").read()
    blocks = text.split("//!DESC ")[1:]
    layers = []
    for raw in blocks:
        header = raw.splitlines()[0].strip()
        binds = re.findall(r"//!BIND (\w+)", raw)
        save = re.search(r"//!SAVE (\w+)", raw)
        bias = {}
        for name, body in re.findall(r"V4 (result\d+) = V4\(([^)]*)\)", raw):
            bias[name] = _vals(body)
        terms = re.findall(
            r"(result\d+) \+= (M4|V4)\(([^)]*)\) \* (inp_\d_\d_\d);", raw)
        layers.append({
            "name": header,
            "binds": binds,
            "save": save.group(1) if save else None,
            "relu": "ReLU" in header,
            "bias": bias,
            "terms": terms,
        })
    return layers


def scan_terms(layer):
    """(out_group, in_group) -> summed 3x3 weight, plus scalar-V4 terms."""
    scalar = {}
    mats = {}
    for name, kind, body, tap in layer["terms"]:
        out = int(name[6:])
        in_group = int(tap.split("_")[1])
        if kind == "V4":
            scalar[out] = scalar.get(out, 0.0) + _vals(body)
        else:
            key = (out, in_group)
            mats[key] = mats.get(key, 0.0) + _mat(body)
    return scalar, mats


def apply_layer(layer, groups, scalar_input=None):
    """groups: list of 4 V4 input groups (the 2x subpixels)."""
    scalar, mats = scan_terms(layer)
    out = {}
    for name, bias in layer["bias"].items():
        g = int(name[6:])
        value = bias.copy()
        if g in scalar:
            value = value + scalar[g] * scalar_input
        for k, x in enumerate(groups):
            m = mats.get((g, k))
            if m is not None:
                value = value + m @ x
        if layer["relu"]:
            value = np.maximum(value, 0.0)
        out[g] = value
    return [out[g] for g in sorted(out)]


class ArtCnnDc:
    def __init__(self, path=SHADER):
        self.layers = parse_layers(path)
        names = [layer["name"] for layer in self.layers]
        if any("Depth-To-Space" in n for n in names):
            self.layers = [l for l in self.layers if "Depth-To-Space" not in l["name"]]
        if len(self.layers) != 7:
            raise RuntimeError("expected 7 convolution layers, got %d" % len(self.layers))

    def response(self, code):
        """One PQ code (0..1) -> four subpixel luma values."""
        # Layer 1: 1 scalar input -> four V4 groups, one per 2x subpixel.
        x0 = apply_layer(self.layers[0], [], scalar_input=code)
        groups = x0
        for layer in self.layers[1:5]:
            groups = apply_layer(layer, groups)
        # Layer 5 has no ReLU and names only conv2d_5.
        groups5 = apply_layer(self.layers[5], groups)
        # Layer 6 adds the layer-1 skip (conv2d) to conv2d_5, then 4 outputs.
        skip = apply_layer(self.layers[6], [x0[i] + groups5[i] for i in range(4)])
        return np.clip(skip[0], 0.0, 1.0)


def main():
    args = sys.argv[1:]
    model = ArtCnnDc()
    print("layers:", ", ".join(l["name"] for l in model.layers))
    codes = [0.0, 0.01, 0.02, 0.05, 0.10, 0.20, 0.30, 0.40,
             0.50, 0.60, 0.70, 0.80, 0.90, 0.95, 1.0]
    print("\nPQ code response (code 0..1), four subpixels:")
    print(" in      out0      out1      out2      out3    dmax(codes)")
    for code in codes:
        out = model.response(code)
        d = np.max(np.abs(out - code)) * 1023.0
        print("%.3f  %8.5f  %8.5f  %8.5f  %8.5f  %8.3f" % (
            code, out[0], out[1], out[2], out[3], d))

    if args:
        path = args[0]
        width = int(args[1])
        height = int(args[2])
        # 10-bit 4:4:4 planar from ffmpeg -pix_fmt yuv444p10le: Y, U, V.
        # ffmpeg pads 10-bit samples into little-endian 16-bit words, so the
        # word already is the 0..1023 code -- do not shift it again.
        raw = np.fromfile(path, dtype="<u2")
        y = raw[: width * height].reshape(height, width)
        luma = y.astype(np.float64) / 1023.0
        out = np.empty_like(luma)
        # The four subpixels differ by at most a code or so; use subpixel 0 for
        # the per-level map and report the spread separately.
        lut = np.array([model.response(c / 1023.0)[0] for c in range(1024)])
        out = lut[np.clip(y, 0, 1023)]
        delta = (out - luma) * 1023.0
        bands = [
            ("0-1 nit", (pq_to_nits(luma * 1023.0) < 1.0)),
            ("1-5", (pq_to_nits(luma * 1023.0) >= 1.0) & (pq_to_nits(luma * 1023.0) < 5.0)),
            ("5-20", (pq_to_nits(luma * 1023.0) >= 5.0) & (pq_to_nits(luma * 1023.0) < 20.0)),
            ("20-100", (pq_to_nits(luma * 1023.0) >= 20.0) & (pq_to_nits(luma * 1023.0) < 100.0)),
            ("100-300", (pq_to_nits(luma * 1023.0) >= 100.0) & (pq_to_nits(luma * 1023.0) < 300.0)),
            ("300+", pq_to_nits(luma * 1023.0) >= 300.0),
        ]
        print("\n%s  %dx%d  mean|d|=%.3f codes  max|d|=%.3f codes" % (
            os.path.basename(path), width, height, np.abs(delta).mean(), np.abs(delta).max()))
        print("band        pixels      mean d(codes)  mean d(nits)")
        before = pq_to_nits(luma * 1023.0)
        after = pq_to_nits(out * 1023.0)
        for name, mask in bands:
            n = int(mask.sum())
            if n == 0:
                continue
            print("%-10s %10d  %+12.3f  %+12.4f" % (
                name, n, delta[mask].mean(), (after[mask] - before[mask]).mean()))


if __name__ == "__main__":
    main()
