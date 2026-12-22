using System;
using System.Collections.Generic;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace DesktopStacks
{
    /// Watches the folders of the taskbar stacks; a new file lights up the stack's taskbar button (glow or ripple)
    /// and puts a count badge on it until the stack is opened. Windows lets no app restyle a pinned button,
    /// so these are small click-through windows over the button.
    static class StackNotify
    {
        static readonly List<FileSystemWatcher> _watchers = new();
        /// The stack shortcuts found by Start: button name, .lnk path, folder (for the settings list).
        public static readonly List<(string Name, string Lnk, string Folder)> Stacks = new();
        internal static readonly Dictionary<string, string> _buttonOf = new(StringComparer.OrdinalIgnoreCase); // folder -> button name
        static readonly Dictionary<string, Badge> _badges = new();
        static readonly Dictionary<string, DateTime> _last = new(StringComparer.OrdinalIgnoreCase);

        static string LinkDir => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DesktopStacks", "Taskbar");

        /// (Re)reads the stack shortcuts and watches their folders.
        public static void Start()
        {
            foreach (var w in _watchers) w.Dispose();
            _watchers.Clear();
            Stacks.Clear();
            if (!Directory.Exists(LinkDir)) return;
            var shell = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell"));
            foreach (var lnk in Directory.GetFiles(LinkDir, "*.lnk"))
            {
                try
                {
                    dynamic sc = ((dynamic)shell).CreateShortcut(lnk);
                    string args = sc.Arguments;
                    int q = args.IndexOf('"');
                    if (q < 0) continue;
                    string folder = args.Substring(q + 1).TrimEnd('"');
                    if (folder.EndsWith(":")) folder += "\\";
                    if (!Directory.Exists(folder)) continue;
                    string button = Path.GetFileNameWithoutExtension(lnk);
                    var w = new FileSystemWatcher(folder) { IncludeSubdirectories = false, NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite };
                    _buttonOf[folder.TrimEnd('\\')] = button;
                    Stacks.Add((button, lnk, folder));
                    w.Created += (s, e) => OnNew(button, e.FullPath);
                    w.Renamed += (s, e) => OnNew(button, e.FullPath); // browsers rename .crdownload/.part when done
                    w.Changed += (s, e) => { if (File.Exists(e.FullPath)) OnNew(button, e.FullPath); }; // a download that replaced an existing file
                    w.EnableRaisingEvents = true;
                    _watchers.Add(w);
                }
                catch (Exception) { }
            }
        }

        /// A new item in a stack that has no files of its own (the bag): same flash and badge.
        public static void Notify(string folder, string path)
        {
            if (_buttonOf.TryGetValue(folder.TrimEnd('\\'), out var button)) OnNew(button, path);
        }

        static void OnNew(string button, string path)
        {
            string ext = Path.GetExtension(path).ToLowerInvariant();
            if (ext is ".tmp" or ".crdownload" or ".part" or ".partial" or ".download" || Path.GetFileName(path).StartsWith("~$")) return;
            try { if ((File.GetAttributes(path) & (FileAttributes.Hidden | FileAttributes.System)) != 0) return; } catch (Exception) { return; }
            Application.Current.Dispatcher.BeginInvoke(async () =>
            {
                var s = AppSettings.Current;
                if (s.StackBadge)
                {
                    if (!_badges.TryGetValue(button, out var b)) { b = new Badge(button); _badges[button] = b; }
                    b.Add(path);
                }
                // One flash for a burst of files (an unzip, a copy of many files).
                if (s.StackFlash == 0 || Native.FullScreenAppInFront() || _last.TryGetValue(button, out var t) && (DateTime.Now - t).TotalSeconds < 3) return;
                _last[button] = DateTime.Now;
                var rect = await System.Threading.Tasks.Task.Run(() => FindButton(button)); // asks Explorer: off the UI thread
                if (!rect.IsEmpty) new FlashWindow(rect, s.StackFlash == 2).Show();
            });
        }

        /// The stack was opened: its new files are seen. Returns their paths, so the popup can mark them once.
        public static HashSet<string> Opened(string folder)
        {
            if (_buttonOf.TryGetValue(folder.TrimEnd('\\'), out var button) && _badges.Remove(button, out var b))
            {
                var files = b.Files;
                b.Close();
                return files;
            }
            return new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        }

        // The badge colour; a greyish one (e.g. a muted Windows accent) is barely visible on the taskbar, so vivid blue then.
        static Color Tint()
        {
            try { if (!string.IsNullOrEmpty(AppSettings.Current.StackFxColor)) return (Color)ColorConverter.ConvertFromString(AppSettings.Current.StackFxColor); } catch (Exception) { }
            var c = AppSettings.Badge();
            double max = Math.Max(c.R, Math.Max(c.G, c.B)), min = Math.Min(c.R, Math.Min(c.G, c.B));
            return max == 0 || (max - min) / max < 0.35 ? Color.FromRgb(0, 122, 255) : c;
        }

        /// Click-through, never activated, above the taskbar; placed in physical pixels.
        class Overlay : Window
        {
            protected IntPtr Hwnd;
            public Overlay()
            {
                WindowStyle = WindowStyle.None; AllowsTransparency = true; Background = Brushes.Transparent;
                ShowInTaskbar = false; Topmost = true; ShowActivated = false; ResizeMode = ResizeMode.NoResize;
                SourceInitialized += (s, e) =>
                {
                    Hwnd = new WindowInteropHelper(this).Handle;
                    long ex = (long)Native.GetWindowLongPtr(Hwnd, Native.GWL_EXSTYLE);
                    Native.SetWindowLongPtr(Hwnd, Native.GWL_EXSTYLE, (IntPtr)(ex | Native.WS_EX_TOOLWINDOW | 0x20 /*TRANSPARENT*/ | 0x08000000 /*NOACTIVATE*/));
                };
            }
            protected double Scale => PresentationSource.FromVisual(this)?.CompositionTarget.TransformToDevice.M11 ?? 1;
            protected void PlaceAt(Rect px) => Native.SetWindowPos(Hwnd, new IntPtr(-1) /*TOPMOST*/, (int)px.X, (int)px.Y, (int)px.Width, (int)px.Height, 0x10 /*NOACTIVATE*/);
        }

        /// Glow: a soft halo behind the button that brightens and fades twice. Ripple: two rings spreading out.
        class FlashWindow : Overlay
        {
            const double Pad = 28; // DIPs around the button

            public FlashWindow(Rect button, bool ripple)
            {
                var grid = new Grid();
                Content = grid;
                SourceInitialized += (s, e) =>
                {
                    double k = Scale, pad = Pad * k;
                    Width = button.Width / k + 2 * Pad; Height = button.Height / k + 2 * Pad;
                    PlaceAt(new Rect(button.X - pad, button.Y - pad, button.Width + 2 * pad, button.Height + 2 * pad));
                };
                Loaded += (s, e) =>
                {
                    var c = Tint();
                    var done = TimeSpan.Zero;
                    // Both follow the button's own rounded tile, like Windows' own hover/flash highlight.
                    Border Tile() => new Border { Margin = new Thickness(Pad + 3), CornerRadius = new CornerRadius(6), Opacity = 0, RenderTransformOrigin = new Point(0.5, 0.5) };
                    if (!ripple)
                    {
                        // Glow: the tile fills with the colour and a soft halo, twice.
                        var tile = Tile();
                        tile.Background = new SolidColorBrush(Color.FromArgb(150, c.R, c.G, c.B));
                        tile.Effect = new System.Windows.Media.Effects.DropShadowEffect { Color = c, BlurRadius = 22, ShadowDepth = 0, Opacity = 1 };
                        grid.Children.Add(tile);
                        var a = new DoubleAnimationUsingKeyFrames();
                        double[] at = { 0, 0.25, 0.6, 0.85, 1.4 }, val = { 0, 1, 0.3, 1, 0 };
                        for (int i = 0; i < at.Length; i++)
                            a.KeyFrames.Add(new EasingDoubleKeyFrame(val[i], KeyTime.FromTimeSpan(TimeSpan.FromSeconds(at[i])), new SineEase { EasingMode = EasingMode.EaseInOut }));
                        tile.BeginAnimation(OpacityProperty, a);
                        done = TimeSpan.FromSeconds(1.4);
                    }
                    else
                    {
                        // Ripple: two outlines of the tile spread out and fade.
                        for (int i = 0; i < 2; i++)
                        {
                            var ring = Tile();
                            var sc = new ScaleTransform(1, 1);
                            ring.RenderTransform = sc;
                            ring.BorderThickness = new Thickness(2.5);
                            ring.BorderBrush = new SolidColorBrush(c);
                            grid.Children.Add(ring);
                            var begin = TimeSpan.FromSeconds(i * 0.3);
                            var dur = TimeSpan.FromSeconds(0.9);
                            var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
                            sc.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(0.9, 1.6, dur) { BeginTime = begin, EasingFunction = ease });
                            sc.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(0.9, 1.6, dur) { BeginTime = begin, EasingFunction = ease });
                            ring.BeginAnimation(OpacityProperty, new DoubleAnimation(1, 0, dur) { BeginTime = begin });
                        }
                        done = TimeSpan.FromSeconds(1.3);
                    }
                    var timer = new DispatcherTimer { Interval = done + TimeSpan.FromMilliseconds(100) };
                    timer.Tick += (s2, e2) => { timer.Stop(); Close(); };
                    timer.Start();
                };
            }
        }

        /// Count of new files at the button's top-right corner; follows the button as the taskbar changes.
        /// A child window of the taskbar: opening Start lifts the taskbar into a window band above every topmost
        /// window, and a click on the taskbar puts it on top too; only a child stays visible through both.
        /// A child shares its input queue with Explorer, so all badges live on a thread of their own that never waits.
        class Badge
        {
            const double D = 18, W = 32;
            static readonly Dispatcher _thread = StartThread();
            readonly string _button;
            readonly HashSet<string> _files = new(StringComparer.OrdinalIgnoreCase); // a file written many times counts once
            public HashSet<string> Files => new(_files, StringComparer.OrdinalIgnoreCase);

            // Below: used on the badge thread only.
            HwndSource _src;
            IntPtr _tray;
            string _count;
            TextBlock _text;
            DispatcherTimer _timer;
            bool _closed, _looking; // _looking: a lookup is still running, skip this tick
            int _missed;

            static Dispatcher StartThread()
            {
                using var ready = new System.Threading.ManualResetEventSlim();
                Dispatcher d = null;
                var t = new System.Threading.Thread(() => { d = Dispatcher.CurrentDispatcher; ready.Set(); Dispatcher.Run(); }) { IsBackground = true, Name = "Taskbar badges" };
                t.SetApartmentState(System.Threading.ApartmentState.STA);
                t.Start();
                ready.Wait();
                return d;
            }

            public Badge(string button) => _button = button;

            public void Add(string path)
            {
                _files.Add(path);
                int n = _files.Count;
                _thread.BeginInvoke(() =>
                {
                    if (_closed) return;
                    _count = n > 99 ? "99+" : n.ToString();
                    if (_text != null) _text.Text = _count;
                    if (_timer == null)
                    {
                        _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
                        _timer.Tick += (s, e) => Follow();
                        _timer.Start();
                    }
                    Follow();
                });
            }

            public void Close() => _thread.BeginInvoke(() => { _closed = true; _timer?.Stop(); _src?.Dispose(); });

            async void Follow()
            {
                // UI Automation asks Explorer and waits for it: never on this thread or the UI thread.
                if (_looking) return;
                _looking = true;
                Rect r; IntPtr tray = IntPtr.Zero;
                try { r = await System.Threading.Tasks.Task.Run(() => FindButton(_button, out tray)); }
                finally { _looking = false; }
                if (_closed) return; // the stack was opened while looking
                if (r.IsEmpty)
                {
                    // One failed lookup is no reason to blink: hide once the button is really gone.
                    if (++_missed >= 3 && _src is { IsDisposed: false }) ShowWindow(_src.Handle, 0);
                    return;
                }
                _missed = 0;
                try
                {
                    // Gone after an Explorer restart; another taskbar when the button moved to another monitor.
                    if (_src == null || _src.IsDisposed || tray != _tray) Create(tray);
                    double k = _src.CompositionTarget.TransformToDevice.M11;
                    // Top-right of the button, a little inside.
                    var pt = new POINT { X = (int)(r.Right - (D + 6) * k), Y = (int)(r.Top + 4 * k) };
                    ScreenToClient(tray, ref pt);
                    Native.SetWindowPos(_src.Handle, IntPtr.Zero /*TOP of the taskbar's children*/, pt.X, pt.Y, (int)(W * k), (int)(D * k), Native.SWP_NOACTIVATE | 0x40 /*SWP_SHOWWINDOW*/);
                }
                catch (Exception) { } // the taskbar went away meanwhile: next tick
            }

            void Create(IntPtr tray)
            {
                _src?.Dispose();
                _src = null;
                _src = new HwndSource(new HwndSourceParameters("DesktopStacksBadge")
                {
                    ParentWindow = tray, UsesPerPixelTransparency = true, Width = 1, Height = 1,
                    WindowStyle = 0x40000000 /*WS_CHILD, shown once placed*/, ExtendedWindowStyle = 0x20 /*TRANSPARENT: click-through*/,
                });
                _tray = tray;
                _text = new TextBlock { Text = _count, Foreground = Brushes.White, FontSize = 11, FontWeight = FontWeights.SemiBold, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, -1, 0, 0) };
                _src.RootVisual = new Border { MinWidth = D, Height = D, CornerRadius = new CornerRadius(D / 2), Padding = new Thickness(5, 0, 5, 0), HorizontalAlignment = HorizontalAlignment.Left,
                                               Background = new SolidColorBrush(Tint()), BorderBrush = new SolidColorBrush(Color.FromArgb(90, 0, 0, 0)), BorderThickness = new Thickness(0.5), Child = _text };
            }
        }

        struct POINT { public int X, Y; }
        [System.Runtime.InteropServices.DllImport("user32.dll")] static extern bool ScreenToClient(IntPtr hwnd, ref POINT p);
        [System.Runtime.InteropServices.DllImport("user32.dll")] static extern bool ShowWindow(IntPtr hwnd, int cmd);

        /// The taskbar button's screen rectangle (physical px), found through UI Automation by its name.
        internal static Rect FindButton(string name) => FindButton(name, out _);

        /// Also the taskbar window (one per monitor) that holds the button.
        static Rect FindButton(string name, out IntPtr tray)
        {
            tray = IntPtr.Zero;
            try
            {
                foreach (string cls in new[] { "Shell_TrayWnd", "Shell_SecondaryTrayWnd" })
                {
                    tray = IntPtr.Zero;
                    while ((tray = FindWindowEx(IntPtr.Zero, tray, cls, null)) != IntPtr.Zero)
                    {
                        var root = AutomationElement.FromHandle(tray);
                        var buttons = root.FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button));
                        foreach (AutomationElement b in buttons)
                        {
                            string n = b.Current.Name ?? "";
                            if (n == name || n.StartsWith(name + " - ") || n.StartsWith(name + " pinned")) return b.Current.BoundingRectangle;
                        }
                    }
                }
            }
            catch (Exception) { }
            return Rect.Empty;
        }

        [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
        static extern IntPtr FindWindowEx(IntPtr parent, IntPtr after, string cls, string title);
    }
}
