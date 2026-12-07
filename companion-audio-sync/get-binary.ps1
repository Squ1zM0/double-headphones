# get-binary.ps1 — assemble audio-bridge.exe from its three chunks and verify it
# Usage: .\get-binary.ps1
#
# The compiled binary is ~162 MB, over GitHub's 100 MB single-file limit, so it
# is stored in the repo in three chunks of ~54 MB each:
#   bin\audio-bridge.exe.part1
#   bin\audio-bridge.exe.part2
#   bin\audio-bridge.exe.part3
# This script concatenates the three chunks in order into bin\audio-bridge.exe,
# verifies its SHA-256 checksum, and deletes the assembled file (not the chunks)
# if the checksum does not match.
#
# If the binary is already present and matches the checksum, nothing is done.
# To rebuild from source instead, see README.md (dotnet publish).

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $MyInvocation.MyCommand.Path
$binDir = Join-Path $root 'bin'
$exeDst = Join-Path $binDir 'audio-bridge.exe'
$expectedSha256 = '680bf16ae5f52c12c9c2020bf0a2cc343df09f70a209776d46b4f329f0eab8bc'
$parts = @('audio-bridge.exe.part1', 'audio-bridge.exe.part2', 'audio-bridge.exe.part3') |
    ForEach-Object { Join-Path $binDir $_ }

New-Item -ItemType Directory -Force -Path $binDir | Out-Null

if (Test-Path $exeDst) {
    $actual = (Get-FileHash $exeDst -Algorithm SHA256).Hash.ToLower()
    if ($actual -eq $expectedSha256) {
        Write-Host "binary already present and verified: $exeDst"
        exit 0
    }
    Write-Warning "existing binary failed the checksum, rebuilding from the chunks"
    Remove-Item $exeDst -Force
}

foreach ($part in $parts) {
    if (-not (Test-Path $part)) { throw "missing chunk: $part" }
}

Write-Host "assembling audio-bridge.exe from 3 chunks..."
$out = [System.IO.File]::Create($exeDst)
try {
    foreach ($part in $parts) {
        $in = [System.IO.File]::OpenRead($part)
        try { $in.CopyTo($out) } finally { $in.Close() }
    }
} finally { $out.Close() }

$actual = (Get-FileHash $exeDst -Algorithm SHA256).Hash.ToLower()
if ($actual -ne $expectedSha256) {
    Remove-Item $exeDst -Force
    throw "checksum mismatch for audio-bridge.exe, assembled file deleted, do not run it"
}
Write-Host "verified: $exeDst"
Write-Host "SHA-256: $actual"
