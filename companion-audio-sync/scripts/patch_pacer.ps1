$path = 'C:\Users\Fred\.openclaw\workspace\projects\audio-bridge\Program.cs'
$c = [IO.File]::ReadAllText($path)
$c = $c.Replace("`r`n", "`n")

# 1) timeBeginPeriod + timeEndPeriod interop
$anchor = '    private static int RunSender(string[] args)'
$interop = @'
    [DllImport("winmm.dll", EntryPoint = "timeBeginPeriod")]
    private static extern uint TimeBeginPeriod(uint ms);

    [DllImport("winmm.dll", EntryPoint = "timeEndPeriod")]
    private static extern uint TimeEndPeriod(uint ms);

'@
if (-not $c.Contains($anchor)) { throw 'sender anchor missing' }
$c = $c.Replace($anchor, $interop + $anchor)

# 2) precise pacing: sleep to within 1 ms, then spin
$oldPace = @'
            long due = tick * FrameMs;
            long wait = due - clock.ElapsedMilliseconds;
            if (wait > 0) Thread.Sleep((int)wait);
'@
$newPace = @'
            long due = tick * FrameMs;
            while (true)
            {
                long wait = due - clock.ElapsedMilliseconds;
                if (wait <= 0) break;
                if (wait > 2) Thread.Sleep((int)(wait - 1));
                else Thread.SpinWait(200);
            }
'@
if (-not $c.Contains($oldPace)) { throw 'pacer anchor missing' }
$c = $c.Replace($oldPace, $newPace)

# 3) raise timer resolution for the life of the process
$oldMain = '        EnableHighResolutionTimer();'
if ($c.Contains($oldMain)) {
    # already present; nothing to do
} else {
    $mainAnchor = '        try
        {'
    # fall back to inserting at the start of RunSender
    $c = $c.Replace('        var devName = Arg(args, "--device") ?? "CABLE Input";' + "`n" + '        var tapExclude = Arg(args, "--tap-exclude");',
                    '        TimeBeginPeriod(1);' + "`n" + '        var devName = Arg(args, "--device") ?? "CABLE Input";' + "`n" + '        var tapExclude = Arg(args, "--tap-exclude");')
}

[IO.File]::WriteAllText($path, $c, (New-Object System.Text.UTF8Encoding($false)))
'pacer patched'
