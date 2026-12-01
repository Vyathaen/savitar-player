"""Numpy port of Assets/AdaptiveSharpen.glsl (bacondither 2021-10-17 port).

mpv cannot return an HDR framebuffer on this machine: every screenshot path
(`video` mode, `window` mode, `vo=image`) hands back an 8-bit SDR re-render, so
the PQ codes the pass actually works on are lost. This port applies the same
algorithm to real PQ frames instead, and `pq-sharpen.py` reports what it does
in nits.

Checked against real gpu-next output (curve_height 3.0, same 8-bit capture):
mean |sim - gpu| 0.109 codes while sharpening itself moved 0.168, p99 2.83,
correlation of the deltas 0.786. Good enough to rank the effect, not exact -
`dxdy()` uses central differences where the GPU uses `fwidth` quad derivatives.
"""

import numpy as np

CURVE_SLOPE = 0.5
L_COMPR_LOW = 0.167
D_COMPR_LOW = 0.250
SCALE_LIM = 0.1
SCALE_CS = 0.056

# PQ-normalised strength, matching UpscaleShaderService and the GLSL branch.
PQ_FLOOR = 0.4
PQ_KNEE_LOW = 0.2
PQ_KNEE_HIGH = 1.0
_M1 = 2610 / 16384
_M2 = 2523 / 4096 * 128
_C1 = 3424 / 4096
_C2 = 2413 / 4096 * 32
_C3 = 2392 / 4096 * 32


def pq_eotf(e):
    """ST 2084 EOTF: normalised PQ signal -> cd/m2."""
    ep = np.power(np.clip(e, 0.0, 1.0), 1.0 / _M2)
    num = np.maximum(ep - _C1, 0.0)
    den = np.maximum(_C2 - _C3 * ep, 1e-9)
    return 10000.0 * np.power(num / den, 1.0 / _M1)


def pq_strength_scale(nits):
    t = np.clip((nits - PQ_KNEE_LOW) / (PQ_KNEE_HIGH - PQ_KNEE_LOW), 0.0, 1.0)
    return PQ_FLOOR + (1.0 - PQ_FLOOR) * (t * t * (3.0 - 2.0 * t))

OFFSETS = [(0, 0), (-1, -1), (0, -1), (1, -1), (-1, 0),
           (1, 0), (-1, 1), (0, 1), (1, 1), (0, -2),
           (-2, 0), (2, 0), (0, 2), (0, 3), (1, 2),
           (-1, 2), (3, 0), (2, 1), (2, -1), (-3, 0),
           (-2, 1), (-2, -1), (0, -3), (1, -2), (-1, -2)]


def shift(image, dx, dy):
    """HOOKED_texOff at an integer offset, clamped at the frame edge."""
    out = np.empty_like(image)
    h, w = image.shape[:2]
    ys = np.clip(np.arange(h) + dy, 0, h - 1)
    xs = np.clip(np.arange(w) + dx, 0, w - 1)
    out[:] = image[ys][:, xs]
    return out


def gradients(image):
    """dxdy(): length(fwidth(vec3)) == per-channel |d/dx| + |d/dy|, combined."""
    gx = np.zeros_like(image)
    gy = np.zeros_like(image)
    gx[:, 1:-1] = (image[:, 2:] - image[:, :-2]) * 0.5
    gy[1:-1, :] = (image[2:, :] - image[:-2, :]) * 0.5
    total = np.abs(gx) + np.abs(gy)
    return np.sqrt((total ** 2).sum(axis=2))


def sat(x):
    return np.clip(x, 0.0, 1.0)


def apply_sharpen(rgb, curve_height, pq_normalized=False):
    """rgb: float array (h, w, 3) in the space the shader runs in.

    pq_normalized applies the PQ branch of the GLSL pass: the curve is scaled by
    the centre pixel's own luminance, so slider 100 measures level with SDR.
    """
    rgb = np.asarray(rgb, dtype=np.float64)
    c = [shift(rgb, dx, dy) for dx, dy in OFFSETS]
    e = [gradients(ci) for ci in c]

    def ct_luma(v):
        s = sat(v)
        return np.sqrt((s * s) @ np.array([0.2126, 0.7152, 0.0722]))

    luma = [ct_luma(ci) for ci in c]
    c0 = luma[0]

    blur = (2.0 * (luma[2] + luma[4] + luma[5] + luma[7])
            + (luma[1] + luma[3] + luma[6] + luma[8]) + 4.0 * luma[0]) / 16.0

    c_comp = sat(0.266666681 + 0.9 * np.exp2(blur * blur * -7.4))

    def b_diff(pix):
        return (blur - luma[pix]) ** 2

    edge = (1.38 * b_diff(0)
            + 1.15 * (b_diff(2) + b_diff(4) + b_diff(5) + b_diff(7))
            + 0.92 * (b_diff(1) + b_diff(3) + b_diff(6) + b_diff(8))
            + 0.23 * (b_diff(9) + b_diff(10) + b_diff(11) + b_diff(12))) * c_comp

    w1 = np.array([0.5, 1.0, 1.41421356237])
    w2 = np.array([0.86602540378, 1.0, 0.54772255751])
    dw = (w1[None, None, :] + (w2 - w1)[None, None, :]
          * sat(2.4 * edge - 0.82)[:, :, None]) ** 2

    modif_e0 = 3.0 * e[0] + 0.02 / 2.5

    def ratio(pix, comp):
        return np.minimum(modif_e0 / np.maximum(e[pix], 1e-12), dw[:, :, comp])

    card = np.broadcast_to(dw[:, :, 0], edge.shape).copy()
    weights = [ratio(1, 1), card.copy(), ratio(3, 1), card.copy(), card.copy(),
               ratio(6, 1), card.copy(), ratio(8, 1),
               ratio(9, 2), ratio(10, 2), ratio(11, 2), ratio(12, 2)]

    weights[0] = (np.maximum(np.maximum((weights[8] + weights[9]) / 4.0, weights[0]), 0.25) + weights[0]) / 2.0
    weights[2] = (np.maximum(np.maximum((weights[8] + weights[10]) / 4.0, weights[2]), 0.25) + weights[2]) / 2.0
    weights[5] = (np.maximum(np.maximum((weights[9] + weights[11]) / 4.0, weights[5]), 0.25) + weights[5]) / 2.0
    weights[7] = (np.maximum(np.maximum((weights[10] + weights[11]) / 4.0, weights[7]), 0.25) + weights[7]) / 2.0

    neg = np.zeros_like(edge)
    weightsum = np.zeros_like(edge)
    lowthrsum = np.zeros_like(edge)
    for pix in range(12):
        lowthr = sat(20.0 * 4.5 * c_comp * e[pix + 1] - 0.221)
        neg = neg + luma[pix + 1] * luma[pix + 1] * weights[pix] * lowthr
        weightsum = weightsum + weights[pix] * lowthr
        lowthrsum = lowthrsum + lowthr / 12.0

    neg_laplace = np.sqrt(neg / np.maximum(weightsum, 1e-12))
    curve = curve_height
    sharpen_val = curve / (curve * CURVE_SLOPE * edge + 0.625)
    sharpdiff = (c0 - neg_laplace) * (lowthrsum * sharpen_val + 0.01)

    low = luma[0].copy()
    high = luma[0].copy()
    for value in luma[1:]:
        low = np.minimum(low, value)
        high = np.maximum(high, value)

    min_dist = np.minimum(np.abs(high - c0), np.abs(c0 - low))
    min_dist = np.minimum(min_dist, SCALE_LIM * (1.0 - SCALE_CS) + min_dist * SCALE_CS)

    def soft_lim(v, s):
        s = np.maximum(s, 1e-9)
        r = np.abs(v / s)
        return sat(r * (27.0 + r * r) / (27.0 + 9.0 * r * r)) * s

    pos = np.maximum(sharpdiff, 0.0)
    negv = np.minimum(sharpdiff, 0.0)
    blended = (L_COMPR_LOW * pos + (1.0 - L_COMPR_LOW) * soft_lim(pos, min_dist)) - (
        D_COMPR_LOW * np.abs(negv) + (1.0 - D_COMPR_LOW) * soft_lim(negv, min_dist))

    sharpdiff_lim = sat(c0 + blended) - c0
    if pq_normalized:
        # The whole correction is scaled, not just the curve: the shader carries
        # a fixed +0.01 term that would otherwise keep sharpening near-black
        # even at curve 0.
        sharpdiff_lim = sharpdiff_lim * pq_strength_scale(pq_eotf(c0))
    return np.clip(rgb + sharpdiff_lim[:, :, None], 0.0, 1.0), sharpdiff_lim
