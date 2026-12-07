$path = 'C:\Users\Fred\.openclaw\workspace\projects\audio-bridge\Program.cs'
$c = [IO.File]::ReadAllText($path)
$c = $c.Replace("`r`n", "`n")

$old = @'
                double low = Math.Clamp(emaDepth * 0.5, 60, 200);
                double high = low + Math.Clamp(emaDepth * 0.6, 80, 250);
'@
$new = @'
                // fixed watermarks with a wide dead band; EMA is logged only, never used to set thresholds
                const double LOW_WATER = 90.0;
                const double HIGH_WATER = 300.0;
                const long MIN_DWELL_MS = 1000;
                double low = LOW_WATER;
                double high = HIGH_WATER;
'@
if (-not $c.Contains($old)) { throw 'threshold anchor missing' }
$c = $c.Replace($old, $new)

$c = $c.Replace('else if (depthMs >= high && clock.ElapsedMilliseconds - mutedAt > 400)',
                'else if (depthMs >= high && clock.ElapsedMilliseconds - mutedAt > MIN_DWELL_MS)')

$oldTrim = @'
                if (depthMs > 450)
                {
                    int drop = ((int)(depthMs - 300) * buffered.WaveFormat.AverageBytesPerSecond) / 1000;
                    if (drop > buffered.BufferedBytes) drop = buffered.BufferedBytes;
                    if (drop > 0) { var skip = new byte[drop]; buffered.Read(skip, 0, drop); }
                }
'@
$newTrim = @'
                if (depthMs > 420)
                {
                    double excess = Math.Min(depthMs - 400.0, 20.0);
                    int drop = (int)(excess * buffered.WaveFormat.AverageBytesPerSecond / 1000);
                    if (drop > buffered.BufferedBytes) drop = buffered.BufferedBytes;
                    if (drop > 0) { var skip = new byte[drop]; buffered.Read(skip, 0, drop); }
                }
'@
if (-not $c.Contains($oldTrim)) { throw 'trim anchor missing' }
$c = $c.Replace($oldTrim, $newTrim)

[IO.File]::WriteAllText($path, $c, (New-Object System.Text.UTF8Encoding($false)))
'gate stabilised'
