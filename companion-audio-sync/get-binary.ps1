# get-binary.ps1 — fetch the prebuilt audio-bridge.exe and verify it
# Usage: .\get-binary.ps1
#
# The compiled binary is NOT stored in the git repo: GitHub rejects any single
# file over 100 MB and this one is ~162 MB. It is distributed as a GitHub
# Release asset instead, and this script fetches it, verifies its SHA-256
# checksum, and places it in bin\audio-bridge.exe next to this script so
# install.ps1 can use it.
#
# If the binary is already present and matches the checksum, nothing is
# downloaded. If a download fails the checksum, it is deleted and the script
# errors out instead of leaving a bad binary behind.

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $MyInvocation.MyCommand.Path
$binDir = Join-Path $root 'bin'
$exeDst = Join-Path $binDir 'audio-bridge.exe'
$releaseTag = 'v1.0.0'
$downloadUrl = "https://github.com/Squ1zM0/double-headphones/releases/download/$releaseTag/audio-bridge.exe"
$expectedSha256 = '680bf16ae5f52c12c9c2020bf0a2cc343df09f70a209776d46b4f329f0eab8bc'

New-Item -ItemType Directory -Force -Path $binDir | Out-Null

if (Test-Path $exeDst) {
    $actual = (Get-FileHash $exeDst -Algorithm SHA256).Hash.ToLower()
    if ($actual -eq $expectedSha256) {
        Write-Host "binary already present and verified: $exeDst"
        exit 0
    }
    Write-Warning "existing binary failed the checksum, re-downloading"
    Remove-Item $exeDst -Force
}

Write-Host "downloading audio-bridge.exe from the release ($releaseTag)..."
Invoke-WebRequest -Uri $downloadUrl -OutFile $exeDst
$actual = (Get-FileHash $exeDst -Algorithm SHA256).Hash.ToLower()
if ($actual -ne $expectedSha256) {
    Remove-Item $exeDst -Force
    throw "checksum mismatch for audio-bridge.exe, download deleted, do not run it"
}
Write-Host "verified: $exeDst"
Write-Host "SHA-256: $actual"
