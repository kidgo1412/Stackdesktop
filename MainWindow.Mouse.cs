using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;

namespace DesktopStacks
{
    /// Mouse hook for the empty desktop: rubber band and focus.
    partial class MainWindow
    {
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
    }
}
