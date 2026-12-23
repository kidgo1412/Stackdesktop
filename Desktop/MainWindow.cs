using System;
using System.Collections.Generic;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;

namespace DesktopStacks
{
    record DItem(string Path, string Name, string Kind, long Stamp, long Created, long Size);

    class Tile : Border
    {
        public string Key, ParentKey, Path, Kind, StackSig, WarmSig;
        public bool IsBin; // the Recycle Bin tile; IsStack is also set, so it is never part of a file selection
        public bool IsStack, Removing, Expanded, Hovered;
        public bool OneIcon; // a closed stack drawn as one full-size icon: its own icon, or its newest item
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
    }
}
