$path = 'C:\Users\Fred\.openclaw\workspace\projects\audio-bridge\Program.cs'
$c = Get-Content $path -Raw

# 1) revert the test signal to a short click
$start = $c.IndexOf('    private static float[] GenerateClick(int rate)')
if ($start -lt 0) { throw 'GenerateClick not found' }
$rb = $c.IndexOf('return buf;', $start)
$end = $c.IndexOf("`n    }", $rb)
if ($rb -lt 0 -or $end -lt 0) { throw 'end of GenerateClick not found' }
$end = $end + 6

$click = @'
    private static float[] GenerateClick(int rate)
    {
        int n = Math.Max(16, rate / 100);
        var buf = new float[n];
        for (int i = 0; i < n; i++)
        {
            double t = (double)i / rate;
            double env = Math.Exp(-t / 0.002);
            buf[i] = (float)(0.9 * env * Math.Sin(2 * Math.PI * 1500 * t));
        }
        return buf;
    }
'@

$c = $c.Substring(0, $start) + $click + $c.Substring($end)
$c = $c.Replace("return buf;`r`n    }`r`n`r`n" + '        return buf;', "return buf;`r`n    }`r`n`r`n" + '        return buf;')

# 2) close the window after Apply + restart
$oldLine = '            lbl.Text = "Applied " + state.Value + " ms";'
if ($c.Contains($oldLine)) {
    $c = $c.Replace($oldLine, '            form.Close();')
    'close-on-apply: patched'
} elseif ($c.Contains('            form.Close();')) {
    'close-on-apply: already present'
} else {
    'close-on-apply: MISS'
}

[IO.File]::WriteAllText($path, $c, [Text.Encoding]::ASCII)
'written'
Select-String -Path $path -Pattern 'GenerateClick\(int rate\)|Math.Exp|form.Close\(\)' | ForEach-Object { $_.LineNumber.ToString() + ': ' + $_.Line.Trim() }
