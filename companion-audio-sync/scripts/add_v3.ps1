$path = 'C:\Users\Fred\.openclaw\workspace\projects\audio-bridge\Program.cs'
$c = Get-Content $path -Raw

# --- 1) control channel: handle TONE as well as VOLADJ
$oldCtl = @'
                if (!s.StartsWith("VOLADJ", StringComparison.OrdinalIgnoreCase)) continue;
                var parts = s.Split(' ');
                if (parts.Length != 2) continue;
                if (!double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out double f)) continue;
                var vol = dev.AudioEndpointVolume;
                double cur = vol.MasterVolumeLevelScalar;
                double next = Math.Clamp(cur * f, 0.0, 1.0);
                vol.MasterVolumeLevelScalar = (float)next;
                Log("Recv: volume " + cur.ToString("0.00") + " -> " + next.ToString("0.00") + " (x" + f.ToString("0.000") + ")");
'@
$newCtl = @'
                var parts = s.Split(' ');
                if (parts.Length < 2) continue;

                if (s.StartsWith("TONE", StringComparison.OrdinalIgnoreCase))
                {
                    if (parts.Length != 3) continue;
                    if (!double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out double hz)) continue;
                    if (!int.TryParse(parts[2], out int ms)) ms = 60;
                    try
                    {
                        var mix = dev.AudioClient.MixFormat;
                        var samples = GenerateTone(mix.SampleRate, hz, Math.Clamp(ms, 20, 500));
                        using var o = new WasapiOut(dev, AudioClientShareMode.Shared, false, 30);
                        o.Init(new FloatMonoProvider(samples, mix));
                        o.Play();
                        Thread.Sleep(Math.Clamp(ms, 20, 500) + 50);
                        o.Stop();
                        Log("Recv: tone " + hz.ToString("0") + " Hz " + ms + " ms");
                    }
                    catch (Exception ex) { Log("Recv: tone failed - " + ex.Message); }
                    continue;
                }

                if (!s.StartsWith("VOLADJ", StringComparison.OrdinalIgnoreCase)) continue;
                if (parts.Length != 2) continue;
                if (!double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out double f)) continue;
                var vol = dev.AudioEndpointVolume;
                double cur = vol.MasterVolumeLevelScalar;
                double next = Math.Clamp(cur * f, 0.0, 1.0);
                vol.MasterVolumeLevelScalar = (float)next;
                Log("Recv: volume " + cur.ToString("0.00") + " -> " + next.ToString("0.00") + " (x" + f.ToString("0.000") + ")");
'@
if (-not $c.Contains($oldCtl)) { throw 'control anchor missing' }
$c = $c.Replace($oldCtl, $newCtl)

# --- 2) two-tone measurement engine
$anchor = '    private static int RunAutoSyncV2(string[] args)'
$block = @'
    private const double RemoteHz = 700;
    private const double LocalHz = 1600;

    private static int RunAutoSyncV3(string[] args)
    {
        var localName = Arg(args, "--local") ?? "XF243Y M3";
        var peerHost = Arg(args, "--peer") ?? Arg(args, "--host") ?? "10.0.0.36";
        var local = FindDevice(DataFlow.Render, localName);
        if (local == null) { Log("AutoSync: local device not found: " + localName); return 2; }

        using var lp = new ChirpPlayer(local);
        Thread.Sleep(200);

        using var en = NewEnum();
        var mics = en.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active)
                     .Where(m => !IsVirtualEndpoint(m.FriendlyName ?? string.Empty)).ToList();
        if (mics.Count == 0) { Log("AutoSync: no physical microphone"); return 3; }

        MMDevice best = null;
        double bestScore = 0;
        foreach (var mic in mics)
        {
            double d, rl, rr, sl, sr;
            if (!MeasureTwoTone(mic, lp, peerHost, out d, out rl, out rr, out sl, out sr))
            {
                Log("AutoSync: mic [" + mic.FriendlyName + "] no two-tone arrivals");
                continue;
            }
            Log("AutoSync: mic [" + mic.FriendlyName + "] peaks " + sl.ToString("0.00") + "/" + sr.ToString("0.00") + " delta " + d.ToString("0.0") + " ms");
            double score = Math.Min(sl, sr);
            if (score > bestScore) { bestScore = score; best = mic; }
        }
        if (best == null || bestScore < 0.05) { Log("AutoSync: no usable microphone"); return 3; }

        var vals = new List<double>();
        double lastLocal = 0, lastRemote = 0;
        for (int i = 0; i < 5; i++)
        {
            double d, rl, rr, sl, sr;
            if (!MeasureTwoTone(best, lp, peerHost, out d, out rl, out rr, out sl, out sr)) continue;
            vals.Add(d); lastLocal = rl; lastRemote = rr;
            Log("AutoSync: round " + (i + 1) + " = " + d.ToString("0.0") + " ms (levels " + rl.ToString("0.000") + "/" + rr.ToString("0.000") + ")");
        }
        if (vals.Count == 0) { Log("AutoSync: no measurement"); return 3; }
        vals.Sort();
        double med = vals[vals.Count / 2];
        var inl = vals.Where(v => Math.Abs(v - med) <= 25.0).ToList();
        double spread = inl.Count > 1 ? inl[inl.Count - 1] - inl[0] : 0;
        Log("AutoSync: median=" + med.ToString("0.0") + " inliers=" + inl.Count + "/" + vals.Count + " spread=" + spread.ToString("0.0"));
        if (inl.Count < 3 || spread > 40.0) { Log("AutoSync: unstable - not applied"); return 4; }

        double value = Math.Max(0, inl[inl.Count / 2]);
        ApplyToAppConfig(local, value);
        Log("AutoSync: applied " + value.ToString("0") + " ms");

        if (lastLocal > 0.0015 && lastRemote > 0.0015)
        {
            double diffDb = 20 * Math.Log10(lastRemote / lastLocal);
            Log("Volume: local=" + lastLocal.ToString("0.0000") + " remote=" + lastRemote.ToString("0.0000") + " (" + diffDb.ToString("0.0") + " dB)");
            if (Math.Abs(diffDb) > 1.0)
            {
                if (lastLocal >= lastRemote) ApplyVolumeToConfig(local, lastRemote / lastLocal);
                else
                {
                    double factor = lastLocal / lastRemote;
                    try
                    {
                        using var u = new UdpClient();
                        var b = System.Text.Encoding.ASCII.GetBytes("VOLADJ " + factor.ToString("0.000", CultureInfo.InvariantCulture));
                        u.Send(b, b.Length, peerHost, 47779);
                        Log("Volume: attenuating peer x" + factor.ToString("0.000"));
                    }
                    catch (Exception ex) { Log("Volume: peer set failed - " + ex.Message); }
                }
            }
            else Log("Volume: already within 1 dB");
        }
        return 0;
    }

    private static bool MeasureTwoTone(MMDevice mic, ChirpPlayer local, string peerHost, out double delta, out double rmsLocal, out double rmsRemote, out double scoreLocal, out double scoreRemote)
    {
        delta = rmsLocal = rmsRemote = scoreLocal = scoreRemote = 0;
        int rate;
        var rec = RecordTwoTone(mic, local, peerHost, 200, 800, 1800, out rate);
        var tRemote = GenerateTone(rate, RemoteHz, 60);
        var tLocal = GenerateTone(rate, LocalHz, 60);

        int lagR, lagL;
        scoreRemote = BestLag(rec, tRemote, MsToSample(120, rate), MsToSample(900, rate), out lagR);
        scoreLocal = BestLag(rec, tLocal, MsToSample(700, rate), MsToSample(1500, rate), out lagL);
        if (scoreRemote < 0.05 || scoreLocal < 0.05 || lagR < 0 || lagL < 0) return false;

        double aRemote = lagR * 1000.0 / rate;
        double aLocal = lagL * 1000.0 / rate;
        delta = (aRemote - aLocal) + 600.0;
        rmsRemote = WindowRms(rec, rate, aRemote, 25);
        rmsLocal = WindowRms(rec, rate, aLocal, 25);
        return true;
    }

    private static float[] RecordTwoTone(MMDevice mic, ChirpPlayer local, string peerHost, int remoteAtMs, int localAtMs, int totalMs, out int micRate)
    {
        var cap = new WasapiCapture(mic);
        micRate = cap.WaveFormat.SampleRate;
        int channels = cap.WaveFormat.Channels;
        bool isFloat = IsFloat32(cap.WaveFormat);
        bool is16 = !isFloat && cap.WaveFormat.BitsPerSample == 16;
        int bytesPer = cap.WaveFormat.BitsPerSample / 8;
        int frame = bytesPer * channels;
        var list = new List<float>(micRate * totalMs / 1000 + 2048);
        cap.DataAvailable += (s, e) =>
        {
            int n = e.BytesRecorded / frame;
            for (int i = 0; i < n; i++)
            {
                float acc = 0;
                for (int c = 0; c < channels; c++)
                {
                    int o = i * frame + c * bytesPer;
                    if (isFloat) acc += BitConverter.ToSingle(e.Buffer, o);
                    else if (is16) acc += BitConverter.ToInt16(e.Buffer, o) / 32768f;
                    else acc += (BitConverter.ToInt32(e.Buffer, o) >> 8) / 8388608f;
                }
                list.Add(acc / channels);
            }
        };

        var sw = Stopwatch.StartNew();
        cap.StartRecording();
        SleepTo(sw, remoteAtMs);
        try
        {
            using var u = new UdpClient();
            var msg = System.Text.Encoding.ASCII.GetBytes("TONE " + RemoteHz.ToString("0", CultureInfo.InvariantCulture) + " 60");
            u.Send(msg, msg.Length, peerHost, 47779);
        }
        catch (Exception ex) { Log("AutoSync: peer tone failed - " + ex.Message); }
        SleepTo(sw, localAtMs);
        local.Play(GenerateTone(local.Rate, LocalHz, 60));
        SleepTo(sw, totalMs);
        cap.StopRecording();
        Thread.Sleep(50);
        cap.Dispose();
        return list.ToArray();
    }

    private static float[] GenerateTone(int rate, double hz, int ms)
    {
        int n = Math.Max(64, rate * ms / 1000);
        var buf = new float[n];
        double dur = ms / 1000.0;
        for (int i = 0; i < n; i++)
        {
            double t = (double)i / rate;
            double edge = 0.005;
            double env = Math.Min(1.0, Math.Min(t / edge, (dur - t) / edge));
            if (env < 0) env = 0;
            buf[i] = (float)(0.5 * env * Math.Sin(2 * Math.PI * hz * t));
        }
        return buf;
    }

'@
if (-not $c.Contains($anchor)) { throw 'v2 anchor missing' }
$c = $c.Replace($anchor, $block + $anchor)
$c = $c.Replace('                case "autosync": return RunAutoSyncV2(args);', '                case "autosync": return RunAutoSyncV3(args);')
$c = $c.Replace('                            RunAutoSyncV2(args);', '                            RunAutoSyncV3(args);')
$c = $c.Replace('        int rc = RunAutoSyncV2(args);', '        int rc = RunAutoSyncV3(args);')

[IO.File]::WriteAllText($path, $c, [Text.Encoding]::ASCII)
'v3 inserted'
