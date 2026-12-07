$path = 'C:\Users\Fred\.openclaw\workspace\projects\audio-bridge\Program.cs'
$c = Get-Content $path -Raw

# 1) repair the duplicated brace
$bad = @'
                            suppressUntil = DateTime.UtcNow.AddMinutes(3);
                        {
'@
$good = @'
                            suppressUntil = DateTime.UtcNow.AddMinutes(3);
'@
if (-not $c.Contains($bad)) { throw 'brace anchor missing' }
$c = $c.Replace($bad, $good)

# 2) add volume matching after the delay is applied
$old = @'
        double value = Math.Max(0, inl[inl.Count / 2]);
        ApplyToAppConfig(local, value);
        Log("AutoSync: applied " + value.ToString("0") + " ms");
'@
$new = @'
        double value = Math.Max(0, inl[inl.Count / 2]);
        ApplyToAppConfig(local, value);
        Log("AutoSync: applied " + value.ToString("0") + " ms");
        MatchVolume(best, lp, rp, local);
'@
if (-not $c.Contains($old)) { throw 'apply anchor missing' }
$c = $c.Replace($old, $new)

# 3) insert volume helpers before RunAutoSync
$anchor = '    private static int RunAutoSync(string[] args)'
$helpers = @'
    private static void MatchVolume(MMDevice mic, ChirpPlayer lp, ChirpPlayer rp, MMDevice local)
    {
        var toneL = GenerateChirp(lp.Rate, true);
        var toneR = GenerateChirp(rp.Rate, true);
        double rmsL = MeasureLevel(mic, lp, toneL, lp.Rate);
        double rmsR = MeasureLevel(mic, rp, toneR, rp.Rate);
        if (rmsL <= 1e-4 || rmsR <= 1e-4) { Log("Volume: signal too low (L=" + rmsL.ToString("0.0000") + " R=" + rmsR.ToString("0.0000") + ")"); return; }
        double gain = rmsR / rmsL;
        Log("Volume: local=" + rmsL.ToString("0.0000") + " remote=" + rmsR.ToString("0.0000") + " gain=" + gain.ToString("0.00"));
        ApplyVolumeToConfig(local, gain);
    }

    private static double MeasureLevel(MMDevice mic, ChirpPlayer player, float[] tone, int rate)
    {
        var cap = new WasapiCapture(mic);
        int channels = cap.WaveFormat.Channels;
        bool isFloat = IsFloat32(cap.WaveFormat);
        bool is16 = !isFloat && cap.WaveFormat.BitsPerSample == 16;
        int bytesPer = cap.WaveFormat.BitsPerSample / 8;
        int frame = bytesPer * channels;
        int micRate = cap.WaveFormat.SampleRate;
        var list = new List<float>(micRate);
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
        SleepTo(sw, 200);
        player.Play(tone);
        SleepTo(sw, 800);
        cap.StopRecording();
        Thread.Sleep(60);
        cap.Dispose();
        var buf = list.ToArray();
        int from = MsToSample(300, micRate);
        int to = MsToSample(650, micRate);
        if (to > buf.Length) to = buf.Length;
        double sum = 0; int count = 0;
        for (int i = from; i < to; i++) { sum += buf[i] * (double)buf[i]; count++; }
        return count > 0 ? Math.Sqrt(sum / count) : 0;
    }

    private static void ApplyVolumeToConfig(MMDevice local, double gain)
    {
        try
        {
            var path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "DoubleHeadphones", "config.json");
            if (!File.Exists(path)) { Log("Volume: config not found"); return; }
            var node = JsonNode.Parse(File.ReadAllText(path))?.AsObject();
            if (node == null) return;
            string id = local.ID;
            double current = 1.0;
            JsonObject target = null;
            if (string.Equals(node["defaultDeviceAId"]?.GetValue<string>(), id, StringComparison.OrdinalIgnoreCase))
            {
                current = node["deviceAVolume"]?.GetValue<double>() ?? 1.0;
                node["deviceAVolume"] = Math.Round(Math.Clamp(current * gain, 0.05, 1.0), 2);
            }
            else if (string.Equals(node["defaultDeviceBId"]?.GetValue<string>(), id, StringComparison.OrdinalIgnoreCase))
            {
                current = node["deviceBVolume"]?.GetValue<double>() ?? 1.0;
                node["deviceBVolume"] = Math.Round(Math.Clamp(current * gain, 0.05, 1.0), 2);
            }
            else if (node["extraDevices"] is JsonArray extra)
            {
                foreach (var ex in extra)
                {
                    if (ex is JsonObject o && string.Equals(o["deviceId"]?.GetValue<string>(), id, StringComparison.OrdinalIgnoreCase))
                    {
                        current = o["volume"]?.GetValue<double>() ?? 1.0;
                        o["volume"] = Math.Round(Math.Clamp(current * gain, 0.05, 1.0), 2);
                    }
                }
            }
            File.WriteAllText(path, node.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
            Log("Volume: applied gain " + gain.ToString("0.00") + " (was " + current.ToString("0.00") + ")");
        }
        catch (Exception ex) { Log("Volume: apply failed - " + ex.Message); }
    }

'@
$c = $c.Replace($anchor, $helpers + $anchor)
[IO.File]::WriteAllText($path, $c, [Text.Encoding]::ASCII)
'patched'
