"""Score generated frames against real reference frames.

    python bench/metrics.py <reference-dir> <generated-dir>

Both folders hold PNGs of the same size, matched by sorted file name. Reports
PSNR, an 8x8-block SSIM over luma, and MAE, plus a warning when a generated
frame is bit-identical to its reference (a passthrough/fallback path rather
than interpolation).

Uses numpy and Pillow when available; falls back to a pure-Python path that is
much slower but needs nothing installed.
"""

import sys
from pathlib import Path

try:
    from PIL import Image
except ImportError:  # pragma: no cover
    print("Pillow is required: python -m pip install pillow")
    raise SystemExit(2)


def load_luma(path):
    image = Image.open(path).convert("RGB")
    width, height = image.size
    data = image.tobytes()

    try:
        import numpy as np

        rgb = np.frombuffer(data, dtype=np.uint8).reshape(height, width, 3).astype(np.float64)
        luma = 0.2126 * rgb[:, :, 0] + 0.7152 * rgb[:, :, 1] + 0.0722 * rgb[:, :, 2]
        return luma, np.frombuffer(data, dtype=np.uint8)
    except ImportError:
        rgb = memoryview(data)
        luma = [[0.0] * width for _ in range(height)]
        for y in range(height):
            row = y * width * 3
            for x in range(width):
                i = row + x * 3
                luma[y][x] = 0.2126 * rgb[i] + 0.7152 * rgb[i + 1] + 0.0722 * rgb[i + 2]
        return luma, data


def ssim_block(a, b, np):
    """Mean SSIM over 8x8 blocks, the same shape used in the recorded runs."""
    height, width = a.shape
    block = 8
    c1, c2 = (0.01 * 255) ** 2, (0.03 * 255) ** 2
    total = 0.0
    count = 0
    for y in range(0, height - block + 1, block):
        for x in range(0, width - block + 1, block):
            pa = a[y:y + block, x:x + block]
            pb = b[y:y + block, x:x + block]
            mu_a, mu_b = pa.mean(), pb.mean()
            var_a, var_b = pa.var(), pb.var()
            cov = ((pa - mu_a) * (pb - mu_b)).mean()
            total += ((2 * mu_a * mu_b + c1) * (2 * cov + c2)) / (
                (mu_a ** 2 + mu_b ** 2 + c1) * (var_a + var_b + c2))
            count += 1
    return total / max(1, count)


def main():
    if len(sys.argv) != 3:
        print(__doc__)
        return 2

    ref_dir, out_dir = Path(sys.argv[1]), Path(sys.argv[2])
    refs = sorted(ref_dir.glob("*.png"))
    outs = sorted(out_dir.glob("*.png"))
    if not refs or len(refs) != len(outs):
        print(f"need matching counts: {len(refs)} references, {len(outs)} generated")
        return 1

    try:
        import numpy as np
    except ImportError:
        np = None

    total_mse = 0.0
    total_abs = 0.0
    total_ssim = 0.0
    pixels = 0
    identical = 0

    for ref_path, out_path in zip(refs, outs):
        ref, ref_bytes = load_luma(ref_path)
        out, out_bytes = load_luma(out_path)
        if np is not None:
            if ref.shape != out.shape:
                print(f"size mismatch: {ref_path.name}")
                return 1
            if ref_bytes.tobytes() == out_bytes.tobytes():
                identical += 1
            diff = ref - out
            total_mse += float((diff ** 2).sum())
            total_abs += float(abs(diff).sum())
            total_ssim += ssim_block(ref, out, np)
            pixels += ref.size
        else:
            for y in range(len(ref)):
                for x in range(len(ref[0])):
                    d = ref[y][x] - out[y][x]
                    total_mse += d * d
                    total_abs += abs(d)
                    pixels += 1

    mse = total_mse / max(1, pixels)
    psnr = float("inf") if mse <= 0 else 10.0 * __import__("math").log10((255.0 ** 2) / mse)
    print(f"frames   : {len(refs)}")
    print(f"PSNR     : {psnr:.2f} dB")
    print(f"MAE      : {total_abs / max(1, pixels):.2f}")
    if np is not None:
        print(f"SSIM     : {total_ssim / len(refs):.6f}")
    print(f"identical: {identical} frame(s) exactly equal to the reference")
    if identical:
        print("WARNING: identical frames mean passthrough or a fallback path, not interpolation.")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
