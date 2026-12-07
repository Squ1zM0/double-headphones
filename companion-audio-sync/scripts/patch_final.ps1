$path = 'C:\Users\Fred\.openclaw\workspace\projects\audio-bridge\Program.cs'
$c = Get-Content $path -Raw

if (-not $c.Contains('using System.Globalization;')) { $c = 'using System.Globalization;' + "`r`n" + $c }

# 1) receiver: control channel for remote volume
$oldRecv = @'
        var output = new WasapiOut(dev, exclusive ? AudioClientShareMode.Exclusive : AudioClientShareMode.Shared, false, 20);
'@
$newRecv = @'
        var ctlThread = new Thread(() => ControlLoop(dev)) { IsBackground = true };
        ctlThread.Start();
        var output = new WasapiOut(dev, exclusive ? AudioClientShareMode.Exclusive : AudioClientShareMode.Shared, false, 20);
'@
if (-not $c.Contains($oldRecv)) { throw 'receiver anchor missing' }
$c = $c.Replace($oldRecv, $newRecv)

# 2) control loop implementation
$anchor = '    private static int RunBeep(string[] args)'
$ctl = @'
    private static void ControlLoop(MMDevice dev)
    {
        try
        {
            using var u = new UdpClient(new IPEndPoint(IPAddress.Any, 47779));
            var ep = new IPEndPoint(IPAddress.Any, 0);
            while (true)
            {
                var data = u.Receive(ref ep);
                var s = System.Text.Encoding.ASCII.GetString(data).Trim();
                if (!s.StartsWith("VOLADJ", StringComparison.OrdinalIgnoreCase)) continue;
                var parts = s.Split(' ');
                if (parts.Length != 2) continue;
                if (!double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out double f)) continue;
                var vol = dev.AudioEndpointVolume;
                double cur = vol.MasterVolumeLevelScalar;
                double next = Math.Clamp(cur * f, 0.0, 1.0);
                vol.MasterVolumeLevelScalar = (float)next;
                Log("Recv: volume " + cur.ToString("0.00") + " -> " + next.ToString("0.00") + " (x" + f.ToString("0.000") + ")");
            }
        }
        catch (Exception ex) { Log("Recv: control channel - " + ex.Message); }
    }

'@
$c = $c.Replace($anchor, $ctl + $anchor)

# 3) autosync: attenuate whichever side is louder
$oldVol = @'
        if (lastLocal > 0.0015 && lastRemote > 0.0015)
        {
            double gain = lastRemote / lastLocal;
            Log("Volume: local=" + lastLocal.ToString("0.0000") + " remote=" + lastRemote.ToString("0.0000") + " gain=" + gain.ToString("0.00"));
            ApplyVolumeToConfig(local, gain);
        }
'@
$newVol = @'
        if (lastLocal > 0.0015 && lastRemote > 0.0015)
        {
            Log("Volume: local=" + lastLocal.ToString("0.0000") + " remote=" + lastRemote.ToString("0.0000"));
            if (lastLocal >= lastRemote)
            {
                ApplyVolumeToConfig(local, lastRemote / lastLocal);
            }
            else
            {
                double factor = lastLocal / lastRemote;
                var host = Arg(args, "--host") ?? "10.0.0.36";
                try
                {
                    using var u = new UdpClient();
                    var bytes = System.Text.Encoding.ASCII.GetBytes("VOLADJ " + factor.ToString("0.000", CultureInfo.InvariantCulture));
                    u.Send(bytes, bytes.Length, host, 47779);
                    Log("Volume: attenuating PC1 x" + factor.ToString("0.000") + " -> " + host);
                }
                catch (Exception ex) { Log("Volume: remote set failed - " + ex.Message); }
            }
        }
'@
if (-not $c.Contains($oldVol)) { throw 'volume anchor missing' }
$c = $c.Replace($oldVol, $newVol)

# 4) watch/refresh use the dual-arrival engine
$c = $c.Replace('                            RunAutoSync(args);', '                            RunAutoSyncV2(args);')
$c = $c.Replace('        int rc = RunAutoSync(args);', '        int rc = RunAutoSyncV2(args);')

[IO.File]::WriteAllText($path, $c, [Text.Encoding]::ASCII)
'final patch done'
