# Publish the compute packs to the PUBLIC release repo.
#
# The repo is public and carries only third-party binaries, so the assets are
# public too: testers and the player's download button fetch them with a plain
# HTTPS GET, no token anywhere. NEVER point this at a repo holding player code -
# see the rule in AGENTS.md.
#
#   winget install --id GitHub.cli
#   gh auth login                      # or: $env:GITHUB_TOKEN = "..." (repo scope)
#   pwsh -NoProfile bench/upload-compute-pack.ps1
#
# Each pack is ONE asset (GitHub caps an asset at 2 GiB); bench/pack-compute.py
# refuses to build something larger. Every upload is checked against the
# manifest's sha256 before it leaves the machine.

param(
    [string]$Tag = "pack-2026-11-25",
    [string]$Title = "Compute packs: ROCm 10.2 (AMD) and CUDA 13 (NVIDIA)",
    [string]$Dir = (Join-Path $PSScriptRoot "release"),
    [string]$Repo = "Vyathaen/rife-torch-pack",
    [string[]]$Engines = @("rocm", "cuda")
)

$ErrorActionPreference = "Stop"

if (-not (Get-Command gh -ErrorAction SilentlyContinue)) {
    throw @"
gh is not installed. Either install it (`winget install --id GitHub.cli`) and run
`gh auth login`, or upload the zips and manifests by hand at
https://github.com/$Repo/releases/new (tag $Tag) - they are a handful of files.
"@
}

$auth = gh auth status 2>&1
if ($LASTEXITCODE -ne 0) { throw "gh is not signed in:`n$auth" }

$assets = @()
foreach ($engine in $Engines) {
    $manifestPath = Join-Path $Dir "compute-pack-$engine*.manifest.json"
    $manifestFile = Get-ChildItem $manifestPath -ErrorAction SilentlyContinue | Select-Object -First 1
    if (-not $manifestFile) { throw "no manifest for $engine in $Dir - run bench/pack-compute.py --engine $engine" }
    $manifest = Get-Content $manifestFile.FullName -Raw | ConvertFrom-Json
    $zip = Join-Path $Dir $manifest.asset
    if (-not (Test-Path $zip)) { throw "missing $($manifest.asset)" }
    $actual = (Get-FileHash $zip -Algorithm SHA256).Hash.ToLowerInvariant()
    if ($actual -ne $manifest.zip_sha256) { throw "$($manifest.asset) does not match the manifest hash" }
    if ((Get-Item $zip).Length -ge 2GB) { throw "$($manifest.asset) is at or over GitHub's 2 GiB asset cap" }
    $assets += $zip
    $assets += $manifestFile.FullName
}

$lines = @(
    "Optional PyTorch RIFE compute packs for the frame-interpolation engine.",
    "",
    "| pack | vendor | runtime | size | status |",
    "|---|---|---|---|---|"
)
foreach ($engine in $Engines) {
    $mf = Get-ChildItem (Join-Path $Dir "compute-pack-$engine*.manifest.json") | Select-Object -First 1
    $m = Get-Content $mf.FullName -Raw | ConvertFrom-Json
    $status = if ($m.measured) { "measured: $($m.measured)" } else { "**not measured** - $($m.unmeasured)" }
    $lines += "| ``$($m.asset)`` | $($m.vendor) | $($m.runtime) | $([math]::Round($m.zip_bytes/1MB)) MiB | $status |"
}
$lines += @(
    "",
    "Verify before use:",
    "``````",
    "Get-FileHash compute-pack-*.zip -Algorithm SHA256   # compare with the .manifest.json next to it",
    "``````",
    "",
    "These archives contain third-party binaries and the RIFE 4.25 weights only.",
    "No application code is published here. Licensing: see THIRD-PARTY-NOTICES.txt",
    "and LICENSES/ inside each archive."
)
$body = $lines -join "`n"

gh api "repos/$Repo/releases/tags/$Tag" --silent 2>$null
if ($LASTEXITCODE -ne 0) {
    gh release create $Tag --repo $Repo --title $Title --notes $body --target main
    if ($LASTEXITCODE -ne 0) { throw "could not create release $Tag" }
}

foreach ($path in $assets) {
    Write-Host "uploading $(Split-Path $path -Leaf) ($((Get-Item $path).Length) bytes)"
    gh release upload $Tag $path --repo $Repo --clobber
    if ($LASTEXITCODE -ne 0) { throw "upload failed for $path" }
}

gh release view $Tag --repo $Repo --json assets -q '.assets[] | "\(.name)  \(.size)  \(.url)"'
"download base: https://github.com/$Repo/releases/download/$Tag"
