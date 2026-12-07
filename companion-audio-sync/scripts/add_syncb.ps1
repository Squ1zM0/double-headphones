$path = 'C:\Users\Fred\.openclaw\workspace\projects\audio-bridge\Program.cs'
$c = [IO.File]::ReadAllText($path).Replace("`r`n","`n")

if ($c.Contains('case "syncB"')) { 'already present'; return }

$anchor = '    private static int RunAutoSyncV2(string[] args)'
if (-not $c.Contains($anchor)) { throw 'anchor missing' }

$block = @'
    private static int RunAutoSyncB(string[] args)
    {
        var localName = Arg(args, "--local") ?? "XF243Y M3";
        var remoteName = Arg(args, "--remote") ?? "Realtek Digital Output";
        var local = FindDevice(DataFlow.Render, localName);
        var remote = FindDevice(DataFlow.Render, remoteName);
        if (local == null || remote == null) { Log("SyncB: device not found"); return 2; }

        using var lp = new ChirpPlayer(local);
        using var rp = new ChirpPlayer(remote);
        Thread.Sleep(200);

        using var en = NewEnum();
        var mics = en.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active)
                     .Where(m => !IsVirtualEndpoint(m.FriendlyName ?? string.Empty)).ToList();
        if (mics.Count == 0) { Log("SyncB: no physical microphone"); return 3; }

        MMDevice best = null;
        double bestScore = 0;
        foreach (var mic in mics)
        {
            double pl, pr, d;
            MeasureClicksB(mic, lp, rp, out pl, out pr, out d);
            Log("SyncB: mic [" + mic.FriendlyName + "] peaks " + pl.ToString("0.00") + "/" + pr.ToString("0.00"));
            double sc = Math.Min(pl, pr);
            if (sc > bestScore) { bestScore = sc; best = mic; }
        }
        if (best == null || bestScore < 0.05) { Log("SyncB: no usable microphone"); return 3; }

        var vals = new List<double>();
        for (int i = 0; i < 5; i++)
        {
            double pl, pr, d;
            MeasureClicksB(best, lp, rp, out pl, out pr, out d);
            if (!double.IsNaN(d)) { vals.Add(d); Log("SyncB: round " + (i + 1) + " = " + d.ToString("0.0") + " ms"); }
        }
        if (vals.Count == 0) { Log("SyncB: no measurement"); return 3; }
        vals.Sort();
        double med = vals[vals.Count / 2];
        var inl = vals.Where(v => Math.Abs(v - med) <= 25.0).ToList();
        double spread = inl.Count > 1 ? inl[inl.Count - 1] - inl[0] : 0;
        Log("SyncB: median=" + med.ToString("0.0") + " inliers=" + inl.Count + "/" + vals.Count + " spread=" + spread.ToString("0.0"));
        if (inl.Count < 3 || spread > 40.0) { Log("SyncB: unstable - not applied"); return 4; }
        double value = Math.Max(0, inl[inl.Count / 2]);
        ApplyToAppConfig(local, value);
        Log("SyncB: applied " + value.ToString("0") + " ms");
        return 0;
    }

    private static void MeasureClicksB(MMDevice mic, ChirpPlayer lp, ChirpPlayer rp, out double peakL, out double peakR, out double delta)
    {
        peakL = 0; peakR = 0; delta = double.NaN;
        int a = 150, b = 600, total = 2400;
        int rate;
        var rec = RecordClicksB(mic, lp, rp, a, b, total, out rate);
        var tpl = GenerateClick(rate);
        int lagL, lagR;
        peakL = BestLag(rec, tpl, MsToSample(a - 60, rate), MsToSample(a + 200, rate), out lagL);
        peakR = BestLag(rec, tpl, MsToSample(b - 50, rate), MsToSample(b + 1000, rate), out lagR);
        if (peakL < 0.05 || peakR < 0.05) return;
        double lms = lagL * 1000.0 / rate;
        double rms = lagR * 1000.0 / rate;
        delta = (rms - b) - (lms - a);
    }

    private static float[] RecordClicksB(MMDevice mic, ChirpPlayer local, ChirpPlayer remote, int aMs, int bMs, int totalMs, out int micRate)
    {
        var cap = new WasapiCapture(mic);
        micRate = cap.WaveFormat.SampleRate;
        int channels = cap.WaveFormat.Channels;
        bool isFloat = IsFloat32(cap.WaveFormat);
        bool is16 = !isFloat && cap.WaveFormat.BitsPerSample == 16;
        int bytesPer = cap.WaveFormat.BitsPerSample / 8;
        int frame = bytesPer * channels;
        var list = new List<float>(micRate * totalMs / 1000 + 4096);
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
        SleepTo(sw, aMs);
        local.Play(GenerateClick(local.Rate));
        SleepTo(sw, bMs);
        remote.Play(GenerateClick(remote.Rate));
        SleepTo(sw, totalMs);
        cap.StopRecording();
        Thread.Sleep(50);
        cap.Dispose();
        return list.ToArray();
    }

'@

$c = $c.Replace($anchor, $block + $anchor)
$c = $c.Replace('                case "sync326": ZeroLatencies(); Log("Sync326: baseline zeroed, measuring"); return RunAutoSync(args);',
                '                case "sync326": ZeroLatencies(); Log("Sync326: baseline zeroed, measuring"); return RunAutoSync(args);' + "`n" + '                case "syncB": ZeroLatencies(); Log("SyncB: baseline zeroed, measuring"); return RunAutoSyncB(args);')
[IO.File]::WriteAllText($path, $c, (New-Object System.Text.UTF8Encoding($false)))
'syncB added'
