# PR: Companion audio sync — mic-measured latency alignment, master volume link, and second-device pairing

**Status:** proposal / reference implementation available
**Scope:** additive, opt-in. No change to existing playback behaviour unless a peer device is configured.

---

## Why

Double Headphones already fans one capture stream out to several local endpoints with a
per-device latency dial. That solves the local case, but two gaps remain for real setups:

1. **A second machine's speakers can't be part of the set.** Endpoints are local to the
   WASAPI enumerator, so a PC across the room never appears in the device list.
2. **Latency alignment is manual.** Users nudge a dial by ear; there's no measurement, and
   nothing matches level between two very different speakers.

This PR describes a companion process plus the small UI surface needed to make both
first-class: a **Sync** action that measures and applies alignment, a **master/link volume
toggle**, and a **Connect second device** flow that pairs over the LAN and includes that
peer in the set.

Everything below is additive. The companion is a separate executable; the app only needs to
expose three buttons/toggles and read the config values it already owns.

---

## Design in one paragraph

A companion process (`audio-bridge`) taps the **system mix** using Windows'
`AUDIOCLIENT_PROCESS_LOOPBACK` (no driver, no virtual cable, Windows 10 2004+), excluding
the Double Headphones process tree so the tap sees the *pre-delay* audio. It packets that
mix as 2 ms int16 frames at a paced 500 pps over UDP to a peer, which renders it on its own
speakers. Because the peer plays at reference speed, the host's local endpoints are the ones
delayed — so the existing `deviceALatencyMs` / `deviceBLatencyMs` dials become the alignment
control, set automatically from a microphone measurement.

Measured on a two-machine test rig (host: NVIDIA HDMI endpoint, peer: Realtek laptop
speakers, USB audio interface as the reference mic):

| Stage | Result |
|---|---|
| Unpaced capture (WASAPI loopback bursts) | offset wandered 328–399 ms, buffer trims every ~200 ms → audible crackle |
| Sender paced to one 2 ms packet per 2 ms | 500.0 pps steady, wander collapsed |
| Virtual-cable transport (prior art) | 235 ms → 199 ms after buffer tuning |
| Native process-loopback transport | 199 ms applied, 5/5 inliers, 30 ms spread |

---

## UI changes requested

Three additions. All are small and self-contained; none require changing the audio path.

### 1. Refresh — zero the dials and re-measure

Purpose: recover from a bad alignment or a changed device without the user editing numbers.

```xml
<Button x:Name="RefreshButton"
        Content="Refresh"
        ToolTip="Reset latency to 0 and re-measure the alignment"
        Click="RefreshButton_Click" />
```

```csharp
private async void RefreshButton_Click(object sender, RoutedEventArgs e)
{
    RefreshButton.IsEnabled = false;
    try
    {
        // Companion does: zero dials -> restart host app -> measure -> write -> restart
        var exit = await BridgeClient.RunAsync("refresh", _localDeviceName);

        if (exit == 4)
        {
            StatusText.Text = "Measurement unstable — keeping previous values";
        }
        else if (exit == 0)
        {
            ReloadConfig();                 // re-read deviceALatencyMs / deviceBLatencyMs
            StatusText.Text = $"Synced: {Config.DeviceALatencyMs} ms";
        }
        else
        {
            StatusText.Text = $"Sync failed (exit {exit})";
        }
    }
    finally
    {
        RefreshButton.IsEnabled = true;
    }
}
```

### 2. Volume auto-sync with master control

Purpose: one control for the set; the measurement equalises the two speakers at the mic,
then a single master scales both.

```xml
<CheckBox x:Name="LinkVolumesToggle"
          Content="Link volumes"
          IsChecked="{Binding LinkVolumes, Mode=TwoWay}"
          Checked="LinkVolumes_Changed"
          Unchecked="LinkVolumes_Changed" />

<Slider x:Name="MasterVolume" Minimum="0" Maximum="100" Value="100"
        Visibility="{Binding LinkVolumes, Converter={StaticResource BoolToVisibility}}"
        ValueChanged="MasterVolume_Changed" />

<!-- shown instead of the master slider when unlinked -->
<StackPanel Visibility="{Binding LinkVolumes, Converter={StaticResource InverseBoolToVisibility}}">
    <Slider x:Name="VolumeA" Minimum="0" Maximum="100" ValueChanged="VolumeA_Changed" />
    <Slider x:Name="VolumeB" Minimum="0" Maximum="100" ValueChanged="VolumeB_Changed" />
</StackPanel>
```

```csharp
private void LinkVolumes_Changed(object sender, RoutedEventArgs e)
{
    Config.LinkVolumes = LinkVolumesToggle.IsChecked == true;
    SaveConfig();
}

private void MasterVolume_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
{
    if (Config.LinkVolumes != true) return;
    var v = (float)(e.NewValue / 100.0);
    Config.DeviceAVolume = v;      // both speakers follow the master
    Config.DeviceBVolume = v;
    ApplyVolumes();
}

// Result of a mic-based level match (written by the companion, read back here)
private void ApplyMeasuredVolumeGain(double gainToQuieterSide)
{
    // Attenuate whichever endpoint is louder, never boost past 1.0
    Config.DeviceAVolume = (float)Math.Clamp(Config.DeviceAVolume * gainToQuieterSide, 0.0, 1.0);
    SaveConfig();
    ApplyVolumes();
}
```

Notes for the implementation:

- The config already has `linkVolumes`; the toggle only needs to drive it.
- The measurement returns a **relative** factor, so it must be applied to the endpoint's
  current volume, not set as an absolute.
- Attenuating the *peer* happens over the same control channel as the peer transport
  (UDP `VOLADJ <factor>`), because only the peer can change its own endpoint level.
- The mic match should write per-device **trims** (e.g. `deviceATrim` / `deviceBTrim`),
  not the master: `effectiveVolume = clamp(masterVolume * trim, 0, 1)`. That way the
  level match survives the user touching the master, and relinking does not undo it.

### 3. Connect a second device (Wi-Fi pairing + sync)

Purpose: add a peer machine to the set once, then treat it like any other output.

```xml
<Button x:Name="AddPeerButton" Content="Connect device…" Click="AddPeer_Click" />
<TextBlock x:Name="PeerStatus" />
```

```csharp
private async void AddPeer_Click(object sender, RoutedEventArgs e)
{
    var dlg = new PeerDialog { Owner = this };       // host/IP, optional port, remembers last
    if (dlg.ShowDialog() != true) return;

    AddPeerButton.IsEnabled = false;
    try
    {
        // 1) prove reachability + protocol version
        var ok = await BridgeClient.PingAsync(dlg.Host, dlg.Port, timeoutMs: 1500);
        if (!ok) { PeerStatus.Text = $"{dlg.Host} did not answer"; return; }

        // 2) remember it so it reconnects at logon
        Config.PeerHost = dlg.Host;
        Config.PeerPort = dlg.Port;
        SaveConfig();

        // 3) measure and apply, now that both ends are live
        var exit = await BridgeClient.RunAsync("autosync", _localDeviceName);
        PeerStatus.Text = exit == 0
            ? $"Connected to {dlg.Host} — aligned at {Config.DeviceALatencyMs} ms"
            : "Connected, but alignment was unstable";
    }
    finally { AddPeerButton.IsEnabled = true; }
}
```

Pairing protocol (minimal, UDP):

```
PING   "ABRIDGE 1 PING"        ->  "ABRIDGE 1 PONG <name> <version>"
SYNC   "ABRIDGE 1 TONE <hz> <ms>"   (optional explicit probe)
LEVEL  "ABRIDGE 1 VOLADJ <factor>"
```

Discovery is hybrid: a broadcast probe on the LAN (UDP 47780) is the primary path and
lists peers as a pick list, with manual host entry always available for networks that
drop broadcast (AP isolation, firewall profiles, VPN). An offer never auto-pairs; a peer
is only joined after an explicit confirm, and auto-connect applies only to peers already
in the paired list.

---

## Contract the app needs with the companion

| Command | Effect | Exit |
|---|---|---|
| `audio-bridge refresh --local "<endpoint>"` | zero latencies, restart, measure, write, restart, resume share | 0 ok / 4 unstable / 2 device missing |
| `audio-bridge autosync --local "<endpoint>"` | measure + write only (no restart) | same |
| `audio-bridge send --tap-exclude "<exe>" --host <ip>` | start the tap and stream | long-running |
| `audio-bridge recv --device "<endpoint>" --port 47777` | receive and render | long-running |

Config fields written by the companion (all already present in the app's schema):

```
deviceALatencyMs, deviceBLatencyMs     // equal value; the two local speakers
extraDevices[].latencyMs               // forced to 0 — the transport is never delayed
deviceAVolume, deviceBVolume           // only when mic levels are healthy
```

Recommended additions to the schema for the peer feature:

```jsonc
{
  "peerHost": "10.0.0.36",
  "peerPort": 47777,
  "peerAutoConnect": true
}
```

---

## Measurement method (for review)

- Two tones per round, one per device: 700 Hz for the peer, 1600 Hz for the host.
  Distinct frequencies remove the two-peaks-from-one-click ambiguity, so each arrival is
  identified by its tone rather than by which peak came first.
- Normalised cross-correlation against each tone template; both peaks must clear an
  amplitude floor (correlation >= 0.05).
- Five rounds, median, inliers within ±25 ms, spread <= 40 ms; otherwise **nothing is
  written** and exit code 4 is returned. A wrong number is worse than no number.
- Result is written to the two speaker dials only — the transport device stays at 0.
- Isolation check: with the peer muted only the 1600 Hz peak is found; with the host
  muted only the 700 Hz peak.

## Caveats worth stating in the UI

- **Windows 10 2004+** for process-loopback capture (build 19041). Below that, fall back to
  a virtual cable.
- **DRM-protected audio** may capture as silence; the tap is a system-level copy, not a
  protected-path bypass.
- **Residual alignment** is ~±15 ms (measurement spread), not sample-locked.
- **Delaying the host speakers is the trade**: the peer plays at reference speed, so the
  host's own endpoints carry the offset. A future "delay the video instead" mode would need
  compositor-level work and is out of scope here.
- **Bluetooth endpoints drift** a few ms/minute; a periodic re-measure (or a short inaudible
  probe) keeps them honest.

## Known limitations (honest list, from the reference implementation)

- **Tap endpoint must match the playback endpoint.** The transport taps one endpoint; if
  media plays to a different endpoint than the tap, the peer receives silence and the
  sync measurement is not valid for what is actually playing. The tap should follow the
  playback endpoint, or the UI should warn when they differ.
- **Auto-share after restart depends on the Share button.** The companion restarts the
  app and resumes sharing by driving the existing Share button. If that control is
  renamed, the resume step fails honestly rather than silently. Keeping that control
  name stable, or exposing a more robust hook for it, keeps the Refresh flow working.
- **The Connect dialog should let the user pick the tap endpoint.** A hardcoded tap
  device breaks as soon as the setup changes; the dialog should offer the current
  playback endpoint (or a picker) instead of assuming one.
- **Probe design, future work.** The two-tone method above isolates the two arrivals by
  frequency. If that proves insufficient in a noisy room, the next step is a two-phase
  probe (mute one endpoint per phase) rather than firing both tones at once.

---

## What would make this a single-app feature

If this belongs in the product rather than beside it, the pieces that would need to move
in-process are:

1. the process-loopback capture (replaces the virtual cable entirely),
2. the 2 ms pacer + UDP transport,
3. the mic measurement and the two-dial write.

The UI changes above stay identical; only the process boundary disappears. The reference
implementation is a single .NET 8 executable (~1,500 lines) and is available on request for
review — it is MIT-licensable and contains no code from this project.

## Reference implementation in this PR

The full companion package ships alongside this proposal in `companion-audio-sync/`:
source (`src/`), the installer (`install.ps1`), the development scripts (`scripts/`),
and the original write-up (`docs/`). The compiled binary is ~162 MB, over GitHub's
100 MB single-file limit, so it ships in the repo in three chunks of ~54 MB each
(`bin/audio-bridge.exe.part1` / `.part2` / `.part3`). `get-binary.ps1` concatenates
the three chunks in order into `bin/audio-bridge.exe` and verifies its SHA-256
(published in the package README); `install.ps1` assembles it automatically when it
is missing. Building from source with `dotnet publish` is the alternative for anyone
who would rather not use a prebuilt binary.
