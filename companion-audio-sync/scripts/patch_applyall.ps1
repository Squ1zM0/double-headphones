$path = 'C:\Users\Fred\.openclaw\workspace\projects\audio-bridge\Program.cs'
$c = Get-Content $path -Raw

$old = @'
            int delay = (int)Math.Round(Math.Max(0, deltaMs));
            string id = local.ID;
            bool applied = false;
            if (string.Equals(node["defaultDeviceAId"]?.GetValue<string>(), id, StringComparison.OrdinalIgnoreCase)) { node["deviceALatencyMs"] = delay; applied = true; }
            else if (string.Equals(node["defaultDeviceBId"]?.GetValue<string>(), id, StringComparison.OrdinalIgnoreCase)) { node["deviceBLatencyMs"] = delay; applied = true; }
            else if (node["extraDevices"] is JsonArray extra)
            {
                foreach (var ex in extra)
                {
                    if (ex is JsonObject o && string.Equals(o["deviceId"]?.GetValue<string>(), id, StringComparison.OrdinalIgnoreCase))
                    {
                        o["latencyMs"] = delay;
                        applied = true;
                    }
                }
            }
            if (!applied) { Log("Calibrate: local device is not in the app config - nothing written"); return; }
'@

$new = @'
            int delay = (int)Math.Round(Math.Max(0, deltaMs));
            node["deviceALatencyMs"] = delay;
            node["deviceBLatencyMs"] = delay;
            int extras = 0;
            if (node["extraDevices"] is JsonArray extra)
            {
                foreach (var ex in extra)
                {
                    if (ex is JsonObject o) { o["latencyMs"] = delay; extras++; }
                }
            }
            Log("Calibrate: applying " + delay + " ms to all outputs (A, B, " + extras + " extra)");
'@

if (-not $c.Contains($old)) { throw 'apply anchor missing' }
$c = $c.Replace($old, $new)
[IO.File]::WriteAllText($path, $c, [Text.Encoding]::ASCII)
'patched'
Select-String -Path $path -Pattern 'applying .* to all outputs' | ForEach-Object { $_.Line.Trim() }
