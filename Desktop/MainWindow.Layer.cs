using System;
using System.Runtime.InteropServices;
using System.Windows.Interop;
using System.Windows.Threading;

namespace DesktopStacks
{
    /// Keeps the window on the desktop layer: above the wallpaper and Explorer's icons, below every other window.
    partial class MainWindow
    {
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
            if (Native.ExplorerMenuInFront || Native.GetAsyncKeyState(1) < 0 || Native.GetAsyncKeyState(2) < 0) return; // next tick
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
            if (msg == 0x0320 /*WM_DWMCOLORIZATIONCOLORCHANGED*/ && (S.BadgeAccent || S.IconTint == 1)) Dispatcher.BeginInvoke(ApplySettings); // accent badge and icons follow Windows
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
    }
}
