$path = 'C:\Users\Fred\.openclaw\workspace\projects\audio-bridge\Program.cs'
$c = [IO.File]::ReadAllText($path)

if ($c.Contains('MuteTargetApp')) { 'already patched'; return }

$anchor = '    private static int RunAutoSyncB(string[] args)'
$helper = @'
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

'@
$c = $c.Replace($anchor, $helper + $anchor)

$oldHead = @'
        if (local == null || remote == null) { Log("SyncB: device not found"); return 2; }
'@
$newHead = @'
        if (local == null || remote == null) { Log("SyncB: device not found"); return 2; }

        var muted = MuteTargetApp(true);
        void RestoreAppAudio()
        {
            foreach (var m in muted) { try { m.vol.Mute = m.wasMute; } catch { } }
        }
'@
if (-not $c.Contains($oldHead)) { throw 'head anchor missing' }
$c = $c.Replace($oldHead, $newHead)

$c = $c.Replace('if (mics.Count == 0) { Log("SyncB: no physical microphone"); return 3; }',
                'if (mics.Count == 0) { Log("SyncB: no physical microphone"); RestoreAppAudio(); return 3; }')
$c = $c.Replace('if (best == null || bestScore < 0.05) { Log("SyncB: no usable microphone"); return 3; }',
                'if (best == null || bestScore < 0.05) { Log("SyncB: no usable microphone"); RestoreAppAudio(); return 3; }')
$c = $c.Replace('if (vals.Count == 0) { Log("SyncB: no measurement"); return 3; }',
                'if (vals.Count == 0) { Log("SyncB: no measurement"); RestoreAppAudio(); return 3; }')
$c = $c.Replace('if (inl.Count < 3 || spread > 40.0) { Log("SyncB: unstable - not applied"); return 4; }',
                'if (inl.Count < 3 || spread > 40.0) { Log("SyncB: unstable - not applied"); RestoreAppAudio(); return 4; }')

$oldTail = @'
        ApplyToAppConfig(local, value);
        Log("SyncB: applied " + value.ToString("0") + " ms");
        return 0;
'@
$newTail = @'
        ApplyToAppConfig(local, value);
        Log("SyncB: applied " + value.ToString("0") + " ms");
        RestoreAppAudio();
        return 0;
'@
if (-not $c.Contains($oldTail)) { throw 'tail anchor missing' }
$c = $c.Replace($oldTail, $newTail)

[IO.File]::WriteAllText($path, $c, (New-Object System.Text.UTF8Encoding($false)))
'mute-during-sync added'
