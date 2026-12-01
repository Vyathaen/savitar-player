"""ArtCNN's first-frame cost on the two gpu-api backends.

The player compiles ArtCNN's passes through libplacebo: GLSL -> HLSL -> DXBC via
D3DCompile on d3d11, one pass at a time on one core (measured 2026-11-27: 8
passes, ~14 s, mpv's process at exactly 1.00 core, the UI thread untouched).
This harness asks whether the vulkan backend compiles those passes cheaper,
and whether its cache is as effective on the second run.

It drives the bundled mpv directly (no player, no window management): a real
film, ArtCNN passed as --glsl-shaders, one screenshot as soon as the first frame
is up, then quit. The wall time therefore contains start-up, the compile and one
render; the same run without the shader gives the start-up floor to subtract.

    python bench/shadercache-backend.py
"""

import os
import shutil
import subprocess
import sys
import tempfile
import time

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
MPV = os.path.join(ROOT, "SavitarPlayer", "dist", "mpv", "mpv.com")
ARTCNN = os.path.join(ROOT, "SavitarPlayer", "Assets", "ArtCNN_C4F16.glsl")
FILM = os.path.join("D:/Downloads", "Fire Particles Background Video With Smoke Effect (1080p).mp4")
WIDTH, HEIGHT = 3840, 2160
BACKENDS = ["d3d11", "vulkan"]

LUA = """
local out = mp.get_opt("out")
mp.register_event("file-loaded", function()
  mp.add_timeout(0.3, function()
    mp.commandv("screenshot-to-file", out, "video")
    mp.commandv("quit")
  end)
end)
"""


def run(backend, shader, cache_dir, out_png, timeout=90):
    lua = os.path.join(cache_dir, "shot.lua")
    with open(lua, "w", encoding="utf-8") as handle:
        handle.write(LUA)
    if os.path.exists(out_png):
        os.remove(out_png)
    args = [
        MPV, "--no-config", "--vo=gpu-next", "--gpu-api=" + backend,
        "--gpu-shader-cache=yes", "--gpu-shader-cache-dir=" + os.path.join(cache_dir, "shaders"),
        "--hwdec=no", "--no-osc", "--no-osd-bar", "--osd-level=0", "--no-border",
        "--scale=lanczos", "--cscale=lanczos", "--dscale=lanczos",
        "--deband=yes", "--deband-iterations=1", "--deband-range=12",
        "--deband-threshold=40", "--deband-grain=0", "--dither=fruit",
        f"--geometry={WIDTH}x{HEIGHT}", "--force-window=yes", "--ontop=no",
        "--input-default-bindings=no", "--msg-level=all=error",
        "--screenshot-format=png", "--pause=yes",
        f"--script={lua}", f"--script-opts=out={out_png}",
    ]
    if shader:
        args.append("--glsl-shaders=" + ARTCNN)
    started = time.perf_counter()
    subprocess.run(args + [FILM], capture_output=True, timeout=timeout)
    elapsed = time.perf_counter() - started
    shaders = os.path.join(cache_dir, "shaders")
    count = len([n for n in os.listdir(shaders) if n.startswith("shader_")]) if os.path.isdir(shaders) else 0
    size = sum(os.path.getsize(os.path.join(shaders, n)) for n in os.listdir(shaders)) if count else 0
    return elapsed, count, size, os.path.exists(out_png)


def main():
    if not os.path.exists(MPV):
        sys.exit("bundled mpv not found: " + MPV)
    print(f"film {os.path.basename(FILM)} at {WIDTH}x{HEIGHT}, first frame to screenshot\n")
    print(f"{'backend':9} {'shader':7} {'run':6} {'cache':6} {'seconds':9} {'cache objects':14} {'cache size'}")
    for backend in BACKENDS:
        for shader in (False, True):
            cache_dir = tempfile.mkdtemp(prefix=f"artcnn-{backend}-{'on' if shader else 'off'}-")
            out_png = os.path.join(cache_dir, "shot.png")
            try:
                for label in ("cold", "warm"):
                    seconds, count, size, wrote = run(backend, shader, cache_dir, out_png)
                    print(f"{backend:9} {('on' if shader else 'off'):7} {label:6} "
                          f"{('yes' if count else '-'):6} {seconds:8.2f}s {count:14} "
                          f"{size / 1e6:6.2f} MB{'  no screenshot!' if not wrote else ''}")
            finally:
                shutil.rmtree(cache_dir, ignore_errors=True)


if __name__ == "__main__":
    main()
