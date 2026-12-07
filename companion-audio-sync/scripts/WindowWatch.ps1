Add-Type @"
using System;
using System.Text;
using System.Runtime.InteropServices;
public class WinWatch {
  [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
  [DllImport("user32.dll")] public static extern int GetWindowText(IntPtr h, StringBuilder s, int n);
  [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
  [DllImport("user32.dll")] public static extern bool IsIconic(IntPtr h);
  [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr h);
  [DllImport("user32.dll")] public static extern bool EnumWindows(EnumProc cb, IntPtr l);
  public delegate bool EnumProc(IntPtr h, IntPtr l);
}
"@

$log = Join-Path $env:LOCALAPPDATA 'AudioBridge\windowwatch.log'
New-Item -ItemType Directory -Force -Path (Split-Path $log) | Out-Null

function Title([IntPtr]$h) {
  $sb = New-Object System.Text.StringBuilder 512
  [void][WinWatch]::GetWindowText($h, $sb, 512)
  $sb.ToString()
}

function ProcName([IntPtr]$h) {
  $pid2 = 0
  [void][WinWatch]::GetWindowThreadProcessId($h, [ref]$pid2)
  try { (Get-Process -Id $pid2 -ErrorAction Stop).ProcessName } catch { "pid$pid2" }
}

$state = @{}

# seed current state
$seed = New-Object 'System.Collections.Generic.List[object]'
$cb = [WinWatch+EnumProc]{ param($h,$l)
  if ([WinWatch]::IsWindowVisible($h)) {
    $t = Title $h
    if ($t) { $script:state[[int64]$h] = [WinWatch]::IsIconic($h) }
  }
  return $true
}
[void][WinWatch]::EnumWindows($cb, [IntPtr]::Zero)

while ($true) {
  $now = Get-Date
  $fg = [WinWatch]::GetForegroundWindow()
  $fgName = ProcName $fg
  $fgTitle = Title $fg

  $cb2 = [WinWatch+EnumProc]{ param($h,$l)
    if (-not [WinWatch]::IsWindowVisible($h)) { return $true }
    $t = Title $h
    if (-not $t) { return $true }
    $key = [int64]$h
    $ic = [WinWatch]::IsIconic($h)
    if ($state.ContainsKey($key)) {
      if ($state[$key] -eq $false -and $ic -eq $true) {
        $line = "$($now.ToString('HH:mm:ss.fff')) MINIMIZED  [$t]  by=$fgName  fg=[$fgTitle]"
        Add-Content -Path $log -Value $line
      }
    }
    $script:state[$key] = $ic
    return $true
  }
  [void][WinWatch]::EnumWindows($cb2, [IntPtr]::Zero)

  Start-Sleep -Milliseconds 250
}
