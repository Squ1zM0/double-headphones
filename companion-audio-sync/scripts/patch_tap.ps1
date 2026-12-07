$path = 'C:\Users\Fred\.openclaw\workspace\projects\audio-bridge\Program.cs'
$c = Get-Content $path -Raw

$old = @'
        var devName = Arg(args, "--device") ?? "CABLE Input";
        var host = Arg(args, "--host") ?? "127.0.0.1";
        var port = ArgInt(args, "--port", 47777);

        var dev = FindDevice(DataFlow.Render, devName);
        if (dev == null) { Log("Sender: device not found: " + devName); return 2; }

        using var udp = new UdpClient();
        udp.Connect(host, port);
        Log("Send: capturing [" + dev.FriendlyName + "] -> udp " + host + ":" + port);

        using var cap = new WasapiLoopbackCapture(dev);
        var target = new WaveFormat(Rate, 16, Channels);
        var buffered = new BufferedWaveProvider(cap.WaveFormat)
        {
            BufferDuration = TimeSpan.FromMilliseconds(200),
            DiscardOnBufferOverflow = true,
            ReadFully = false
        };
        cap.DataAvailable += (s, e) => { try { buffered.AddSamples(e.Buffer, 0, e.BytesRecorded); } catch { } };
        IWaveProvider src;
        if (IsFloat32(cap.WaveFormat) && cap.WaveFormat.SampleRate == Rate && cap.WaveFormat.Channels == Channels)
            src = new FloatTo16Provider(buffered, Rate, Channels);
        else if (cap.WaveFormat.BitsPerSample == 16 && cap.WaveFormat.SampleRate == Rate && cap.WaveFormat.Channels == Channels)
            src = buffered;
        else
            src = new FloatTo16Provider(new MediaFoundationResampler(buffered, new WaveFormat(Rate, 32, Channels)), Rate, Channels);

        cap.StartRecording();
'@

$new = @'
        var devName = Arg(args, "--device") ?? "CABLE Input";
        var tapExclude = Arg(args, "--tap-exclude");
        var host = Arg(args, "--host") ?? "127.0.0.1";
        var port = ArgInt(args, "--port", 47777);

        ITap tap;
        if (!string.IsNullOrWhiteSpace(tapExclude))
        {
            var name = tapExclude.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
                ? tapExclude.Substring(0, tapExclude.Length - 4) : tapExclude;
            var proc = Process.GetProcessesByName(name).FirstOrDefault();
            if (proc == null) { Log("Send: tap target not running: " + tapExclude); return 2; }
            tap = new ProcessTap(proc.Id, true);
            Log("Send: process-loopback tap (exclude " + tapExclude + " pid " + proc.Id + ") -> udp " + host + ":" + port);
        }
        else
        {
            var dev = FindDevice(DataFlow.Render, devName);
            if (dev == null) { Log("Sender: device not found: " + devName); return 2; }
            tap = new WasapiTap(dev);
            Log("Send: capturing [" + dev.FriendlyName + "] -> udp " + host + ":" + port);
        }

        using var udp = new UdpClient();
        udp.Connect(host, port);

        var buffered = new BufferedWaveProvider(tap.WaveFormat)
        {
            BufferDuration = TimeSpan.FromMilliseconds(200),
            DiscardOnBufferOverflow = true,
            ReadFully = false
        };
        tap.Data += (buf, count) => { try { buffered.AddSamples(buf, 0, count); } catch { } };
        IWaveProvider src;
        if (IsFloat32(tap.WaveFormat) && tap.WaveFormat.SampleRate == Rate && tap.WaveFormat.Channels == Channels)
            src = new FloatTo16Provider(buffered, Rate, Channels);
        else if (tap.WaveFormat.BitsPerSample == 16 && tap.WaveFormat.SampleRate == Rate && tap.WaveFormat.Channels == Channels)
            src = buffered;
        else
            src = new FloatTo16Provider(new MediaFoundationResampler(buffered, new WaveFormat(Rate, 32, Channels)), Rate, Channels);

        tap.Start();
'@

if (-not $c.Contains($old)) { throw 'RunSender anchor missing' }
$c = $c.Replace($old, $new)
if (-not $c.Contains('using AudioBridge;')) { $c = 'using AudioBridge;' + "`r`n" + $c }
[IO.File]::WriteAllText($path, $c, [Text.Encoding]::ASCII)
'patched'
