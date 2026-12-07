$path = 'C:\Users\Fred\.openclaw\workspace\projects\audio-bridge\Program.cs'
$c = Get-Content $path -Raw
$start = $c.IndexOf('    private static int RunBeep(string[] args)')
$end = $c.IndexOf('    private sealed class DelayState')
if ($start -lt 0 -or $end -le $start) { throw 'anchors not found' }

$new = @'
    private static int RunBeep(string[] args)
    {
        var localName = Arg(args, "--local") ?? "Speakers";
        var remoteName = Arg(args, "--remote") ?? "CABLE Input";
        int startDelay = ArgInt(args, "--delay", 0);
        int period = ArgInt(args, "--period", 700);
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
                rp.Play(clickRemote);
                int d = state.Value;
                if (d > 0) Thread.Sleep(Math.Min(d, period - 60));
                lp.Play(clickLocal);
                int rest = period - state.Value;
                if (rest > 20) Thread.Sleep(rest);
            }
        }) { IsBackground = true };
        worker.Start();

        var form = new System.Windows.Forms.Form
        {
            Text = "Beep Sync",
            Width = 380,
            Height = 190,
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
        stop.Click += (s, e) => form.Close();
        form.FormClosing += (s, e) => { state.Stop = true; };
        form.Controls.Add(lbl);
        form.Controls.Add(b25);
        form.Controls.Add(b5);
        form.Controls.Add(p5);
        form.Controls.Add(p25);
        form.Controls.Add(stop);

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

'@

$c = $c.Substring(0, $start) + $new + $c.Substring($end)
$c = $c.Replace(' && mode != "beep") return;', ') return;').Replace(' && mode != "help" && mode != "beep"', ' && mode != "help"')
Set-Content -Path $path -Value $c -Encoding ASCII
'done'
Select-String -Path $path -Pattern 'mode != "list"' | ForEach-Object { $_.Line.Trim() }
