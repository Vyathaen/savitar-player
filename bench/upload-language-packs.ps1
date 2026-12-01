# Publish the language packs to the PUBLIC data repo.
#
# Copies SavitarPlayer/Languages/*.json into a clone of
# Vyathaen/savitar-language-packs, regenerates packs/manifest.json from the copies
# that will be served, gates on bench/pack-languages.py --check, and commits to a
# dated branch. The manifest is what the player hashes a download against, so a
# pack and its entry have to travel in the same commit: pushed alone, the packs
# are discarded as a mismatch until the manifest lands.
#
# It never pushes main. main is protected by a ruleset that requires the
# 'manifest' check, so a direct push is refused there - and that refusal is the
# point: a pack must not reach the served bytes without its manifest. The branch
# is pushed, its pull request opened from the printed compare link, and the check
# runs there.
#
# NEVER point this at a repo holding player code - see the rule in AGENTS.md. The
# guard below refuses anything whose origin is not the pack repository.
#
#   git clone https://github.com/Vyathaen/savitar-language-packs C:\src\savitar-language-packs
#   pwsh -NoProfile bench/upload-language-packs.ps1 -Repo C:\src\savitar-language-packs
#   pwsh -NoProfile bench/upload-language-packs.ps1 -Repo ... -NoPush     # commit only
#   pwsh -NoProfile bench/upload-language-packs.ps1 -Repo ... -Branch packs/v2
#
# The branch defaults to packs/<today>, so a day's publishes gather on one branch
# and one pull request; -Branch names it something else.
#
# English is not copied: no pack ships for it, and the copy inside the player is
# empty on purpose.

param(
    [Parameter(Mandatory = $true)]
    [string]$Repo,
    [string]$Remote = "Vyathaen/savitar-language-packs",
    [string]$Packs = (Join-Path $PSScriptRoot "..\SavitarPlayer\Languages"),
    [string]$Message = "",
    [string]$Branch = "",
    [switch]$NoPush
)

$ErrorActionPreference = "Stop"

function Step($text) { Write-Host "== $text" }

if (-not (Test-Path (Join-Path $Repo ".git"))) {
    throw "$Repo is not a git clone. Clone it first:
  git clone https://github.com/$Remote `"$Repo`""
}

$origin = (git -C $Repo remote get-url origin 2>$null)
if ($LASTEXITCODE -ne 0) { throw "$Repo has no 'origin' remote" }
if ($origin -notmatch [regex]::Escape($Remote)) {
    throw @"
$Repo points at '$origin', not $Remote.

This script only ever publishes the JSON packs. Refusing to push to a repository
that is not the language-pack repo (AGENTS.md: nothing that belongs to the player
is ever uploaded to GitHub).
"@
}

# A clone can carry commits without having an identity of its own, and the failure
# then lands at the commit after the copy has already happened.
if (-not (git -C $Repo config user.email)) {
    $previous = git -C $Repo log -1 --format="%an <%ae>" 2>$null
    throw @"
No git identity is configured for $Repo, so the commit would fail. Set it for
this clone (not globally) and run again:

  git -C $Repo config user.name  "<name>"
  git -C $Repo config user.email "<email>"

Its last commit was authored by: $previous
"@
}

$packsDir = (Resolve-Path $Packs).Path
if (-not (Test-Path $packsDir)) { throw "no packs folder at $packsDir" }

$script:UseUv = [bool](Get-Command uv -ErrorAction SilentlyContinue)
$hasher = Join-Path $PSScriptRoot "pack-languages.py"

function Invoke-Python([string[]]$Arguments) {
    if ($script:UseUv) { & uv run python @Arguments } else { & python @Arguments }
    if ($LASTEXITCODE -ne 0) { throw "pack-languages.py failed ($LASTEXITCODE)" }
}

# 1. Copy, and say what actually changed.
Step "copying $packsDir -> $Repo\packs"
$copied = @()
foreach ($source in Get-ChildItem (Join-Path $packsDir "*.json")) {
    if ($source.Name -eq "en.json") { continue }
    $target = Join-Path (Join-Path $Repo "packs") $source.Name
    $same = (Test-Path $target) -and
            ((Get-FileHash $source.FullName -Algorithm SHA256).Hash -eq
             (Get-FileHash $target -Algorithm SHA256).Hash)
    if ($same) { continue }
    Copy-Item $source.FullName $target -Force
    $copied += $source.Name
    Write-Host "   $($source.Name)"
}
if ($copied.Count -eq 0) { Write-Host "   (all packs already identical)" }

# 2. The manifest describes the bytes being served, so it is regenerated from the
#    repo's own copies, never from the tree's.
$manifestPath = Join-Path (Join-Path $Repo "packs") "manifest.json"
Step "regenerating packs/manifest.json"
Invoke-Python @($hasher, "--packs", (Join-Path $Repo "packs"), "--out", $manifestPath)

# 3. Gate: the manifest must match the packs, and git must store them byte for
#    byte - core.autocrlf=true rewrites CRLF to LF in the blob, and the hash then
#    describes a file nobody downloads.
Step "gate: manifest against packs"
Invoke-Python @($hasher, "--packs", (Join-Path $Repo "packs"), "--check", $manifestPath)

git -C $Repo add --all
if ($LASTEXITCODE -ne 0) { throw "git add failed" }

$dirty = git -C $Repo status --porcelain
if (-not $dirty) {
    Write-Host "nothing to publish: packs and manifest are already committed"
    exit 0
}

# What is actually going into this commit, which is not the same as what this run
# copied: a previous run may have copied before failing further down.
$staged = @(git -C $Repo diff --cached --name-only | Where-Object { $_ -like "packs/*.json" -and $_ -notlike "packs/manifest.json" })

Step "gate: git stores the packs unmodified"
foreach ($name in (Get-ChildItem (Join-Path $Repo "packs\*.json")).Name) {
    $blobSize = git -C $Repo cat-file -s ":packs/$name" 2>$null
    $fileSize = (Get-Item (Join-Path $Repo "packs" $name)).Length
    if ($blobSize -and [int]$blobSize -ne $fileSize) {
        throw @"
packs/$name is $fileSize bytes on disk but $blobSize bytes in git: line endings
are being normalised, so the hash in manifest.json would not describe what a
download receives. Fix it once with:

  echo "*.json -text" > $Repo\.gitattributes
  git -C $Repo add --renormalize packs
"@
    }
}

# The publish lands on a branch, never on main: main requires the manifest check
# and refuses a direct push. One branch per day keeps a day's publishes together.
$branch = if ($Branch) { $Branch } else { "packs/" + (Get-Date -Format "yyyy-MM-dd") }
Step "branch: $branch"
if ((git -C $Repo branch --list $branch)) {
    git -C $Repo checkout -q $branch
} else {
    git -C $Repo checkout -q -b $branch
}
if ($LASTEXITCODE -ne 0) { throw "could not check out $branch" }

$body = if ($Message) { $Message } else {
    if ($staged.Count -gt 0) {
        "Publish $($staged.Count) language pack(s), and the manifest that hashes them"
    } else {
        "Regenerate packs/manifest.json"
    }
}
Step "commit"
git -C $Repo commit -q -m $body
if ($LASTEXITCODE -ne 0) { throw "git commit failed" }

git -C $Repo log --oneline -1

if ($NoPush) {
    Write-Host "-NoPush: committed on $branch locally, nothing sent to ${Remote}"
    Write-Host ('   push it and open the request when ready:  git -C "{0}" push -u origin "HEAD:refs/heads/{1}"' -f $Repo, $branch)
    exit 0
}

Step "push $branch"
git -C $Repo push -u origin "HEAD:refs/heads/$branch" 2>&1 | Out-Host
if ($LASTEXITCODE -ne 0) { throw "git push failed - the commit is on $branch locally and can be retried" }

$compare = "https://github.com/${Remote}/compare/main...${branch}?expand=1"
Write-Host @"

Pushed to the branch, not to main.

Open the pull request here:
  $compare

The 'manifest' check runs on the request; merge it when it is green. main refuses
a direct push by design, so this branch is the only way a pack reaches the served
bytes.

After merging, raw.githubusercontent.com caches for 5 minutes, so a download in
that window can still see the previous bytes; the player discards a mismatch, so
wait before testing one. Then in the player: Preferences -> Download or update
this pack, and check app.log for 'language: <id> matched its published SHA-256'.

Back to main once merged:
  git -C "$Repo" checkout main
  git -C "$Repo" pull --ff-only
"@
