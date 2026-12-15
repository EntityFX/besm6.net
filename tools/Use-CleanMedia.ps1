param(
    [string]$Source = 'C:\projects\os-dubna\BUILD\data\base',
    [string]$Destination = "$env:TEMP\besm6-clean-media\data",
    [switch]$VerifyOnly
)

$ErrorActionPreference = 'Stop'
$files = @('dubdrum1.bin', 'dubdrum2.bin', 'disk9.bin', 'disk11.bin')

if (-not (Test-Path $Source)) { throw "Media source not found: $Source" }

Write-Host "Canonical media source: $Source"
$status = git -C 'C:\projects\os-dubna' status --short -- BUILD/data/base 2>$null
if ($status) {
    Write-Host "WARNING: base media differ from git HEAD:" -ForegroundColor Yellow
    $status | ForEach-Object { Write-Host "  $_" -ForegroundColor Yellow }
    Write-Host "Using the current BUILD/data/base bytes; verify the intended OS build." -ForegroundColor Yellow
}

if (-not $VerifyOnly) {
    New-Item -ItemType Directory -Force $Destination | Out-Null
    foreach ($name in $files) {
        $src = Join-Path $Source $name
        if (-not (Test-Path $src)) { throw "Missing canonical image: $src" }
        Copy-Item $src (Join-Path $Destination $name) -Force
    }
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

if ($bad -ne 0) { throw "$bad media file(s) differ from the canonical base" }
Write-Host "Clean media ready: $Destination" -ForegroundColor Green
