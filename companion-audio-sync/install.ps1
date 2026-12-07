# install.ps1 — Audio Bridge + Companion Panel
# Usage:
#   Source PC : .\install.ps1 -Role Source -PeerIp 10.0.0.36
#   Peer PC   : .\install.ps1 -Role Peer
#
# Requires: Windows 10/11 x64, PowerShell 5.1+
# Third-party prerequisites (not redistributable, must be installed separately):
#   - VB-Audio Cable  (https://vb-audio.com/Cable/)  -> provides "CABLE Input"
#   - Double Headphones (source PC only)

param(
    [Parameter(Mandatory = $true)][ValidateSet('Source','Peer')][string]$Role,
    [string]$PeerIp = '',
    [int]$Port = 47777,
    [string]$SpeakerName = 'Speakers'
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $MyInvocation.MyCommand.Path
$exeSrc = Join-Path $root 'bin\audio-bridge.exe'
$exeDir = Join-Path $env:LOCALAPPDATA 'AudioBridge'
$exeDst = Join-Path $exeDir 'audio-bridge.exe'
$principal = New-ScheduledTaskPrincipal -UserId $env:USERNAME -LogonType Interactive

function Test-Endpoint([string]$name) {
    try {
        Add-Type -AssemblyName System.Windows.Forms | Out-Null
        $enum = New-Object -ComObject MMDeviceEnumerator -ErrorAction Stop
        return $true
    } catch { }
    # fallback: registry-friendly check via DirectSound device list
    try {
        $null = [System.Runtime.InteropServices.Marshal]::ReleaseComObject($null)
    } catch { }
    return $null
}

Write-Host "== Audio Bridge installer ==" -ForegroundColor Cyan
Write-Host "role      : $Role"
Write-Host "target    : $exeDst"

New-Item -ItemType Directory -Force -Path $exeDir | Out-Null

if (-not (Test-Path $exeSrc)) {
    $getBinary = Join-Path $root 'get-binary.ps1'
    if (Test-Path $getBinary) {
        Write-Host "binary not in the package, fetching it from the release..."
        & $getBinary
    }
    if (-not (Test-Path $exeSrc)) { throw "Missing bin\audio-bridge.exe in the package" }
}
Copy-Item $exeSrc $exeDst -Force
Write-Host "copied    : audio-bridge.exe"

if ($Role -eq 'Source') {
    if ([string]::IsNullOrWhiteSpace($PeerIp)) { throw "-PeerIp is required for -Role Source" }

    if (-not (Get-Process DoubleHeadphones -ErrorAction SilentlyContinue)) {
        Write-Warning "Double Headphones is not running. Install and start it, then re-run."
    } else {
        Write-Host "app       : running"
    }

    $cableOk = $false
    try {
        $dev = Get-CimInstance Win32_PnPEntity -ErrorAction SilentlyContinue |
               Where-Object { $_.Name -match 'CABLE Input' } | Select-Object -First 1
        $cableOk = ($null -ne $dev)
    } catch { }
    if ($cableOk) { Write-Host "cable     : CABLE Input found" }
    else { Write-Warning "CABLE Input not found. Install VB-Audio Cable first (https://vb-audio.com/Cable/), reboot, then re-run." }

    Register-ScheduledTask -TaskName 'AB_Sender' -Force `
        -Action (New-ScheduledTaskAction -Execute $exeDst -Argument "send --device `"CABLE Input`" --host $PeerIp --port $Port") `
        -Trigger (New-ScheduledTaskTrigger -AtLogOn) -Principal $principal | Out-Null

    Register-ScheduledTask -TaskName 'AudioBridge Watch' -Force `
        -Action (New-ScheduledTaskAction -Execute $exeDst -Argument 'watch') `
        -Trigger (New-ScheduledTaskTrigger -AtLogOn) -Principal $principal | Out-Null

    Register-ScheduledTask -TaskName 'SyncPanel' -Force `
        -Action (New-ScheduledTaskAction -Execute $exeDst -Argument 'panel') `
        -Trigger (New-ScheduledTaskTrigger -AtLogOn) -Principal $principal | Out-Null

    foreach ($t in 'AB_Sender','AudioBridge Watch','SyncPanel') { Start-ScheduledTask -TaskName $t }
    Write-Host "tasks     : AB_Sender, AudioBridge Watch, SyncPanel started" -ForegroundColor Green
}
else {
    Register-ScheduledTask -TaskName 'AudioBridge Recv' -Force `
        -Action (New-ScheduledTaskAction -Execute $exeDst -Argument "recv --device `"$SpeakerName`" --port $Port --low 60 --high 200") `
        -Trigger (New-ScheduledTaskTrigger -AtLogOn) -Principal $principal | Out-Null

    Start-ScheduledTask -TaskName 'AudioBridge Recv'
    Write-Host "task      : AudioBridge Recv started on $SpeakerName" -ForegroundColor Green
    Write-Host "firewall  : allow inbound UDP $Port (Windows will usually prompt on first run)"
}

Write-Host ""
Write-Host "Done. Verify with:" -ForegroundColor Cyan
Write-Host "  Get-ScheduledTask -TaskName 'AB_Sender','AudioBridge*','SyncPanel' | Select TaskName,State"
Write-Host "  Get-Content `"$env:LOCALAPPDATA\AudioBridge\audiobridge.log`" -Tail 5"
