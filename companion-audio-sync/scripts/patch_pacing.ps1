$path = 'C:\Users\Fred\.openclaw\workspace\projects\audio-bridge\Program.cs'
$c = Get-Content $path -Raw

$old = @'
        cap.StartRecording();
        var packet = new byte[HeaderBytes + PayloadBytes];
        Array.Copy(Magic, packet, 4);
        int filled = 0;
        uint seq = 0;
        int pkts = 0;
        var lastReport = Stopwatch.StartNew();
        var buf = new byte[PayloadBytes];

        while (true)
        {
            int n = src.Read(buf, 0, buf.Length);
            if (n <= 0) { Thread.Sleep(2); continue; }

            int off = 0;
            while (off < n)
            {
                int take = Math.Min(n - off, PayloadBytes - filled);
                Array.Copy(buf, off, packet, HeaderBytes + filled, take);
                filled += take;
                off += take;
                if (filled == PayloadBytes)
                {
                    BitConverter.GetBytes(seq++).CopyTo(packet, 4);
                    BitConverter.GetBytes((ushort)FramesPerPacket).CopyTo(packet, 8);
                    udp.Send(packet, packet.Length);
                    pkts++;
                    filled = 0;
                }
            }

            if (lastReport.ElapsedMilliseconds >= 5000)
            {
                Log("Send: " + pkts + " packets, " + (pkts * FrameMs / 1000.0).ToString("0.0") + "s audio");
                lastReport.Restart();
            }
        }
'@

$new = @'
        cap.StartRecording();
        var packet = new byte[HeaderBytes + PayloadBytes];
        Array.Copy(Magic, packet, 4);
        var frame = new byte[PayloadBytes];
        uint seq = 0;
        int pkts = 0;
        var clock = Stopwatch.StartNew();
        var lastReport = Stopwatch.StartNew();
        long tick = 0;

        while (true)
        {
            long due = tick * FrameMs;
            long wait = due - clock.ElapsedMilliseconds;
            if (wait > 0) Thread.Sleep((int)wait);

            int got = 0;
            while (got < frame.Length)
            {
                int n = src.Read(frame, got, frame.Length - got);
                if (n <= 0) break;
                got += n;
            }
            if (got < frame.Length) Array.Clear(frame, got, frame.Length - got);

            Array.Copy(frame, 0, packet, HeaderBytes, PayloadBytes);
            BitConverter.GetBytes(seq++).CopyTo(packet, 4);
            BitConverter.GetBytes((ushort)FramesPerPacket).CopyTo(packet, 8);
            udp.Send(packet, packet.Length);
            pkts++;
            tick++;

            if (lastReport.ElapsedMilliseconds >= 5000)
            {
                double real = clock.Elapsed.TotalSeconds;
                Log("Send: " + pkts + " packets, " + (pkts * FrameMs / 1000.0).ToString("0.0") + "s audio, " + (pkts / real).ToString("0.0") + " pps");
                lastReport.Restart();
            }
        }
'@

if (-not $c.Contains($old)) { throw 'sender loop anchor missing' }
$c = $c.Replace($old, $new)

$c = $c.Replace('if (ms > 200)', 'if (ms > 80)')
$c = $c.Replace('int excessMs = ms - 100;', 'int excessMs = ms - 40;')
$c = $c.Replace('int prebuffer = 4;', 'int prebuffer = 3;')
$c = $c.Replace('exclusive ? AudioClientShareMode.Exclusive : AudioClientShareMode.Shared, false, 30', 'exclusive ? AudioClientShareMode.Exclusive : AudioClientShareMode.Shared, false, 20')

[IO.File]::WriteAllText($path, $c, [Text.Encoding]::ASCII)
'patched'
Select-String -Path $path -Pattern 'pps|ms > 80|prebuffer = 3|Shared, false, 20' | ForEach-Object { $_.Line.Trim() }
