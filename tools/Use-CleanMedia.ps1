param(
    [string]$Source = $env:BESM6_OSDUBNA_SOURCE,
    [string]$Destination = (Join-Path (Split-Path $PSScriptRoot -Parent) 'media\os-dubna'),
    [switch]$VerifyOnly
)

$ErrorActionPreference = 'Stop'
$files = @('dubdrum1.bin', 'dubdrum2.bin', 'disk9.bin', 'disk11.bin')

if (-not (Test-Path $Destination)) { throw "Media destination not found: $Destination" }
if (-not $VerifyOnly -and [string]::IsNullOrWhiteSpace($Source)) {
    throw 'Specify -Source or set BESM6_OSDUBNA_SOURCE to the pristine OS Dubna media directory.'
}

if (-not $VerifyOnly) {
    if (-not (Test-Path $Source)) { throw "Media source not found: $Source" }
    foreach ($name in $files) {
        $src = Join-Path $Source $name
        if (-not (Test-Path $src)) { throw "Missing canonical image: $src" }
        Copy-Item $src (Join-Path $Destination $name) -Force
    }
}

if ([string]::IsNullOrWhiteSpace($Source)) {
    Write-Host "Repo-local media present: $Destination"
    exit 0
}

$bad = 0
foreach ($name in $files) {
    $src = Join-Path $Source $name
    $dst = Join-Path $Destination $name
    if (-not (Test-Path $dst)) { Write-Host "MISSING $dst" -ForegroundColor Red; $bad++; continue }
    $a = (Get-FileHash $src -Algorithm SHA256).Hash
    $b = (Get-FileHash $dst -Algorithm SHA256).Hash
    if ($a -ne $b) { Write-Host "MISMATCH $name" -ForegroundColor Red; $bad++ }
    else { Write-Host "OK $name $a" }
}

if ($bad -ne 0) { throw "$bad media file(s) differ from the canonical source" }
Write-Host "Media verified: $Destination" -ForegroundColor Green
