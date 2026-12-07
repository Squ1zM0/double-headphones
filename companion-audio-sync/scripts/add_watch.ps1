$path = 'C:\Users\Fred\.openclaw\workspace\projects\audio-bridge\Program.cs'
$c = Get-Content $path -Raw

$anchor = '    private static int RunAutoSync(string[] args)'
if (-not $c.Contains($anchor)) { throw 'anchor missing' }

$block = @'
    private static int RunWatch(string[] args)
    {
        var logPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "DoubleHeadphones", "logs", "doubleheadphones.log");
        long pos = 0;
        try { if (File.Exists(logPath)) pos = new FileInfo(logPath).Length; } catch { }
        Log("Watch: watching " + logPath + " from " + pos);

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
                        if (text.IndexOf("Share start:", StringComparison.OrdinalIgnoreCase) >= 0)
                        {
                            Log("Watch: share detected - syncing");
                            RunAutoSync(args);
                            Log("Watch: restarting app to load delay");
                            RestartApp();
                            Thread.Sleep(7000);
                            ClickShare();
                        }
                    }
                }
            }
            catch (Exception ex) { Log("Watch: " + ex.Message); }
            Thread.Sleep(1000);
        }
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

'@

$c = $c.Replace($anchor, $block + $anchor)
$c = $c.Replace('                case "autosync": return RunAutoSync(args);', '                case "autosync": return RunAutoSync(args);' + "`r`n" + '                case "watch": return RunWatch(args);' + "`r`n" + '                case "click": ClickShare(); return 0;')
[IO.File]::WriteAllText($path, $c, [Text.Encoding]::ASCII)
'watch inserted'
