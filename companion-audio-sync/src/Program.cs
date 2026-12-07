using System.Globalization;
using AudioBridge;
using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Threading;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

internal static class Program
{
    private const int Rate = 48000;
    private const int Channels = 2;
    private const int FrameMs = 2;
    private const int FramesPerPacket = Rate * FrameMs / 1000;
    private const int PayloadBytes = FramesPerPacket * Channels * 2;
    private const int HeaderBytes = 10;
    private static readonly byte[] Magic = { (byte)'A', (byte)'B', (byte)'R', (byte)'1' };

    private static int Main(string[] args)
    {
        try
        {
            EnsureConsole(args);
            if (args.Length == 0) return Help();
            switch (args[0].ToLowerInvariant())
            {
                case "list": return ListDevices();
                case "send": return RunSender(args);
                case "recv": return RunReceiver(args);
                case "tone": return RunTone(args);
                case "probe": return RunProbe(args);
                case "calibrate": return RunCalibrate(args);
                case "mic": return RunMic(args);
                case "loopcheck": return RunLoopCheck(args);
                case "beep": return RunBeep(args);
                case "autosync": return RunAutoSyncV2(args);
                case "watch": return RunWatch(args);
                case "refresh": return RunRefresh(args);
                case "sync326": ZeroLatencies(); Log("Sync326: baseline zeroed, measuring"); return RunAutoSync(args);
                case "syncb": ZeroLatencies(); Log("SyncB: baseline zeroed, measuring"); return RunAutoSyncB(args);
                case "panel": return PanelWindow.Run();
                case "retest": return RunAutoSyncB(args);
                case "apply": { int rc = RunAutoSyncB(args); if (rc == 0) { RestartApp(); Thread.Sleep(6000); ClickShareWhenReady(); } return rc; }
                case "click": ClickShare(); return 0;
                default: return Help();
            }
        }
        catch (Exception ex)
        {
            Log("FATAL: " + ex);
            return 1;
        }
    }

    private static int Help()
    {
        Console.WriteLine("AudioBridge - LAN audio hop for Double Headphones");
        Console.WriteLine("  AudioBridge list");
        Console.WriteLine("  AudioBridge send --device \"CABLE Input\" --host 10.0.0.x [--port 47777]");
        Console.WriteLine("  AudioBridge recv [--device \"Speakers\"] [--port 47777]");
        Console.WriteLine("  AudioBridge tone --device \"CABLE Input\" [--seconds 6]");
        Console.WriteLine("  AudioBridge probe [--device \"Speakers\"] [--seconds 4]");
        Console.WriteLine("  AudioBridge calibrate [--local \"Speakers\"] [--remote \"CABLE Input\"] [--apply]");
        Console.WriteLine("  AudioBridge mic [--device \"Headset\"] [--unmute]");
        Console.WriteLine("  AudioBridge loopcheck [--play \"CABLE Input\"] [--record \"CABLE Output\"]");
        Console.WriteLine("  AudioBridge beep [--local \"Speakers\"] [--remote \"CABLE Input\"] [--delay ms]");
        Console.WriteLine("  AudioBridge autosync [--local \"Speakers\"] [--remote \"CABLE Input\"]");
        return 0;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AttachConsole(int dwProcessId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AllocConsole();

    private static void EnsureConsole(string[] args)
    {
        if (args.Length == 0) return;
        var mode = args[0].ToLowerInvariant();
        if (mode != "list" && mode != "tone" && mode != "probe" && mode != "help") return;
        if (!AttachConsole(-1)) AllocConsole();
    }

    private static string? Arg(string[] a, string name)
    {
        for (int i = 1; i < a.Length - 1; i++)
            if (string.Equals(a[i], name, StringComparison.OrdinalIgnoreCase)) return a[i + 1];
        return null;
    }

    private static int ArgInt(string[] a, string name, int fallback)
    {
        var v = Arg(a, name);
        return int.TryParse(v, out var n) ? n : fallback;
    }

    private static void Log(string s)
    {
        var line = DateTime.Now.ToString("HH:mm:ss.fff") + " " + s;
        Console.WriteLine(line);
        try
        {
            var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AudioBridge");
            Directory.CreateDirectory(dir);
            File.AppendAllText(Path.Combine(dir, "audiobridge.log"), line + Environment.NewLine);
        }
        catch { }
    }

    private static MMDeviceEnumerator NewEnum() => new MMDeviceEnumerator();

    private static MMDevice? FindDevice(DataFlow flow, string? query)
    {
        using var en = NewEnum();
        var devices = en.EnumerateAudioEndPoints(flow, DeviceState.Active).ToList();
        if (devices.Count == 0) return null;
        if (string.IsNullOrWhiteSpace(query)) return devices[0];
        var exact = devices.FirstOrDefault(d => string.Equals(d.FriendlyName, query, StringComparison.OrdinalIgnoreCase));
        if (exact != null) return exact;
        var part = devices.FirstOrDefault(d => d.FriendlyName.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0);
        return part;
    }

    private static int ListDevices()
    {
        using var en = NewEnum();
        foreach (var flow in new[] { DataFlow.Render, DataFlow.Capture })
        {
            Console.WriteLine(flow == DataFlow.Render ? "RENDER (playback):" : "CAPTURE (recording):");
            foreach (var d in en.EnumerateAudioEndPoints(flow, DeviceState.Active))
                Console.WriteLine("  [" + d.FriendlyName + "]  " + d.AudioClient.MixFormat);
        }
        return 0;
    }

    [DllImport("winmm.dll", EntryPoint = "timeBeginPeriod")]
    private static extern uint TimeBeginPeriod(uint ms);

    [DllImport("winmm.dll", EntryPoint = "timeEndPeriod")]
    private static extern uint TimeEndPeriod(uint ms);
    private static int RunSender(string[] args)
    {
        TimeBeginPeriod(1);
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
            try
            {
                var cfgPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "DoubleHeadphones", "config.json");
                if (File.Exists(cfgPath))
                {
                    var node = JsonNode.Parse(File.ReadAllText(cfgPath))?.AsObject();
                    if (node != null)
                    {
                        node["transportDeviceId"] = dev.ID;
                        File.WriteAllText(cfgPath, node.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
                    }
                }
            }
            catch { }
        }

        using var udp = new UdpClient();
        udp.Connect(host, port);

        var buffered = new BufferedWaveProvider(tap.WaveFormat)
        {
            BufferDuration = TimeSpan.FromMilliseconds(500),
            DiscardOnBufferOverflow = true,
            ReadFully = true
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
            while (true)
            {
                long wait = due - clock.ElapsedMilliseconds;
                if (wait <= 0) break;
                if (wait > 2) Thread.Sleep((int)(wait - 1));
                else Thread.SpinWait(200);
            }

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
                Log("Send: " + pkts + " packets, " + (pkts / real).ToString("0.0") + " pps, buffer " + (buffered.BufferedBytes * 1000 / (Rate * Channels * 2)) + " ms");
                lastReport.Restart();
            }
        }
    }

    private static int lowWater = 90;
    private static int highWater = 300;

    private static int RunReceiver(string[] args)
    {
        lowWater = ArgInt(args, "--low", 90);
        highWater = ArgInt(args, "--high", 300);
        var devName = Arg(args, "--device");
        var port = ArgInt(args, "--port", 47777);
        bool exclusive = args.Any(a => string.Equals(a, "--exclusive", StringComparison.OrdinalIgnoreCase));

        var dev = FindDevice(DataFlow.Render, devName);
        if (dev == null) { Log("Receiver: device not found: " + (devName ?? "<default>")); return 2; }

        var mix = dev.AudioClient.MixFormat;
        var buffered = new BufferedWaveProvider(new WaveFormat(Rate, 16, Channels))
        {
            BufferDuration = TimeSpan.FromMilliseconds(500),
            DiscardOnBufferOverflow = true,
            ReadFully = true
        };
        IWaveProvider outProv;
        if (IsFloat32(mix) && mix.SampleRate == Rate && mix.Channels == Channels)
            outProv = new Int16ToFloatProvider(buffered, mix);
        else if (mix.BitsPerSample == 16 && mix.SampleRate == Rate && mix.Channels == Channels)
            outProv = buffered;
        else
            outProv = new MediaFoundationResampler(buffered, mix) { ResamplerQuality = 30 };
        var gate = new GateProvider(outProv);
        outProv = gate;
        var ctlThread = new Thread(() => ControlLoop(dev)) { IsBackground = true };
        ctlThread.Start();
        var output = new WasapiOut(dev, exclusive ? AudioClientShareMode.Exclusive : AudioClientShareMode.Shared, false, 20);
        try
        {
            output.Init(outProv);
        }
        catch (Exception ex)
        {
            Log("Recv: " + (exclusive ? "exclusive" : "shared") + " init failed (" + ex.Message + ") - falling back to shared");
            output.Dispose();
            output = new WasapiOut(dev, AudioClientShareMode.Shared, false, 20);
            output.Init(outProv);
        }

        Log("Recv: playing [" + dev.FriendlyName + "] mix=" + mix + " on udp port " + port);
        Console.WriteLine("WAITING");

        using var udp = new UdpClient(new IPEndPoint(IPAddress.Any, port));
        udp.Client.ReceiveBufferSize = 1024 * 1024;
        var remote = new IPEndPoint(IPAddress.Any, 0);
        bool started = false;
        int prebuffer = 6;
        int pkts = 0, lost = 0;
        uint expect = 0;
        var lastReport = Stopwatch.StartNew();
        var clock = Stopwatch.StartNew();
        double emaDepth = 0;
        int lastLost = 0;
        long lastLossAt = -10000;
        long mutedAt = 0;

        while (true)
        {
            var data = udp.Receive(ref remote);
            if (data.Length != HeaderBytes + PayloadBytes) continue;
            for (int i = 0; i < 4; i++) if (data[i] != Magic[i]) goto skip;
            {
                uint s = BitConverter.ToUInt32(data, 4);
                if (expect != 0 && s > expect) lost += (int)(s - expect);
                expect = s + 1;
                buffered.AddSamples(data, HeaderBytes, PayloadBytes);
                pkts++;

                var depthMs = buffered.BufferedDuration.TotalMilliseconds;
                emaDepth = emaDepth <= 0 ? depthMs : emaDepth * 0.85 + depthMs * 0.15;

                bool lossNow = lost != lastLost;
                if (lossNow) { lastLost = lost; lastLossAt = clock.ElapsedMilliseconds; }
                bool recentLoss = clock.ElapsedMilliseconds - lastLossAt < 400;

                // fixed watermarks with a wide dead band; EMA is logged only, never used to set thresholds
                double LOW_WATER = lowWater;
                double HIGH_WATER = highWater;
                const long MIN_DWELL_MS = 1000;
                double low = LOW_WATER;
                double high = HIGH_WATER;

                if (!gate.Muted)
                {
                    if (depthMs < low || recentLoss)
                    {
                        gate.Muted = true;
                        mutedAt = clock.ElapsedMilliseconds;
                        Log("Recv: gate CLOSED depth=" + (int)depthMs + "ms low=" + (int)low + " loss=" + (lossNow ? "now" : "recent"));
                    }
                }
                else if (depthMs >= high && clock.ElapsedMilliseconds - mutedAt > MIN_DWELL_MS)
                {
                    gate.Muted = false;
                    Log("Recv: gate OPEN depth=" + (int)depthMs + "ms high=" + (int)high);
                }

                if (!started && pkts >= prebuffer)
                {
                    output.Play();
                    started = true;
                    Log("Recv: first audio from " + remote + ", playback started");
                }

                if (depthMs > highWater + 120)
                {
                    double excess = Math.Min(depthMs - (highWater + 100.0), 20.0);
                    int drop = (int)(excess * buffered.WaveFormat.AverageBytesPerSecond / 1000);
                    if (drop > buffered.BufferedBytes) drop = buffered.BufferedBytes;
                    if (drop > 0) { var skip = new byte[drop]; buffered.Read(skip, 0, drop); }
                }
            }
        skip:
            if (lastReport.ElapsedMilliseconds >= 5000)
            {
                Log("Recv: " + pkts + " packets, lost " + lost + ", buffer " + (int)buffered.BufferedDuration.TotalMilliseconds + " ms");
                lastReport.Restart();
            }
        }
    }

    private static int RunTone(string[] args)
    {
        var devName = Arg(args, "--device") ?? "CABLE Input";
        var seconds = ArgInt(args, "--seconds", 6);
        var dev = FindDevice(DataFlow.Render, devName);
        if (dev == null) { Log("Tone: device not found: " + devName); return 2; }

        var tone = new SignalGenerator(Rate, Channels) { Gain = 0.25, Frequency = 440, Type = SignalGeneratorType.Sin };
        var wp = new SampleToWaveProvider16(tone);
        using var output = new WasapiOut(dev, AudioClientShareMode.Shared, false, 100);
        output.Init(wp);
        Log("Tone: 440 Hz " + seconds + "s -> [" + dev.FriendlyName + "]");
        output.Play();
        Thread.Sleep(seconds * 1000);
        output.Stop();
        Log("Tone: done");
        return 0;
    }

    private static int RunProbe(string[] args)
    {
        var devName = Arg(args, "--device");
        var seconds = ArgInt(args, "--seconds", 4);
        var dev = FindDevice(DataFlow.Render, devName);
        if (dev == null) { Log("Probe: device not found: " + (devName ?? "<default>")); return 2; }

        using var cap = new WasapiLoopbackCapture(dev);
        var fmt = cap.WaveFormat;
        Log("Probe: listening to [" + dev.FriendlyName + "] " + fmt + " for " + seconds + "s");
        double peakWindow = 0;
        var sw = Stopwatch.StartNew();
        cap.DataAvailable += (s, e) =>
        {
            double sum = 0; int count = 0;
            if (fmt.Encoding == WaveFormatEncoding.IeeeFloat && fmt.BitsPerSample == 32)
            {
                for (int i = 0; i + 4 <= e.BytesRecorded; i += 4)
                {
                    float v = BitConverter.ToSingle(e.Buffer, i);
                    sum += v * v; count++;
                }
            }
            else if (fmt.BitsPerSample == 16)
            {
                for (int i = 0; i + 2 <= e.BytesRecorded; i += 2)
                {
                    short v = BitConverter.ToInt16(e.Buffer, i);
                    double f = v / 32768.0;
                    sum += f * f; count++;
                }
            }
            if (count > 0)
            {
                double rms = Math.Sqrt(sum / count);
                if (rms > peakWindow) peakWindow = rms;
            }
            if (sw.ElapsedMilliseconds >= 500)
            {
                Log("Probe RMS=" + peakWindow.ToString("0.0000"));
                peakWindow = 0;
                sw.Restart();
            }
        };
        cap.StartRecording();
        Thread.Sleep(seconds * 1000);
        cap.StopRecording();
        Log("Probe: done");
        return 0;
    }

    private static int RunMic(string[] args)
    {
        var name = Arg(args, "--device");
        bool unmute = args.Any(a => string.Equals(a, "--unmute", StringComparison.OrdinalIgnoreCase));
        var dev = FindDevice(DataFlow.Capture, name);
        if (dev == null) { Log("Mic: not found: " + (name ?? "<default>")); return 2; }
        var vol = dev.AudioEndpointVolume;
        Log("Mic: [" + dev.FriendlyName + "] mute=" + vol.Mute + " level=" + vol.MasterVolumeLevelScalar.ToString("0.00"));
        if (unmute && vol.Mute)
        {
            vol.Mute = false;
            Log("Mic: unmuted -> mute=" + vol.Mute);
        }
        return 0;
    }

    private static int RunLoopCheck(string[] args)
    {
        var playName = Arg(args, "--play") ?? "CABLE Input";
        var recName = Arg(args, "--record") ?? "CABLE Output";
        var play = FindDevice(DataFlow.Render, playName);
        var rec = FindDevice(DataFlow.Capture, recName);
        if (play == null || rec == null) { Log("Loopcheck: device not found"); return 2; }

        using var player = new ChirpPlayer(play);
        Thread.Sleep(200);

        var cap = new WasapiCapture(rec);
        int rate = cap.WaveFormat.SampleRate;
        int channels = cap.WaveFormat.Channels;
        bool isFloat = IsFloat32(cap.WaveFormat);
        bool is16 = !isFloat && cap.WaveFormat.BitsPerSample == 16;
        int bytesPer = cap.WaveFormat.BitsPerSample / 8;
        int frame = bytesPer * channels;
        var list = new List<float>(rate * 2);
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
        SleepTo(sw, 300);
        player.Play(GenerateChirp(player.Rate, true));
        SleepTo(sw, 900);
        cap.StopRecording();
        Thread.Sleep(150);
        cap.Dispose();

        var buf = list.ToArray();
        var tpl = GenerateChirp(rate, true);
        int lag;
        double score = BestLag(buf, tpl, MsToSample(150, rate), MsToSample(880, rate), out lag);
        if (lag < 0) { Log("Loopcheck: no peak"); return 3; }
        double arrival = lag * 1000.0 / rate - 300;
        Log("Loopcheck: [" + play.FriendlyName + "] -> [" + rec.FriendlyName + "] = " + arrival.ToString("0.0") + " ms (score " + score.ToString("0.00") + ")");
        return 0;
    }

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
    private static int RunBeep(string[] args)
    {
        var localName = Arg(args, "--local") ?? "Speakers";
        var remoteName = Arg(args, "--remote") ?? "CABLE Input";
        int startDelay = ArgInt(args, "--delay", 0);
        int period = ArgInt(args, "--period", 900);
        var local = FindDevice(DataFlow.Render, localName);
        var remote = FindDevice(DataFlow.Render, remoteName);
        if (local == null || remote == null) { Log("Beep: device not found"); return 2; }

        var state = new DelayState { Value = Math.Max(0, startDelay) };
        var lp = new ChirpPlayer(local);
        var rp = new ChirpPlayer(remote);
        Thread.Sleep(200);
        var clickLocal = GenerateClick(lp.Rate);
        var clickRemote = GenerateClick(rp.Rate);

        var worker = new Thread(() =>
        {
            while (!state.Stop)
            {
                int d = state.Value;
                int half = period / 2;
                rp.Play(clickRemote);
                int first = half + d;
                if (first < 80) first = 80;
                Thread.Sleep(first);
                lp.Play(clickLocal);
                int second = period - first;
                if (second < 80) second = 80;
                Thread.Sleep(second);
            }
        }) { IsBackground = true };
        worker.Start();

        var form = new System.Windows.Forms.Form
        {
            Text = "Beep Sync",
            Width = 380,
            Height = 240,
            TopMost = true,
            StartPosition = System.Windows.Forms.FormStartPosition.CenterScreen,
            FormBorderStyle = System.Windows.Forms.FormBorderStyle.FixedDialog,
            MaximizeBox = false
        };
        var lbl = new System.Windows.Forms.Label
        {
            Left = 16,
            Top = 12,
            Width = 340,
            Height = 30,
            Font = new System.Drawing.Font("Segoe UI", 14f),
            Text = "Delay: " + state.Value + " ms"
        };
        System.Action<int> adjust = delta =>
        {
            state.Value = Math.Max(0, state.Value + delta);
            lbl.Text = "Delay: " + state.Value + " ms";
        };
        var b25 = new System.Windows.Forms.Button { Text = "-25", Left = 16, Top = 56, Width = 80 };
        var b5 = new System.Windows.Forms.Button { Text = "-5", Left = 102, Top = 56, Width = 80 };
        var p5 = new System.Windows.Forms.Button { Text = "+5", Left = 188, Top = 56, Width = 80 };
        var p25 = new System.Windows.Forms.Button { Text = "+25", Left = 274, Top = 56, Width = 80 };
        var stop = new System.Windows.Forms.Button { Text = "Stop", Left = 16, Top = 96, Width = 338 };
        b25.Click += (s, e) => adjust(-25);
        b5.Click += (s, e) => adjust(-5);
        p5.Click += (s, e) => adjust(5);
        p25.Click += (s, e) => adjust(25);
        var applyBtn = new System.Windows.Forms.Button { Text = "Apply to app + restart", Left = 16, Top = 136, Width = 338, Height = 34 };
        applyBtn.Click += (s, e) =>
        {
            ApplyToAppConfig(local, state.Value);
            RestartApp();
            form.Close();
        };
        stop.Click += (s, e) => form.Close();
        form.FormClosing += (s, e) => { state.Stop = true; };
        form.Controls.Add(lbl);
        form.Controls.Add(b25);
        form.Controls.Add(b5);
        form.Controls.Add(p5);
        form.Controls.Add(p25);
        form.Controls.Add(stop);
        form.Controls.Add(applyBtn);

        Log("Beep: GUI start delay=" + state.Value + " ms");
        var ui = new Thread(() => System.Windows.Forms.Application.Run(form));
        ui.SetApartmentState(ApartmentState.STA);
        ui.Start();
        ui.Join();

        state.Stop = true;
        Thread.Sleep(100);
        lp.Dispose();
        rp.Dispose();
        Log("Beep: final delay=" + state.Value + " ms");
        return 0;
    }
    private static void RestartApp()
    {
        try
        {
            foreach (var p in Process.GetProcessesByName("DoubleHeadphones"))
            {
                try { p.Kill(); } catch { }
            }
            Thread.Sleep(1500);
            var exe = @"C:\Users\lkjhg\Apps\DoubleHeadphones\DoubleHeadphones.exe";
            if (File.Exists(exe))
                Process.Start(new ProcessStartInfo(exe) { UseShellExecute = true, WorkingDirectory = Path.GetDirectoryName(exe) });
        }
        catch (Exception ex) { Log("RestartApp: " + ex.Message); }
    }

    private sealed class DelayState
    {
        public volatile int Value;
        public volatile bool Stop;
    }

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

    private static int RunRefresh(string[] args)
    {
        bool noShare = args.Any(a => string.Equals(a, "--noshare", StringComparison.OrdinalIgnoreCase));
        Log("Refresh: zeroing all latency dials");
        ZeroLatencies();
        RestartApp();
        Thread.Sleep(6000);
        int rc = RunAutoSyncB(args);
        if (rc != 0) { Log("Refresh: sync failed, leaving zeroed"); return rc; }
        RestartApp();
        Thread.Sleep(7000);
        if (!noShare) ClickShare();
        Log("Refresh: done");
        return 0;
    }

    private static void ZeroLatencies()
    {
        try
        {
            var path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "DoubleHeadphones", "config.json");
            if (!File.Exists(path)) { Log("Refresh: config not found"); return; }
            var node = JsonNode.Parse(File.ReadAllText(path))?.AsObject();
            if (node == null) return;
            node["deviceALatencyMs"] = 0;
            node["deviceBLatencyMs"] = 0;
            if (node["extraDevices"] is JsonArray extra)
            {
                foreach (var ex in extra) { if (ex is JsonObject o) o["latencyMs"] = 0; }
            }
            File.WriteAllText(path, node.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
            Log("Refresh: latencies set to 0");
        }
        catch (Exception ex) { Log("Refresh: zero failed - " + ex.Message); }
    }
    private static volatile bool refreshRequested;

    private static void HookRefreshButton()
    {
        IntPtr attached = IntPtr.Zero;
        while (true)
        {
            try
            {
                var proc = Process.GetProcessesByName("DoubleHeadphones").FirstOrDefault();
                if (proc != null)
                {
                    var root = System.Windows.Automation.AutomationElement.RootElement;
                    var win = root.FindFirst(System.Windows.Automation.TreeScope.Children,
                        new System.Windows.Automation.PropertyCondition(System.Windows.Automation.AutomationElement.ProcessIdProperty, proc.Id));
                    if (win != null && proc.MainWindowHandle != attached)
                    {
                        attached = proc.MainWindowHandle;
                        var buttons = win.FindAll(System.Windows.Automation.TreeScope.Descendants,
                            new System.Windows.Automation.PropertyCondition(System.Windows.Automation.AutomationElement.ControlTypeProperty, System.Windows.Automation.ControlType.Button));
                        foreach (System.Windows.Automation.AutomationElement b in buttons)
                        {
                            string name = b.Current.Name ?? string.Empty;
                            if (name.IndexOf("refresh", StringComparison.OrdinalIgnoreCase) >= 0)
                            {
                                System.Windows.Automation.Automation.AddAutomationEventHandler(
                                    System.Windows.Automation.InvokePattern.InvokedEvent, b, System.Windows.Automation.TreeScope.Element,
                                    (s, e) => { Log("Watch: refresh button pressed"); refreshRequested = true; });
                                Log("Watch: hooked refresh button [" + name + "]");
                            }
                        }
                    }
                }
            }
            catch (Exception ex) { Log("Watch: hook - " + ex.Message); }
            Thread.Sleep(2000);
        }
    }
    private static int RunWatch(string[] args)
    {
        var logPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "DoubleHeadphones", "logs", "doubleheadphones.log");
        long pos = 0;
        try { if (File.Exists(logPath)) pos = new FileInfo(logPath).Length; } catch { }
        Log("Watch: watching " + logPath + " from " + pos);
        new Thread(HookRefreshButton) { IsBackground = true }.Start();
        var suppressUntil = DateTime.MinValue;

        while (true)
        {
            try
            {
                if (File.Exists(logPath))
                {
                    var fi = new FileInfo(logPath);
                    if (fi.Length > pos)
                    {
                        string text;
                        using (var fs = new FileStream(logPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                        {
                            fs.Seek(pos, SeekOrigin.Begin);
                            using var sr = new StreamReader(fs);
                            text = sr.ReadToEnd();
                            pos = fs.Position;
                        }
                        if (text.IndexOf("Share start:", StringComparison.OrdinalIgnoreCase) >= 0 && DateTime.UtcNow > suppressUntil)
                        {
                            suppressUntil = DateTime.UtcNow.AddMinutes(3);
                            Log("Watch: share detected - syncing");
                            RunAutoSyncV2(args);
                            Log("Watch: restarting app to load delay");
                            RestartApp();
                            Thread.Sleep(7000);
                            ClickShare();
                        }
                    }
                }
                if (refreshRequested)
                {
                    refreshRequested = false;
                    Log("Watch: refresh requested - zeroing and resyncing");
                    RunRefresh(args);
                    suppressUntil = DateTime.UtcNow.AddMinutes(3);
                }
            }
            catch (Exception ex) { Log("Watch: " + ex.Message); }
            Thread.Sleep(1000);
        }
    }

    private static void ClickShareWhenReady()
    {
        var appLog = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "DoubleHeadphones", "logs", "doubleheadphones.log");
        for (int attempt = 0; attempt < 10; attempt++)
        {
            long mark = 0;
            try { if (File.Exists(appLog)) mark = new FileInfo(appLog).Length; } catch { }
            ClickShare();
            Thread.Sleep(1600);
            try
            {
                if (File.Exists(appLog))
                {
                    using var fs = new FileStream(appLog, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                    fs.Seek(Math.Min(mark, fs.Length), SeekOrigin.Begin);
                    using var sr = new StreamReader(fs);
                    if (sr.ReadToEnd().IndexOf("Share start:", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        Log("Click: sharing started (attempt " + (attempt + 1) + ")");
                        return;
                    }
                }
            }
            catch { }
        }
        Log("Click: sharing did not start after retries");
    }
    private static void ClickShare()
    {
        try
        {
            var proc = Process.GetProcessesByName("DoubleHeadphones").FirstOrDefault();
            if (proc == null) { Log("Click: app not running"); return; }
            var root = System.Windows.Automation.AutomationElement.RootElement;
            var cond = new System.Windows.Automation.PropertyCondition(System.Windows.Automation.AutomationElement.ProcessIdProperty, proc.Id);
            var win = root.FindFirst(System.Windows.Automation.TreeScope.Children, cond);
            if (win == null) { Log("Click: app window not found"); return; }
            var buttons = win.FindAll(System.Windows.Automation.TreeScope.Descendants,
                new System.Windows.Automation.PropertyCondition(System.Windows.Automation.AutomationElement.ControlTypeProperty, System.Windows.Automation.ControlType.Button));
            Log("Click: found " + buttons.Count + " buttons");
            foreach (System.Windows.Automation.AutomationElement b in buttons)
            {
                string name = b.Current.Name ?? string.Empty;
                Log("Click: button [" + name + "]");
                if (name.IndexOf("Share", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    if (b.TryGetCurrentPattern(System.Windows.Automation.InvokePattern.Pattern, out object pat))
                    {
                        ((System.Windows.Automation.InvokePattern)pat).Invoke();
                        Log("Click: invoked [" + name + "]");
                        return;
                    }
                }
            }
            Log("Click: no Share button matched");
        }
        catch (Exception ex) { Log("Click: " + ex.Message); }
    }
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
    [DllImport("user32.dll")]
    private static extern void keybd_event(byte bVk, byte bScan, uint dwFlags, UIntPtr dwExtraInfo);

    private static bool MediaWasPlaying()
    {
        try
        {
            using var en = NewEnum();
            foreach (var dev in en.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active))
            {
                var sm = dev.AudioSessionManager;
                sm.RefreshSessions();
                for (int i = 0; i < sm.Sessions.Count; i++)
                {
                    var s = sm.Sessions[i];
                    if (s == null) continue;
                    if (s.State.ToString() == "AudioSessionStateActive")
                    {
                        float peak = 0f;
                        try { peak = dev.AudioMeterInformation.MasterPeakValue; } catch { }
                        if (peak > 0.005f) return true;
                    }
                }
            }
        }
        catch { }
        return false;
    }

    private static bool MediaPauseToggle()
    {
        if (!MediaWasPlaying()) return false;
        keybd_event(0xB3, 0, 0, UIntPtr.Zero);
        keybd_event(0xB3, 0, 2, UIntPtr.Zero);
        Log("SyncB: media paused");
        return true;
    }
    private static List<(SimpleAudioVolume vol, bool wasMute)> MuteTargetApp(bool mute)
    {
        var saved = new List<(SimpleAudioVolume, bool)>();
        try
        {
            var ids = new HashSet<int>();
            foreach (var p in Process.GetProcessesByName("DoubleHeadphones")) ids.Add(p.Id);
            if (ids.Count == 0) return saved;

            using var en = NewEnum();
            foreach (var dev in en.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active))
            {
                try
                {
                    var sm = dev.AudioSessionManager;
                    sm.RefreshSessions();
                    var sessions = sm.Sessions;
                    for (int i = 0; i < sessions.Count; i++)
                    {
                        var s = sessions[i];
                        if (s == null) continue;
                        if (!ids.Contains((int)s.GetProcessID)) continue;
                        var v = s.SimpleAudioVolume;
                        if (v == null) continue;
                        saved.Add((v, v.Mute));
                        if (mute) v.Mute = true;
                    }
                }
                catch { }
            }
            Log("SyncB: app audio " + (mute ? "muted" : "restored") + " (" + saved.Count + " sessions)");
        }
        catch (Exception ex) { Log("SyncB: mute failed - " + ex.Message); }
        return saved;
    }
    private static int RunAutoSyncB(string[] args)
    {
        var localName = Arg(args, "--local") ?? "XF243Y M3";
        var remoteName = Arg(args, "--remote") ?? "Realtek Digital Output";
        var local = FindDevice(DataFlow.Render, localName);
        var remote = FindDevice(DataFlow.Render, remoteName);
        if (local == null || remote == null) { Log("SyncB: device not found"); return 2; }

        ZeroLatencies();
        Log("SyncB: latencies reset to 0 before test");

        var muted = MuteTargetApp(true);
        bool pausedMedia = MediaPauseToggle();
        void RestoreAppAudio()
        {
            foreach (var m in muted) { try { m.vol.Mute = m.wasMute; } catch { } }
            if (pausedMedia) { keybd_event(0xB3, 0, 0, UIntPtr.Zero); keybd_event(0xB3, 0, 2, UIntPtr.Zero); Log("SyncB: media resumed"); }
        }

        using var lp = new ChirpPlayer(local);
        using var rp = new ChirpPlayer(remote);
        Thread.Sleep(200);

        using var en = NewEnum();
        var mics = en.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active)
                     .Where(m => !IsVirtualEndpoint(m.FriendlyName ?? string.Empty)).ToList();
        if (mics.Count == 0) { Log("SyncB: no physical microphone"); RestoreAppAudio(); return 3; }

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
        if (best == null || bestScore < 0.05) { Log("SyncB: no usable microphone"); RestoreAppAudio(); return 3; }

        var vals = new List<double>();
        for (int i = 0; i < 5; i++)
        {
            double pl, pr, d;
            MeasureClicksB(best, lp, rp, out pl, out pr, out d);
            if (!double.IsNaN(d)) { vals.Add(d); Log("SyncB: round " + (i + 1) + " = " + d.ToString("0.0") + " ms"); }
        }
        if (vals.Count == 0) { Log("SyncB: no measurement"); RestoreAppAudio(); return 3; }
        vals.Sort();
        double med = vals[vals.Count / 2];
        var inl = vals.Where(v => Math.Abs(v - med) <= 25.0).ToList();
        double spread = inl.Count > 1 ? inl[inl.Count - 1] - inl[0] : 0;
        Log("SyncB: median=" + med.ToString("0.0") + " inliers=" + inl.Count + "/" + vals.Count + " spread=" + spread.ToString("0.0"));
        if (inl.Count < 3 || spread > 40.0) { Log("SyncB: unstable - not applied"); RestoreAppAudio(); return 4; }
        double value = Math.Max(0, inl[inl.Count / 2]);
        ApplyToAppConfig(local, value);
        Log("SyncB: applied " + value.ToString("0") + " ms");
        RestoreAppAudio();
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
        int minGap = MsToSample(90, rate);
        double bestSecond = 0;
        for (int i = i1 + 1; i < count; i++)
        {
            if (lagStart[i] - lagStart[i1] < minGap) continue;
            if (lagScore[i] > bestSecond) { bestSecond = lagScore[i]; i2 = i; }
        }
        if (i2 < 0) return false;
        if (bestSecond < lagScore[i1] * 0.3) return false;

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
    private static int RunAutoSync(string[] args)
    {
        var localName = Arg(args, "--local") ?? "XF243Y M3";
        var remoteName = Arg(args, "--remote") ?? "CABLE Input";
        var local = FindDevice(DataFlow.Render, localName);
        var remote = FindDevice(DataFlow.Render, remoteName);
        if (local == null || remote == null) { Log("AutoSync: device not found"); return 2; }

        using var lp = new ChirpPlayer(local);
        using var rp = new ChirpPlayer(remote);
        Thread.Sleep(150);

        using var en = NewEnum();
        var mics = en.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active)
                     .Where(m => !IsVirtualEndpoint(m.FriendlyName ?? string.Empty)).ToList();
        if (mics.Count == 0) { Log("AutoSync: no physical microphone"); return 3; }

        MMDevice best = null;
        double bestScore = 0;
        foreach (var mic in mics)
        {
            double pl, pr, d;
            MeasureClicks(mic, lp, rp, out pl, out pr, out d);
            double score = Math.Min(pl, pr);
            Log("AutoSync: mic [" + mic.FriendlyName + "] peakL=" + pl.ToString("0.00") + " peakR=" + pr.ToString("0.00"));
            if (score > bestScore) { bestScore = score; best = mic; }
        }
        if (best == null || bestScore < 0.05) { Log("AutoSync: no microphone heard both outputs"); return 3; }

        var vals = new List<double>();
        for (int i = 0; i < 5; i++)
        {
            double pl, pr, d;
            MeasureClicks(best, lp, rp, out pl, out pr, out d);
            if (!double.IsNaN(d)) { vals.Add(d); Log("AutoSync: round " + (i + 1) + " = " + d.ToString("0.0") + " ms"); }
        }
        if (vals.Count == 0) { Log("AutoSync: no measurement"); return 3; }
        vals.Sort();
        double med = vals[vals.Count / 2];
        var inl = vals.Where(v => Math.Abs(v - med) <= 20.0).ToList();
        double spread = inl.Count > 1 ? inl[inl.Count - 1] - inl[0] : 0;
        Log("AutoSync: median=" + med.ToString("0.0") + " ms inliers=" + inl.Count + "/" + vals.Count + " spread=" + spread.ToString("0.0"));
        if (inl.Count < 3 || spread > 50.0) { Log("AutoSync: unstable - not applied"); return 4; }
        double value = Math.Max(0, inl[inl.Count / 2]);
        ApplyToAppConfig(local, value);
        Log("AutoSync: applied " + value.ToString("0") + " ms");
        MatchVolume(best, lp, rp, local);
        return 0;
    }

    private static void MeasureClicks(MMDevice mic, ChirpPlayer lp, ChirpPlayer rp, out double peakL, out double peakR, out double delta)
    {
        peakL = 0; peakR = 0; delta = double.NaN;
        int a = 100, b = 700, total = 1400;
        int rate;
        var rec = RecordProbe(mic, lp, rp, a, b, total, out rate);
        var tpl = GenerateClick(rate);
        int lagL, lagR;
        peakL = BestLag(rec, tpl, MsToSample(a - 60, rate), MsToSample(a + 200, rate), out lagL);
        peakR = BestLag(rec, tpl, MsToSample(b - 100, rate), MsToSample(b + 460, rate), out lagR);
        if (peakL < 0.05 || peakR < 0.05) return;
        double lms = lagL * 1000.0 / rate;
        double rms = lagR * 1000.0 / rate;
        delta = (rms - b) - (lms - a);
    }

    private static float[] RecordProbe(MMDevice mic, ChirpPlayer local, ChirpPlayer remote, int aMs, int bMs, int totalMs, out int micRate)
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
        SleepTo(sw, aMs);
        local.Play(GenerateClick(local.Rate));
        SleepTo(sw, bMs);
        remote.Play(GenerateClick(remote.Rate));
        SleepTo(sw, totalMs);
        cap.StopRecording();
        Thread.Sleep(60);
        cap.Dispose();
        return list.ToArray();
    }
    private static int RunCalibrate(string[] args)
    {
        var localName = Arg(args, "--local") ?? "Speakers";
        var remoteName = Arg(args, "--remote") ?? "CABLE Input";
        bool apply = args.Any(a => string.Equals(a, "--apply", StringComparison.OrdinalIgnoreCase));

        var local = FindDevice(DataFlow.Render, localName);
        var remote = FindDevice(DataFlow.Render, remoteName);
        if (local == null || remote == null)
        {
            Log("Calibrate: device not found (local=" + localName + ", remote=" + remoteName + ")");
            return 2;
        }
        Log("Calibrate: local=[" + local.FriendlyName + "] remote=[" + remote.FriendlyName + "]");

        using var en = NewEnum();
        var mics = en.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active).ToList();
        if (mics.Count == 0) { Log("Calibrate: no capture devices"); return 3; }

        MMDevice? best = null;
        double bestScore = 0;
        using var localPlayer = new ChirpPlayer(local);
        using var remotePlayer = new ChirpPlayer(remote);
        Thread.Sleep(250);
        foreach (var mic in mics)
        {
            var micName = mic.FriendlyName ?? string.Empty;
            if (IsVirtualEndpoint(micName)) { Log("Calibrate: skipping virtual endpoint [" + micName + "]"); continue; }
            try
            {
                var vol = mic.AudioEndpointVolume;
                Log("Calibrate: mic state [" + micName + "] mute=" + vol.Mute + " level=" + vol.MasterVolumeLevelScalar.ToString("0.00"));
            }
            catch { }
            double pl, pr;
            double score = ScoreMic(mic, localPlayer, remotePlayer, out pl, out pr);
            Log(string.Format("Calibrate: mic [{0}] local={1:0.00} remote={2:0.00} score={3:0.00}", micName, pl, pr, score));
            if (score > bestScore) { bestScore = score; best = mic; }
        }
        if (best == null || bestScore < 0.05)
        {
            Log("Calibrate: no microphone heard both outputs (best " + bestScore.ToString("0.00") + ")");
            return 3;
        }
        Log("Calibrate: using mic [" + best.FriendlyName + "]");

        var deltas = new List<double>();
        for (int i = 0; i < 7; i++)
        {
            double lm, rm;
            double d = MeasureOnce(best, localPlayer, remotePlayer, out lm, out rm);
            if (!double.IsNaN(d))
            {
                deltas.Add(d);
                Log(string.Format("Calibrate: round {0} local={1:0.0}ms remote={2:0.0}ms delta={3:0.0}ms", i + 1, lm, rm, d));
            }
        }
        if (deltas.Count == 0) { Log("Calibrate: measurement failed"); return 3; }
        deltas.Sort();
        double median = deltas[deltas.Count / 2];
        var inliers = deltas.Where(x => Math.Abs(x - median) <= 20.0).ToList();
        double inlierSpread = inliers.Count > 1 ? inliers[inliers.Count - 1] - inliers[0] : 0;
        Log("Calibrate: median=" + median.ToString("0.0") + " ms inliers=" + inliers.Count + "/" + deltas.Count + " spread=" + inlierSpread.ToString("0.0") + " ms");
        if (inliers.Count < 3 || inlierSpread > 15.0)
        {
            Log("Calibrate: unstable measurement - refusing to apply");
            return 4;
        }
        double applied = inliers[inliers.Count / 2];

        if (apply) ApplyToAppConfig(local, applied);
        else Log("Calibrate: not applied (add --apply to write it into the app config)");
        return 0;
    }

    private static bool IsVirtualEndpoint(string name)
    {
        return name.IndexOf("CABLE", StringComparison.OrdinalIgnoreCase) >= 0
            || name.IndexOf("VB-Audio", StringComparison.OrdinalIgnoreCase) >= 0
            || name.IndexOf("VoiceMeeter", StringComparison.OrdinalIgnoreCase) >= 0
            || name.IndexOf("Virtual", StringComparison.OrdinalIgnoreCase) >= 0
            || name.IndexOf("Steam Streaming", StringComparison.OrdinalIgnoreCase) >= 0
            || name.IndexOf("Loopback", StringComparison.OrdinalIgnoreCase) >= 0;
    }

    private static int MsToSample(int ms, int rate) => (int)((long)ms * rate / 1000);

    private static double ScoreMic(MMDevice mic, ChirpPlayer local, ChirpPlayer remote, out double peakLocal, out double peakRemote)
    {
        int a = 250, b = 800, total = 1300;
        int rate;
        float[] up, down;
        var rec = RecordPair(mic, local, remote, a, b, total, out rate, out up, out down);
        int lag;
        peakLocal = BestLag(rec, up, MsToSample(a - 150, rate), MsToSample(a + 350, rate), out lag);
        peakRemote = BestLag(rec, down, MsToSample(b - 150, rate), MsToSample(b + 450, rate), out lag);
        return Math.Min(peakLocal, peakRemote);
    }

    private static double MeasureOnce(MMDevice mic, ChirpPlayer local, ChirpPlayer remote, out double localMs, out double remoteMs)
    {
        localMs = 0; remoteMs = 0;
        int a = 250, b = 850, total = 1600;
        int rate;
        float[] up, down;
        var rec = RecordPair(mic, local, remote, a, b, total, out rate, out up, out down);
        int lagL, lagR;
        double sL = BestLag(rec, up, MsToSample(a - 150, rate), MsToSample(a + 300, rate), out lagL);
        double sR = BestLag(rec, down, MsToSample(b - 150, rate), MsToSample(b + 400, rate), out lagR);
        if (sL < 0.04 || sR < 0.04) return double.NaN;
        localMs = lagL * 1000.0 / rate;
        remoteMs = lagR * 1000.0 / rate;
        return (remoteMs - localMs) - (b - a);
    }

    private static float[] RecordPair(MMDevice mic, ChirpPlayer local, ChirpPlayer remote, int localAtMs, int remoteAtMs, int totalMs, out int micRate, out float[] tplUp, out float[] tplDown)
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
        SleepTo(sw, localAtMs);
        local.Play(GenerateChirp(local.Rate, true));
        SleepTo(sw, remoteAtMs);
        remote.Play(GenerateChirp(remote.Rate, false));
        SleepTo(sw, totalMs);
        cap.StopRecording();
        Thread.Sleep(200);
        cap.Dispose();
        tplUp = GenerateChirp(micRate, true);
        tplDown = GenerateChirp(micRate, false);
        return list.ToArray();
    }

    private static void SleepTo(Stopwatch sw, int ms)
    {
        int remaining = ms - (int)sw.ElapsedMilliseconds;
        if (remaining > 0) Thread.Sleep(remaining);
    }

    private static float[] GenerateChirp(int rate, bool up)
    {
        int durMs = 35;
        int n = Math.Max(16, rate * durMs / 1000);
        var buf = new float[n];
        double f0 = up ? 500 : 3000;
        double f1 = up ? 3000 : 500;
        double dur = durMs / 1000.0;
        double k = (f1 - f0) / dur;
        for (int i = 0; i < n; i++)
        {
            double t = (double)i / rate;
            double phase = 2 * Math.PI * (f0 * t + 0.5 * k * t * t);
            double w = 0.5 - 0.5 * Math.Cos(2 * Math.PI * t / dur);
            buf[i] = (float)(0.6 * w * Math.Sin(phase));
        }
        return buf;
    }

    private static void PlayChirp(MMDevice dev, bool up)
    {
        var mix = dev.AudioClient.MixFormat;
        var samples = GenerateChirp(mix.SampleRate, up);
        using var output = new WasapiOut(dev, AudioClientShareMode.Shared, false, 40);
        output.Init(new FloatMonoProvider(samples, mix));
        output.Play();
        Thread.Sleep(samples.Length * 1000 / mix.SampleRate + 40);
        output.Stop();
    }

    private static void PlaySilence(MMDevice dev)
    {
        var mix = dev.AudioClient.MixFormat;
        var samples = new float[mix.SampleRate / 20];
        using var output = new WasapiOut(dev, AudioClientShareMode.Shared, false, 40);
        output.Init(new FloatMonoProvider(samples, mix));
        output.Play();
        Thread.Sleep(samples.Length * 1000 / mix.SampleRate + 20);
        output.Stop();
    }

    private static double BestLag(float[] rec, float[] tpl, int from, int to, out int bestLag)
    {
        bestLag = -1;
        if (from < 0) from = 0;
        if (to > rec.Length - tpl.Length) to = rec.Length - tpl.Length;
        if (to <= from) return 0;
        double tplE = 0;
        for (int i = 0; i < tpl.Length; i++) tplE += tpl[i] * tpl[i];
        if (tplE <= 1e-12) return 0;
        var pre = new double[rec.Length + 1];
        for (int i = 0; i < rec.Length; i++) pre[i + 1] = pre[i] + rec[i] * rec[i];
        double best = 0;
        for (int lag = from; lag < to; lag += 2)
        {
            double dot = 0;
            for (int i = 0; i < tpl.Length; i++) dot += rec[lag + i] * tpl[i];
            double e = pre[lag + tpl.Length] - pre[lag];
            if (e <= 1e-9) continue;
            double sc = dot / Math.Sqrt(e * tplE);
            if (sc > best) { best = sc; bestLag = lag; }
        }
        if (bestLag < 0) return 0;
        int first = bestLag;
        double threshold = best * 0.70;
        for (int lag = from; lag < bestLag; lag += 2)
        {
            double dot = 0;
            for (int i = 0; i < tpl.Length; i++) dot += rec[lag + i] * tpl[i];
            double e = pre[lag + tpl.Length] - pre[lag];
            if (e <= 1e-9) continue;
            double sc = dot / Math.Sqrt(e * tplE);
            if (sc >= threshold) { first = lag; break; }
        }
        bestLag = first;
        return best;
    }

    private static void ApplyToAppConfig(MMDevice local, double deltaMs)
    {
        try
        {
            var path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "DoubleHeadphones", "config.json");
            if (!File.Exists(path)) { Log("Calibrate: app config not found at " + path); return; }
            var node = JsonNode.Parse(File.ReadAllText(path))?.AsObject();
            if (node == null) { Log("Calibrate: could not parse config"); return; }
            int delay = (int)Math.Round(Math.Max(0, deltaMs));
            node["deviceALatencyMs"] = delay;
            node["deviceBLatencyMs"] = delay;
            int extras = 0;
            if (node["extraDevices"] is JsonArray extra)
            {
                foreach (var ex in extra)
                {
                    if (ex is JsonObject o)
                    {
                        string tid = node["transportDeviceId"]?.GetValue<string>() ?? "";
                        string did = o["deviceId"]?.GetValue<string>() ?? "";
                        o["latencyMs"] = (!string.IsNullOrEmpty(tid) && string.Equals(did, tid, StringComparison.OrdinalIgnoreCase)) ? 0 : delay;
                        extras++;
                    }
                }
            }
            Log("Calibrate: applying " + delay + " ms to speakers only (tap kept at 0, " + extras + " extra)");
            File.WriteAllText(path, node.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
            Log("Calibrate: wrote " + delay + " ms delay for the local device; restart the app to apply");
        }
        catch (Exception ex) { Log("Calibrate: apply failed - " + ex.Message); }
    }

    private sealed class ChirpPlayer : IDisposable
    {
        private readonly WasapiOut output;
        private readonly ChirpProvider provider;
        public int Rate { get; }

        public ChirpPlayer(MMDevice dev)
        {
            var mix = dev.AudioClient.MixFormat;
            Rate = mix.SampleRate;
            provider = new ChirpProvider(mix);
            output = new WasapiOut(dev, AudioClientShareMode.Shared, false, 40);
            output.Init(provider);
            output.Play();
        }

        public void Play(float[] mono) => provider.Enqueue(mono);

        public void Dispose()
        {
            try { output.Stop(); } catch { }
            output.Dispose();
        }
    }

    private sealed class ChirpProvider : IWaveProvider
    {
        private readonly WaveFormat format;
        private readonly bool isFloat;
        private readonly bool is16;
        private readonly int channels;
        private readonly object gate = new object();
        private float[] pending = Array.Empty<float>();
        private int pos;

        public ChirpProvider(WaveFormat format)
        {
            this.format = format;
            channels = format.Channels;
            isFloat = IsFloat32(format);
            is16 = !isFloat && format.BitsPerSample == 16;
        }

        public WaveFormat WaveFormat => format;

        public void Enqueue(float[] mono)
        {
            lock (gate) { pending = mono; pos = 0; }
        }

        public int Read(byte[] buffer, int offset, int count)
        {
            int bytesPer = format.BitsPerSample / 8;
            int frame = bytesPer * channels;
            int frames = count / frame;
            int written = 0;
            for (int f = 0; f < frames; f++)
            {
                float v = 0f;
                lock (gate)
                {
                    if (pos < pending.Length) v = pending[pos++];
                }
                for (int c = 0; c < channels; c++)
                {
                    int o = offset + written;
                    if (isFloat) { BitConverter.GetBytes(v).CopyTo(buffer, o); }
                    else if (is16) { short s = (short)Math.Max(-32768, Math.Min(32767, (int)(v * 32767))); BitConverter.GetBytes(s).CopyTo(buffer, o); }
                    else { int s24 = (int)(v * 8388607); buffer[o] = (byte)(s24 & 0xFF); buffer[o + 1] = (byte)((s24 >> 8) & 0xFF); buffer[o + 2] = (byte)((s24 >> 16) & 0xFF); }
                    written += bytesPer;
                }
            }
            return written;
        }
    }

    private sealed class GateProvider : IWaveProvider
    {
        private readonly IWaveProvider inner;
        public volatile bool Muted;
        public GateProvider(IWaveProvider inner) { this.inner = inner; }
        public WaveFormat WaveFormat => inner.WaveFormat;
        public int Read(byte[] buffer, int offset, int count)
        {
            if (!Muted) return inner.Read(buffer, offset, count);
            Array.Clear(buffer, offset, count);
            return count;
        }
    }
    private sealed class FloatMonoProvider : IWaveProvider
    {
        private readonly float[] samples;
        private readonly WaveFormat format;
        private readonly bool isFloat;
        private readonly bool is16;
        private readonly int channels;
        private int pos;

        public FloatMonoProvider(float[] samples, WaveFormat format)
        {
            this.samples = samples;
            this.format = format;
            channels = format.Channels;
            isFloat = IsFloat32(format);
            is16 = !isFloat && format.BitsPerSample == 16;
        }

        public WaveFormat WaveFormat => format;

        public int Read(byte[] buffer, int offset, int count)
        {
            int bytesPer = format.BitsPerSample / 8;
            int frame = bytesPer * channels;
            int frames = count / frame;
            int written = 0;
            for (int f = 0; f < frames && pos < samples.Length; f++, pos++)
            {
                float v = samples[pos];
                for (int c = 0; c < channels; c++)
                {
                    int o = offset + written;
                    if (isFloat) { BitConverter.GetBytes(v).CopyTo(buffer, o); }
                    else if (is16) { short s = (short)Math.Max(-32768, Math.Min(32767, (int)(v * 32767))); BitConverter.GetBytes(s).CopyTo(buffer, o); }
                    else { int s24 = (int)(v * 8388607); buffer[o] = (byte)(s24 & 0xFF); buffer[o + 1] = (byte)((s24 >> 8) & 0xFF); buffer[o + 2] = (byte)((s24 >> 16) & 0xFF); }
                    written += bytesPer;
                }
            }
            return written;
        }
    }

    private static readonly Guid SubtypeIeeeFloat = new Guid("00000003-0000-0010-8000-00aa00389b71");

    private static bool IsFloat32(WaveFormat wf)
    {
        if (wf.Encoding == WaveFormatEncoding.IeeeFloat) return true;
        if (wf.Encoding == WaveFormatEncoding.Extensible && wf.BitsPerSample == 32 && wf is WaveFormatExtensible wfe)
            return wfe.SubFormat == SubtypeIeeeFloat;
        return false;
    }

    private sealed class FloatTo16Provider : IWaveProvider
    {
        private readonly IWaveProvider source;
        private byte[] tmp = new byte[65536];
        public WaveFormat WaveFormat { get; }

        public FloatTo16Provider(IWaveProvider source, int rate, int channels)
        {
            this.source = source;
            WaveFormat = new WaveFormat(rate, 16, channels);
        }

        public int Read(byte[] buffer, int offset, int count)
        {
            int samplesOut = count / 2;
            int bytesInWanted = samplesOut * 4;
            if (tmp.Length < bytesInWanted) tmp = new byte[bytesInWanted];
            int read = source.Read(tmp, 0, bytesInWanted);
            int n = read / 4;
            for (int i = 0; i < n; i++)
            {
                float f = BitConverter.ToSingle(tmp, i * 4);
                int v = (int)(f * 32767f);
                if (v > 32767) v = 32767;
                else if (v < -32768) v = -32768;
                buffer[offset + i * 2] = (byte)(v & 0xFF);
                buffer[offset + i * 2 + 1] = (byte)((v >> 8) & 0xFF);
            }
            return n * 2;
        }
    }

    private sealed class Int16ToFloatProvider : IWaveProvider
    {
        private readonly IWaveProvider source;
        private byte[] tmp = new byte[65536];
        public WaveFormat WaveFormat { get; }

        public Int16ToFloatProvider(IWaveProvider source, WaveFormat deviceFormat)
        {
            this.source = source;
            WaveFormat = deviceFormat;
        }

        public int Read(byte[] buffer, int offset, int count)
        {
            int samplesOut = count / 4;
            int bytesInWanted = samplesOut * 2;
            if (tmp.Length < bytesInWanted) tmp = new byte[bytesInWanted];
            int read = source.Read(tmp, 0, bytesInWanted);
            int n = read / 2;
            for (int i = 0; i < n; i++)
            {
                short s = BitConverter.ToInt16(tmp, i * 2);
                float f = s / 32768f;
                BitConverter.GetBytes(f).CopyTo(buffer, offset + i * 4);
            }
            return n * 4;
        }
    }
}






















