# Runs the published player's own UI smoke test. The player builds every screen
# it owns, checks the lists and the calibration card, writes a report and exits
# with code 0 only when every check passed. Close any running Savitar Player
# first: a second instance forwards to the first and exits without testing.
param(
    [string]$Exe = "$PSScriptRoot\..\SavitarPlayer\dist\SavitarPlayer.exe",
    [int]$TimeoutSeconds = 120,
    # Its own instance slot: the run must not forward to a player the user has
    # open, and it must not read that player's settings either.
    [string]$Instance = "smoke"
)

$ErrorActionPreference = "Stop"

if (-not (Test-Path -LiteralPath $Exe)) {
    throw "SavitarPlayer.exe not found at $Exe - publish first."
}

$report = Join-Path $env:LOCALAPPDATA "SavitarPlayer\smoke-test.txt"
Remove-Item -LiteralPath $report -ErrorAction SilentlyContinue

$process = Start-Process -FilePath $Exe -ArgumentList "--smoke-test", "--instance", $Instance -PassThru
if (-not $process.WaitForExit($TimeoutSeconds * 1000)) {
    try { $process.Kill() } catch { }
    throw "smoke test did not finish within $TimeoutSeconds s"
}

if (Test-Path -LiteralPath $report) {
    Get-Content -LiteralPath $report | Write-Output
} else {
    # A second instance forwards its arguments to the first and exits 0 without
    # testing, which used to read as a pass: the gate has to see the report.
    throw "smoke test wrote no report (is another Savitar Player instance running?)"
}

if ($process.ExitCode -ne 0) {
    throw "smoke test failed (exit $($process.ExitCode))"
}

Write-Output "smoke test passed (exit 0)"
