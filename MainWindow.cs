using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Threading;

namespace DesktopStacks
{
    record DItem(string Path, string Name, string Kind, long Stamp, long Created, long Size);

    class Tile : Border
    {
        public string Key, ParentKey, Path, Kind, StackSig, WarmSig;
        public bool IsBin; // the Recycle Bin tile; IsStack is also set, so it is never part of a file selection
        public bool IsStack, Removing, Expanded, Hovered;
        public double X, Y;
        public int Col;
        public Grid IconHost;
        public TextBlock Label;
        // Moves are animated on these transforms, not on Canvas.Left/Top: no layout pass per frame.
        public readonly ScaleTransform Scale = new(1, 1);
        public readonly TranslateTransform Shift = new();
    }

    partial class MainWindow : Window
    {
        const double Pad = 16;
        // Geometry follows the settings: icon size, and name under or beside the icon.
        static AppSettings S => AppSettings.Current;
        static double IconSize => S.IconSize;
        static double BaseW => S.TextRight ? IconSize + 170 : IconSize + 44 + (S.FontSize - 12) * 3;
        static double TwoLines => Math.Ceiling(S.FontSize * 2.8); // a name gets at most two lines (34 at size 12)
        static double CellW => BaseW + S.Spacing;
        static double CellH => (S.TextRight ? Math.Max(IconSize, TwoLines) + 18 : IconSize + 26 + TwoLines) + S.Spacing;
        static double LabelMaxH => S.TextRight ? Math.Max(TwoLines, IconSize) : TwoLines;
        static readonly Brush HitBrush = new SolidColorBrush(Color.FromArgb(1, 255, 255, 255));
        static readonly Brush HoverBrush = new SolidColorBrush(Color.FromArgb(40, 255, 255, 255));
        static readonly Brush SelectBrush = new SolidColorBrush(Color.FromArgb(80, 255, 255, 255));

        readonly Canvas _canvas = new Canvas();
        readonly Dictionary<string, Tile> _tiles = new();
        readonly HashSet<string> _expanded = new();
        HashSet<string> _cut = new(StringComparer.OrdinalIgnoreCase); // paths cut to the clipboard (by us or Explorer)
        readonly Dictionary<string, ImageSource> _icons = new();
        readonly List<FileSystemWatcher> _watchers = new();
        readonly DispatcherTimer _rescan = new() { Interval = TimeSpan.FromMilliseconds(400) };
        readonly string[] _dirs =
        {
            Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
            Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory),
        };
        List<DItem> _items = new();
        bool _firstScan = true;
        readonly HashSet<string> _new = new(StringComparer.OrdinalIgnoreCase); // paths added since last seen; cleared once their tile is shown
        List<string> _fileOrder = new();      // file tile keys in screen order, for Shift+click ranges
        readonly HashSet<Tile> _sel = new();  // selected tiles; _selected is the last clicked one (anchor)
        Tile _selected, _dragTile;
        Tile _cursor;                         // moving end of the selection for the arrow keys
        bool _clickKeepsSel;                  // pressed on a tile of a multi-selection: narrow it on release if no drag
        Point _dragStart;
        TextBox _renameBox;
        Action<bool> _finishRename;
        (string from, string to)? _renamed;
        IntPtr Hwnd => new WindowInteropHelper(this).Handle;
        string UserDesktop => _dirs[0];

        public MainWindow()
        {
            WindowStyle = WindowStyle.None;
            AllowsTransparency = true;
            Background = Brushes.Transparent;   // fully transparent pixels let clicks reach the real desktop
            ShowInTaskbar = false;
            ResizeMode = ResizeMode.NoResize;
            Content = _canvas;
            _canvas.Focusable = true;
            _canvas.FocusVisualStyle = null;   // no dotted keyboard-focus rectangle along the work-area edge

            _rescan.Tick += (s, e) => { _rescan.Stop(); Rescan(); };
            _warmTimer.Tick += WarmNext;
            SourceInitialized += OnSourceInitialized;
            Loaded += (s, e) => { Rescan(); Watch(); };
            SizeChanged += (s, e) => Layout();
            PreviewKeyDown += OnKey;
            PreviewTextInput += OnType;
            // Another app got the focus: the search box goes away (a click inside the search panel does not count).
            Deactivated += (s, e) => Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
            {
                if (_typedBox is { IsOpen: true } && !IsActive && !(_spBox is { IsOpen: true } && _spBox.Child.IsMouseOver)) EndTyped();
            });
            PreviewMouseWheel += OnWheel;
            Closed += (s, e) =>
            {
                foreach (var w in _watchers) w.Dispose();
                _hookThread.InvokeShutdown();
                _midnight.Stop();
                _ownerRelease.Stop();
                Shell.SHChangeNotifyDeregister(_binWatch);
                Microsoft.Win32.SystemEvents.DisplaySettingsChanged -= OnDisplayChanged; // static event: would keep this window alive
            };
            StartMouseHook();
            _ownerRelease.Tick += (s, e) => ReleaseOwner();
            _midnight.Tick += (s, e) => { if (_day != DateTime.Today) { _day = DateTime.Today; if (S.GroupByDate) Layout(); } };
            _midnight.Start();
            Microsoft.Win32.SystemEvents.DisplaySettingsChanged += OnDisplayChanged;
        }

        // "Today" and "Yesterday" stacks change at midnight.
        readonly DispatcherTimer _midnight = new() { Interval = TimeSpan.FromMinutes(1) };
        DateTime _day = DateTime.Today;

        void OnDisplayChanged(object sender, EventArgs e) => Dispatcher.BeginInvoke(FitWorkArea);

        // Cover the primary monitor's work area, in physical pixels. SystemParameters.WorkArea is in
        // system-DPI units and is wrong when the primary monitor has a different scale (e.g. external monitor).
        void FitWorkArea()
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd == IntPtr.Zero) return;
            var r = Native.PrimaryWorkArea();
            Native.SetWindowPos(hwnd, (IntPtr)1, r.Left, r.Top, r.Right - r.Left, r.Bottom - r.Top, Native.SWP_NOACTIVATE);
        }

        // ---- keep the window on the desktop layer ----

        void OnSourceInitialized(object sender, EventArgs e)
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            long ex = (long)Native.GetWindowLongPtr(hwnd, Native.GWL_EXSTYLE);
            Native.SetWindowLongPtr(hwnd, Native.GWL_EXSTYLE, (IntPtr)(ex | Native.WS_EX_TOOLWINDOW | 0x08000000 /*WS_EX_NOACTIVATE*/));
            _hookHwnd = hwnd;
            AttachToDesktop();
            FollowDesktop();
            var source = HwndSource.FromHwnd(hwnd);
            source.AddHook(WndProc);
            // A see-through window is copied to the screen by the CPU anyway. Drawing it there too was as smooth
            // and took about 80 MB instead of 260. Menus and settings stay on the GPU (acrylic, Mica).
            source.CompositionTarget.RenderMode = RenderMode.SoftwareOnly;
            AddClipboardFormatListener(hwnd);
            Shell.FollowSystemThemeForMenus(hwnd);
            _binWatch = Shell.WatchBin(hwnd, WM_BINCHANGED);
            FitWorkArea();
        }

        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int RegisterWindowMessage(string name);
        static readonly int TaskbarCreated = RegisterWindowMessage("TaskbarCreated");

        // Show desktop (Win+D) raises Explorer's desktop above all windows and lowers it again later. Our window
        // always goes right above it (WM_WINDOWPOSCHANGING), checked at every change of the foreground window.
        // It has no owner and WS_EX_NOACTIVATE: owned by Progman it got the focus on Win+D, and Explorer then
        // did not bring the windows back on the second press. Clicks take the focus themselves (TakeFocus).
        async void AttachToDesktop()
        {
            while (!Native.DesktopReady) await System.Threading.Tasks.Task.Delay(500);
            if (Hwnd == IntPtr.Zero) return; // closed meanwhile
            Native.SetWindowLongPtr(Hwnd, Native.GWLP_HWNDPARENT, IntPtr.Zero); // WPF gives it a hidden owner
            FitWorkArea();
        }

        // A click activates Explorer's desktop, which then jumps above our window for a moment: the icons blinked.
        // An owned window moves together with its owner, so the desktop owns us around a click (set by the mouse hook
        // before Explorer gets it) and while its menu is open. Not all the time: that breaks the second Win+D.
        void StartOwnerRelease()
        {
            _ownerRelease.Stop();
            _ownerRelease.Start();
        }

        void ReleaseOwner()
        {
            if (Native.ExplorerMenuInFront || GetAsyncKeyState(1) < 0 || GetAsyncKeyState(2) < 0) return; // next tick
            _ownerRelease.Stop();
            Native.SetWindowLongPtr(Hwnd, Native.GWLP_HWNDPARENT, IntPtr.Zero);
            KeepAboveDesktop();
        }
        readonly DispatcherTimer _ownerRelease = new() { Interval = TimeSpan.FromMilliseconds(400) };

        delegate void WinEventProc(IntPtr hook, uint ev, IntPtr hwnd, int obj, int child, uint thread, uint time);
        [DllImport("user32.dll")] static extern IntPtr SetWinEventHook(uint min, uint max, IntPtr mod, WinEventProc fn, uint pid, uint tid, uint flags);
        [DllImport("user32.dll")] static extern bool UnhookWinEvent(IntPtr hook);
        WinEventProc _fgProc; // kept alive for the hook
        IntPtr _fgHook;

        void FollowDesktop()
        {
            _fgProc = async (a, b, c, d, e, f, g) =>
            {
                KeepAboveDesktop();
                // The desktop may move after the focus did: on the second Win+D it drops back below the
                // restored windows later than 150 ms, and we stayed on top of them.
                foreach (int ms in new[] { 150, 350, 500 })
                {
                    await System.Threading.Tasks.Task.Delay(ms);
                    KeepAboveDesktop();
                }
            };
            _fgHook = SetWinEventHook(3, 3 /*EVENT_SYSTEM_FOREGROUND*/, IntPtr.Zero, _fgProc, 0, 0, 0);
            Closed += (s, e) => UnhookWinEvent(_fgHook);
        }

        void KeepAboveDesktop()
        {
            if (Hwnd != IntPtr.Zero && Native.AboveDesktop() != Hwnd)
                Native.SetWindowPos(Hwnd, (IntPtr)1, 0, 0, 0, 0, Native.SWP_NOACTIVATE | 0x3 /*SWP_NOSIZE | SWP_NOMOVE*/);
        }

        IntPtr WndProc(IntPtr hwnd, int msg, IntPtr w, IntPtr l, ref bool handled)
        {
            // WPF resizes the window by its own rule on a DPI change: put it back on the work area afterwards.
            if (Shell.HandleMenuMsg(msg, w, l, out var menuResult)) { handled = true; return menuResult; }
            if (msg == TaskbarCreated) AttachToDesktop();
            if (msg == Native.WM_DPICHANGED) Dispatcher.BeginInvoke(FitWorkArea);
            if (msg == 0x001A /*WM_SETTINGCHANGE*/ && (long)w == 0x2F /*SPI_SETWORKAREA*/) Dispatcher.BeginInvoke(FitWorkArea); // taskbar moved or resized
            if (msg == 0x001A /*WM_SETTINGCHANGE*/ && (long)w == 0x14 /*SPI_SETDESKWALLPAPER*/ && S.TextAuto) Dispatcher.BeginInvoke(TintLabels);
            if (msg == WM_BINCHANGED) RefreshBin();
            if (msg == 0x0320 /*WM_DWMCOLORIZATIONCOLORCHANGED*/ && S.BadgeAccent) Dispatcher.BeginInvoke(ApplySettings); // accent badge follows Windows
            if (msg == 0x031D /*WM_CLIPBOARDUPDATE*/) Dispatcher.BeginInvoke(ReadCut); // clipboard may still be open by its writer
            if (msg == Native.WM_WINDOWPOSCHANGING)
            {
                var pos = Marshal.PtrToStructure<Native.WINDOWPOS>(l);
                IntPtr above = Native.AboveDesktop();
                if (above == hwnd) pos.flags |= Native.SWP_NOZORDER; // already right above the desktop
                else
                {
                    pos.hwndInsertAfter = Native.DesktopReady ? above : (IntPtr)1; // zero = HWND_TOP; 1 = HWND_BOTTOM
                    pos.flags &= ~Native.SWP_NOZORDER;
                }
                Marshal.StructureToPtr(pos, l, false);
            }
            return IntPtr.Zero;
        }

        // ---- desktop folder contents ----

        void Watch()
        {
            foreach (var dir in _dirs.Where(Directory.Exists))
            {
                var fw = new FileSystemWatcher(dir)
                {
                    NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Attributes,
                };
                FileSystemEventHandler h = (s, e) => Dispatcher.BeginInvoke(RestartRescan);
                fw.Created += h; fw.Deleted += h; fw.Changed += h;
                fw.Renamed += (s, e) => Dispatcher.BeginInvoke(RestartRescan);
                fw.EnableRaisingEvents = true;
                _watchers.Add(fw);
            }
        }

        // Several events come per change (and files still being written): wait for quiet, then rescan.
        void RestartRescan() { _rescan.Stop(); _rescan.Start(); }

        void Rescan()
        {
            var list = new List<DItem>();
            foreach (var dir in _dirs.Where(Directory.Exists))
            {
                try
                {
                    foreach (var f in new DirectoryInfo(dir).EnumerateFileSystemInfos())
                    {
                        if ((f.Attributes & (FileAttributes.Hidden | FileAttributes.System)) != 0) continue;
                        string ext = f.Extension.ToLowerInvariant();
                        string name = f is FileInfo && (ext == ".lnk" || ext == ".url") ? System.IO.Path.GetFileNameWithoutExtension(f.Name) : f.Name;
                        // The stamp is part of the icon cache key: a changed file gets a fresh icon, others keep theirs.
                        list.Add(new DItem(f.FullName, name, Kinds.Of(f), f.LastWriteTimeUtc.Ticks, f.CreationTimeUtc.Ticks, f is FileInfo fi ? fi.Length : 0));
                    }
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
            if (!_firstScan)
            {
                var oldPaths = _items.Select(i => i.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
                foreach (var it in list) if (!oldPaths.Contains(it.Path)) _new.Add(it.Path);
            }
            _firstScan = false;
            var livePaths = list.Select(i => i.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
            _new.RemoveWhere(p => !livePaths.Contains(p));
            _items = list;
            // Drop icons of deleted files and of older versions of changed files.
            var keys = list.Select(i => IconKey(i)).Concat(list.Select(i => IconKey(i, true))).ToHashSet();
            foreach (var old in _icons.Keys.Where(k => !keys.Contains(k)).ToList()) _icons.Remove(old);
            Layout();
            UpdatePanel();
            RefreshBin();
            // Load every icon at idle time, so opening a stack never waits for icons mid-animation.
            foreach (var it in list) if (!_icons.ContainsKey(IconKey(it))) LoadInBackground(it, null);
        }

        static string Look => $"{S.IconSize}|{S.FontSize}|{S.TextFont}|{S.TextRight}|{S.English}|{AppSettings.Badge()}";
        string _look = Look;
        string _shadow = $"{S.ShadowLevel}|{S.ShadowBlur}";

        /// After a settings change: rebuild the tiles when their look changed (size, name position, language),
        /// otherwise just move them (side, spacing, speed).
        public void ApplySettings()
        {
            string shadow = $"{S.ShadowLevel}|{S.ShadowBlur}";
            if (shadow != _shadow)
            {
                _shadow = shadow;
                foreach (var t in _tiles.Values) SetShadow(t.Label, t.Label.Foreground == DarkText);
            }
            string look = Look;
            if (look == _look) { Layout(); UpdatePanel(); return; }
            _look = look;
            _finishRename?.Invoke(false);
            _canvas.Children.Clear();
            _nameCard = null; _nameTile = null;
            _tiles.Clear();
            _warm.Clear();
            _sel.Clear();
            _selected = null;
            Layout();
            UpdatePanel();
            RefreshBin(); // its icon in the new size
        }

        // Order of the items inside a stack, from the settings.
        static List<DItem> Sorted(IEnumerable<DItem> group)
        {
            var cmp = StringComparer.CurrentCultureIgnoreCase;
            var list = (S.SortBy switch
            {
                1 => group.OrderBy(i => i.Stamp),
                2 => group.OrderBy(i => i.Created),
                3 => group.OrderBy(i => i.Size),
                4 => group.OrderBy(i => System.IO.Path.GetExtension(i.Path), cmp),
                _ => group.OrderBy(i => i.Name, cmp),
            }).ThenBy(i => i.Name, cmp).ToList();
            if (S.SortDesc) list.Reverse();
            return list;
        }

        public void CloseAllStacks()
        {
            if (_expanded.Count == 0) return;
            _expanded.Clear();
            Layout();
        }

        // Ctrl + mouse wheel resizes the icons, like the Windows desktop.
        void OnWheel(object sender, MouseWheelEventArgs e)
        {
            if (!Keyboard.Modifiers.HasFlag(ModifierKeys.Control)) { ScrollBy(-Math.Sign(e.Delta)); return; }
            e.Handled = true;
            int i = Array.IndexOf(AppSettings.Sizes, S.IconSize);
            if (i < 0) i = Array.IndexOf(AppSettings.Sizes, AppSettings.Medium);
            int next = Math.Clamp(i + (e.Delta > 0 ? 1 : -1), 0, AppSettings.Sizes.Length - 1);
            if (next != i) AppSettings.Update(s => s.IconSize = AppSettings.Sizes[next]);
        }

        // ---- more columns than fit on the screen: the wheel or the edge arrows scroll by column ----

        int _scroll, _maxScroll, _visibleCols;
        Border _moreArrow, _backArrow;

        void ScrollBy(int cols)
        {
            int next = Math.Clamp(_scroll + cols, 0, _maxScroll);
            if (next == _scroll) return;
            _finishRename?.Invoke(true);
            _scroll = next;
            Layout();
        }

        void EnsureVisible(Tile t)
        {
            if (t.Col < _scroll) ScrollBy(t.Col - _scroll);
            else if (t.Col >= _scroll + _visibleCols) ScrollBy(t.Col - _scroll - _visibleCols + 1);
        }

        void ShowArrows()
        {
            _moreArrow ??= Arrow(1);
            _backArrow ??= Arrow(-1);
            Place(_moreArrow, _scroll < _maxScroll, S.AlignLeft);
            Place(_backArrow, _scroll > 0, !S.AlignLeft);

            Border Arrow(int dir)
            {
                var b = new Border
                {
                    Width = 28, Height = 56, CornerRadius = new CornerRadius(8),
                    Background = new SolidColorBrush(Color.FromArgb(170, 32, 32, 32)),
                    Child = new TextBlock
                    {
                        FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"), FontSize = 14, Foreground = Brushes.White,
                        HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
                    },
                };
                Panel.SetZIndex(b, 150);
                b.MouseLeftButtonDown += (s, e) => { e.Handled = true; ScrollBy(dir * Math.Max(1, _visibleCols - 1)); };
                return b;
            }

            void Place(Border b, bool show, bool onRight)
            {
                _canvas.Children.Remove(b);
                if (!show) return;
                ((TextBlock)b.Child).Text = onRight ? "\uE76C" : "\uE76B";
                Canvas.SetLeft(b, onRight ? ActualWidth - 32 : 4);
                Canvas.SetTop(b, (ActualHeight - 56) / 2);
                _canvas.Children.Add(b);
            }
        }

        // ---- layout: columns from the top-right (macOS) or top-left (Windows) ----

        void Layout()
        {
            var order = new List<(string key, string parent, DItem item, string stackKind, List<DItem> group)>();
            foreach (var kind in Kinds.Groups)
            {
                var group = Sorted(_items.Where(i => Kinds.GroupOf(i) == kind));
                if (group.Count == 0) continue;
                if (group.Count == 1) { order.Add(("f:" + group[0].Path, null, group[0], null, null)); continue; }
                string sk = "s:" + kind;
                order.Add((sk, null, null, kind, group));
                if (_expanded.Contains(kind))
                    foreach (var it in group) order.Add(("f:" + it.Path, sk, it, null, null));
            }

            if (S.ShowBin) order.Add((BinKey, null, null, null, null)); // last, like the macOS Trash

            _fileOrder = order.Where(o => o.item != null).Select(o => o.key).ToList();
            int rows = Math.Max(1, (int)((ActualHeight - 2 * Pad) / CellH));
            _visibleCols = Math.Max(1, (int)((ActualWidth - 2 * Pad) / CellW));
            _maxScroll = Math.Max(0, (order.Count + rows - 1) / rows - _visibleCols);
            _scroll = Math.Min(_scroll, _maxScroll);
            ShowArrows();
            var keep = new HashSet<string>();
            for (int i = 0; i < order.Count; i++)
            {
                var o = order[i];
                keep.Add(o.key);
                int col = i / rows - _scroll;
                double x = S.AlignLeft ? Pad + col * CellW : ActualWidth - Pad - (col + 1) * CellW;
                double y = Pad + (i % rows) * CellH;

                bool isNew = !_tiles.TryGetValue(o.key, out var t) || t.Removing;
                // A file we just renamed keeps its tile and slides to its new place instead of blinking.
                if (isNew && _renamed.HasValue && o.item?.Path == _renamed.Value.to
                    && _tiles.TryGetValue("f:" + _renamed.Value.from, out var old) && !old.Removing)
                {
                    if (t != null) _canvas.Children.Remove(t);
                    _tiles.Remove(old.Key);
                    old.Key = o.key; old.Path = o.item.Path;
                    old.Label.Text = o.item.Name; old.ToolTip = o.item.Name;
                    _tiles[o.key] = t = old;
                    isNew = false;
                }
                if (isNew)
                {
                    // Reopened while it was still flying back: reuse it rather than make a new one.
                    if (t != null && !(t.Removing && _tiles.Remove(o.key) && Rewarm(t))) _canvas.Children.Remove(t);
                    t = o.key == BinKey ? MakeBin() : o.stackKind != null ? MakeStack(o.key, o.stackKind) : TakeWarm(o.key, o.item) ?? MakeFile(o.key, o.item);
                    t.ParentKey = o.parent;
                    _tiles[o.key] = t;
                    if (t.Parent == null) _canvas.Children.Add(t);
                    // children fly out of their stack: start drawn on the stack, MoveTo slides them out
                    var from = o.parent != null && _tiles.TryGetValue(o.parent, out var p) ? p : null;
                    Canvas.SetLeft(t, x);
                    Canvas.SetTop(t, y);
                    if (from != null) { t.Shift.X = from.X - x; t.Shift.Y = from.Y - y; }
                    t.Opacity = 0;
                    t.BeginAnimation(OpacityProperty, Anim(1));
                    t.Scale.BeginAnimation(ScaleTransform.ScaleXProperty, Anim(1, 0.6));
                    t.Scale.BeginAnimation(ScaleTransform.ScaleYProperty, Anim(1, 0.6));
                }
                t.Col = i / rows;
                t.ParentKey = o.parent;
                t.Expanded = o.stackKind != null && _expanded.Contains(o.stackKind);
                if (o.stackKind != null) FillStack(t, o.group);
                Paint(t);
                MoveTo(t, x, y);
            }
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, TintLabels); // after layout: names need their size
            if (_renamed.HasValue && _tiles.TryGetValue("f:" + _renamed.Value.to, out var renamedTile)) Select(renamedTile);
            _renamed = null;

            foreach (var t in _tiles.Values.Where(t => !keep.Contains(t.Key) && !t.Removing).ToList())
            {
                t.Removing = true;
                if (_selected == t) _selected = null;
                _sel.Remove(t);
                // children fly back into their stack
                if (t.ParentKey != null && _tiles.TryGetValue(t.ParentKey, out var p) && !p.Removing)
                {
                    t.Shift.BeginAnimation(TranslateTransform.XProperty, Anim(p.X - Canvas.GetLeft(t)));
                    t.Shift.BeginAnimation(TranslateTransform.YProperty, Anim(p.Y - Canvas.GetTop(t)));
                    t.Scale.BeginAnimation(ScaleTransform.ScaleXProperty, Anim(0.6));
                    t.Scale.BeginAnimation(ScaleTransform.ScaleYProperty, Anim(0.6));
                }
                var fade = Anim(0);
                fade.Completed += (s, e) =>
                {
                    if (!t.Removing) return;
                    if (_tiles.TryGetValue(t.Key, out var cur) && cur == t) _tiles.Remove(t.Key);
                    if (!Rewarm(t)) _canvas.Children.Remove(t);
                };
                t.BeginAnimation(OpacityProperty, fade);
            }
            _warmTimer.Stop(); _warmTimer.Interval = TimeSpan.FromMilliseconds(S.AnimMs + 400); _warmTimer.Start(); // after the moves settle
        }

        // ---- files of closed stacks, made ahead of time ----
        // A new tile's first frame draws its shadows (software rendering): 24 of them took ~400 ms and ate the
        // fly-out. So the tiles of closed stacks are made at idle, one at a time, and kept invisible behind their
        // stack; opening a stack takes them instead of making new ones.

        readonly Dictionary<string, Tile> _warm = new();
        readonly DispatcherTimer _warmTimer = new(DispatcherPriority.ApplicationIdle);

        string WarmSig(DItem item) => $"{_look}|{_shadow}|{item.Name}|{item.Stamp}";

        Tile TakeWarm(string key, DItem item)
        {
            if (!_warm.Remove(key, out var t)) return null;
            if (t.WarmSig == WarmSig(item)) { t.IsHitTestVisible = true; return t; }
            _canvas.Children.Remove(t);
            return null;
        }

        // A file tile that flew back into its closed stack is kept, hidden, for the next opening: rebuilding
        // all of them took ~1.5 s, and reopening sooner held the fly-out up to half a second.
        bool Rewarm(Tile t)
        {
            var item = t.ParentKey != null && !t.IsStack ? _items.Find(i => i.Path == t.Path) : null;
            if (item == null || _warm.ContainsKey(t.Key) || _tiles.ContainsKey(t.Key)) return false;
            t.Removing = t.Hovered = false;
            t.IsHitTestVisible = false;
            t.BeginAnimation(OpacityProperty, null); t.Opacity = 0;
            t.Shift.BeginAnimation(TranslateTransform.XProperty, null); t.Shift.BeginAnimation(TranslateTransform.YProperty, null);
            t.Shift.X = t.Shift.Y = 0;
            t.Scale.BeginAnimation(ScaleTransform.ScaleXProperty, null); t.Scale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
            t.Scale.ScaleX = t.Scale.ScaleY = 1;
            while (t.IconHost.Children.Count > 1) t.IconHost.Children.RemoveAt(1); // the "new" dot is shown once
            Paint(t);
            t.WarmSig = WarmSig(item);
            _warm[t.Key] = t;
            return true;
        }

        void WarmNext(object sender, EventArgs e)
        {
            _warmTimer.Interval = TimeSpan.FromMilliseconds(40); // one tile per tick: the desktop stays responsive
            var want = new Dictionary<string, (DItem item, Tile stack)>();
            foreach (var kind in Kinds.Groups)
            {
                if (_expanded.Contains(kind) || !_tiles.TryGetValue("s:" + kind, out var stack) || stack.Removing) continue;
                foreach (var it in _items.Where(i => Kinds.GroupOf(i) == kind)) want["f:" + it.Path] = (it, stack);
            }
            foreach (var k in _warm.Keys.Where(k => !want.TryGetValue(k, out var w) || _warm[k].WarmSig != WarmSig(w.item)).ToList())
            {
                _canvas.Children.Remove(_warm[k]);
                _warm.Remove(k);
            }
            var next = want.FirstOrDefault(w => !_warm.ContainsKey(w.Key) && !_tiles.ContainsKey(w.Key));
            if (next.Key == null) { _warmTimer.Stop(); return; }
            var t = MakeFile(next.Key, next.Value.item);
            t.WarmSig = WarmSig(next.Value.item);
            t.IsHitTestVisible = false;
            t.Opacity = 0.01; // drawn once (fills its bitmap cache), then hidden below; off screen it is never drawn
            Panel.SetZIndex(t, -1);
            Canvas.SetLeft(t, next.Value.stack.X);
            Canvas.SetTop(t, next.Value.stack.Y);
            _canvas.Children.Add(t);
            _warm[next.Key] = t;
            // Once drawn, fully transparent: it keeps its bitmap but costs nothing in other animations' frames.
            // (At 0.01 it stayed faintly visible: 27 of them stacked behind a stack showed as ghost names and icons.)
            string key = next.Key;
            Dispatcher.InvokeAsync(async () =>
            {
                await System.Threading.Tasks.Task.Delay(200); // let the first frame draw it
                if (_warm.TryGetValue(key, out var w) && w == t) t.Opacity = 0;
            }, DispatcherPriority.ApplicationIdle);
        }

        static readonly IEasingFunction Ease = new QuarticEase { EasingMode = EasingMode.EaseOut };

        static DoubleAnimation Anim(double to, double? from = null) =>
            new DoubleAnimation { To = to, From = from, Duration = TimeSpan.FromMilliseconds(S.AnimMs), EasingFunction = Ease };

        // Put the tile at its new place at once and slide its picture there from where it is now drawn.
        static void MoveTo(Tile t, double x, double y)
        {
            double left = Canvas.GetLeft(t), top = Canvas.GetTop(t);
            double dx = (double.IsNaN(left) ? x : left) + t.Shift.X - x;
            double dy = (double.IsNaN(top) ? y : top) + t.Shift.Y - y;
            t.X = x; t.Y = y;
            if (left != x) Canvas.SetLeft(t, x);
            if (top != y) Canvas.SetTop(t, y);
            Slide(t.Shift, TranslateTransform.XProperty, dx);
            Slide(t.Shift, TranslateTransform.YProperty, dy);
        }

        static void Slide(TranslateTransform tr, DependencyProperty p, double from)
        {
            tr.SetValue(p, 0.0);
            tr.BeginAnimation(p, Math.Abs(from) < 0.5 ? null : Anim(0, from));
        }

        // ---- tiles ----

        Tile NewTile(string key, string labelText)
        {
            var t = new Tile
            {
                Key = key,
                Width = BaseW - 8,
                Padding = new Thickness(4),
                CornerRadius = new CornerRadius(6),
                Background = HitBrush,   // alpha 1: keeps the whole tile clickable
                RenderTransformOrigin = new Point(0.5, 0.5),
                // Drawn once into a bitmap: moving it does not redraw the shadows every frame.
                CacheMode = new BitmapCache(VisualTreeHelper.GetDpi(this).DpiScaleX) { SnapsToDevicePixels = true },
            };
            t.RenderTransform = new TransformGroup { Children = { t.Scale, t.Shift } };
            bool right = S.TextRight;
            t.IconHost = new Grid { Width = IconSize + 8, Height = IconSize + 8, HorizontalAlignment = HorizontalAlignment.Center };
            t.Label = new TextBlock
            {
                Text = labelText,
                Foreground = Brushes.White,
                FontSize = S.FontSize,
                FontFamily = S.TextFont == "" ? SystemFonts.MessageFontFamily : new FontFamily(S.TextFont),
                TextAlignment = right ? TextAlignment.Left : TextAlignment.Center,
                TextWrapping = TextWrapping.Wrap,
                TextTrimming = TextTrimming.CharacterEllipsis,
                MaxHeight = LabelMaxH,
                // Icons sit at the bottom of IconHost (IconSize + 8 high): a top margin of 8 centres the name on
                // the icon, not on the host. MakeStack lowers it more for the smaller stack icons.
                Margin = right ? new Thickness(8, 8, 0, 0) : new Thickness(0, 4, 0, 0),
                Width = right ? BaseW - 8 - 8 - (IconSize + 8) - 8 : double.NaN,
                VerticalAlignment = VerticalAlignment.Center,
            };
            // Snapped to pixels: software rendering has no ClearType, and the default (Ideal) looked thin and grey.
            TextOptions.SetTextFormattingMode(t.Label, TextFormattingMode.Display);
            var panel = new StackPanel { Orientation = right ? Orientation.Horizontal : Orientation.Vertical };
            panel.Children.Add(t.IconHost);
            panel.Children.Add(new Border { Child = t.Label }); // carries the second shadow layer above 100%
            SetShadow(t.Label, false);
            panel.IsHitTestVisible = false; // the tile itself takes the mouse: one DragEnter / DragLeave per visit
            t.Child = panel;
            t.ToolTip = labelText;

            t.MouseEnter += (s, e) => { t.Hovered = true; Paint(t); };
            t.MouseLeave += (s, e) => { t.Hovered = false; Paint(t); };
            t.MouseLeftButtonDown += (s, e) => OnTileClick(t, e);
            t.MouseLeftButtonUp += (s, e) =>
            {
                if (_clickKeepsSel && _selected == t) Select(t);
                _clickKeepsSel = false;
                // A stack opens on release, so a press can also start a drag of the whole stack.
                if (t.IsStack && _dragTile == t) { _dragTile = null; if (!_panelWasOpen) ToggleStack(t.Kind); }
                _panelWasOpen = false;
            };
            t.MouseRightButtonUp += (s, e) => OnTileRightClick(t, e);
            t.MouseMove += (s, e) => OnTileMouseMove(t, e);
            return t;
        }

        Tile MakeFile(string key, DItem item)
        {
            var t = NewTile(key, item.Name);
            t.Path = item.Path;
            if (item.Kind == "Thư mục")
            {
                t.AllowDrop = true;
                t.DragOver += (s, e) => { e.Effects = DropEffectFor(t, e); e.Handled = true; };
                t.Drop += (s, e) => OnDropOnFolder(t, e);
                GrowOnDrag(t);
            }
            var img = new Image
            {
                Width = IconSize, Height = IconSize, VerticalAlignment = VerticalAlignment.Bottom,
                Effect = new DropShadowEffect { BlurRadius = 6, ShadowDepth = 1, Opacity = 0.5 }, // same as the stack icons
            };
            RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.HighQuality); // 96+ px source shrunk: bilinear looked soft
            t.IconHost.Children.Add(img);
            LoadIcon(img, item);
            // A file new since the last scan: a small dot, shown once (consumed here) when its tile first appears
            // - including the first time its stack is opened, which is how a file hidden inside a stack gets marked.
            if (_new.Remove(item.Path))
                t.IconHost.Children.Add(new Border
                {
                    Width = 10, Height = 10,
                    CornerRadius = new CornerRadius(5),
                    Background = new SolidColorBrush(AppSettings.Badge()),
                    BorderBrush = Brushes.White, BorderThickness = new Thickness(1.2),
                    HorizontalAlignment = HorizontalAlignment.Right,
                    VerticalAlignment = VerticalAlignment.Top,
                    Effect = new DropShadowEffect { BlurRadius = 3, ShadowDepth = 0, Opacity = 0.6 },
                });
            return t;
        }

        // ---- Recycle Bin tile ----

        const string BinKey = "bin";
        const int WM_BINCHANGED = 0x8000 + 1; // WM_APP + 1, from Shell.WatchBin
        uint _binWatch;
        bool _binQuery, _binAgain;
        ImageSource _binIcon;

        Tile MakeBin()
        {
            var t = NewTile(BinKey, AppSettings.L("Thùng rác", "Recycle Bin"));
            t.IsStack = t.IsBin = true;
            t.AllowDrop = true;
            t.DragOver += (s, e) => { e.Effects = DroppedFiles(e) != null ? DragDropEffects.Move & e.AllowedEffects : DragDropEffects.None; e.Handled = true; };
            t.Drop += (s, e) =>
            {
                e.Handled = true;
                var files = DroppedFiles(e);
                if (files != null && e.AllowedEffects.HasFlag(DragDropEffects.Move)) RunDrop(Shell.FO_DELETE, files, null, t, e);
                else e.Effects = DragDropEffects.None;
            };
            GrowOnDrag(t);
            var binImg = new Image { Width = IconSize, Height = IconSize, VerticalAlignment = VerticalAlignment.Bottom, Source = _binIcon,
                Effect = new DropShadowEffect { BlurRadius = 6, ShadowDepth = 1, Opacity = 0.5 } };
            RenderOptions.SetBitmapScalingMode(binImg, BitmapScalingMode.HighQuality);
            t.IconHost.Children.Add(binImg);
            return t;
        }

        // Empty or full icon. Off the UI thread: a big bin takes time to count.
        async void RefreshBin()
        {
            _binAgain = true;
            if (_binQuery) return; // one at a time; changes come in bursts
            _binQuery = true;
            while (_binAgain)
            {
                await System.Threading.Tasks.Task.Delay(300);
                _binAgain = false;
                _binIcon = Native.BinIcon(await System.Threading.Tasks.Task.Run(Shell.BinHasItems), IconPx);
                if (_tiles.TryGetValue(BinKey, out var t)) ((Image)t.IconHost.Children[0]).Source = _binIcon;
            }
            _binQuery = false;
        }

        static void OpenBin() => Process.Start(new ProcessStartInfo("explorer.exe", "shell:RecycleBinFolder"));

        void ShowBinMenu(Point p) => Win11Menu.Show(_canvas, p, new List<RowButton>(), new List<MenuItemSpec>
        {
            new() { Glyph = "\uE8E5", Text = AppSettings.L("Mở", "Open"), Shortcut = "Enter", Run = OpenBin },
            new() { Glyph = "\uE74D", Text = AppSettings.L("Dọn sạch Thùng rác", "Empty Recycle Bin"), Run = Shell.EmptyBin },
            null,
            new() { Glyph = "\uE90F", Text = AppSettings.L("Thuộc tính", "Properties"), Run = () => Shell.InvokeVerb(Hwnd, Shell.BinPath, "properties") },
        });

        Tile MakeStack(string key, string kind)
        {
            var t = NewTile(key, Kinds.Label(kind));
            t.IsStack = true;
            t.Kind = kind;
            if (S.TextRight) t.Label.Margin = new Thickness(8, 8 + IconSize * 0.14, 0, 0); // stack icons are 0.86 x IconSize
            if (kind == "Thư mục") SpringOpen(t);
            return t;
        }

        // A stack shows its first three items fanned out, plus a count badge.
        void FillStack(Tile t, List<DItem> group)
        {
            // Rebuild only when what the stack shows changed, so its icons do not blink on every rescan.
            string sig = t.Expanded + "|" + group.Count + "|" + string.Join("|", group.Take(3).Select(i => i.Path + i.Stamp));
            if (sig == t.StackSig) return;
            t.StackSig = sig;
            t.IconHost.Children.Clear();
            if (t.Expanded)
            {
                // Open stack: a clear white block with one plain symbol of the kind, like macOS.
                // Click it again to close the stack.
                t.IconHost.Children.Add(new Border
                {
                    Width = IconSize * 0.93, Height = IconSize * 0.93,
                    CornerRadius = new CornerRadius(IconSize * 0.18),
                    Background = new SolidColorBrush(Color.FromArgb(70, 255, 255, 255)),
                    BorderBrush = new SolidColorBrush(Color.FromArgb(150, 255, 255, 255)),
                    BorderThickness = new Thickness(1),
                    VerticalAlignment = VerticalAlignment.Bottom,
                    Effect = new DropShadowEffect { BlurRadius = 8, ShadowDepth = 1, Opacity = 0.35 },
                    Child = new TextBlock
                    {
                        Text = Kinds.Glyph(t.Kind),
                        FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
                        FontSize = IconSize * 0.42,
                        Foreground = Brushes.White,
                        HorizontalAlignment = HorizontalAlignment.Center,
                        VerticalAlignment = VerticalAlignment.Center,
                    },
                });
                return;
            }
            // Small tilt only: a strong fan is tiring to look at.
            double[] angle = { -4, 3, 0 };
            double[] dx = { -4, 4, 0 };
            var shown = group.Take(3).Reverse().ToList();
            int start = 3 - shown.Count;
            // The three icons, their tilt and the shadow are drawn once into one bitmap at the real pixel size,
            // so the screen shows it 1:1 (live rotation + shadow + scaling in software rendering looked broken up).
            double S = Math.Round(IconSize * 0.86), W = S + 16, H = S + 12; // room for the tilt, and 8 below for the shadow
            var img = new Image { Width = W, Height = H, VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(0, 0, 0, -8), Tag = t.StackSig };
            RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.Fant);
            t.IconHost.Children.Add(img);
            var layers = shown.Select((it, i) => (it, a: angle[start + i], x: dx[start + i])).ToList();
            int missing = 0;
            void Compose()
            {
                if ((string)img.Tag != t.StackSig) return; // the stack changed meanwhile
                double sc = VisualTreeHelper.GetDpi(this).DpiScaleX * 3; // 3x supersampling: tilted edges come out smooth
                var dv = new DrawingVisual { Effect = new DropShadowEffect { BlurRadius = 6, ShadowDepth = 1, Opacity = 0.5 } };
                using (var dc = dv.RenderOpen())
                    foreach (var l in layers)
                    {
                        if (!_icons.TryGetValue(IconKey(l.it, true), out var src) || src == null) continue;
                        dc.PushTransform(new TransformGroup { Children = { new RotateTransform(l.a, W / 2, H - 8), new TranslateTransform(l.x, 0) } });
                        double ar = (double)((System.Windows.Media.Imaging.BitmapSource)src).PixelWidth / ((System.Windows.Media.Imaging.BitmapSource)src).PixelHeight;
                        double w = ar >= 1 ? S : S * ar, h = ar >= 1 ? S / ar : S; // thumbnails are not square: keep the shape
                        dc.DrawImage(src, new Rect((W - w) / 2, H - 8 - h, w, h));
                        dc.Pop();
                    }
                var rtb = new System.Windows.Media.Imaging.RenderTargetBitmap((int)Math.Round(W * sc), (int)Math.Round(H * sc), 96 * sc, 96 * sc, PixelFormats.Pbgra32);
                rtb.Render(dv);
                rtb.Freeze();
                img.Source = rtb; // 3x pixels shrunk by WPF's best filter
            }
            foreach (var l in layers)
                if (!_icons.ContainsKey(IconKey(l.it, true))) { missing++; LoadInBackground(l.it, null, true, () => { if (--missing == 0) Compose(); }); }
            if (missing == 0) Compose();
            var badge = new Border
            {
                Background = new SolidColorBrush(AppSettings.Badge()),
                CornerRadius = new CornerRadius(9),
                MinWidth = 18, Height = 18,
                Padding = new Thickness(5, 0, 5, 0),
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Top,
                Child = new TextBlock
                {
                    Text = group.Count.ToString(), Foreground = Brushes.White, FontSize = 10, FontWeight = FontWeights.SemiBold,
                    HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
                },
            };
            t.IconHost.Children.Add(badge);
        }

        // Pixels really shown on this screen; smaller sizes share one image.
        int IconPx => Math.Min(256, Math.Max(96, 2 * (int)Math.Round(IconSize * VisualTreeHelper.GetDpi(this).DpiScaleX))); // shell scales its 256 px icon down well; asking a size near the hand-drawn ones gave rough edges

        // Stack icons: asked from the shell at 3x their size and composed at 3x (see FillStack).
        int StackPx => Math.Min(256, 3 * (int)Math.Round(Math.Round(IconSize * 0.86) * VisualTreeHelper.GetDpi(this).DpiScaleX)); // 3x: drawn at 3x, then shrunk (smooth edges)

        string IconKey(DItem item, bool stack = false) => item.Path + "|" + item.Stamp + "|" + (stack ? "s" + StackPx : IconPx.ToString());

        ImageSource IconOf(DItem item)
        {
            string key = IconKey(item);
            if (!_icons.TryGetValue(key, out var src)) _icons[key] = src = Native.GetShellImage(item.Path, IconPx);
            return src;
        }

        void LoadIcon(Image img, DItem item, bool stack = false)
        {
            if (_icons.TryGetValue(IconKey(item, stack), out var cached)) { img.Source = cached; return; }
            LoadInBackground(item, img, stack);
        }

        // Icons and thumbnails can take seconds: made on the icon thread, so the desktop stays clickable.
        void LoadInBackground(DItem item, Image img, bool stack = false, Action done = null)
        {
            string key = IconKey(item, stack), path = item.Path;
            int px = stack ? StackPx : IconPx;
            Native.OnIconThread(() =>
            {
                var src = Native.GetShellImage(path, px);
                Dispatcher.BeginInvoke(() =>
                {
                    if (IconKey(item, stack) != key) return; // icon size changed meanwhile: a newer load follows
                    if (!_icons.TryGetValue(key, out var have)) _icons[key] = have = src;
                    if (img != null) img.Source = have;
                    done?.Invoke();
                });
            });
        }

        // Open or close a stack. Icons of the items are loaded first, so the fly-out does not stutter.
        // Returns false when the stack opened as a panel (or the click closed its panel): no tiles were spread.
        bool ToggleStack(string kind, string select = null, bool rename = false, List<string> also = null)
        {
            if (_panelKind == kind) return false; // already open as a panel (e.g. spring-open again)
            _typedKind = _springKind = null;
            if (!_expanded.Contains(kind) && UsePanel(kind)) { OpenPanel(kind, select, rename, also); return false; }
            if (!_expanded.Remove(kind))
            {
                foreach (var it in _items.Where(i => Kinds.GroupOf(i) == kind)) IconOf(it);
                _expanded.Add(kind);
            }
            Layout();
            return true;
        }

        // Settings > Desktop > Open stacks as: 0 spread, 1 panel, 2 auto (panel above PanelOver items). Never the Bin.
        bool UsePanel(string kind)
        {
            if (!_tiles.TryGetValue("s:" + kind, out var t) || t.IsBin) return false;
            int n = _items.Count(i => Kinds.GroupOf(i) == kind);
            return n > 0 && (S.StackOpen == 1 || S.StackOpen == 2 && n > S.PanelOver);
        }

        string _panelKind; // the stack whose panel is open
        int _panelId;      // which opening: a replaced panel's close must not clear the new one
        bool _panelWasOpen; // the press on a stack tile found its panel open

        List<string> PanelPaths(string kind) => Sorted(_items.Where(i => Kinds.GroupOf(i) == kind)).Select(i => i.Path).ToList();

        void OpenPanel(string kind, string select, bool rename, List<string> also = null)
        {
            var t = _tiles["s:" + kind];
            var a = t.PointToScreen(new Point(0, 0)); // physical px, with scrolling and the tile's own shift
            var b = t.PointToScreen(new Point(t.ActualWidth, t.ActualHeight));
            _panelKind = kind;
            int id = ++_panelId;
            Select(t);
            FolderPopup.ShowGroup(UserDesktop, new FolderPopup.Group(kind, Kinds.Label(kind), PanelPaths(kind), new Rect(a, b), !S.AlignLeft,
                () => { if (_panelId != id) return; _panelKind = null; if (_selected == t) Select(null); }), select, rename, also);
        }

        // The desktop changed (rescan, sort, grouping): the open panel follows.
        void UpdatePanel() { if (_panelKind != null) FolderPopup.UpdateGroup(_panelKind, PanelPaths(_panelKind)); }

        /// Select only this tile (null: nothing).
        void Select(Tile t) => SetSelection(t == null ? Array.Empty<Tile>() : new[] { t }, t);

        void SetSelection(IEnumerable<Tile> tiles, Tile anchor)
        {
            var old = _sel.ToList();
            _sel.Clear();
            foreach (var x in tiles) _sel.Add(x);
            var oldAnchor = _selected;
            _selected = _cursor = anchor;
            foreach (var x in old) Paint(x);
            foreach (var x in _sel) Paint(x);
            if (oldAnchor != null) Paint(oldAnchor);
        }

        /// Selected files (stacks are never part of an action), in screen order.
        List<Tile> SelectedFiles() =>
            _fileOrder.Select(k => _tiles.TryGetValue(k, out var t) ? t : null).Where(t => t != null && _sel.Contains(t) && !t.Removing).ToList();

        List<string> SelectedPaths() => SelectedFiles().Select(t => t.Path).ToList();

        static readonly Brush DarkText = new SolidColorBrush(Color.FromRgb(0x14, 0x14, 0x14));

        // Setting TextAuto: a name is black where the wallpaper under it is light, white where it is dark.
        // The shadow stays dark in both cases, only softer under black text.
        void TintLabels()
        {
            if (PresentationSource.FromVisual(_canvas) == null) return; // window closed meanwhile
            if (S.TextAuto)
            {
                var origin = _canvas.PointToScreen(new Point(0, 0));
                Wallpaper.Update((int)origin.X, (int)origin.Y);
            }
            foreach (var t in _tiles.Values)
            {
                bool dark = false;
                if (S.TextAuto)
                {
                    // Where the tile will be (t.X, t.Y), not where an animation has it now.
                    var off = t.Label.TranslatePoint(new Point(0, 0), t);
                    var a = _canvas.PointToScreen(new Point(t.X + off.X, t.Y + off.Y));
                    var b = _canvas.PointToScreen(new Point(t.X + off.X + t.Label.ActualWidth, t.Y + off.Y + t.Label.ActualHeight));
                    dark = Wallpaper.Brightness(new Rect(a, b)) > 0.6;
                }
                var brush = dark ? DarkText : Brushes.White;
                if (t.Label.Foreground == brush) continue;
                t.Label.Foreground = brush;
                SetShadow(t.Label, dark);
            }
        }

        // Name shadow from the settings; dark names get a lighter one. A shadow is at most fully opaque,
        // so above 50% the Border around the name adds a second layer with the rest.
        static void SetShadow(TextBlock label, bool dark)
        {
            double k = S.ShadowLevel / 50.0 * (dark ? 0.35 : 1);
            DropShadowEffect Layer(double o) => o <= 0 ? null
                : new DropShadowEffect { BlurRadius = S.ShadowBlur, ShadowDepth = 1, Opacity = Math.Min(o, 1), Color = Colors.Black };
            label.Effect = Layer(k);
            ((Border)label.Parent).Effect = Layer(k - 1);
        }

        Border _nameCard;
        Tile _nameTile;

        void ShowNameCard(Tile t, bool show)
        {
            if (!show)
            {
                if (_nameTile == t) { _nameTile = null; if (_nameCard != null) _nameCard.Visibility = Visibility.Collapsed; }
                return;
            }
            var lb = t.Label;
            if (lb.ActualWidth <= 0 || lb.ActualHeight <= 0) return;
            // Measured like the label (a long word breaks by character), without the height limit.
            var probe = new TextBlock { Text = lb.Text, FontSize = lb.FontSize, FontFamily = lb.FontFamily, TextWrapping = TextWrapping.Wrap, Width = lb.ActualWidth };
            TextOptions.SetTextFormattingMode(probe, TextFormattingMode.Display);
            probe.Measure(new Size(lb.ActualWidth, double.PositiveInfinity));
            if (probe.DesiredSize.Height <= lb.ActualHeight + 1) { ShowNameCard(t, false); return; } // the whole name already fits
            if (_nameCard == null)
            {
                _nameCard = new Border
                {
                    CornerRadius = new CornerRadius(6), Padding = new Thickness(8, 4, 8, 5), IsHitTestVisible = false,
                    Background = new SolidColorBrush(Color.FromArgb(235, 32, 32, 32)),
                    BorderBrush = new SolidColorBrush(Color.FromArgb(60, 255, 255, 255)), BorderThickness = new Thickness(1),
                    Child = new TextBlock { Foreground = Brushes.White, TextWrapping = TextWrapping.Wrap },
                };
                Panel.SetZIndex(_nameCard, 300);
                _canvas.Children.Add(_nameCard);
            }
            var tb = (TextBlock)_nameCard.Child;
            tb.Text = lb.Text; tb.FontSize = lb.FontSize; tb.FontFamily = lb.FontFamily;
            _nameCard.MaxWidth = BaseW + 60;
            double x = Canvas.GetLeft(t), y = Canvas.GetTop(t);
            Canvas.SetLeft(_nameCard, double.IsNaN(x) ? t.X : x);
            Canvas.SetTop(_nameCard, (double.IsNaN(y) ? t.Y : y) + t.ActualHeight + 2);
            _nameCard.Visibility = Visibility.Visible;
            _nameTile = t;
        }

        void Paint(Tile t)
        {
            bool sel = _sel.Contains(t);
            t.Background = sel ? SelectBrush
                : t.Hovered ? HoverBrush
                : HitBrush;
            // Selecting must not resize the tile: a cut-off name of a lone selected file shows in a card below it.
            bool full = false;
            ShowNameCard(t, sel && _sel.Count == 1 && !t.IsStack && !t.Removing);
            // Cut files have a faded icon, like Explorer, until the clipboard changes.
            t.IconHost.Opacity = _dragging.Contains(t) ? 0.35 : t.Path != null && _cut.Contains(t.Path) ? 0.5 : 1;
            t.Label.MaxHeight = full ? double.PositiveInfinity : LabelMaxH;
            t.Label.TextTrimming = full ? TextTrimming.None : TextTrimming.CharacterEllipsis;
            Panel.SetZIndex(t, full ? 100 : 0);
        }

        // Keyboard focus must sit inside the window, or F2 / Delete / Ctrl+C never arrive.
        void TakeFocus()
        {
            Unown();
            Activate();
            Keyboard.Focus(_canvas);
        }

        void OnTileClick(Tile t, MouseButtonEventArgs e)
        {
            _finishRename?.Invoke(true); // clicking another file ends a rename in progress, like Explorer
            _panelWasOpen = t.IsStack && _panelKind == t.Kind; // TakeFocus closes the panel: this click only closes it
            TakeFocus();
            _dragTile = t.IsStack ? null : t; // a stack is set below
            _dragStart = e.GetPosition(this);
            _clickKeepsSel = false;

            if (t.IsStack)
            {
                Select(t);
                if (t.IsBin) { if (e.ClickCount == 2) OpenBin(); }
                else if (e.ClickCount == 1) _dragTile = t;
                return;
            }
            if (e.ClickCount == 2) { Select(t); Open(SelectedPaths()); return; }

            bool ctrl = Keyboard.Modifiers.HasFlag(ModifierKeys.Control);
            bool shift = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift);
            if (shift && _selected != null && !_selected.IsStack && _fileOrder.Contains(_selected.Key))
            {
                // Shift = range from the anchor; Ctrl+Shift adds the range to the selection
                SelectRange(t, add: ctrl);
            }
            else if (ctrl)
            {
                var next = _sel.Where(x => !x.IsStack).ToList();
                if (!next.Remove(t)) next.Add(t);
                SetSelection(next, t);
                _dragTile = _sel.Contains(t) ? t : null;
            }
            else if (_sel.Contains(t) && _sel.Count > 1)
            {
                _selected = _cursor = t; // keep the group for a drag; a plain click narrows it on release
                _clickKeepsSel = true;
            }
            else Select(t);
        }

        // Files from the anchor to t, in screen order. The anchor stays, t becomes the moving end.
        void SelectRange(Tile t, bool add)
        {
            int a = _fileOrder.IndexOf(_selected.Key), b = _fileOrder.IndexOf(t.Key);
            var range = _fileOrder.Skip(Math.Min(a, b)).Take(Math.Abs(a - b) + 1).Select(k => _tiles[k]);
            SetSelection(add ? _sel.Union(range).ToList() : range.ToList(), _selected);
            _cursor = t;
        }

        void Open(IEnumerable<string> paths)
        {
            foreach (var path in paths)
            {
                try { Process.Start(new ProcessStartInfo(path) { UseShellExecute = true }); }
                catch (Exception ex) { MessageBox.Show(ex.Message, "Desktop Stacks"); }
            }
        }

        // ---- right-click: Explorer's own menu ----

        void OnTileRightClick(Tile t, MouseButtonEventArgs e)
        {
            e.Handled = true; // never let it reach the desktop menu behind
            TakeFocus(); // menus close on outside clicks only while our app is in front
            if (t.IsBin) { Select(t); ShowBinMenu(e.GetPosition(_canvas)); return; }
            if (t.IsStack) { ShowStackMenu(t, e.GetPosition(_canvas)); return; }
            _finishRename?.Invoke(true);
            if (!_sel.Contains(t)) Select(t); // right-click inside a selection keeps it, like Explorer
            else _selected = _cursor = t;
            var p = e.GetPosition(_canvas);
            // Shift+right-click = Explorer's full classic menu, as in Windows 11.
            if (Keyboard.Modifiers.HasFlag(ModifierKeys.Shift)) ShowClassicMenu(t, p, extended: true);
            else ShowMenu(t, p);
        }

        void ShowStackMenu(Tile t, Point p)
        {
            bool open = _expanded.Contains(t.Kind);
            var paths = StackPaths(t);
            var row = new List<RowButton>
            {
                new("\uE8C6", AppSettings.L("Cắt hết", "Cut all"), () => CopyToClipboard(paths, cut: true)),
                new("\uE8C8", AppSettings.L("Chép hết", "Copy all"), () => CopyToClipboard(paths, cut: false)),
                new("\uE74D", AppSettings.L("Xoá hết", "Delete all"), () => DeleteStack(t)),
            };
            var items = new List<MenuItemSpec>
            {
                new() { Glyph = open ? "" : "", Text = open ? AppSettings.L("Đóng stack này", "Close this stack") : AppSettings.L("Mở stack này", "Open this stack"),
                        Run = () => ToggleStack(t.Kind) },
                new() { Glyph = "", Text = AppSettings.L("Đóng tất cả stack", "Close all stacks"), Shortcut = "Esc", Run = CloseAllStacks },
                null,
                new() { Glyph = "", Text = AppSettings.L("Sắp xếp theo", "Sort by"), Sub = SortMenu },
                new() { Glyph = "\uF168", Text = AppSettings.L("Nhóm stack theo", "Group stacks by"), Sub = () => new List<MenuItemSpec>
                {
                    new() { Glyph = S.GroupByDate ? "" : "\uE73E", Text = AppSettings.L("Loại file", "Kind"), Run = () => AppSettings.Update(x => x.GroupByDate = false) },
                    new() { Glyph = S.GroupByDate ? "\uE73E" : "", Text = AppSettings.L("Ngày sửa", "Date modified"), Run = () => AppSettings.Update(x => x.GroupByDate = true) },
                } },
            };
            if (Bag.AddMenu(paths, null) is MenuItemSpec toBag) items.Insert(items.IndexOf(null), toBag); // the whole stack into a bag
            Win11Menu.Show(_canvas, p, row, items);
        }

        /// Every file of a stack, open or closed.
        List<string> StackPaths(Tile t) => Sorted(_items.Where(i => Kinds.GroupOf(i) == t.Kind)).Select(i => i.Path).ToList();

        // To the Recycle Bin. Asks first: the files of a closed stack are not all visible.
        void DeleteStack(Tile t)
        {
            var paths = StackPaths(t);
            string ask = AppSettings.L($"Chuyển {paths.Count} mục trong \"{Kinds.Label(t.Kind)}\" vào Thùng rác?",
                                       $"Move {paths.Count} items in \"{Kinds.Label(t.Kind)}\" to the Recycle Bin?");
            if (MessageBox.Show(ask, "Desktop Stacks", MessageBoxButton.OKCancel, MessageBoxImage.Question, MessageBoxResult.Cancel) == MessageBoxResult.OK)
                Shell.FileOp(Shell.FO_DELETE, paths, null, Shell.FOF_ALLOWUNDO);
        }

        /// Sort choices for the items inside stacks (also in the settings window).
        public static List<MenuItemSpec> SortMenu()
        {
            const string Check = "";
            MenuItemSpec Choice(string text, bool on, Action<AppSettings> set) =>
                new() { Glyph = on ? Check : "", Text = text, Run = () => AppSettings.Update(set) };
            var list = new List<MenuItemSpec>();
            for (int i = 0; i < SortNames.Length; i++)
            {
                int k = i;
                list.Add(Choice(AppSettings.L(SortNames[i].vn, SortNames[i].en), S.SortBy == k, x => x.SortBy = k));
            }
            list.Add(null);
            list.Add(Choice(AppSettings.L("Tăng dần", "Ascending"), !S.SortDesc, x => x.SortDesc = false));
            list.Add(Choice(AppSettings.L("Giảm dần", "Descending"), S.SortDesc, x => x.SortDesc = true));
            return list;
        }

        public static readonly (string vn, string en)[] SortNames =
            { ("Tên", "Name"), ("Ngày sửa", "Date modified"), ("Ngày tạo", "Date created"), ("Dung lượng", "Size"), ("Loại file", "Type") };

        void ShowClassicMenu(Tile t, Point p, bool extended)
        {
            var pt = _canvas.PointToScreen(p); // physical pixels
            var paths = _sel.Contains(t) ? SelectedPaths() : new List<string> { t.Path };
            if (Shell.ShowContextMenu(Hwnd, paths, (int)pt.X, (int)pt.Y, extended) == "rename") StartRename(t);
        }

        // Windows 11 style menu. Commands go through Explorer's own verbs, so they behave the same.
        void ShowMenu(Tile t, Point p)
        {
            string path = t.Path;
            var paths = _sel.Contains(t) ? SelectedPaths() : new List<string> { path };
            bool multi = paths.Count > 1;
            bool isFolder = !multi && Directory.Exists(path);
            void Verb(string v) => Shell.InvokeVerb(Hwnd, paths, v);

            var row = new List<RowButton>
            {
                new("", AppSettings.L("Cắt", "Cut"), () => CopyToClipboard(paths, cut: true)),
                new("", AppSettings.L("Sao chép", "Copy"), () => CopyToClipboard(paths, cut: false)),
                new("", AppSettings.L("Đổi tên", "Rename"), () => StartRename(t)),
            };
            if (!isFolder) row.Add(new("", AppSettings.L("Chia sẻ", "Share"), () => Verb("Windows.ModernShare")));
            row.Add(new("", AppSettings.L("Xoá", "Delete"), () => Shell.FileOp(Shell.FO_DELETE, paths, null, Shell.FOF_ALLOWUNDO)));
            if (multi) row.RemoveAll(r => r.Text == AppSettings.L("Đổi tên", "Rename"));

            var items = new List<MenuItemSpec>
            {
                new() { Glyph = "", Text = AppSettings.L("Mở", "Open"), Shortcut = "Enter", Run = () => Open(paths) },
            };
            if (!isFolder && !multi)
                items.Add(new() { Glyph = "", Text = AppSettings.L("Mở bằng", "Open with"), Sub = () =>
                {
                    var apps = Shell.OpenWithApps(path).Select(a => new MenuItemSpec { Icon = a.Icon, Glyph = "", Text = a.Name, Run = () => a.Open(path) }).ToList();
                    if (apps.Count > 0) apps.Add(null);
                    apps.Add(new MenuItemSpec { Text = AppSettings.L("Chọn ứng dụng khác", "Choose another app"), Run = () => Verb("openas") });
                    return apps;
                } });
            items.Add(new() { Glyph = "", Text = AppSettings.L("Tạo shortcut", "Create shortcut"), Run = () => Verb("link") });
            if (isFolder) items.Add(new() { Glyph = "", Text = AppSettings.L("Tạo stack cho taskbar", "Make taskbar stack"), Run = () => FolderPopup.MakeShortcut(path) });
            if (Bag.AddMenu(paths, null) is MenuItemSpec toBag) items.Add(toBag);
            items.Add(new() { Glyph = "", Text = AppSettings.L("Sao chép đường dẫn", "Copy as path"), Shortcut = "Ctrl+Shift+C", Run = () => Verb("copyaspath") });
            items.Add(new() { Glyph = "", Text = AppSettings.L("Nén thành", "Compress to"), Sub = () => new List<MenuItemSpec>
            {
                new() { Glyph = "", Text = AppSettings.L("File ZIP", "ZIP File"), Run = () => CompressToZip(path, paths) },
            } });
            string fav = isFolder ? "pintohome" : "pintohomefile";
            items.Add(new() { Glyph = "", Text = AppSettings.L("Thêm vào Yêu thích", "Add to Favorites"), Run = () => Verb(fav) });
            items.Add(null);
            items.Add(new() { Glyph = "", Text = AppSettings.L("Thuộc tính", "Properties"), Shortcut = "Alt+Enter", Run = () => Verb("properties") });
            items.Add(null);
            items.Add(new() { Glyph = "", Text = AppSettings.L("Thêm tuỳ chọn", "Show more options"), Shortcut = "Shift+F10", Run = () => ShowClassicMenu(t, p, extended: false) });

            if (multi) items.RemoveAll(i => i != null && i.Text == AppSettings.L("Thêm vào Yêu thích", "Add to Favorites")); // one item only
            Win11Menu.Show(_canvas, p, row, items);
        }

        // Same result as Windows 11 "Compress to > ZIP File": all items in one zip next to the clicked item and
        // named after it, "name (2).zip" if taken.
        void CompressToZip(string clicked, List<string> paths)
        {
            string dir = System.IO.Path.GetDirectoryName(clicked);
            string name = Directory.Exists(clicked) ? System.IO.Path.GetFileName(clicked) : System.IO.Path.GetFileNameWithoutExtension(clicked);
            string zip = System.IO.Path.Combine(dir, name + ".zip");
            for (int n = 2; File.Exists(zip); n++) zip = System.IO.Path.Combine(dir, $"{name} ({n}).zip");
            System.Threading.Tasks.Task.Run(() =>
            {
                try { ZipTo(zip, paths); }
                catch (Exception ex)
                {
                    try { File.Delete(zip); } catch (Exception) { } // a half-written zip looks like a good one
                    Dispatcher.BeginInvoke(() => MessageBox.Show(ex.Message, "Desktop Stacks"));
                }
            });
        }

        public static void ZipTo(string zip, List<string> paths)
        {
            using var archive = System.IO.Compression.ZipFile.Open(zip, System.IO.Compression.ZipArchiveMode.Create);
            foreach (var path in paths)
            {
                if (!Directory.Exists(path))
                {
                    System.IO.Compression.ZipFileExtensions.CreateEntryFromFile(archive, path, System.IO.Path.GetFileName(path));
                    continue;
                }
                string root = System.IO.Path.GetDirectoryName(path);
                string Entry(string p) => System.IO.Path.GetRelativePath(root, p).Replace('\\', '/');
                archive.CreateEntry(Entry(path) + "/");
                foreach (var d in Directory.EnumerateDirectories(path, "*", SearchOption.AllDirectories)) archive.CreateEntry(Entry(d) + "/");
                foreach (var f in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
                    System.IO.Compression.ZipFileExtensions.CreateEntryFromFile(archive, f, Entry(f));
            }
        }

        // ---- rubber band: drag on the empty desktop ----
        // Empty desktop pixels are fully transparent, so the press goes to Explorer's desktop, not to us.
        // A low-level mouse hook sees it anyway; it only watches, so right-click on the empty desktop still
        // gives Explorer's menu. One exception: a left click while our window has the focus is swallowed.
        // Explorer's desktop would be activated and placed above our window for a moment: the icons blinked.

        delegate IntPtr LowLevelProc(int code, IntPtr w, IntPtr l);
        [DllImport("user32.dll")] static extern IntPtr SetWindowsHookEx(int id, LowLevelProc fn, IntPtr mod, uint thread);
        [DllImport("user32.dll")] static extern bool UnhookWindowsHookEx(IntPtr h);
        [DllImport("user32.dll")] static extern IntPtr CallNextHookEx(IntPtr h, int code, IntPtr w, IntPtr l);
        [DllImport("user32.dll")] static extern IntPtr WindowFromPoint(POINT p);
        [DllImport("user32.dll")] static extern IntPtr GetAncestor(IntPtr h, uint flags);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassName(IntPtr h, System.Text.StringBuilder sb, int n);
        [DllImport("user32.dll")] static extern short GetAsyncKeyState(int vk);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern IntPtr GetModuleHandle(string name);
        struct POINT { public int X, Y; }
        struct MSLLHOOKSTRUCT { public POINT pt; public uint mouseData, flags, time; public IntPtr extra; }

        LowLevelProc _hookProc; // kept in a field: the GC must not collect the delegate the hook calls
        IntPtr _hook;
        Dispatcher _hookThread;
        bool _pressed;          // hook thread only: the left button went down on the empty desktop
        bool _swallowed;        // hook thread only: Explorer did not get that press, so it must not get the release
        IntPtr _hookHwnd;       // our window, readable from the hook thread
        volatile bool _movePosted;
        long _movePt;           // newest mouse position, x and y packed
        Point? _bandStart;
        System.Windows.Shapes.Rectangle _band;
        List<Tile> _bandBase;   // selection kept under the band (Ctrl+drag adds)

        // Every mouse event of the whole system waits for the hook: it has its own thread, so a busy UI
        // never makes the mouse lag (and Windows never drops the hook for being slow).
        void StartMouseHook()
        {
            var ready = new System.Threading.ManualResetEventSlim();
            var th = new System.Threading.Thread(() =>
            {
                _hookThread = Dispatcher.CurrentDispatcher;
                _hookProc = MouseHook;
                _hook = SetWindowsHookEx(14 /*WH_MOUSE_LL*/, _hookProc, GetModuleHandle(null), 0);
                ready.Set();
                Dispatcher.Run();
                UnhookWindowsHookEx(_hook);
            }) { IsBackground = true };
            th.Start();
            ready.Wait();
        }

        IntPtr MouseHook(int code, IntPtr w, IntPtr l)
        {
            if (code >= 0)
            {
                var m = Marshal.PtrToStructure<MSLLHOOKSTRUCT>(l);
                int msg = (int)w;
                if (msg == 0x201 /*WM_LBUTTONDOWN*/)
                {
                    _pressed = IsDesktopWindow(WindowFromPoint(m.pt));
                    bool ctrl = (GetAsyncKeyState(0x11 /*VK_CONTROL*/) & 0x8000) != 0;
                    if (_pressed) Dispatcher.BeginInvoke(() => OnDesktopDown(m.pt, ctrl));
                    _swallowed = _pressed && Native.HasFocusNoMenu(_hookHwnd) && Native.InPrimaryWorkArea(m.pt.X, m.pt.Y);
                    if (_swallowed) return (IntPtr)1;
                    if (_pressed) OwnByDesktop();
                }
                else if (msg == 0x204 /*WM_RBUTTONDOWN*/ && IsDesktopWindow(WindowFromPoint(m.pt))) OwnByDesktop();
                else if (msg == 0x20A /*WM_MOUSEWHEEL*/ && _maxScroll > 0 && (GetAsyncKeyState(0x11) & 0x8000) == 0 && IsDesktopWindow(WindowFromPoint(m.pt)))
                {
                    int dir = -Math.Sign((short)(m.mouseData >> 16));
                    Dispatcher.BeginInvoke(() =>
                    {
                        if (PresentationSource.FromVisual(_canvas) == null) return;
                        var p = _canvas.PointFromScreen(new Point(m.pt.X, m.pt.Y));
                        if (p.X >= 0 && p.Y >= 0 && p.X <= ActualWidth && p.Y <= ActualHeight) ScrollBy(dir); // not on another monitor
                    });
                }
                else if (msg == 0x200 /*WM_MOUSEMOVE*/ && _pressed)
                {
                    System.Threading.Interlocked.Exchange(ref _movePt, ((long)m.pt.X << 32) | (uint)m.pt.Y);
                    if (!_movePosted)
                    {
                        _movePosted = true;
                        Dispatcher.BeginInvoke(() =>
                        {
                            _movePosted = false;
                            long pt = System.Threading.Interlocked.Read(ref _movePt);
                            if (_bandStart != null) OnBandMove(new POINT { X = (int)(pt >> 32), Y = (int)pt });
                        });
                    }
                }
                else if (msg == 0x202 /*WM_LBUTTONUP*/ && _pressed)
                {
                    _pressed = false;
                    Dispatcher.BeginInvoke(() => { if (_bandStart != null) EndBand(); });
                    if (_swallowed) { _swallowed = false; return (IntPtr)1; }
                }
            }
            return CallNextHookEx(_hook, code, w, l);
        }

        void OwnByDesktop()
        {
            if (_hookHwnd == IntPtr.Zero) return;
            Native.SetWindowLongPtr(_hookHwnd, Native.GWLP_HWNDPARENT, Native.Progman);
            Dispatcher.BeginInvoke(StartOwnerRelease);
        }

        static bool IsDesktopWindow(IntPtr h)
        {
            var sb = new System.Text.StringBuilder(32);
            GetClassName(GetAncestor(h, 2 /*GA_ROOT*/), sb, sb.Capacity);
            return sb.ToString() is "Progman" or "WorkerW";
        }

        void OnDesktopDown(POINT pt, bool ctrl)
        {
            if (PresentationSource.FromVisual(_canvas) == null) return; // window closed meanwhile
            var p = _canvas.PointFromScreen(new Point(pt.X, pt.Y));
            if (p.X < 0 || p.Y < 0 || p.X > ActualWidth || p.Y > ActualHeight) return;
            _finishRename?.Invoke(true);
            _bandBase = ctrl ? SelectedFiles() : new List<Tile>();
            if (!ctrl) Select(null); // a click on the empty desktop clears the selection
            _bandStart = p;
        }

        void OnBandMove(POINT pt)
        {
            var p = _canvas.PointFromScreen(new Point(pt.X, pt.Y));
            var s = _bandStart.Value;
            if (_band == null)
            {
                if (Math.Abs(p.X - s.X) < 4 && Math.Abs(p.Y - s.Y) < 4) return;
                _band = new System.Windows.Shapes.Rectangle
                {
                    Stroke = new SolidColorBrush(Color.FromArgb(200, 255, 255, 255)),
                    StrokeThickness = 1,
                    Fill = new SolidColorBrush(Color.FromArgb(45, 255, 255, 255)),
                    RadiusX = 3, RadiusY = 3,
                    IsHitTestVisible = false,
                };
                Panel.SetZIndex(_band, 200);
                _canvas.Children.Add(_band);
            }
            var r = new Rect(s, p);
            Canvas.SetLeft(_band, r.X); Canvas.SetTop(_band, r.Y);
            _band.Width = r.Width; _band.Height = r.Height;
            var hit = _fileOrder.Select(k => _tiles[k])
                .Where(t => !t.Removing && new Rect(t.X, t.Y, t.ActualWidth, t.ActualHeight).IntersectsWith(r)).ToList();
            SetSelection(_bandBase.Union(hit).ToList(), hit.FirstOrDefault() ?? _bandBase.FirstOrDefault());
        }

        void EndBand()
        {
            _bandStart = null;
            if (_band != null) _canvas.Children.Remove(_band);
            _band = null;
            // Also after a plain click on the empty desktop: typing, arrows and shortcuts must reach us.
            // Later, so Explorer has finished with the click.
            Dispatcher.BeginInvoke(DispatcherPriority.Background, () => { Unown(); Native.ForceForeground(Hwnd); TakeFocus(); });
        }

        // Activated while owned, we stay Progman's "last active popup": Win+D then activates us instead of the
        // desktop and the second press does not bring the windows back. So drop the owner before any activation.
        void Unown()
        {
            if (Native.GetWindowLongPtr(Hwnd, Native.GWLP_HWNDPARENT) == IntPtr.Zero) return;
            _ownerRelease.Stop();
            Native.SetWindowLongPtr(Hwnd, Native.GWLP_HWNDPARENT, IntPtr.Zero);
            KeepAboveDesktop();
        }

        // ---- drag out to Explorer / other apps; drop onto folder tiles ----

        void OnTileMouseMove(Tile t, MouseEventArgs e)
        {
            if (_dragTile != t || e.LeftButton != MouseButtonState.Pressed) return;
            var d = e.GetPosition(this) - _dragStart;
            if (Math.Abs(d.X) < SystemParameters.MinimumHorizontalDragDistance && Math.Abs(d.Y) < SystemParameters.MinimumVerticalDragDistance) return;
            _dragTile = null;
            var files = t.IsStack ? StackPaths(t) : _sel.Contains(t) ? SelectedPaths() : new List<string> { t.Path };
            var data = new DataObject(DataFormats.FileDrop, files.ToArray());

            // The originals are dimmed and their icons follow the mouse.
            var mine = t.IsStack ? _tiles.Values.Where(x => x == t || x.ParentKey == t.Key).ToHashSet()
                : _sel.Contains(t) ? SelectedFiles().ToHashSet() : new HashSet<Tile> { t };
            SetDragging(mine);
            var icons = files.Take(3).Select(f => _items.Find(i => i.Path == f)).Where(i => i != null).Select(IconOf).ToList();
            var ghost = new DragGhost(icons, files.Count, t.IsStack ? IconSize * 0.86 : IconSize); // as drawn on the tile
            ghost.Show();
            ghost.Follow();

            var effect = DragDropEffects.None;
            bool dropped = false;
            GiveFeedbackEventHandler feedback = (s, a) =>
            {
                effect = a.Effects;
                if (!OverDesktop()) return;
                // The files are already on the desktop: nothing to copy or move there, so no such cursor.
                a.UseDefaultCursors = false;
                Mouse.SetCursor(Cursors.Arrow);
                a.Handled = true;
            };
            QueryContinueDragEventHandler query = (s, a) =>
            {
                ghost.Follow();
                if (a.EscapePressed || a.KeyStates.HasFlag(DragDropKeyStates.LeftMouseButton)) return;
                bool desktop = OverDesktop();
                dropped = !desktop && effect != DragDropEffects.None;
                // Explorer would try to move the files onto themselves ("source and destination are the same").
                if (desktop) { a.Action = DragAction.Cancel; a.Handled = true; }
            };
            t.GiveFeedback += feedback;
            t.QueryContinueDrag += query;
            _ownDrag = true;
            _dropTile = null;
            try { DragDrop.DoDragDrop(t, data, DragDropEffects.Copy | DragDropEffects.Move | DragDropEffects.Link); }
            finally
            {
                _ownDrag = false;
                t.GiveFeedback -= feedback;
                t.QueryContinueDrag -= query;
                EndDrag(t, ghost, mine, dropped);
            }
        }

        HashSet<Tile> _dragging = new(); // tiles being dragged, drawn dimmed
        Tile _dropTile;                  // our folder / Recycle Bin tile that took the drop

        void SetDragging(HashSet<Tile> tiles)
        {
            _dragging = tiles;
            foreach (var x in _tiles.Values) Paint(x);
        }

        static bool OverDesktop()
        {
            var p = Native.CursorPos();
            return IsDesktopWindow(WindowFromPoint(new POINT { X = (int)p.X, Y = (int)p.Y }));
        }

        // Dropped on our tile: the icons vanish into it. Not dropped: they fly back home.
        async void EndDrag(Tile source, DragGhost ghost, HashSet<Tile> mine, bool dropped)
        {
            var goal = _dropTile ?? (dropped ? null : source);
            bool into = _dropTile != null;
            void Done()
            {
                if (into) Bounce(goal);
                else if (!dropped && _dragging == mine) SetDragging(new());
            }
            if (goal == null || PresentationSource.FromVisual(goal) == null) { ghost.Close(); Done(); }
            else
            {
                var host = goal.IconHost;
                ghost.FlyTo(host.PointToScreen(new Point(host.ActualWidth / 2, host.ActualHeight - IconSize * (goal.IsStack && !goal.IsBin ? 0.86 : 1) / 2)), into, into ? 220 : 280, Done);
            }
            // Moved files disappear with the next rescan: keep them dimmed until then, instead of a flash.
            await System.Threading.Tasks.Task.Delay(1200);
            if (_dragging == mine) SetDragging(new());
            if (!_ownDrag) CloseSpring();
        }

        // A folder or the Recycle Bin swells while files hang over it.
        static void GrowOnDrag(Tile t)
        {
            void Grow(double to)
            {
                t.Scale.BeginAnimation(ScaleTransform.ScaleXProperty, Anim(to));
                t.Scale.BeginAnimation(ScaleTransform.ScaleYProperty, Anim(to));
            }
            t.DragEnter += (s, e) => { if (e.Data.GetDataPresent(DataFormats.FileDrop)) Grow(1.12); };
            t.DragLeave += (s, e) => Grow(1);
        }

        // Hold files over the closed Folders stack: it opens, so they can be dropped on a folder inside.
        string _springKind; // stack opened this way: closed again after the drag

        void SpringOpen(Tile t)
        {
            var wait = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(600) };
            wait.Tick += (s, e) =>
            {
                wait.Stop();
                if (t.Expanded || !Shown(t)) return;
                if (ToggleStack(t.Kind)) _springKind = t.Kind; // a panel closes by itself
            };
            t.AllowDrop = true;
            t.DragEnter += (s, e) => { if (!t.Expanded && !_dragging.Contains(t) && e.Data.GetDataPresent(DataFormats.FileDrop)) wait.Start(); };
            t.DragLeave += (s, e) => wait.Stop();
            t.DragOver += (s, e) => { e.Effects = DragDropEffects.None; e.Handled = true; };
            t.Drop += (s, e) => { wait.Stop(); e.Effects = DragDropEffects.None; e.Handled = true; };
        }

        void CloseSpring()
        {
            if (_springKind != null && _expanded.Remove(_springKind)) Layout();
            _springKind = null;
        }

        static string[] DroppedFiles(DragEventArgs e) =>
            e.Data.GetDataPresent(DataFormats.FileDrop) ? (string[])e.Data.GetData(DataFormats.FileDrop) : null;

        static DragDropEffects DropEffectFor(Tile folder, DragEventArgs e)
        {
            var files = DroppedFiles(e);
            if (files == null || files.Any(f => string.Equals(f, folder.Path, StringComparison.OrdinalIgnoreCase))) return DragDropEffects.None;
            // Like Explorer: move on the same drive, copy from another one; Ctrl = copy, Shift = move.
            bool sameDrive = files.All(f => string.Equals(System.IO.Path.GetPathRoot(f), System.IO.Path.GetPathRoot(folder.Path), StringComparison.OrdinalIgnoreCase));
            var want = e.KeyStates.HasFlag(DragDropKeyStates.ControlKey) || Bag.WantsCopy(e.Data, e.KeyStates) ? DragDropEffects.Copy
                : e.KeyStates.HasFlag(DragDropKeyStates.ShiftKey) || sameDrive ? DragDropEffects.Move
                : DragDropEffects.Copy;
            return e.AllowedEffects.HasFlag(want) ? want : DragDropEffects.Copy & e.AllowedEffects;
        }

        void OnDropOnFolder(Tile folder, DragEventArgs e)
        {
            var effect = DropEffectFor(folder, e);
            e.Handled = true;
            if (effect == DragDropEffects.None) { e.Effects = effect; return; }
            RunDrop(effect == DragDropEffects.Copy ? Shell.FO_COPY : Shell.FO_MOVE, DroppedFiles(e), folder.Path, folder, e);
        }

        bool _ownDrag; // the files being dragged come from this window

        void RunDrop(uint func, string[] files, string to, Tile target, DragEventArgs e)
        {
            // "Move" would tell the source to delete its files; we do the whole move ourselves.
            e.Effects = func == Shell.FO_COPY ? DragDropEffects.Copy : DragDropEffects.None;
            var op = Shell.FileOp(func, files, to, Shell.FOF_ALLOWUNDO);
            if (_ownDrag) { _dropTile = target; return; } // the icons still have to fly into it
            Bounce(target);
            CloseSpring();
            // Another app may delete its temporary files (e.g. 7-Zip) once the drop returns: wait, with the UI alive.
            var frame = new DispatcherFrame();
            op.ContinueWith(_ => frame.Continue = false);
            Dispatcher.PushFrame(frame);
        }

        // ---- keyboard: F2, Delete, Enter, Ctrl+C / X / V ----

        void OnKey(object sender, KeyEventArgs e)
        {
            if (_renameBox != null) return;
            bool ctrl = Keyboard.Modifiers.HasFlag(ModifierKeys.Control);
            var file = _selected != null && _sel.Contains(_selected) && !_selected.IsStack && !_selected.Removing ? _selected : null;

            if (e.Key == Key.Escape && _typedBox is { IsOpen: true }) { EndTyped(); e.Handled = true; return; } // also "no match" and the select-style box
            if (_spBox is { IsOpen: true } && HandleSearchKey(e)) { e.Handled = true; return; }
            if (ctrl && e.Key == Key.V) { Paste(); e.Handled = true; return; }
            if (e.Key == Key.Escape)
            {
                // Like Explorer, Esc first cancels a pending cut (WM_CLIPBOARDUPDATE then clears the fade); next Esc closes stacks.
                if (_cut.Count > 0) { try { Clipboard.Clear(); } catch (Exception) { } }
                else CloseAllStacks();
                e.Handled = true; return;
            }
            // Keys of the Explorer desktop, which no longer gets them
            bool ctrlOnly = Keyboard.Modifiers == ModifierKeys.Control;
            if (e.Key == Key.F5) { Rescan(); e.Handled = true; return; }
            if (ctrlOnly && e.Key == Key.Z) { Native.DesktopCommand(Native.DesktopUndo); e.Handled = true; return; }
            if (ctrlOnly && e.Key == Key.Y) { Native.DesktopCommand(Native.DesktopRedo); e.Handled = true; return; }
            if (Keyboard.Modifiers == (ModifierKeys.Control | ModifierKeys.Shift) && e.Key == Key.N) { NewFolder(); e.Handled = true; return; }
            if (e.Key == Key.System && e.SystemKey == Key.F4)
            {
                // Alt+F4 on the desktop = the Shut Down Windows dialog; it must not close our window
                dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("Shell.Application"));
                shell.ShutdownWindows();
                e.Handled = true;
                return;
            }
            if (ctrl && e.Key == Key.A)
            {
                // Ctrl+A: every file shown (loose files and open stacks)
                SetSelection(_fileOrder.Select(k => _tiles[k]).Where(x => !x.Removing).ToList(), _selected);
                e.Handled = true;
                return;
            }
            if (!ctrl && e.Key is (Key.Left or Key.Right or Key.Up or Key.Down))
            {
                MoveCursor(e.Key, Keyboard.Modifiers.HasFlag(ModifierKeys.Shift));
                e.Handled = true;
                return;
            }
            if (e.Key == Key.Tab && _typed.Length > 0 && _hits.Count > 1 && (Keyboard.Modifiers & ~ModifierKeys.Shift) == 0)
            {
                // Tab / Shift+Tab: one match at a time (same name, other type)
                bool back = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift);
                _hitAt = _hitAt < 0 ? (back ? _hits.Count - 1 : 0) : (_hitAt + (back ? -1 : 1) + _hits.Count) % _hits.Count;
                ShowTyped($"{_hitAt + 1}/{_hits.Count}");
                SelectHit(_hits[_hitAt]);
                e.Handled = true;
                return;
            }
            if (e.Key == Key.Back && _typed.Length > 0)
            {
                // Vietnamese keyboards (Unikey) send Backspace + the accented letter
                _typed = _typed[..^1];
                ShowTyped("");
                if (SearchPanelOn) UpdateSearchPanel();
                e.Handled = true;
                return;
            }
            if (_selected is { IsStack: true, Removing: false } stack && _sel.Contains(stack))
            {
                if (e.Key == Key.Enter) { if (stack.IsBin) OpenBin(); else ToggleStack(stack.Kind); }
                else if (stack.IsBin) return;
                else if (ctrlOnly && e.Key is (Key.C or Key.X)) CopyToClipboard(StackPaths(stack), cut: e.Key == Key.X);
                else if (e.Key == Key.Delete && Keyboard.Modifiers == ModifierKeys.None) DeleteStack(stack);
                else return;
                e.Handled = true;
                return;
            }
            if (file == null) return;
            var paths = SelectedPaths();
            bool shift = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift);
            // Shortcuts shown in the menu
            if (e.Key == Key.System && e.SystemKey == Key.Enter) Shell.InvokeVerb(Hwnd, paths, "properties");
            else if (ctrl && shift && e.Key == Key.C) Shell.InvokeVerb(Hwnd, paths, "copyaspath");
            else if ((shift && e.Key == Key.F10) || (e.Key == Key.System && e.SystemKey == Key.F10 && shift)) ShowClassicMenu(file, new Point(file.X + 40, file.Y + 40), extended: false);
            else if (e.Key == Key.Apps) ShowMenu(file, new Point(file.X + 40, file.Y + 40));
            else if (e.Key == Key.F2) StartRename(file);
            else if (e.Key == Key.Enter) Open(paths);
            else if (e.Key == Key.Delete)
            {
                // Delete = Recycle Bin, Shift+Delete = permanently (Windows asks to confirm)
                Shell.FileOp(Shell.FO_DELETE, paths, null, shift ? (ushort)0 : Shell.FOF_ALLOWUNDO);
            }
            else if (ctrl && (e.Key == Key.C || e.Key == Key.X)) CopyToClipboard(paths, cut: e.Key == Key.X);
            else return;
            e.Handled = true;
        }

        // Ctrl+Shift+N: new folder on the desktop, ready to be named.
        void NewFolder()
        {
            string name = AppSettings.L("Thư mục mới", "New folder");
            string path = System.IO.Path.Combine(UserDesktop, name);
            for (int n = 2; Directory.Exists(path) || File.Exists(path); n++) path = System.IO.Path.Combine(UserDesktop, $"{name} ({n})");
            Directory.CreateDirectory(path);
            Rescan();
            string key = "f:" + path;
            if (!_fileOrder.Contains(key) && !ToggleStack("Thư mục", select: path, rename: true)) return; // opened as a panel, renamed there
            Select(_tiles[key]);
            EnsureVisible(_tiles[key]);
            // The name box is placed over the label: wait until the tile has stopped moving.
            var wait = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(S.AnimMs + 60) };
            wait.Tick += (s, e) => { wait.Stop(); if (_tiles.TryGetValue(key, out var t) && Shown(t)) StartRename(t); };
            wait.Start();
        }

        bool Shown(Tile t) => t != null && !t.Removing && _tiles.TryGetValue(t.Key, out var cur) && cur == t;

        // Arrow keys: go to the next tile on screen. Shift extends the selection over files (stacks are skipped).
        void MoveCursor(Key key, bool shift)
        {
            var from = Shown(_cursor) ? _cursor : Shown(_selected) ? _selected : null;
            if (from == null)
            {
                Select(_tiles.Values.Where(t => !t.Removing).OrderBy(t => S.AlignLeft ? t.X : -t.X).ThenBy(t => t.Y).FirstOrDefault());
                return;
            }
            bool range = shift && Shown(_selected) && !_selected.IsStack;
            bool vertical = key is Key.Up or Key.Down;
            int dir = key is Key.Down or Key.Right ? 1 : -1;
            var next = _tiles.Values
                .Where(t => !t.Removing && !(range && t.IsStack))
                .Where(t => vertical ? Math.Abs(t.X - from.X) < 1 && (t.Y - from.Y) * dir > 1 : (t.X - from.X) * dir > 1)
                .OrderBy(t => vertical ? 0 : Math.Abs(t.X - from.X)).ThenBy(t => Math.Abs(t.Y - from.Y))
                .FirstOrDefault();
            if (next == null) return;
            if (range) SelectRange(next, add: false);
            else Select(next);
            EnsureVisible(next);
        }

        // ---- type a name to jump to a file ----

        string _typed = "";
        List<DItem> _hits = new(); // matches of the current search (Tab steps through them)
        int _hitAt;
        string _typedKind; // stack opened by the current search: closed again when the match moves elsewhere

        void OnType(object sender, TextCompositionEventArgs e)
        {
            if (_renameBox != null || e.Text.Length == 0 || char.IsControl(e.Text[0])) return;
            if (_typed == "" && e.Text == " ") return;
            _typed += e.Text;
            e.Handled = true;
            if (SearchPanelOn) { _hits = new(); UpdateSearchPanel(); return; }

            // Names that start with the text come first, then names that contain it; files on screen before
            // files in closed stacks. Accents are ignored.
            var all = Kinds.Groups.SelectMany(k => Sorted(_items.Where(i => Kinds.GroupOf(i) == k))).ToList();
            var cmp = System.Globalization.CultureInfo.CurrentCulture.CompareInfo;
            const System.Globalization.CompareOptions Loose = System.Globalization.CompareOptions.IgnoreCase | System.Globalization.CompareOptions.IgnoreNonSpace;
            List<DItem> Find(Func<DItem, bool> match)
            {
                var found = all.Where(match).ToList();
                if (_typed.Length > 1) return found; // 2+ letters: every match, also those in closed stacks
                var shown = found.Where(i => _fileOrder.Contains("f:" + i.Path)).ToList();
                return shown.Count > 0 ? shown : found;
            }
            string text = _typed;
            var hits = Find(i => cmp.IsPrefix(i.Name, text, Loose));
            if (hits.Count == 0 && text.Length > 1 && text.All(c => c == text[0]))
            {
                text = text[..1]; // same letter again and again: step through the files, like Explorer
                hits = Find(i => cmp.IsPrefix(i.Name, text, Loose));
            }
            if (hits.Count == 0) hits = Find(i => cmp.IndexOf(i.Name, text, Loose) >= 0);
            if (hits.Count == 0) { ShowTyped(AppSettings.L("không thấy", "no match")); return; }

            // Several files match (same name, other type): select them all; Tab then steps through them one by one.
            _hits = hits;
            if (text.Length > 1 && hits.Count > 1)
            {
                // Matches in closed stacks: spread stacks open all together; of the stacks shown as a panel, the first one opens.
                var byGroup = hits.GroupBy(Kinds.GroupOf).ToList();
                bool opened = false;
                foreach (var g in byGroup)
                    if (!_expanded.Contains(g.Key) && !UsePanel(g.Key))
                    {
                        foreach (var it in _items.Where(i => Kinds.GroupOf(i) == g.Key)) IconOf(it);
                        _expanded.Add(g.Key);
                        opened = true;
                    }
                if (opened) Layout();
                var pg = byGroup.FirstOrDefault(g => !_expanded.Contains(g.Key) && UsePanel(g.Key));
                if (pg != null)
                {
                    var pp = pg.Select(i => i.Path).ToList();
                    if (_panelKind == pg.Key) FolderPopup.SelectGroup(pg.Key, pp);
                    else ToggleStack(pg.Key, pp[0], false, pp);
                }
                var shownTiles = hits.Where(i => _fileOrder.Contains("f:" + i.Path)).Select(i => _tiles["f:" + i.Path]).ToList();
                if (shownTiles.Count > 0)
                {
                    SetSelection(shownTiles, shownTiles[0]);
                    EnsureVisible(shownTiles[0]);
                    foreach (var m in shownTiles) Bounce(m);
                }
                _hitAt = -1;
                ShowTyped(AppSettings.L($"{hits.Count} tệp · Tab", $"{hits.Count} files · Tab"));
                return;
            }

            // One letter moves on to the next match; more letters stay on the current file while it still matches.
            int at = hits.FindIndex(i => i.Path == _selected?.Path);
            at = at < 0 ? 0 : text.Length == 1 ? (at + 1) % hits.Count : at;
            _hitAt = at;
            ShowTyped($"{at + 1}/{hits.Count}");
            SelectHit(hits[at]);
        }

        void SelectHit(DItem hit)
        {
            string key = "f:" + hit.Path;
            string group = Kinds.GroupOf(hit);
            if (_panelKind == group) { FolderPopup.SelectGroup(group, new[] { hit.Path }); return; }
            if (_typedKind != null && _typedKind != group) { _expanded.Remove(_typedKind); _typedKind = null; Layout(); }
            if (!_fileOrder.Contains(key)) { if (!ToggleStack(group, select: hit.Path)) return; _typedKind = group; }
            var t = _tiles[key];
            Select(t);
            EnsureVisible(t);
            Bounce(t);
        }

        // The text being typed and which match is selected, shown until typing stops; then the search starts over.
        // A popup, because acrylic needs a window of its own. It never takes the focus.
        System.Windows.Controls.Primitives.Popup _typedBox;
        readonly TextBlock _typedGlyph = new() { Text = "\uE721", FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"), FontSize = 15, Margin = new Thickness(0, 0, 12, 0), VerticalAlignment = VerticalAlignment.Center };
        readonly TextBlock _typedText = new() { FontSize = 16, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
        readonly TextBlock _typedInfo = new() { FontSize = 12, Opacity = 0.65, Margin = new Thickness(14, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        readonly DispatcherTimer _typedEnd = new() { Interval = TimeSpan.FromSeconds(1.5) };

        /// Centred on the canvas, above the bottom edge (or below the top one). The callback gets the target and the popup
        /// in the same units (device pixels), so a scale mismatch between window and popup cannot shift it
        /// (with offsets worked out from ActualWidth the search box sat in the left corner on another PC).
        System.Windows.Controls.Primitives.CustomPopupPlacementCallback CenterPlacement(double topDip, double bottomDip) => // gaps in DIPs: from the top edge, from the bottom edge
            (popup, target, offset) =>
            {
                double sc = VisualTreeHelper.GetDpi(this).DpiScaleY;
                double y = S.SearchTop ? topDip * sc : target.Height - popup.Height - bottomDip * sc;
                return new[] { new System.Windows.Controls.Primitives.CustomPopupPlacement(new Point((target.Width - popup.Width) / 2, y), System.Windows.Controls.Primitives.PopupPrimaryAxis.None) };
            };

        void ShowTyped(string info)
        {
            const double W = 320, H = 44, Gap = 12;
            if (_typedBox == null)
            {
                var row = new DockPanel { Margin = new Thickness(16, 0, 16, 0) };
                DockPanel.SetDock(_typedGlyph, Dock.Left);
                DockPanel.SetDock(_typedInfo, Dock.Right);
                row.Children.Add(_typedGlyph);
                row.Children.Add(_typedInfo);
                row.Children.Add(_typedText);
                _typedBox = new System.Windows.Controls.Primitives.Popup
                {
                    Placement = System.Windows.Controls.Primitives.PlacementMode.Custom, PlacementTarget = _canvas, StaysOpen = true,
                    CustomPopupPlacementCallback = CenterPlacement(Gap, Gap),
                    Child = new Border { Width = W, Height = H, Background = Brushes.Transparent, Child = row },
                };
                System.Windows.Documents.TextElement.SetFontFamily(_typedBox.Child, new FontFamily("Segoe UI Variable Text, Segoe UI"));
                _typedBox.Opened += (s, e) => Win11Menu.Acrylic(_typedBox);
                _typedEnd.Tick += (s, e) => { if (!Win11Menu.IsOpen) EndTyped(); };
                Closed += (s, e) => EndTyped();
            }
            _typedText.Text = _typed;
            _typedInfo.Text = info;
            _typedText.Foreground = _typedInfo.Foreground = Win11Menu.IsLight() ? Brushes.Black : Brushes.White;
            _typedGlyph.Foreground = new SolidColorBrush(AppSettings.Accent());
            // Our window is the work area, so its bottom edge is the top of a bottom taskbar.
            _typedBox.IsOpen = true;
            _typedEnd.Stop();
            _typedEnd.Interval = TimeSpan.FromSeconds(SearchPanelOn ? 8 : 1.5);
            _typedEnd.Start();
        }

        void EndTyped()
        {
            if (_spBox != null) _spBox.IsOpen = false;
            _typedEnd.Stop();
            _typed = "";
            _typedKind = null;
            _typedBox.IsOpen = false;
        }

        static void Bounce(Tile t)
        {
            var bounce = new DoubleAnimation(1.2, 1, TimeSpan.FromMilliseconds(450)) { EasingFunction = new BounceEase { Bounces = 2, Bounciness = 3 } };
            t.Scale.BeginAnimation(ScaleTransform.ScaleXProperty, bounce);
            t.Scale.BeginAnimation(ScaleTransform.ScaleYProperty, bounce);
        }

        internal static void CopyToClipboard(IEnumerable<string> paths, bool cut)
        {
            var data = new DataObject();
            var list = new StringCollection();
            foreach (var p in paths) list.Add(p);
            data.SetFileDropList(list);
            // Same marker Explorer uses: 2 = move (cut), 5 = copy
            data.SetData("Preferred DropEffect", new MemoryStream(BitConverter.GetBytes(cut ? 2 : 5)));
            Clipboard.SetDataObject(data, true);
        }

        [DllImport("user32.dll")] static extern bool AddClipboardFormatListener(IntPtr hwnd);

        // Which files are on the clipboard as "cut": their icons are drawn faded.
        void ReadCut()
        {
            var cut = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                if (Clipboard.ContainsFileDropList() && Clipboard.GetData("Preferred DropEffect") is MemoryStream ms
                    && ms.Length >= 4 && (BitConverter.ToInt32(ms.ToArray(), 0) & 2) != 0)
                    foreach (string p in Clipboard.GetFileDropList()) cut.Add(p);
            }
            catch (Exception) { return; } // clipboard busy: keep the faded state as it was
            _cut = cut;
            foreach (var t in _tiles.Values) Paint(t);
        }

        async void Paste()
        {
            if (!Clipboard.ContainsFileDropList()) return;
            var files = Clipboard.GetFileDropList().Cast<string>().ToArray();
            bool cut = Clipboard.GetData("Preferred DropEffect") is MemoryStream ms && ms.Length >= 4
                       && (BitConverter.ToInt32(ms.ToArray(), 0) & 2) != 0;
            uint seq = Native.GetClipboardSequenceNumber();
            bool ok = await Shell.FileOp(cut ? Shell.FO_MOVE : Shell.FO_COPY, files, UserDesktop, Shell.FOF_ALLOWUNDO | Shell.FOF_RENAMEONCOLLISION);
            // Keep the cut when the move failed or was cancelled, or when something else was copied meanwhile.
            if (cut && ok && seq == Native.GetClipboardSequenceNumber()) Clipboard.Clear();
        }

        // ---- inline rename ----

        void StartRename(Tile t)
        {
            if (_renameBox != null) return;
            string shown = t.Label.Text;
            string hiddenExt = shown == System.IO.Path.GetFileName(t.Path) ? "" : System.IO.Path.GetExtension(t.Path); // .lnk / .url
            var at = t.Label.TranslatePoint(new Point(0, 0), _canvas); // over the name, wherever it sits
            var box = new TextBox
            {
                Text = shown,
                Width = S.TextRight ? t.Label.ActualWidth : t.ActualWidth,
                FontSize = S.FontSize,
                TextAlignment = S.TextRight ? TextAlignment.Left : TextAlignment.Center,
                TextWrapping = TextWrapping.Wrap,
            };
            Canvas.SetLeft(box, S.TextRight ? at.X : t.X);
            Canvas.SetTop(box, at.Y);
            _canvas.Children.Add(box);
            t.Label.Visibility = Visibility.Hidden; // the box replaces the name while editing
            _renameBox = box;

            bool done = false;
            void Finish(bool commit)
            {
                if (done) return;
                done = true;
                _renameBox = null;
                _finishRename = null;
                Keyboard.Focus(_canvas); // keep keys working for the next F2
                _canvas.Children.Remove(box);
                t.Label.Visibility = Visibility.Visible;
                string name = box.Text.Trim();
                if (!commit || name.Length == 0 || name == shown) return;
                // A name with a backslash or ":" is a path: the rename would move the file away.
                if (name.IndexOfAny(System.IO.Path.GetInvalidFileNameChars()) >= 0 || name.Trim('.').Length == 0)
                {
                    Dispatcher.BeginInvoke(() => MessageBox.Show(AppSettings.L("Tên file không hợp lệ. Không dùng các ký tự:", "Invalid file name. These characters are not allowed:") + "\n\\ / : * ? \" < > |", "Desktop Stacks"));
                    return;
                }
                string target = System.IO.Path.Combine(System.IO.Path.GetDirectoryName(t.Path), name + hiddenExt);
                _renamed = (t.Path, target);
                Shell.FileOp(Shell.FO_RENAME, new[] { t.Path }, target, Shell.FOF_ALLOWUNDO);
            }
            _finishRename = Finish;
            box.KeyDown += (s, e) =>
            {
                if (e.Key == Key.Enter) { Finish(true); e.Handled = true; }
                else if (e.Key == Key.Escape) { Finish(false); e.Handled = true; }
            };
            box.LostKeyboardFocus += (s, e) => Finish(true);

            Activate();
            box.Focus();
            // Select the name without its extension, like Explorer.
            int dot = shown.LastIndexOf('.');
            box.Select(0, hiddenExt == "" && dot > 0 && !Directory.Exists(t.Path) ? dot : shown.Length);
        }
    }
}