# Build the CUDA half of the compute pack: a venv with torch's official Windows
# CUDA wheel plus vsrife, laid out exactly like bench/_build/rocm so that
# bench/pack-compute.py --engine cuda can package it.
#
# Why cu130 and not the newest-looking index: GitHub caps a release asset at
# 2 GiB and the pack must be ONE file (zips ~65 % of the raw site-packages).
# The cp312 Windows wheels measure
#   2.6.0+cu124  2,532,302,369   (too big)
#   2.9.1+cu126  2,584,508,946   (too big)
#   2.9.0+cu129  3,062,478,305   (too big)
#   2.9.1+cu130  1,862,081,240   (pack 1.78 GiB)
#   2.14.1+cu130 1,990,608,063   (pack 1.90 GiB - what ships)
#   2.15.0+cu132 2,108,273,925   (pack would pass 2 GiB: 2.15 is not shippable)
# so a CUDA 13.0 wheel is what fits; 2.15 moved its CUDA wheels to cu132/cu134
# only, and cu130 stops at 2.14.1. CUDA 13 needs a 580-series (or newer) driver
# and Turing (sm_75) or newer silicon.
#
# vsrife: 5.7.0 declares torch>=2.10.0, which 2.14.1 satisfies - the same
# version as the ROCm pack, with the same RIFE 4.25 network code.
#
#   pwsh -NoProfile bench/setup-cuda-pack.ps1
#
# Writes: bench/_build/cuda/venv/Lib/site-packages (+ added.txt)

param(
    [string]$Root = (Join-Path $PSScriptRoot "_build/cuda"),
    [string]$RocmRoot = (Join-Path $PSScriptRoot "_build/rocm"),
    [string]$Python = "$env:LOCALAPPDATA\Programs\Python\Python312\python.exe",
    [string]$IndexUrl = "https://download.pytorch.org/whl/cu130",
    [string]$Torch = "torch==2.14.1+cu130",
    [string]$Vsrife = "vsrife==5.7.0",
    [string]$Numpy = "numpy==2.5.5"
)

$ErrorActionPreference = "Stop"
$venv = Join-Path $Root "venv"
$py = Join-Path $venv "Scripts\python.exe"
$site = Join-Path $venv "Lib\site-packages"
$rocmSite = Join-Path $RocmRoot "venv\Lib\site-packages"
$rocmAdded = Join-Path $RocmRoot "added.txt"

if (-not (Test-Path $Python)) { throw "no Python 3.12 at $Python - the pack must be cp312 to match the player's interpreter" }
New-Item -ItemType Directory -Force -Path $Root | Out-Null

if (-not (Test-Path $py)) {
    Write-Host "creating venv $venv"
    & $Python -m venv $venv
    if ($LASTEXITCODE -ne 0) { throw "venv creation failed" }
}

Write-Host "installing $Torch from $IndexUrl (1.99 GB, several minutes)"
& $py -m pip install --disable-pip-version-check --no-input --index-url $IndexUrl $Torch
if ($LASTEXITCODE -ne 0) { throw "torch install failed" }

# vsrife's deps by hand: its own metadata pulls vapoursynth, which the pack
# deliberately excludes (the player ships a version-matched one).
Write-Host "installing numpy/requests/tqdm/typing_extensions + $Vsrife"
& $py -m pip install --disable-pip-version-check --no-input $Numpy requests tqdm typing_extensions
if ($LASTEXITCODE -ne 0) { throw "dependency install failed" }
& $py -m pip install --disable-pip-version-check --no-input --no-deps $Vsrife
if ($LASTEXITCODE -ne 0) { throw "vsrife install failed" }

# The player's bundled interpreter is trimmed: it lacks these stdlib extension
# modules and libcrypto/libssl. The ROCm venv has byte-identical copies (same
# Python 3.12 build) at the root of its site-packages, so reuse that exact set
# and the same assert list the packaging step checks.
if (-not (Test-Path $rocmAdded)) { throw "no added.txt at $rocmAdded" }
$extras = (Get-Content $rocmAdded -Raw) -split '\s+' | Where-Object { $_ }
$missingSource = @()
foreach ($name in $extras) {
    $src = Join-Path $rocmSite $name
    if (-not (Test-Path $src)) { $missingSource += $name; continue }
    Copy-Item $src (Join-Path $site $name) -Force
}
if ($missingSource) { throw "extras missing from the ROCm venv: $($missingSource -join ', ')" }
Copy-Item $rocmAdded (Join-Path $Root "added.txt") -Force
Copy-Item (Join-Path $RocmRoot "probe.py") (Join-Path $Root "probe.py") -Force

# The 4.25 weights are the network the player asks for; every other pkl in
# vsrife/models is a zero-byte placeholder whose presence with auto_download=True
# crashes the bundled interpreter, so they are deleted here and skipped by the
# packaging step.
#
# vsrife ships the placeholders, not the weights: the ROCm venv already holds
# the real 24.6 MB 4.25 checkpoint, and `vsrife/IFNet_HDv3_v4_25.py` is
# byte-identical between 5.6.0 and 5.7.0, so the same bytes are correct for
# both packs instead of a second download.
$model = Join-Path $site "vsrife\models\flownet_v4.25.pkl"
$sourceModel = Join-Path $rocmSite "vsrife\models\flownet_v4.25.pkl"
if (-not (Test-Path $model) -or (Get-Item $model).Length -lt 20MB) {
    if (-not (Test-Path $sourceModel)) {
        throw "no real flownet_v4.25.pkl at $model or $sourceModel - fetch it with a normal Python first"
    }
    Copy-Item $sourceModel $model -Force
    Write-Host "copied 4.25 weights from the ROCm venv"
}
Get-ChildItem (Join-Path $site "vsrife\models") -Filter *.pkl |
    Where-Object { $_.Length -eq 0 } | Remove-Item -Force

# `import vsrife` needs vapoursynth, which the pack deliberately omits (the
# player ships it), so the check stubs that one module and then proves the
# weights really are the 4.25 network: every parameter present, and the only
# unexpected tensors are the checkpoint's training-only teacher/caltime blocks.
Write-Host "smoke: torch import + 4.25 weights against the packaged IFNet"
$probe = @"
import sys, types, pathlib, torch
sys.modules['vapoursynth'] = types.ModuleType('vapoursynth')
from vsrife.IFNet_HDv3_v4_25 import IFNet
net = IFNet()
pkl = pathlib.Path(r'$site') / 'vsrife' / 'models' / 'flownet_v4.25.pkl'
sd = torch.load(pkl, map_location='cpu', weights_only=True)
sd = {k[len('module.'):] if k.startswith('module.') else k: v for k, v in sd.items()}
res = net.load_state_dict(sd, strict=False)
assert not res.missing_keys, res.missing_keys
assert len(sd) == 198, len(sd)
print('torch', torch.__version__, 'cuda', torch.version.cuda, 'missing', len(res.missing_keys), 'training-only extras', len(res.unexpected_keys))
"@
& $py -c $probe
if ($LASTEXITCODE -ne 0) { throw "weights smoke failed" }

$du = (Get-ChildItem $site -Recurse -File | Measure-Object -Property Length -Sum).Sum
Write-Host ("site-packages {0:N0} bytes - now run: uv run python bench/pack-compute.py --engine cuda" -f $du)
