using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;

namespace DesktopStacks
{
    /// Windows 11 refuses drops on pinned taskbar buttons (⊘). Instead, holding dragged files over a stack's button
    /// springs its popup open, and the files are dropped inside it (Mac Dock style).
    ///
    /// How it stays reliable: while the left button is held and has moved (polled, no hooks), a nearly invisible
    /// drop target is laid over each stack button. Only a real OLE drag of files reaches it (DragEnter with FileDrop),
    /// so nothing opens for clicks, taskbar re-ordering or other drags. It is removed as soon as the button is released.
    static class StackDrag
    {
        [DllImport("user32.dll")] static extern short GetAsyncKeyState(int key);

        const double HoldMs = 550;
        static readonly DispatcherTimer _poll = new() { Interval = TimeSpan.FromMilliseconds(60) };
        static bool _down, _armed;
        static Point _downAt;
        static readonly List<Catcher> _catchers = new();

        public static void Start()
        {
            _poll.Tick += (s, e) => Poll();
            _poll.Start();
        }

        static void Poll()
        {
            if (!AppSettings.Current.StackSpringOpen) return;
            bool lb = GetAsyncKeyState(SystemParameters.SwapButtons ? 0x02 : 0x01) < 0;
            if (!lb)
            {
                if (_down) { _down = _armed = false; Clear(); }
                return;
            }
            var p = Native.CursorPos();
            if (!_down) { _down = true; _downAt = p; return; }
            if (_armed || Math.Abs(p.X - _downAt.X) + Math.Abs(p.Y - _downAt.Y) < 12) return;
            _armed = true;
            // Button rectangles via UI Automation, off the UI thread (it can take ~100 ms).
            var stacks = StackNotify._buttonOf.ToList();
            Task.Run(() => stacks.Select(kv => (folder: kv.Key, rect: StackNotify.FindButton(kv.Value))).Where(x => !x.rect.IsEmpty).ToList())
                .ContinueWith(t =>
                {
                    if (!_armed || t.Result == null) return;
                    foreach (var (folder, rect) in t.Result) { var c = new Catcher(folder, rect); _catchers.Add(c); c.Show(); }
                }, TaskScheduler.FromCurrentSynchronizationContext());
        }

        static void Clear()
        {
            foreach (var c in _catchers) c.Close();
            _catchers.Clear();
        }

        /// Covers one taskbar button while a drag may be going on; opens the stack after the files rest on it.
        class Catcher : Window
        {
            readonly DispatcherTimer _hold = new() { Interval = TimeSpan.FromMilliseconds(HoldMs) };

            public Catcher(string folder, Rect button)
            {
                WindowStyle = WindowStyle.None; AllowsTransparency = true; ShowInTaskbar = false; Topmost = true; ShowActivated = false; ResizeMode = ResizeMode.NoResize;
                var idle = new SolidColorBrush(Color.FromArgb(1, 0, 0, 0)); // alpha 1: alpha 0 pixels are not hit (no drop)
                var c = AppSettings.Badge();
                Background = idle;
                AllowDrop = true;
                SourceInitialized += (s, e) =>
                {
                    var hwnd = new WindowInteropHelper(this).Handle;
                    long ex = (long)Native.GetWindowLongPtr(hwnd, Native.GWL_EXSTYLE);
                    Native.SetWindowLongPtr(hwnd, Native.GWL_EXSTYLE, (IntPtr)(ex | Native.WS_EX_TOOLWINDOW | 0x08000000 /*NOACTIVATE*/));
                    Native.SetWindowPos(hwnd, new IntPtr(-1), (int)button.X, (int)button.Y, (int)button.Width, (int)button.Height, 0x10 /*NOACTIVATE*/);
                };
                _hold.Tick += (s, e) =>
                {
                    _hold.Stop();
                    Clear();
                    FolderPopup.Open(folder);
                };
                DragEnter += (s, e) =>
                {
                    bool files = e.Data.GetDataPresent(DataFormats.FileDrop);
                    e.Effects = DragDropEffects.None; // the drop itself goes into the popup
                    e.Handled = true;
                    if (!files) return;
                    Background = new SolidColorBrush(Color.FromArgb(70, c.R, c.G, c.B));
                    _hold.Start();
                };
                DragOver += (s, e) => { e.Effects = DragDropEffects.None; e.Handled = true; };
                DragLeave += (s, e) => { _hold.Stop(); Background = idle; };
                Closed += (s, e) => _hold.Stop();
            }
        }
    }
}
