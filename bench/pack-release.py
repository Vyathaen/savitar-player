import os
import re
import subprocess
import zipfile

# The portable copy of the player. It lives in the project root beside the
# setup, so a release round produces one folder holding both assets (2026-11-30;
# it used to be written inside `SavitarPlayer\`, one level away from the setup).
root = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
src = os.path.join(root, "SavitarPlayer", "dist")

# Read the version rather than repeating it: the setup takes its own from the
# same place, and two hardcoded numbers drift the day one is bumped.
with open(os.path.join(root, "SavitarPlayer", "SavitarPlayer.csproj"), encoding="utf-8") as f:
    match = re.search(r"<Version>([^<]+)</Version>", f.read())
if not match:
    raise SystemExit("no <Version> in SavitarPlayer.csproj")
version = match.group(1)

# The beta lags the tree on purpose (2026-12-01): `dev` is where a change is
# tested, and `dist` only becomes the tree's build when a round is promoted. The
# zip's name comes from the csproj and its bytes from `dist`, so the two disagree
# the moment the publish step is skipped - read the exe's own file version and
# stop rather than shipping a zip named for a version it does not contain.
dist_exe = os.path.join(src, "SavitarPlayer.exe")
if not os.path.exists(dist_exe):
    raise SystemExit("no SavitarPlayer.exe in dist - publish the tree into dist first")
dist_version = subprocess.run(
    [
        "powershell",
        "-NoProfile",
        "-Command",
        "(Get-Item -LiteralPath '%s').VersionInfo.FileVersion" % dist_exe,
    ],
    capture_output=True,
    text=True,
).stdout.strip()
if dist_version.split(".")[:3] != version.split(".")[:3]:
    raise SystemExit(
        "dist carries %s, the tree is %s - publish the tree into dist first"
        % (dist_version or "no readable version", version)
    )

# An override exists so the packaging rules can be exercised without replacing
# the zip a download page already publishes a hash for.
dst = os.environ.get("SAVITAR_ZIP_OUT") or os.path.join(root, f"SavitarPlayer-{version}-win-x64.zip")

# Nothing that is generated at play time ships. The frame-generation script in
# particular is written beside mpv.exe and embeds absolute paths (the compute
# pack, the model), so a packaged copy is a stale script carrying the builder's
# machine - and it was in every zip until 0.50.42.
SKIP_SUFFIXES = (".vpy",)

# Downloaded packs never ship. `packages\` is where the compute pack, the
# speech model and the translation model land; `compute-pack\` is the older
# location the player still looks in. A dev copy with a 4.4 GB pack beside the
# executable must not turn the release zip into a 4.7 GB one - the packs live
# in Vyathaen/rife-torch-pack, and the player fetches them on request
# (0.60.70 follow-up).
SKIP_DIRS = ("packages", "compute-pack")


def pack_relative(rel):
    """True for anything under a downloaded-pack folder."""
    return any(rel == d or rel.startswith(d + "/") for d in SKIP_DIRS)


if os.path.exists(dst):
    os.remove(dst)
count = 0
skipped = []
pruned = []
with zipfile.ZipFile(dst, "w", zipfile.ZIP_DEFLATED) as z:
    for walk_root, dirs, files in os.walk(src):
        # Cut the pack folders at the top level so their ~15,000 files are
        # never walked, and so the reason is printed rather than silently lost.
        if os.path.normpath(walk_root) == os.path.normpath(src):
            for d in list(dirs):
                if d in SKIP_DIRS:
                    dirs.remove(d)
                    pruned.append(d)
        for f in files:
            p = os.path.join(walk_root, f)
            rel = os.path.relpath(p, src).replace("\\", "/")
            if pack_relative(rel):
                pruned.append(rel)
                continue
            if rel.endswith(SKIP_SUFFIXES):
                skipped.append(rel)
                continue
            z.write(p, rel)
            count += 1
with zipfile.ZipFile(dst) as z:
    bad = z.testzip()
    left = [n for n in z.namelist() if n.endswith(SKIP_SUFFIXES)]
    if left:
        raise SystemExit("generated files are still packaged: " + ", ".join(left))
    packed = [n for n in z.namelist() if pack_relative(n)]
    if packed:
        raise SystemExit("downloaded packs are still packaged: " + ", ".join(packed[:5]))
print("zip", dst)
print("entries", count, "testzip", bad)
