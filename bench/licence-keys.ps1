#Requires -Version 7.2
<#
.SYNOPSIS
    Creates the licence keypair and issues a licence key for Savitar Player.

.DESCRIPTION
    The player verifies a key offline, with an ECDSA P-256 public key compiled
    into the build (Services/Entitlement.cs). This script owns the other half:
    it makes the pair once, and signs the payload of each key after that.

    Run it with pwsh (PowerShell 7): Windows PowerShell 5.1's ECDsa cannot
    export a PKCS#8 private key.

    The private key is the whole business. It never ships, never goes in the
    player folder, and losing it means every key already sold can only be
    re-issued under a new public key. Keep the folder out of the repository -
    bench/licence-keys/.gitignore is there for that.

.PARAMETER New
    Create the keypair in bench/licence-keys and print the public key to paste
    into Services/Entitlement.cs. Refuses to overwrite an existing private key.

.PARAMETER Issue
    Licence id to sign, e.g. LIC-2026-0001. Free-form; the seller's own
    reference is the useful thing to put here.

.PARAMETER Features
    Comma-separated features the key unlocks. Today: export. (library is
    reserved for the catalogue server and is not sold yet.)

.PARAMETER Issued
    Issue date, yyyy-MM-dd. Defaults to today.

.PARAMETER Check
    Verify a key against the public key, without the player.

.EXAMPLE
    pwsh -NoProfile -File bench/licence-keys.ps1 -New

.EXAMPLE
    pwsh -NoProfile -File bench/licence-keys.ps1 -Issue LIC-2026-0001 -Features export
#>
param(
    [switch]$New,
    [string]$Issue,
    [string]$Features = 'export',
    [string]$Issued = (Get-Date -Format 'yyyy-MM-dd'),
    [string]$Check,
    [string]$Folder = (Join-Path $PSScriptRoot 'licence-keys')
)

$ErrorActionPreference = 'Stop'
$privatePath = Join-Path $Folder 'private.pem'
$publicPath = Join-Path $Folder 'public.txt'
$prefix = 'SVTR1'
$product = 'savitar-player'

function ConvertTo-Base64Url([byte[]]$bytes) {
    return ([Convert]::ToBase64String($bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_'))
}

function ConvertFrom-Base64Url([string]$text) {
    $padded = [string]$text
    $padded = $padded.Replace('-', '+').Replace('_', '/')
    switch ($padded.Length % 4) {
        2 { $padded += '==' }
        3 { $padded += '=' }
    }
    # The comma stops PowerShell unrolling the bytes into an object array,
    # which the crypto calls cannot take.
    return ,([Convert]::FromBase64String($padded))
}

function Read-PrivateKey {
    if (-not (Test-Path $privatePath)) {
        throw "No private key at $privatePath - run with -New first."
    }
    $ecdsa = [System.Security.Cryptography.ECDsa]::Create()
    $ecdsa.ImportPkcs8PrivateKey([IO.File]::ReadAllBytes($privatePath), [ref]0)
    return $ecdsa
}

if ($New) {
    if (Test-Path $privatePath) {
        throw "A private key already exists at $privatePath. Move it away before making another."
    }
    New-Item -ItemType Directory -Force -Path $Folder | Out-Null
    $ecdsa = [System.Security.Cryptography.ECDsa]::Create(
        [System.Security.Cryptography.ECCurve+NamedCurves]::nistP256)
    $pkcs8 = $ecdsa.ExportPkcs8PrivateKey()
    [IO.File]::WriteAllBytes($privatePath, $pkcs8)
    $public = ConvertTo-Base64Url $ecdsa.ExportSubjectPublicKeyInfo()
    Set-Content -Path $publicPath -Value $public -NoNewline -Encoding ascii
    Write-Output "private key: $privatePath (back this up; it is the only copy)"
    Write-Output "public key : $public"
    Write-Output "paste that into Entitlement.PublicKeyBase64"
    return
}

if ($Issue) {
    $ecdsa = Read-PrivateKey
    $featureList = @($Features.Split(',') | ForEach-Object { $_.Trim().ToLowerInvariant() } | Where-Object { $_ })
    $payload = [ordered]@{
        v = 1
        p = $product
        l = $Issue
        i = $Issued
        f = $featureList
    } | ConvertTo-Json -Compress
    $payloadBytes = [Text.Encoding]::UTF8.GetBytes($payload)
    $signature = $ecdsa.SignData($payloadBytes,
        [System.Security.Cryptography.HashAlgorithmName]::SHA256,
        [System.Security.Cryptography.DSASignatureFormat]::IeeeP1363FixedFieldConcatenation)
    $key = '{0}.{1}.{2}' -f $prefix, (ConvertTo-Base64Url $payloadBytes), (ConvertTo-Base64Url $signature)
    $path = Join-Path $Folder ("{0}.key.txt" -f $Issue)
    Set-Content -Path $path -Value $key -NoNewline -Encoding ascii
    Write-Output $key
    Write-Output ''
    Write-Output "written to $path"
    return
}

if ($Check) {
    $publicBytes = ConvertFrom-Base64Url (Get-Content -Raw $publicPath).Trim()
    $ecdsa = [System.Security.Cryptography.ECDsa]::Create()
    $ecdsa.ImportSubjectPublicKeyInfo($publicBytes, [ref]0)
    $parts = $Check.Trim() -split '\.'
    if ($parts.Count -ne 3 -or $parts[0] -ne $prefix) { throw 'not a key of this format' }
    $payload = ConvertFrom-Base64Url $parts[1]
    $signature = ConvertFrom-Base64Url $parts[2]
    $ok = $ecdsa.VerifyData($payload, $signature,
        [System.Security.Cryptography.HashAlgorithmName]::SHA256,
        [System.Security.Cryptography.DSASignatureFormat]::IeeeP1363FixedFieldConcatenation)
    if ($ok) { Write-Output 'valid' } else { Write-Output 'INVALID signature' }
    Write-Output ([Text.Encoding]::UTF8.GetString($payload))
    return
}

Get-Help $MyInvocation.MyCommand.Path -Detailed | Out-String | Write-Output
