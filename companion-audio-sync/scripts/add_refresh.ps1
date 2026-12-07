$path = 'C:\Users\Fred\.openclaw\workspace\projects\audio-bridge\Program.cs'
$c = Get-Content $path -Raw

$anchor = '    private static int RunWatch(string[] args)'
if (-not $c.Contains($anchor)) { throw 'anchor missing' }

$block = @'
    private static int RunRefresh(string[] args)
    {
        bool noShare = args.Any(a => string.Equals(a, "--noshare", StringComparison.OrdinalIgnoreCase));
        Log("Refresh: zeroing all latency dials");
        ZeroLatencies();
        RestartApp();
        Thread.Sleep(6000);
        int rc = RunAutoSync(args);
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

'@

$c = $c.Replace($anchor, $block + $anchor)
$c = $c.Replace('                case "watch": return RunWatch(args);', '                case "watch": return RunWatch(args);' + "`r`n" + '                case "refresh": return RunRefresh(args);')
[IO.File]::WriteAllText($path, $c, [Text.Encoding]::ASCII)
'refresh inserted'
