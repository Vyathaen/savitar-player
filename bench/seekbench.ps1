# Seek latency in the frame-generation chain: exact vs keyframe-first.
#
# The measurement lives in seekbench.py. This wrapper keeps the documented
# PowerShell interface; the Python implementation is the one that actually
# launches mpv and times the `playback-restart` event (see the comment at the
# top of seekbench.py for why the original PowerShell harness could not run).
#
# Example:
#   ./bench/seekbench.ps1 -Media "D:/clip4k.mp4" -Times 30,60,90 `
#       -Vpy "$env:LOCALAPPDATA\SavitarPlayer\frame-generation.vpy"
#
# -NoFilter gives the baseline with no VapourSynth chain. With -Vpy, the app's
# default wrapper queue (24 buffered, 12 concurrent frames) is applied.
# -Reps repeats every target and prints median/min/max; the no-filter exact
# time is bimodal with keyframe distance, so one sample is not a result.
param(
    [Parameter(Mandatory=$true)][string]$Media,
    [double[]]$Times = @(30, 60, 90),
    [string]$Vpy = '',
    [switch]$NoFilter,
    [int]$Reps = 1
)
$ErrorActionPreference = 'Stop'
$py = (Get-Command python -ErrorAction Stop).Source
$pyArgs = @(
    (Join-Path $PSScriptRoot 'seekbench.py'),
    '--media', $Media,
    '--times', ($Times -join ','),
    '--reps', $Reps
)
if ($Vpy) { $pyArgs += @('--vpy', $Vpy) }
if ($NoFilter) { $pyArgs += '--no-filter' }
& $py @pyArgs
exit $LASTEXITCODE
