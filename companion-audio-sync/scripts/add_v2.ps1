$path = 'C:\Users\Fred\.openclaw\workspace\projects\audio-bridge\Program.cs'
$c = Get-Content $path -Raw

$anchor = '    private static int RunAutoSync(string[] args)'
if (-not $c.Contains($anchor)) { throw 'anchor missing' }

$block = @'
    private static int RunAutoSyncV2(string[] args)
    {
        var localName = Arg(args, "--local") ?? "XF243Y M3";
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
            double t1, t2, s1, s2, r1, r2;
            if (!MeasureDual(mic, lp, out t1, out t2, out s1, out s2, out r1, out r2))
            {
                Log("AutoSync: mic [" + mic.FriendlyName + "] heard no dual arrival");
                continue;
            }
            Log("AutoSync: mic [" + mic.FriendlyName + "] peaks " + s1.ToString("0.00") + "/" + s2.ToString("0.00") +
                " delta " + (t2 - t1).ToString("0.0") + " ms");
            double score = Math.Min(s1, s2);
            if (score > bestScore) { bestScore = score; best = mic; }
        }
        if (best == null || bestScore < 0.05) { Log("AutoSync: no usable microphone"); return 3; }

        var vals = new List<double>();
        double lastLocal = 0, lastRemote = 0;
        for (int i = 0; i < 5; i++)
        {
            double t1, t2, s1, s2, r1, r2;
            if (!MeasureDual(best, lp, out t1, out t2, out s1, out s2, out r1, out r2)) continue;
            vals.Add(t2 - t1);
            lastLocal = r1; lastRemote = r2;
            Log("AutoSync: round " + (i + 1) + " = " + (t2 - t1).ToString("0.0") + " ms (levels " + r1.ToString("0.000") + "/" + r2.ToString("0.000") + ")");
        }
        if (vals.Count == 0) { Log("AutoSync: no measurement"); return 3; }
        vals.Sort();
        double med = vals[vals.Count / 2];
        var inl = vals.Where(v => Math.Abs(v - med) <= 25.0).ToList();
        double spread = inl.Count > 1 ? inl[inl.Count - 1] - inl[0] : 0;
        Log("AutoSync: median=" + med.ToString("0.0") + " inliers=" + inl.Count + "/" + vals.Count + " spread=" + spread.ToString("0.0"));
        if (inl.Count < 3 || spread > 50.0) { Log("AutoSync: unstable - not applied"); return 4; }

        double value = Math.Max(0, inl[inl.Count / 2]);
        ApplyToAppConfig(local, value);
        Log("AutoSync: applied " + value.ToString("0") + " ms");

        if (lastLocal > 1e-5 && lastRemote > 1e-5)
        {
            double gain = lastRemote / lastLocal;
            Log("Volume: local=" + lastLocal.ToString("0.0000") + " remote=" + lastRemote.ToString("0.0000") + " gain=" + gain.ToString("0.00"));
            ApplyVolumeToConfig(local, gain);
        }
        return 0;
    }

    private static bool MeasureDual(MMDevice mic, ChirpPlayer player, out double t1, out double t2, out double s1, out double s2, out double r1, out double r2)
    {
        t1 = t2 = s1 = s2 = r1 = r2 = 0;
        int rate;
        var rec = RecordSingle(mic, player, 150, 1400, out rate);
        var tpl = GenerateClick(rate);
        if (!FindTwoPeaks(rec, tpl, rate, out t1, out t2, out s1, out s2)) return false;
        r1 = WindowRms(rec, rate, t1, 25);
        r2 = WindowRms(rec, rate, t2, 25);
        return true;
    }

    private static float[] RecordSingle(MMDevice mic, ChirpPlayer player, int playAtMs, int totalMs, out int micRate)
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
        SleepTo(sw, playAtMs);
        player.Play(GenerateClick(player.Rate));
        SleepTo(sw, totalMs);
        cap.StopRecording();
        Thread.Sleep(50);
        cap.Dispose();
        return list.ToArray();
    }

    private static bool FindTwoPeaks(float[] rec, float[] tpl, int rate, out double t1, out double t2, out double s1, out double s2)
    {
        t1 = t2 = s1 = s2 = 0;
        int from = MsToSample(100, rate);
        int to = rec.Length - tpl.Length;
        if (to <= from + tpl.Length) return false;

        double tplE = 0;
        for (int i = 0; i < tpl.Length; i++) tplE += tpl[i] * tpl[i];
        if (tplE <= 1e-12) return false;

        var pre = new double[rec.Length + 1];
        for (int i = 0; i < rec.Length; i++) pre[i + 1] = pre[i] + rec[i] * rec[i];

        var lagStart = new int[to - from + 1];
        var lagScore = new float[to - from + 1];
        double best = 0;
        int count = 0;
        for (int lag = from; lag < to; lag += 2)
        {
            double dot = 0;
            for (int i = 0; i < tpl.Length; i++) dot += rec[lag + i] * tpl[i];
            double e = pre[lag + tpl.Length] - pre[lag];
            if (e <= 1e-9) continue;
            double sc = dot / Math.Sqrt(e * tplE);
            lagStart[count] = lag;
            lagScore[count] = (float)sc;
            if (sc > best) best = sc;
            count++;
        }
        if (count < 2 || best <= 0) return false;

        double threshold = best * 0.45;
        int i1 = -1, i2 = -1;
        for (int i = 0; i < count; i++) { if (lagScore[i] >= threshold) { i1 = i; break; } }
        if (i1 < 0) return false;
        int minGap = MsToSample(40, rate);
        for (int i = i1 + 1; i < count; i++)
        {
            if (lagStart[i] - lagStart[i1] >= minGap && lagScore[i] >= threshold) { i2 = i; break; }
        }
        if (i2 < 0) return false;

        t1 = lagStart[i1] * 1000.0 / rate;
        t2 = lagStart[i2] * 1000.0 / rate;
        s1 = lagScore[i1];
        s2 = lagScore[i2];
        return true;
    }

    private static double WindowRms(float[] rec, int rate, double atMs, int halfMs)
    {
        int from = Math.Max(0, MsToSample((int)atMs - halfMs, rate));
        int to = Math.Min(rec.Length, MsToSample((int)atMs + halfMs, rate));
        if (to <= from) return 0;
        double sum = 0;
        for (int i = from; i < to; i++) sum += rec[i] * (double)rec[i];
        return Math.Sqrt(sum / (to - from));
    }

'@

$c = $c.Replace($anchor, $block + $anchor)
$c = $c.Replace('                case "autosync": return RunAutoSync(args);', '                case "autosync": return RunAutoSyncV2(args);')
[IO.File]::WriteAllText($path, $c, [Text.Encoding]::ASCII)
'v2 inserted'
