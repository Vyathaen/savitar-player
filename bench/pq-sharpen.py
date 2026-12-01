"""What adaptive-sharpen does to a PQ (HDR) signal, measured in nits.

    dist\\ffmpeg\\ffmpeg.exe -ss 32 -i "<hdr file>" -frames:v 1 `
        -pix_fmt yuv444p10le -f rawvideo frame.yuv
    python bench/pq-sharpen.py frame.yuv 25 50 100

The pass is an OUTPUT hook, so under HDR passthrough it runs on the PQ-encoded
R'G'B' values that go to the panel. This applies the same GLSL algorithm
(`adaptive-sharpen-sim.py`) to a real PQ frame and to the same content
tone-mapped into an SDR gamma-2.2/300-nit encode, and reports the change in
absolute nits, in PQ codes, and in local contrast per luminance band.

Decoding matters: BT.2020 non-constant-luminance applies its matrix to the
PQ-encoded R'G'B' codes, not to linear light. Decoding chroma as if it were
PQ light gives a flat ~45 nits in every band and is silently wrong.
"""

import os
import sys

import numpy as np

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import importlib.util

_spec = importlib.util.spec_from_file_location(
    "sharpen_sim", os.path.join(os.path.dirname(os.path.abspath(__file__)), "adaptive-sharpen-sim.py"))
S = importlib.util.module_from_spec(_spec)
_spec.loader.exec_module(S)

M1 = 2610 / 16384
M2 = 2523 / 4096 * 128
C1 = 3424 / 4096
C2 = 2413 / 4096 * 32
C3 = 2392 / 4096 * 32
LMAX = 10000.0


def pq_eotf(e):
    e = np.clip(e, 0.0, 1.0)
    ep = np.power(e, 1.0 / M2)
    num = np.maximum(ep - C1, 0.0)
    den = C2 - C3 * ep
    return LMAX * np.power(np.maximum(num / np.maximum(den, 1e-9), 0.0), 1.0 / M1)


def luma_nits(rgb):
    r, g, b = (pq_eotf(rgb[:, :, i]) for i in range(3))
    return 0.2627 * r + 0.6780 * g + 0.0593 * b


def sdr_luma_nits(rgb):
    lin = np.power(np.clip(rgb, 0, 1), 2.2) * 300.0
    return 0.2126 * lin[:, :, 0] + 0.7152 * lin[:, :, 1] + 0.0722 * lin[:, :, 2]


def load_yuv444_10(path, width, height):
    yuv = np.fromfile(path, dtype=np.uint16).reshape(3, height, width).astype(np.float64)
    y = (yuv[0] - 64.0) / 876.0
    cb = (yuv[1] - 512.0) / 448.0
    cr = (yuv[2] - 512.0) / 448.0
    r = y + 1.4746 * cr
    b = y + 1.8814 * cb
    g = (y - 0.2627 * r - 0.0593 * b) / 0.6780
    return np.clip(np.dstack([r, g, b]), 0.0, 1.0)


BANDS = [(0.0, 1.0), (1.0, 5.0), (5.0, 20.0), (20.0, 100.0),
         (100.0, 300.0), (300.0, 10000.0)]


def band_row(base, out, base_lum, out_lum, lo, hi):
    mask = (base_lum >= lo) & (base_lum < hi)
    if mask.sum() < 500:
        return None
    a, b = base_lum[mask].mean(), out_lum[mask].mean()
    codes = np.abs(out - base).max(axis=2)[mask] * 1023.0
    return mask.sum(), a, b, (b / a - 1) * 100, codes.mean(), np.percentile(codes, 99)


def flat_noise(img, lum, lo, hi, window=5):
    """Mean local standard deviation over flat areas inside a band."""
    from numpy.lib.stride_tricks import sliding_window_view
    mask = (lum >= lo) & (lum < hi)
    inside = np.zeros_like(lum, dtype=bool)
    inside[1:-1, 1:-1] = mask[1:-1, 1:-1]
    pad = np.pad(img.mean(axis=2), window // 2, mode="edge")
    std = sliding_window_view(pad, (window, window)).std(axis=(2, 3))
    inside_pad = np.pad(inside, window // 2, mode="constant", constant_values=False)
    std = std * sliding_window_view(inside_pad, (window, window)).all(axis=(2, 3))
    sel = mask & (std > 0)
    if sel.sum() < 1000:
        return None, 0
    return std[sel].mean() * 1023.0, sel.sum()


def main():
    if len(sys.argv) < 2:
        print(__doc__)
        return 2
    path = sys.argv[1]
    rest = sys.argv[2:]
    width, height = 1920, 1080
    if "--size" in rest:
        i = rest.index("--size")
        width, height = (int(v) for v in rest[i + 1].lower().split("x"))
        del rest[i:i + 2]
    match_pq = "--match-pq" in rest
    if match_pq:
        rest.remove("--match-pq")
    sliders = [int(a) for a in rest] or [25, 50, 100]
    pq = load_yuv444_10(path, width, height)
    active = pq.max(axis=(1, 2)) > 1e-4
    if active.any():
        rows = np.where(active)[0]
        pq = pq[rows[0]:rows[-1] + 1]

    lin = np.dstack([pq_eotf(pq[:, :, i]) for i in range(3)])
    lum_pq = luma_nits(pq)
    sdr = np.power(np.clip(lin / 300.0, 0, 1), 1 / 2.2)
    lum_sdr = sdr_luma_nits(sdr)
    print("frame %s: %dx%d active, PQ mean %.2f nits p95 %.1f max %.0f" % (
        path, pq.shape[1], pq.shape[0], lum_pq.mean(), np.percentile(lum_pq, 95), lum_pq.max()))

    for slider in sliders:
        curve = slider / 100.0 * 3.0
        out_pq, _ = S.apply_sharpen(pq, curve, pq_normalized=match_pq)
        out_sdr, _ = S.apply_sharpen(sdr, curve)
        lp, ls = luma_nits(out_pq), sdr_luma_nits(out_sdr)
        unit = "PQ-normalised" if match_pq else "same curve"
        print("\n=== slider %d (curve_height %.2f, %s) ===" % (slider, curve, unit))
        print("%-14s%9s%24s%14s%24s%14s" % ("band (nits)", "PQ px", "PQ nits", "PQ code|d|",
                                           "SDR nits", "SDR code|d|"))
        for lo, hi in BANDS:
            rp = band_row(pq, out_pq, lum_pq, lp, lo, hi)
            rs = band_row(sdr, out_sdr, lum_sdr, ls, lo, hi)
            if rp is None and rs is None:
                continue
            label = "%.0f-%s" % (lo, "up" if hi > 9999 else "%.0f" % hi)
            pqtxt = "%9.2f->%8.2f%+8.1f%%" % (rp[1], rp[2], rp[3]) if rp else ""
            sdrtxt = "%9.2f->%8.2f%+8.1f%%" % (rs[1], rs[2], rs[3]) if rs else ""
            print("%-14s%9s%24s%14.2f%24s%14.2f" % (
                label, rp[0] if rp else 0, pqtxt, rp[4] if rp else 0,
                sdrtxt, rs[4] if rs else 0))

        print("\n  local contrast (5x5 std) over flat areas, PQ codes:")
        for lo, hi in ((0.0, 1.0), (1.0, 5.0), (5.0, 20.0), (20.0, 100.0)):
            a, n = flat_noise(pq, lum_pq, lo, hi)
            b, _ = flat_noise(out_pq, lum_pq, lo, hi)
            if a:
                print("    %g-%g nits  %6.2f -> %6.2f codes (%+6.1f%%)  over %d px" % (
                    lo, hi, a, b, b / a * 100 - 100, n))
        print("  same windows, SDR gamma2.2 encode, 8-bit codes:")
        for lo, hi in ((0.0, 1.0), (1.0, 5.0), (5.0, 20.0), (20.0, 100.0)):
            a, n = flat_noise(sdr, lum_sdr, lo, hi)
            b, _ = flat_noise(out_sdr, lum_sdr, lo, hi)
            if a:
                print("    %g-%g nits  %6.2f -> %6.2f codes (%+6.1f%%)  over %d px" % (
                    lo, hi, a, b, b / a * 100 - 100, n))
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
