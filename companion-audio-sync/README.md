# Audio Bridge + Companion Panel — complete package

Everything changed or added over the course of this work, with a clear line between
what existed before and what we built.

---

## 1. What is original (not ours)

**Double Headphones** — a third-party, closed-source Windows app:

| Item | Status |
|---|---|
| `C:\Users\lkjhg\Apps\DoubleHeadphones\DoubleHeadphones.exe` | **untouched** — no binary patching, no resource edits, no BAML/IL changes |
| Its UI, layout, branding, tray behaviour | **untouched** |
| Its config file (`%APPDATA%\DoubleHeadphones\config.json`) | **modified by us** — only the documented keys (latencies, volumes, extraDevices, linkVolumes, transportDeviceId) |
| VB-Audio Cable driver | third-party; installed earlier, **not used** in the final transport |

We drive the app only from outside: by writing its config file and by UI Automation
clicking its existing Refresh / Share buttons. Nothing of theirs was decompiled into
the shipped code, and no code was copied from them.

---

## 2. What we built (all ours)

### Core process — `audio-bridge.exe` (.NET 8, self-contained, single file)

| Source | Purpose |
|---|---|
| `src/Program.cs` | capture, pacing, transport, receiver, measurement, sync, watcher, refresh, tone/probe |
| `src/PanelWindow.cs` | the companion strip UI (WPF), incl. floating coffee tile |
| `src/ProcessTap.cs` | process-loopback capture helper (kept for reference; **not used** in the final build because it caused playback dropouts on this machine) |
| `src/audio-bridge.csproj` | project file, WinForms + WPF enabled |

### Modes

| Mode | Purpose |
|---|---|
| `send --device "<name>" --host <ip> [--port]` | capture a render endpoint's loopback and stream it as UDP |
| `recv --device "<name>" [--port] [--low N] [--high N]` | receive, jitter-buffer with a gated output, render |
| `retest --local "<dev>" [--remote "<dev>"]` | measure only: zero dials, 5 rounds, median + inliers, write A/B |
| `apply` | measure, write, restart the app, then auto-start sharing |
| `refresh` | zero, measure, restart, auto-start sharing |
| `syncb` / `sync326` | explicit measurement paths (kept for comparison) |
| `panel` | the companion strip UI |
| `watch` | tails the app log, triggers sync on share start, hooks the Refresh button |
| `tone`, `probe`, `mic`, `beep`, `calibrate`, `list` | diagnostics |

### Receiver behaviour (quality work)

- 2 ms integer frames, paced 500 pps with `timeBeginPeriod(1)` + spin-wait
- Jitter buffer with **gated output**: closed below low watermark or on recent loss, opens at high watermark, 1 s minimum dwell
- Gentle drift correction in 20 ms steps above `high + 120`
- Watermarks tunable (`--low`, `--high`)

### Companion panel (WPF)

- Vertical strip anchored to the app window's right edge, height tracks the window
- Icon buttons: Sync (measure/apply/restart), trim ±5 ms for A and B, tone A/B
- Vertical master volume slider (endpoint volume, cached, instant; persists on drag end)
- Collapse chevron (double-click the strip also toggles)
- Window styles: `WS_EX_NOACTIVATE` + `WS_EX_TOOLWINDOW`; z-ordered behind the app once, then position-only updates
- Floating coffee tile: 172×48, opaque `#232327`, spaceman icon, two lines
  (`Buy me a coffee` / `voicesbyfred.com`), links to https://voicesbyfred.com

### Measurement / sync

- Two-click probe: local click to the local speaker, remote click into the tapped endpoint
- 5 rounds, median, inlier filter (±25 ms), spread limit, **refuses to write when unstable**
- Latencies are **always zeroed before each test**
- Result written to A, B and every local speaker; only the device marked
  `transportDeviceId` stays at 0
- App must restart for latency to take effect → `apply` does that and then auto-starts sharing

### Scripts (development history, included for reference)

`add_*.ps1`, `patch_*.ps1`, `sender.ps1`, `splice.ps1`, `patch2.ps1` — the incremental
patches that built the binary. Not needed at runtime.

`WindowWatch.ps1` — standalone diagnostic that logs any window being minimised, with the
foreground process at that instant (used to chase a tab-minimise issue).

### Documentation

- `docs/PR-companion-sync.md` — the PR write-up for the app's author
- `docs/PR-companion-sync.xml` — the same plan as structured XML (phases, tests, risks, decisions)

---

## 3. Deployed state on the two machines

### PC2 — `DESKTOP-UDGQK4T` `10.0.0.197` — **SOURCE** (host: capture, render, transport sender)

| Task | Runs |
|---|---|
| `AB_Sender` | `send --device "Realtek Digital Output" --host 10.0.0.36 --port 47777` |
| `AudioBridge Watch` | `watch` |
| `SyncPanel` | `panel` |
| `WindowWatch` | diagnostic window-minimise logger |

### PC1 — `DESKTOP-EM4RDA1` `10.0.0.36` — **PEER** (receiver: plays the stream, no app installed)

| Task | Runs |
|---|---|
| `AudioBridge Recv` | `recv --device "Speakers" --port 47777 --low 60 --high 200` |

Network: UDP **47777** audio, UDP **47779** control (`VOLADJ`, `TONE`).

---

## 4. Known gaps (honest list)

1. **Tap device vs. playback device.** The transport taps `Realtek Digital Output`,
   but media on PC2 plays to `XF243Y M3`. Sync measurements are only valid when the
   probe and the tap are the same endpoint; with media on `XF243Y`, PC1 receives silence.
2. **Probe design.** Firing both probes into the tapped device gives three overlapping
   arrivals at the mic; the two-phase (mute-one-endpoint) design is the fix, not yet built.
3. **Session mute** (`MuteTargetApp`) finds `0 sessions` on this machine — the media-pause
   key (only when audio is actually audible) is what silences playback during a test.
4. **Discovery/pairing** (broadcast, code confirm, push-install) is designed in the docs
   but **not implemented**; the panel's Connect dialog saves the peer and re-registers the
   sender task only.
5. **Panel Connect dialog** hardcodes `Realtek Digital Output` and does not ping or
   measure after connecting.
6. **Auto-share after restart** uses UI Automation on their Share button and confirms via
   the app log line `Share start:` — it fails honestly if they rename that control.
7. **sshd throttling** on PC2 after interrupted sessions can drop new connections at
   banner-exchange for a short while; it clears on its own.

---

## 5. Build

```powershell
cd src
dotnet publish -c Release -r win-x64 --self-contained true `
  -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true `
  -p:DebugType=None -o ..\publish
```

Result: `publish\audio-bridge.exe` (~162 MB, bundles the .NET runtime — no install on the
peer, no admin, no dependencies).

### Binary distribution

The compiled binary is **not** stored in the git repo: GitHub rejects any single file
over 100 MB and this one is ~162 MB. It is distributed as a GitHub Release asset
instead, and `install.ps1` fetches it automatically when it is missing:

- Release: `v1.0.0` on this repo — `audio-bridge.exe`
- SHA-256: `680bf16ae5f52c12c9c2020bf0a2cc343df09f70a209776d46b4f329f0eab8bc`
- `get-binary.ps1` downloads it, verifies the checksum, and places it in `bin\`.
  A download that fails the checksum is deleted, not left behind. Run it by hand
  with `.\get-binary.ps1`, or just run `install.ps1` and it fetches the binary
  itself when needed. Building from source (above) is the alternative if you
  would rather not download a binary at all.

---

## 6. How the companion panel stays locked (sub-menus and strip)

This is deliberate behaviour, not incidental — if you change the panel, preserve it.

**Window styles (applied once at startup)**

| Style | Value | Effect |
|---|---|---|
| `WS_EX_NOACTIVATE` | `0x08000000` | clicking the strip or its sub-menus never activates the panel, so Windows cannot raise it above the app window |
| `WS_EX_TOOLWINDOW` | `0x00000080` | panel never appears in Alt-Tab or the taskbar |

**Z-order (insert once, then never claim it again)**

1. First placement: `SetWindowPos(panelHwnd, appHwnd, x, y, 0, 0, SWP_NOSIZE | SWP_NOACTIVATE)` — inserts the panel directly **behind** the app window.
2. Every later update: `SetWindowPos(panelHwnd, IntPtr.Zero, x, y, 0, 0, SWP_NOSIZE | SWP_NOACTIVATE | SWP_NOZORDER)` — position only.

The `SWP_NOZORDER` on subsequent calls is the lock: the panel moves with the app but never re-enters the z-order contest. Re-inserting on every tick (the earlier behaviour) caused periodic foreground activation that demoted other windows.

**Anchoring**

- The app window handle is cached and validated with `IsWindow`; it is re-acquired at most every 5 s, and immediately if the app restarts.
- Geometry: `x = app.Right − 4` (expanded) or `app.Right − 54` (collapsed); `y = app.Top + 10`; `height = app height`.
- Tracking runs at 60 ms and is skipped entirely when nothing moved.

**Collapse**

- Chevron at the top of the strip, or double-click anywhere on the strip.
- Collapsing only slides the strip behind the app; it does not change z-order or activation.
- The collapsed state changes **only** on explicit user action — nothing in the refresh loop flips it.

**Coffee tile (separate layered window)**

- Own 190 × 40 window, `ShowActivated = false`, `ShowInTaskbar = false`, `SWP_NOZORDER` tracking of `app.Left − 15` / `app.Bottom − 12`.
- Clicks open `https://ko-fi.com/voicesbyfred`; the tile never takes focus from the app.

**Rule of thumb:** the panel is a satellite. It may be moved, but it must never be raised, activated, or given focus — and it must never reclaim z-order on a timer.

---

## 7. What is inside the archive (deployable)

| Path | Contents |
|---|---|
| `install.ps1` | role-aware installer: `-Role Source -PeerIp <ip>` or `-Role Peer` |
| `bin/audio-bridge.exe` | the compiled, self-contained binary (~162 MB) |
| `src/` | C# source + csproj |
| `docs/` | PR write-up (md + xml) |
| `scripts/` | development patches, WindowWatch.ps1 |

**Install**

```powershell
# source PC (has the app + cable)
.\install.ps1 -Role Source -PeerIp 10.0.0.36
# peer PC (plays only)
.\install.ps1 -Role Peer -SpeakerName "Speakers"
```

**Still external, by licence** — neither can be redistributed in this zip:

| Component | Needed on | Where |
|---|---|---|
| VB-Audio Cable (`CABLE Input`) | source | https://vb-audio.com/Cable/ |
| Double Headphones | source | author's release |

`install.ps1` checks for both and refuses to pretend it succeeded when they are missing.
