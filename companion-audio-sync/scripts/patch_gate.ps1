$path = 'C:\Users\Fred\.openclaw\workspace\projects\audio-bridge\Program.cs'
$c = [IO.File]::ReadAllText($path)
$c = $c.Replace("`r`n", "`n")

# 1) wrap the output chain in a gate
$oldChain = '        var ctlThread = new Thread(() => ControlLoop(dev)) { IsBackground = true };'
$newChain = @'
        var gate = new GateProvider(outProv);
        outProv = gate;
        var ctlThread = new Thread(() => ControlLoop(dev)) { IsBackground = true };
'@
if (-not $c.Contains($oldChain)) { throw 'chain anchor missing' }
$c = $c.Replace($oldChain, $newChain)

# 2) gate state after the udp socket setup
$oldState = '        int prebuffer = 6;
        int pkts = 0, lost = 0;
        uint expect = 0;
        var lastReport = Stopwatch.StartNew();'
$newState = @'
        int prebuffer = 6;
        int pkts = 0, lost = 0;
        uint expect = 0;
        var lastReport = Stopwatch.StartNew();
        var clock = Stopwatch.StartNew();
        double emaDepth = 0;
        int lastLost = 0;
        long lastLossAt = -10000;
        long mutedAt = 0;
'@
if (-not $c.Contains($oldState)) { throw 'state anchor missing' }
$c = $c.Replace($oldState, $newState)

# 3) replace the start/trim block with hysteresis gating
$oldBlock = @'
                if (!started && pkts >= prebuffer)
                {
                    output.Play();
                    started = true;
                    Log("Recv: first audio from " + remote + ", playback started");
                }
                else if (started)
                {
                    var ms = (int)buffered.BufferedDuration.TotalMilliseconds;
                    if (ms > 300)
                    {
                        int excessMs = ms - 150;
                        int drop = (excessMs * buffered.WaveFormat.AverageBytesPerSecond) / 1000;
                        if (drop > 0)
                        {
                            if (drop > buffered.BufferedBytes) drop = buffered.BufferedBytes;
                            var skip = new byte[drop];
                            buffered.Read(skip, 0, drop);
                            Log("Recv: trimmed " + excessMs + " ms (was " + ms + " ms)");
                        }
                    }
                }
'@
$newBlock = @'
                var depthMs = buffered.BufferedDuration.TotalMilliseconds;
                emaDepth = emaDepth <= 0 ? depthMs : emaDepth * 0.85 + depthMs * 0.15;

                bool lossNow = lost != lastLost;
                if (lossNow) { lastLost = lost; lastLossAt = clock.ElapsedMilliseconds; }
                bool recentLoss = clock.ElapsedMilliseconds - lastLossAt < 400;

                double low = Math.Clamp(emaDepth * 0.5, 60, 200);
                double high = low + Math.Clamp(emaDepth * 0.6, 80, 250);

                if (!gate.Muted)
                {
                    if (depthMs < low || recentLoss)
                    {
                        gate.Muted = true;
                        mutedAt = clock.ElapsedMilliseconds;
                        Log("Recv: gate CLOSED depth=" + (int)depthMs + "ms low=" + (int)low + " loss=" + (lossNow ? "now" : "recent"));
                    }
                }
                else if (depthMs >= high && clock.ElapsedMilliseconds - mutedAt > 400)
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

                if (depthMs > 450)
                {
                    int drop = ((int)(depthMs - 300) * buffered.WaveFormat.AverageBytesPerSecond) / 1000;
                    if (drop > buffered.BufferedBytes) drop = buffered.BufferedBytes;
                    if (drop > 0) { var skip = new byte[drop]; buffered.Read(skip, 0, drop); }
                }
'@
if (-not $c.Contains($oldBlock)) { throw 'gate block anchor missing' }
$c = $c.Replace($oldBlock, $newBlock)

# 4) gate provider class
$anchor = '    private sealed class FloatMonoProvider : IWaveProvider'
$gateClass = @'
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

'@
if (-not $c.Contains($anchor)) { throw 'gate class anchor missing' }
$c = $c.Replace($anchor, $gateClass + $anchor)

[IO.File]::WriteAllText($path, $c, (New-Object System.Text.UTF8Encoding($false)))
'gate patched'
