$path = 'C:\Users\Fred\.openclaw\workspace\projects\audio-bridge\Program.cs'
$c = Get-Content $path -Raw

# 1) hook thread + flag
$anchor = '    private static int RunWatch(string[] args)'
$block = @'
    private static volatile bool refreshRequested;

    private static void HookRefreshButton()
    {
        object attached = null;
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
                    if (win != null && (attached == null || !attached.Equals(win)))
                    {
                        attached = win;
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

'@
if (-not $c.Contains($anchor)) { throw 'watch anchor missing' }
$c = $c.Replace($anchor, $block + $anchor)

# 2) start the hook thread and react to it
$c = $c.Replace('        Log("Watch: watching " + logPath + " from " + pos);',
                '        Log("Watch: watching " + logPath + " from " + pos);' + "`r`n" +
                '        new Thread(HookRefreshButton) { IsBackground = true }.Start();')

$oldLoop = @'
            catch (Exception ex) { Log("Watch: " + ex.Message); }
            Thread.Sleep(1000);
'@
$newLoop = @'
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
'@
$c = $c.Replace($oldLoop, $newLoop)
[IO.File]::WriteAllText($path, $c, [Text.Encoding]::ASCII)
'hook inserted'
