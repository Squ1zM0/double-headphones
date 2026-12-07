using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;

using Application = System.Windows.Application;
using Window = System.Windows.Window;
using WindowStyle = System.Windows.WindowStyle;
using ShutdownMode = System.Windows.ShutdownMode;
using ResizeMode = System.Windows.ResizeMode;
using Button = System.Windows.Controls.Button;
using CheckBox = System.Windows.Controls.CheckBox;
using TextBlock = System.Windows.Controls.TextBlock;
using StackPanel = System.Windows.Controls.StackPanel;
using Border = System.Windows.Controls.Border;
using Thickness = System.Windows.Thickness;
using CornerRadius = System.Windows.CornerRadius;
using Brush = System.Windows.Media.Brush;
using Brushes = System.Windows.Media.Brushes;
using Color = System.Windows.Media.Color;
using SolidColorBrush = System.Windows.Media.SolidColorBrush;
using FontWeights = System.Windows.FontWeights;
using FontFamily = System.Windows.Media.FontFamily;
using HorizontalAlignment = System.Windows.HorizontalAlignment;
using DispatcherTimer = System.Windows.Threading.DispatcherTimer;
using WindowInteropHelper = System.Windows.Interop.WindowInteropHelper;
using Orientation = System.Windows.Controls.Orientation;
using Slider = System.Windows.Controls.Slider;
using TextBox = System.Windows.Controls.TextBox;
using WindowStartupLocation = System.Windows.WindowStartupLocation;

namespace AudioBridge
{
    internal static class PanelWindow
    {
        [StructLayout(LayoutKind.Sequential)]
        private struct RECT { public int Left, Top, Right, Bottom; }

        [DllImport("user32.dll")]
        private static extern bool IsWindow(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern bool GetWindowRect(IntPtr hWnd, out RECT rect);

        [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
        private static extern IntPtr GetWindowLongPtr(IntPtr hWnd, int index);

        [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
        private static extern IntPtr SetWindowLongPtr(IntPtr hWnd, int index, IntPtr value);

        [DllImport("user32.dll")]
        private static extern bool SetWindowPos(IntPtr hWnd, IntPtr insertAfter, int x, int y, int cx, int cy, uint flags);

        private static readonly string ConfigPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "DoubleHeadphones", "config.json");

        private static readonly string LogPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "AudioBridge", "audiobridge.log");

        private static Window window;
        private static Window badge;
        private static int lastX = int.MinValue, lastY = int.MinValue, lastH = int.MinValue;
        private static bool zOrdered;
        private static bool collapsed;
        private static DateTime lastStatusAt = DateTime.MinValue;
        private static IntPtr appHwnd = IntPtr.Zero;
        private static DateTime lastFindUtc = DateTime.MinValue;
        private static TextBlock status;
        private static TextBlock valA;
        private static TextBlock valB;
        private static TextBlock dot;
        
        private static CheckBox linkToggle;
        private static readonly Brush Bg = new SolidColorBrush(Color.FromRgb(0x17, 0x17, 0x1A));
        private static readonly Brush Card = new SolidColorBrush(Color.FromRgb(0x23, 0x23, 0x27));
        private static readonly Brush Fg = new SolidColorBrush(Color.FromRgb(0xF2, 0xF2, 0xF4));
        private static readonly Brush Muted = new SolidColorBrush(Color.FromRgb(0x8E, 0x8E, 0x96));
        private static readonly Brush Accent = new SolidColorBrush(Color.FromRgb(0x7A, 0xA2, 0xFF));

        public static int Run()
        {
            var t = new Thread(RunUi);
            t.SetApartmentState(ApartmentState.STA);
            t.Start();
            t.Join();
            return 0;
        }

        private static void RunUi()
        {
            var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            window = Build();
            badge = BuildBadge();
            badge.Show();
            var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(60) };
            timer.Tick += (s, e) => { Follow(); if ((DateTime.UtcNow - lastStatusAt).TotalMilliseconds > 900) { lastStatusAt = DateTime.UtcNow; RefreshStatus(); } };
            timer.Start();
            Follow();
            RefreshStatus();
            try
            {
                var h = new WindowInteropHelper(window).Handle;
                if (h != IntPtr.Zero)
                {
                    long ex = GetWindowLongPtr(h, -20).ToInt64();
                    ex |= 0x08000000L;
                    ex |= 0x00000080L;
                    SetWindowLongPtr(h, -20, new IntPtr(ex));
                }
            }
            catch { }
            app.Run(window);
        }

        private static Window BuildBadge()
        {
            var w = new Window
            {
                Width = 172,
                Height = 48,
                WindowStyle = WindowStyle.None,
                AllowsTransparency = true,
                Background = Brushes.Transparent,
                Topmost = false,
                ShowInTaskbar = false,
                ShowActivated = false,
                ResizeMode = ResizeMode.NoResize,
                Title = "Buy me a coffee",
                FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI")
            };
            var b = new Border
            {
                Background = Card,
                BorderBrush = new SolidColorBrush(Color.FromRgb(0x33, 0x33, 0x3A)),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(6)
            };
            var row = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
            row.Children.Add(new System.Windows.Shapes.Path
            {
                Data = Geometry.Parse("M8,2.3 A3.1,3.1 0 1 1 7.98,2.3 Z M6.4,4.9 H9.6 M5.6,9.1 H10.4 V13.2 H5.6 Z M5.6,10.3 H3.9 M10.4,10.3 H12.1"),
                Stroke = Muted,
                StrokeThickness = 1.4,
                Width = 15,
                Height = 15,
                Stretch = Stretch.Uniform,
                Margin = new Thickness(0, 0, 6, 0),
                VerticalAlignment = VerticalAlignment.Center
            });
            var txt = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            txt.Children.Add(new TextBlock { Text = "Buy me a coffee", Foreground = Fg, FontSize = 11, FontWeight = FontWeights.SemiBold });
            txt.Children.Add(new TextBlock { Text = "voicesbyfred.com", Foreground = Muted, FontSize = 8 });
            row.Children.Add(txt);
            b.Child = row;
            b.Cursor = System.Windows.Input.Cursors.Hand;
            b.MouseLeftButtonUp += (s, e) =>
            {
                try { Process.Start(new ProcessStartInfo("https://voicesbyfred.com") { UseShellExecute = true }); }
                catch { }
            };
            w.Content = b;
            return w;
        }
        private static Window Build()
        {
            var w = new Window
            {
                Width = 60,
                Height = 520,
                WindowStyle = WindowStyle.None,
                AllowsTransparency = true,
                Background = Brushes.Transparent,
                Topmost = false,
                ShowInTaskbar = false,
                ShowActivated = false,
                ResizeMode = ResizeMode.NoResize,
                Title = "Headphones Sync",
                FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI")
            };

            var border = new Border
            {
                Background = Bg,
                BorderBrush = new SolidColorBrush(Color.FromRgb(0x33, 0x33, 0x3A)),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(12),
                Padding = new Thickness(5, 8, 5, 8)
            };

            var stack = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center };

            stack.Children.Add(new TextBlock { Text = "A", Foreground = Muted, FontSize = 8, HorizontalAlignment = HorizontalAlignment.Center });
            valA = new TextBlock { Text = "0", Foreground = Fg, FontSize = 10, FontWeight = FontWeights.SemiBold, HorizontalAlignment = HorizontalAlignment.Center };
            stack.Children.Add(valA);
            stack.Children.Add(new TextBlock { Text = "B", Foreground = Muted, FontSize = 9, Margin = new Thickness(0, 6, 0, 0), HorizontalAlignment = HorizontalAlignment.Center });
            valB = new TextBlock { Text = "0", Foreground = Fg, FontSize = 10, FontWeight = FontWeights.SemiBold, HorizontalAlignment = HorizontalAlignment.Center };
            stack.Children.Add(valB);

            // single combined action: measure, apply, restart
            stack.Children.Add(IconButton(collapsed ? "M4,4 L9,8 L4,12" : "M9,4 L4,8 L9,12", "Collapse / expand panel", ToggleCollapse));
            var syncIcon = IconButton("M3,8 H13 M9.5,4.5 L13,8 L9.5,11.5", "Sync: measure, apply, restart app", () => RunBridge("apply --local \"XF243Y M3\" --remote \"Realtek Digital Output\""));
            syncIcon.Background = Accent;
            syncIcon.Foreground = Bg;
            stack.Children.Add(syncIcon);

            stack.Children.Add(new TextBlock { Text = "A", Foreground = Muted, FontSize = 8, Margin = new Thickness(0, 8, 0, 0), HorizontalAlignment = HorizontalAlignment.Center });
            stack.Children.Add(IconButton("M4,8 H12", "Speaker A -5 ms", () => Nudge(0, -5)));
            stack.Children.Add(IconButton("M4,8 H12 M8,4 V12", "Speaker A +5 ms", () => Nudge(0, 5)));

            stack.Children.Add(new TextBlock { Text = "B", Foreground = Muted, FontSize = 8, Margin = new Thickness(0, 8, 0, 0), HorizontalAlignment = HorizontalAlignment.Center });
            stack.Children.Add(IconButton("M4,8 H12", "Speaker B -5 ms", () => Nudge(1, -5)));
            stack.Children.Add(IconButton("M4,8 H12 M8,4 V12", "Speaker B +5 ms", () => Nudge(1, 5)));

            stack.Children.Add(IconButton("M3,6.5 H6 L10,3.5 V12.5 L6,9.5 H3 Z", "Tone on speaker A", () => RunBridge("tone --device \"XF243Y M3\" --seconds 2")));
            stack.Children.Add(IconButton("M3,6.5 H6 L10,3.5 V12.5 L6,9.5 H3 Z", "Tone on speaker B", () => RunBridge("tone --device \"MG248\" --seconds 2")));
            stack.Children.Add(IconButton("M6.5,9.5 A2.5,2.5 0 0 0 9.5,9.5 L11,8 A2.5,2.5 0 0 0 7.5,4.5 L9.5,10.5 M9.5,6.5 A2.5,2.5 0 0 0 6.5,6.5 L5,8 A2.5,2.5 0 0 0 8.5,11.5 L6.5,5.5", "Connect second device", ShowPeerDialog));

            var linkBox = new CheckBox { Margin = new Thickness(0, 8, 0, 0), HorizontalAlignment = HorizontalAlignment.Center, ToolTip = "Enable / disable the peer link" };
            linkBox.Template = null;
            var linkIcon = new System.Windows.Shapes.Path
            {
                Data = Geometry.Parse("M6.5,9.5 A2.5,2.5 0 0 0 9.5,9.5 L11,8 A2.5,2.5 0 0 0 7.5,4.5 L6.5,5.5 M9.5,6.5 A2.5,2.5 0 0 0 6.5,6.5 L5,8 A2.5,2.5 0 0 0 8.5,11.5 L9.5,10.5"),
                Stroke = Fg, StrokeThickness = 1.6, Width = 11, Height = 11, Stretch = Stretch.Uniform
            };
            linkBox.Content = linkIcon;
            linkBox.Checked += (s, e) => SetLink(true);
            linkBox.Unchecked += (s, e) => SetLink(false);
            linkToggle = linkBox;
            stack.Children.Add(linkBox);

            status = new TextBlock { Foreground = Muted, FontSize = 9, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 0), TextAlignment = TextAlignment.Center };
            stack.Children.Add(status);
            status.Visibility = Visibility.Collapsed;
            var root = new Grid();
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            Grid.SetRow(stack, 0);
            var master = new Slider
            {
                Orientation = Orientation.Vertical,
                Minimum = 0,
                Maximum = 100,
                Value = 70,
                Width = 16,
                Margin = new Thickness(0, 10, 0, 6),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Stretch,
                Foreground = Accent,
                Background = Card
            };
            master.ValueChanged += (s, e) => SetMasterVolume((int)e.NewValue);
            master.AddHandler(System.Windows.Controls.Primitives.Thumb.DragCompletedEvent,
                new System.Windows.Controls.Primitives.DragCompletedEventHandler((s2, e2) => PersistVolume()));
            Grid.SetRow(master, 1);
            root.Children.Add(stack);
            root.Children.Add(master);
            var bmc = new Border
            {
                Background = new SolidColorBrush(Color.FromArgb(170, 0x23, 0x23, 0x27)),
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(8, 10, 8, 10),
                HorizontalAlignment = HorizontalAlignment.Stretch,
                VerticalAlignment = VerticalAlignment.Bottom,
                Margin = new Thickness(4, 10, 4, 8),
                ToolTip = "Buy me a coffee"
            };
            bmc.Visibility = Visibility.Collapsed;
            bmc.Child = new TextBlock { Text = "Buy me a coffee", Foreground = Fg, FontSize = 12, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center };
            bmc.Cursor = System.Windows.Input.Cursors.Hand;
            bmc.MouseLeftButtonUp += (s2, e2) =>
            {
                try { Process.Start(new ProcessStartInfo("https://voicesbyfred.com") { UseShellExecute = true }); }
                catch { }
            };
            Grid.SetRow(bmc, 2);
            root.Children.Add(bmc);
            border.Child = root;
            border.MouseLeftButtonDown += (s, e) => { if (e.ClickCount >= 2) ToggleCollapse(); };
            w.Content = border;
            return w;
        }

        private static Button IconButton(string geometry, string tip, Action onClick)
        {
            var b = new Button
            {
                Width = 42,
                Height = 34,
                Margin = new Thickness(0, 4, 0, 0),
                Background = Card,
                BorderThickness = new Thickness(0, 0, 1, 0),
                BorderBrush = new SolidColorBrush(Color.FromRgb(0x44, 0x44, 0x4E)),
                ToolTip = tip,
                Cursor = System.Windows.Input.Cursors.Hand,
                HorizontalAlignment = HorizontalAlignment.Right
            };
            b.Content = new System.Windows.Shapes.Path
            {
                Data = Geometry.Parse(geometry),
                Stroke = Fg,
                StrokeThickness = 1.6,
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round,
                Width = 11,
                Height = 11,
                Stretch = Stretch.Uniform
            };
            b.Click += (s, e) => { try { onClick(); } catch (Exception ex) { status.Text = ex.Message; } };
            return b;
        }
        private static Button MakeButton(string text, double width, Action onClick)
        {
            var b = new Button
            {
                Content = text,
                Width = width,
                Foreground = Fg,
                Background = Card,
                BorderThickness = new Thickness(0, 0, 1, 0),
                BorderBrush = new SolidColorBrush(Color.FromRgb(0x44, 0x44, 0x4E)),
                Padding = new Thickness(8, 6, 8, 6),
                Margin = new Thickness(0, 0, 4, 0),
                FontSize = 11,
                Cursor = System.Windows.Input.Cursors.Hand
            };
            b.Click += (s, e) => { try { onClick(); } catch (Exception ex) { status.Text = ex.Message; } };
            return b;
        }

        private static void RunBridge(string arguments)
        {
            var exe = Environment.ProcessPath;
            if (string.IsNullOrEmpty(exe)) return;
            status.Text = "working...";
            Process.Start(new ProcessStartInfo(exe, arguments)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden
            });
        }

        private static void Nudge(int which, int delta)
        {
            try
            {
                var node = JsonNode.Parse(File.ReadAllText(ConfigPath))?.AsObject();
                if (node == null) return;
                string key = which == 0 ? "deviceALatencyMs" : "deviceBLatencyMs";
                int cur = node[key]?.GetValue<int>() ?? 0;
                node[key] = Math.Max(0, Math.Min(2000, cur + delta));
                File.WriteAllText(ConfigPath, node.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
            }
            catch { }
        }

        private static readonly string PeerPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AudioBridge", "peer.txt");

        private static string ReadPeer()
        {
            try { return File.Exists(PeerPath) ? File.ReadAllText(PeerPath).Trim() : null; } catch { return null; }
        }

        private static void ShowPeerDialog()
        {
            var dlg = new Window
            {
                Width = 268,
                Height = 158,
                WindowStyle = WindowStyle.ToolWindow,
                Title = "Connect second device",
                Background = Bg,
                Owner = window,
                ResizeMode = ResizeMode.NoResize,
                WindowStartupLocation = WindowStartupLocation.CenterOwner
            };
            var p = new StackPanel { Margin = new Thickness(12) };
            p.Children.Add(new TextBlock { Text = "Peer address", Foreground = Fg, FontSize = 11 });
            var tb = new TextBox { Text = ReadPeer() ?? "10.0.0.36", Margin = new Thickness(0, 6, 0, 10), FontSize = 12 };
            p.Children.Add(tb);
            p.Children.Add(new TextBlock { Text = "Pairing measures latency, applies it, then restarts the app.", Foreground = Muted, FontSize = 10, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 10) });
            var ok = MakeButton("Connect", 110, () => { ConnectPeer(tb.Text.Trim()); dlg.Close(); });
            p.Children.Add(ok);
            dlg.Content = p;
            dlg.ShowDialog();
        }

        private static void ConnectPeer(string host)
        {
            if (string.IsNullOrWhiteSpace(host)) return;
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(PeerPath));
                File.WriteAllText(PeerPath, host);
            }
            catch { }
            var exe = Environment.ProcessPath;
            if (string.IsNullOrEmpty(exe)) return;
            string tr = "\"" + exe + "\" send --device \"Realtek Digital Output\" --host " + host + " --port 47777";
            var psi = new ProcessStartInfo("schtasks.exe")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                Arguments = "/Create /TN AB_Sender /TR \"" + tr.Replace("\"", "\\\"") + "\" /SC ONLOGON /F"
            };
            try { Process.Start(psi)?.WaitForExit(4000); } catch { }
            try { Process.Start(new ProcessStartInfo("schtasks.exe", "/End /TN AB_Sender") { UseShellExecute = false, CreateNoWindow = true })?.WaitForExit(3000); } catch { }
            try { Process.Start(new ProcessStartInfo("schtasks.exe", "/Run /TN AB_Sender") { UseShellExecute = false, CreateNoWindow = true })?.WaitForExit(3000); } catch { }
            status.Text = "peer " + host;
        }
        private static DateTime lastVolWrite = DateTime.MinValue;
        private static bool volsInit;
        private static double lastVol = 0.7;
        private static NAudio.CoreAudioApi.AudioEndpointVolume volA, volB;

        private static void ToggleCollapse()
        {
            collapsed = !collapsed;
            lastX = int.MinValue;
            try { Log2("Panel: collapsed=" + collapsed); } catch { }
        }

        private static void Log2(string text)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(LogPath));
                File.AppendAllText(LogPath, DateTime.Now.ToString("HH:mm:ss.fff") + " " + text + Environment.NewLine);
            }
            catch { }
        }
        private static void InitVolumes()
        {
            volsInit = true;
            try
            {
                using var en = new NAudio.CoreAudioApi.MMDeviceEnumerator();
                var all = en.EnumerateAudioEndPoints(NAudio.CoreAudioApi.DataFlow.Render, NAudio.CoreAudioApi.DeviceState.Active).ToList();
                volA = all.FirstOrDefault(x => x.FriendlyName.StartsWith("XF243Y M3", StringComparison.OrdinalIgnoreCase))?.AudioEndpointVolume;
                volB = all.FirstOrDefault(x => x.FriendlyName.StartsWith("MG248", StringComparison.OrdinalIgnoreCase))?.AudioEndpointVolume;
            }
            catch { }
        }

        private static void PersistVolume()
        {
            try
            {
                var node = JsonNode.Parse(File.ReadAllText(ConfigPath))?.AsObject();
                if (node == null) return;
                node["deviceAVolume"] = lastVol;
                node["deviceBVolume"] = lastVol;
                File.WriteAllText(ConfigPath, node.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
            }
            catch { }
        }
        private static void SetMasterVolume(int percent)
        {
            double v = Math.Round(Math.Clamp(percent / 100.0, 0.0, 1.0), 2);
            lastVol = v;
            try
            {
                if (!volsInit) InitVolumes();
                if (volA != null) volA.MasterVolumeLevelScalar = (float)v;
                if (volB != null) volB.MasterVolumeLevelScalar = (float)v;
            }
            catch { }
            // persist, but throttled so dragging stays smooth
            if ((DateTime.UtcNow - lastVolWrite).TotalMilliseconds < 120) return;
            lastVolWrite = DateTime.UtcNow;
            try
            {
                var node = JsonNode.Parse(File.ReadAllText(ConfigPath))?.AsObject();
                if (node == null) return;
                node["deviceAVolume"] = v;
                node["deviceBVolume"] = v;
                File.WriteAllText(ConfigPath, node.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
            }
            catch { }
        }
        private static void SetLink(bool on)
        {
            try
            {
                var psi = new ProcessStartInfo("schtasks.exe",
                    "/Change /TN AB_Sender /" + (on ? "ENABLE" : "DISABLE"))
                { UseShellExecute = false, CreateNoWindow = true };
                if (on)
                {
                    Process.Start(psi)?.WaitForExit(3000);
                    Process.Start(new ProcessStartInfo("schtasks.exe", "/Run /TN AB_Sender") { UseShellExecute = false, CreateNoWindow = true })?.WaitForExit(3000);
                }
                else
                {
                    Process.Start(new ProcessStartInfo("schtasks.exe", "/End /TN AB_Sender") { UseShellExecute = false, CreateNoWindow = true })?.WaitForExit(3000);
                    Process.Start(psi)?.WaitForExit(3000);
                }
            }
            catch { }
        }

        private static void Follow()
        {
            try
            {
                if (appHwnd == IntPtr.Zero || !IsWindow(appHwnd) || (DateTime.UtcNow - lastFindUtc).TotalSeconds > 5)
                {
                    appHwnd = IntPtr.Zero;
                    foreach (var p in Process.GetProcessesByName("DoubleHeadphones"))
                    {
                        if (p.MainWindowHandle != IntPtr.Zero) { appHwnd = p.MainWindowHandle; break; }
                    }
                    lastFindUtc = DateTime.UtcNow;
                }
                if (appHwnd == IntPtr.Zero) return;
                if (!GetWindowRect(appHwnd, out RECT r)) return;
                if (badge != null) { badge.Left = r.Left - 15; badge.Top = r.Bottom - 12; }
                int x = r.Right - 9;
                int y = r.Top + 10;
                int h = Math.Max(420, r.Bottom - r.Top);
                if (x == lastX && y == lastY && h == lastH) return;
                lastX = x; lastY = y; lastH = h;
                if (Math.Abs(window.Height - h) > 2) window.Height = h;
                var hwnd = new WindowInteropHelper(window).Handle;
                if (hwnd != IntPtr.Zero)
                {
                    window.Left = x; window.Top = y;
                    if (!zOrdered)
                    {
                        SetWindowPos(hwnd, appHwnd, x, y, 0, 0, 0x0001 | 0x0010);
                        zOrdered = true;
                    }
                    else
                    {
                        SetWindowPos(hwnd, IntPtr.Zero, x, y, 0, 0, 0x0001 | 0x0010 | 0x0004);
                    }
                    return;
                }
                if (x + window.Width > SystemParameters.WorkArea.Right) x = r.Left - (int)window.Width + 6;
                if (y + window.Height > SystemParameters.WorkArea.Bottom) y = (int)(SystemParameters.WorkArea.Bottom - window.Height - 8);
                window.Left = x;
                window.Top = Math.Max(8, y);
            }
            catch { }
        }

        private static void RefreshStatus()
        {
            try
            {
                if (!File.Exists(ConfigPath)) { status.Text = "no config"; return; }
                var node = JsonNode.Parse(File.ReadAllText(ConfigPath));
                if (node == null) return;
                int a = node["deviceALatencyMs"]?.GetValue<int>() ?? 0;
                int b = node["deviceBLatencyMs"]?.GetValue<int>() ?? 0;
                bool linked = node["linkVolumes"]?.GetValue<bool>() ?? false;
                if (linkToggle.IsChecked != linked) linkToggle.IsChecked = linked;
                valA.Text = a + " ms";
                valB.Text = b + " ms";

                string lastSend = "";
                if (File.Exists(LogPath))
                {
                    string[] lines;
                    using (var fs = new FileStream(LogPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                    {
                        long start = Math.Max(0, fs.Length - 16384);
                        fs.Seek(start, SeekOrigin.Begin);
                        using var sr = new StreamReader(fs);
                        lines = sr.ReadToEnd().Split('\n');
                    }
                    for (int i = lines.Length - 1; i >= 0 && i > lines.Length - 40; i--)
                    {
                        var L = lines[i];
                        if (L.Contains("Send:") && L.Contains("pps")) { lastSend = L; break; }
                    }
                    if (lastSend.Length > 20)
                    {
                        int k = lastSend.IndexOf("Send:");
                        lastSend = lastSend.Substring(k + 5).Trim();
                    }
                }
                status.Text = lastSend.Length > 0 ? "PC1 Â· " + lastSend : "PC1 Â· no feed";
                dot.Foreground = lastSend.Length > 0 ? Accent : Muted;
            }
            catch { }
        }
    }
}

