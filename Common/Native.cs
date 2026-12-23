using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace DesktopStacks
{
    static class Native
    {
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern IntPtr FindWindow(string cls, string name);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern IntPtr FindWindowEx(IntPtr parent, IntPtr after, string cls, string name);
        [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr hwnd);
        [DllImport("user32.dll")] static extern IntPtr SendMessage(IntPtr hwnd, int msg, IntPtr w, IntPtr l);
        [DllImport("user32.dll")] public static extern IntPtr SetWindowLongPtr(IntPtr hwnd, int index, IntPtr value);
        [DllImport("user32.dll")] public static extern IntPtr GetWindowLongPtr(IntPtr hwnd, int index);

        public const int GWL_EXSTYLE = -20, GWLP_HWNDPARENT = -8;
        public const int WS_EX_TOOLWINDOW = 0x80;
        public const int WM_WINDOWPOSCHANGING = 0x46, WM_DPICHANGED = 0x2E0;
        public const uint SWP_NOZORDER = 0x4, SWP_NOACTIVATE = 0x10;

        [DllImport("user32.dll")] public static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int cx, int cy, uint flags);
        [DllImport("user32.dll")] static extern IntPtr MonitorFromPoint(POINT pt, uint flags);
        [DllImport("user32.dll")] static extern bool GetMonitorInfo(IntPtr mon, ref MONITORINFO mi);

        [DllImport("user32.dll")] public static extern short GetAsyncKeyState(int vk);
        [DllImport("dwmapi.dll")] public static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);
        [DllImport("dwmapi.dll")] public static extern int DwmExtendFrameIntoClientArea(IntPtr hwnd, ref MARGINS m);
        [StructLayout(LayoutKind.Sequential)] public struct MARGINS { public int l, r, t, b; }

        [StructLayout(LayoutKind.Sequential)] struct POINT { public int x, y; }
        [StructLayout(LayoutKind.Sequential)] public struct RECT { public int Left, Top, Right, Bottom; }
        [StructLayout(LayoutKind.Sequential)] struct MONITORINFO { public int cbSize; public RECT rcMonitor, rcWork; public uint dwFlags; }

        [DllImport("user32.dll")] static extern bool GetCursorPos(out POINT p);
        /// Mouse position in physical pixels.
        public static Point CursorPos() { GetCursorPos(out var p); return new Point(p.x, p.y); }

        /// Monitor and work area (physical pixels) under a point.
        public static (RECT mon, RECT work) MonitorAt(Point p)
        {
            var mi = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
            GetMonitorInfo(MonitorFromPoint(new POINT { x = (int)p.X, y = (int)p.Y }, 2 /*MONITOR_DEFAULTTONEAREST*/), ref mi);
            return (mi.rcMonitor, mi.rcWork);
        }

        public static RECT PrimaryWorkArea()
        {
            var mi = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
            GetMonitorInfo(MonitorFromPoint(new POINT(), 1 /*MONITOR_DEFAULTTOPRIMARY*/), ref mi);
            return mi.rcWork;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct WINDOWPOS { public IntPtr hwnd, hwndInsertAfter; public int x, y, cx, cy; public uint flags; }

        public static IntPtr Progman => FindWindow("Progman", null);

        static IntPtr FindDefView()
        {
            IntPtr dv = FindWindowEx(Progman, IntPtr.Zero, "SHELLDLL_DefView", null);
            if (dv != IntPtr.Zero) return dv;
            IntPtr w = IntPtr.Zero;
            while ((w = FindWindowEx(IntPtr.Zero, w, "WorkerW", null)) != IntPtr.Zero)
            {
                dv = FindWindowEx(w, IntPtr.Zero, "SHELLDLL_DefView", null);
                if (dv != IntPtr.Zero) return dv;
            }
            return IntPtr.Zero;
        }

        [DllImport("user32.dll")] static extern IntPtr GetParent(IntPtr h);
        [DllImport("user32.dll")] static extern IntPtr GetWindow(IntPtr h, uint cmd);

        /// The window just above Explorer's desktop in the z-order (zero: the desktop is on top or missing).
        public static IntPtr AboveDesktop()
        {
            IntPtr dv = FindDefView();
            return dv == IntPtr.Zero ? IntPtr.Zero : GetWindow(GetParent(dv), 3 /*GW_HWNDPREV*/);
        }

        /// False while explorer is restarting.
        public static bool DesktopReady => FindDefView() != IntPtr.Zero;

        /// Same as desktop right-click > View > Show desktop icons. Returns true if it changed anything.
        public static bool SetDesktopIconsVisible(bool visible)
        {
            IntPtr dv = FindDefView();
            if (dv == IntPtr.Zero) return false;
            IntPtr lv = FindWindowEx(dv, IntPtr.Zero, "SysListView32", null);
            if (IsWindowVisible(lv) == visible) return false;
            SendMessage(dv, 0x111 /*WM_COMMAND*/, (IntPtr)0x7402, IntPtr.Zero);
            return true;
        }

        /// Run a command of Explorer's desktop view (ids from shell32's accelerator table).
        public const int DesktopUndo = 0x701B, DesktopRedo = 0x7020;
        public static void DesktopCommand(int id) => PostMessage(FindDefView(), 0x111 /*WM_COMMAND*/, (IntPtr)id, IntPtr.Zero);
        [DllImport("user32.dll")] static extern bool PostMessage(IntPtr hwnd, int msg, IntPtr w, IntPtr l);

        [DllImport("user32.dll")] public static extern uint GetClipboardSequenceNumber();
        [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr hwnd);
        [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr hwnd, IntPtr pid);
        [DllImport("user32.dll")] static extern bool AttachThreadInput(uint from, uint to, bool attach);
        [DllImport("kernel32.dll")] static extern uint GetCurrentThreadId();

        [StructLayout(LayoutKind.Sequential)] struct GUITHREADINFO { public int cbSize, flags; public IntPtr active, focus, capture, menuOwner, moveSize, caret; public RECT rcCaret; }
        [DllImport("user32.dll")] static extern bool GetGUIThreadInfo(uint thread, ref GUITHREADINFO info);

        /// The window is in front and no menu or popup of its thread waits for an outside click (those hold the mouse capture).
        public static bool HasFocusNoMenu(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero || GetForegroundWindow() != hwnd) return false;
            var gi = new GUITHREADINFO { cbSize = Marshal.SizeOf<GUITHREADINFO>() };
            return GetGUIThreadInfo(GetWindowThreadProcessId(hwnd, IntPtr.Zero), ref gi) && gi.capture == IntPtr.Zero && gi.menuOwner == IntPtr.Zero;
        }

        [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern int GetClassName(IntPtr h, System.Text.StringBuilder sb, int n);

        /// The Windows 11 desktop menu is open (it takes the focus; the classic menu does not).
        public static bool ExplorerMenuInFront
        {
            get
            {
                var sb = new System.Text.StringBuilder(64);
                GetClassName(GetForegroundWindow(), sb, sb.Capacity);
                return sb.ToString().StartsWith("XamlExplorerHostIslandWindow");
            }
        }

        [DllImport("user32.dll")] static extern uint GetDpiForSystem();
        /// System DPI scale (1.0 = 100 %), for sizes needed before a window exists.
        public static double SystemScale() => GetDpiForSystem() / 96.0;

        [DllImport("shcore.dll")] static extern int GetDpiForMonitor(IntPtr mon, int type, out uint x, out uint y);
        /// DPI scale of the monitor under a screen point (physical px), for sizes needed before a window is placed.
        public static double ScaleAt(Point p) =>
            GetDpiForMonitor(MonitorFromPoint(new POINT { x = (int)p.X, y = (int)p.Y }, 2 /*NEAREST*/), 0 /*EFFECTIVE*/, out uint x, out _) == 0
                ? x / 96.0 : SystemScale();

        [DllImport("shell32.dll")] static extern int SHQueryUserNotificationState(out int state);
        /// A full-screen app, game or presentation is in front (QUNS_BUSY / D3D full screen / presentation mode).
        public static bool FullScreenAppInFront() => SHQueryUserNotificationState(out int s) == 0 && s is 2 or 3 or 4;

        /// The taskbar has the focus (a click on it, e.g. on a pinned button).
        public static bool TaskbarIsForeground()
        {
            var sb = new System.Text.StringBuilder(64);
            GetClassName(GetForegroundWindow(), sb, sb.Capacity);
            return sb.ToString() is "Shell_TrayWnd" or "Shell_SecondaryTrayWnd";
        }

        public static bool InPrimaryWorkArea(int x, int y)
        {
            var r = PrimaryWorkArea();
            return x >= r.Left && x < r.Right && y >= r.Top && y < r.Bottom;
        }

        /// Windows may refuse a plain activation after a click that went to Explorer: share its input state for the call.
        public static void ForceForeground(IntPtr hwnd)
        {
            IntPtr fg = GetForegroundWindow();
            if (fg == hwnd) return;
            uint me = GetCurrentThreadId(), other = GetWindowThreadProcessId(fg, IntPtr.Zero);
            bool attached = other != 0 && other != me && AttachThreadInput(me, other, true);
            SetForegroundWindow(hwnd);
            if (attached) AttachThreadInput(me, other, false);
        }

        // ---- Thumbnails / icons via IShellItemImageFactory ----

        [ComImport, Guid("bcc18b79-ba16-442f-80c4-8a59c30c463b"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IShellItemImageFactory { [PreserveSig] int GetImage(SIZE size, int flags, out IntPtr phbm); }

        [StructLayout(LayoutKind.Sequential)] struct SIZE { public int cx, cy; }

        [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = false)]
        static extern void SHCreateItemFromParsingName(string path, IntPtr pbc,
            [MarshalAs(UnmanagedType.LPStruct)] Guid riid,
            [MarshalAs(UnmanagedType.Interface)] out IShellItemImageFactory ppv);

        [StructLayout(LayoutKind.Sequential)]
        struct BITMAP { public int bmType, bmWidth, bmHeight, bmWidthBytes; public ushort bmPlanes, bmBitsPixel; public IntPtr bmBits; }
        [StructLayout(LayoutKind.Sequential)]
        struct BITMAPINFOHEADER { public uint biSize; public int biWidth, biHeight; public ushort biPlanes, biBitCount; public uint biCompression, biSizeImage; public int biXPelsPerMeter, biYPelsPerMeter; public uint biClrUsed, biClrImportant; }
        [StructLayout(LayoutKind.Sequential)]
        struct DIBSECTION { public BITMAP dsBm; public BITMAPINFOHEADER dsBmih; public uint b0, b1, b2; public IntPtr dshSection; public uint dsOffset; }

        [DllImport("gdi32.dll")] static extern int GetObject(IntPtr h, int size, out DIBSECTION ds);
        [DllImport("gdi32.dll")] static extern bool DeleteObject(IntPtr h);
        [DllImport("gdi32.dll")] static extern IntPtr CreateCompatibleDC(IntPtr dc);
        [DllImport("gdi32.dll")] static extern bool DeleteDC(IntPtr dc);
        [DllImport("gdi32.dll")] static extern int GetDIBits(IntPtr dc, IntPtr hbm, uint start, uint lines, byte[] bits, ref BITMAPINFOHEADER bmi, uint usage);

        /// One background STA thread (shell COM objects) for icons and thumbnails: they can take seconds
        /// (a slow thumbnail handler, a network drive) and must never hold up the UI thread.
        public static void OnIconThread(Action a) => _iconWork.Add(a);
        static readonly System.Collections.Concurrent.BlockingCollection<Action> _iconWork = IconThread();

        static System.Collections.Concurrent.BlockingCollection<Action> IconThread()
        {
            var q = new System.Collections.Concurrent.BlockingCollection<Action>();
            var t = new System.Threading.Thread(() => { foreach (var a in q.GetConsumingEnumerable()) try { a(); } catch (Exception) { } }) { IsBackground = true };
            t.SetApartmentState(System.Threading.ApartmentState.STA);
            t.Start();
            return q;
        }

        /// cacheOnly: only what Windows' thumbnail / icon cache already has (SIIGBF_INCACHEONLY), else null at once.
        /// style: the icon is redrawn that way, except real thumbnails of images and videos.
        public static ImageSource GetShellImage(string path, int px, bool cacheOnly = false, IconStyle style = default)
        {
            if (style.Plain) return ShellImage(path, px, cacheOnly ? 0x10 : 0);
            if (Kinds.HasPicture(path))
            {
                var thumb = ShellImage(path, px, 0x8 /*SIIGBF_THUMBNAILONLY*/ | (cacheOnly ? 0x10 : 0));
                if (thumb != null && style.Frame != 0)
                {
                    int more = IconStyle.PhotoPx(thumb, px);
                    if (more > px) thumb = ShellImage(path, more, 0x8 | (cacheOnly ? 0x10 : 0)) ?? (cacheOnly ? null : thumb);
                }
                if (thumb != null || cacheOnly) return style.Photo(thumb); // not in the cache is not "has none": the full pass decides
            }
            return style.Apply(ShellImage(path, px, cacheOnly ? 0x10 : 0));
        }

        static ImageSource ShellImage(string path, int px, int extra)
        {
            try
            {
                SHCreateItemFromParsingName(path, IntPtr.Zero, typeof(IShellItemImageFactory).GUID, out var factory);
                // Folders: icon only (SIIGBF_ICONONLY). Their thumbnail (a folder with its contents) sometimes came
                // back half drawn, a blue block without the tab, mostly at larger sizes.
                // Shortcuts too: a shortcut to a folder showed the same block.
                string ext = System.IO.Path.GetExtension(path).ToLowerInvariant();
                int flags = extra | (System.IO.Directory.Exists(path) || ext is ".lnk" or ".url" ? 0x4 : 0);
                try
                {
                    if (factory.GetImage(new SIZE { cx = px, cy = px }, flags, out IntPtr hbm) != 0) return null;
                    try { return FromHBitmap(hbm); }
                    finally { DeleteObject(hbm); }
                }
                finally { Marshal.ReleaseComObject(factory); }
            }
            catch { return null; }
        }

        /// Recycle Bin icon, empty or full, from where Windows keeps it (the user's theme first).
        public static ImageSource BinIcon(bool full, int px)
        {
            string spec = Microsoft.Win32.Registry.GetValue(
                @"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Explorer\CLSID\{645FF040-5081-101B-9F08-00AA002F954E}\DefaultIcon",
                full ? "full" : "empty", null) as string
                ?? @"%SystemRoot%\System32\imageres.dll," + (full ? "-54" : "-55");
            int comma = spec.LastIndexOf(',');
            string file = Environment.ExpandEnvironmentVariables(comma < 0 ? spec : spec[..comma]);
            int index = comma >= 0 && int.TryParse(spec[(comma + 1)..], out int n) ? n : 0;
            if (SHDefExtractIcon(file, index, 0, out IntPtr icon, IntPtr.Zero, (uint)px) != 0 || icon == IntPtr.Zero) return null;
            try
            {
                var src = Imaging.CreateBitmapSourceFromHIcon(icon, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
                src.Freeze();
                return src;
            }
            finally { DestroyIcon(icon); }
        }

        [DllImport("shell32.dll", CharSet = CharSet.Unicode)] static extern int SHDefExtractIcon(string file, int index, uint flags, out IntPtr large, IntPtr small, uint size);
        [DllImport("user32.dll")] public static extern bool DestroyIcon(IntPtr h);

        // CreateBitmapSourceFromHBitmap drops alpha, so copy the 32-bit bits ourselves.
        static ImageSource FromHBitmap(IntPtr hbm)
        {
            GetObject(hbm, Marshal.SizeOf<DIBSECTION>(), out var ds);
            BitmapSource bs;
            if (ds.dsBm.bmBitsPixel != 32 || ds.dsBm.bmBits == IntPtr.Zero)
            {
                bs = Imaging.CreateBitmapSourceFromHBitmap(hbm, IntPtr.Zero, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
            }
            else
            {
                // Let GDI hand the rows back top-down: the header's row order did not match the real one for
                // some photo and video thumbnails (they came out upside down).
                int w = ds.dsBm.bmWidth, h = ds.dsBm.bmHeight, stride = w * 4;
                var buf = new byte[stride * h];
                var bmi = new BITMAPINFOHEADER { biSize = (uint)Marshal.SizeOf<BITMAPINFOHEADER>(), biWidth = w, biHeight = -h, biPlanes = 1, biBitCount = 32 };
                IntPtr dc = CreateCompatibleDC(IntPtr.Zero);
                try { GetDIBits(dc, hbm, 0, (uint)h, buf, ref bmi, 0); }
                finally { DeleteDC(dc); }
                // Some handlers return straight alpha (a colour above its alpha is impossible when premultiplied).
                // Taken as premultiplied, the soft edges get a light fringe once the icon is scaled: premultiply them.
                int bad = 0;
                for (int i = 0; i < buf.Length; i += 4)
                    if (buf[i] > buf[i + 3] || buf[i + 1] > buf[i + 3] || buf[i + 2] > buf[i + 3]) bad++;
                if (bad > 16)
                    for (int i = 0; i < buf.Length; i += 4)
                    {
                        int a = buf[i + 3];
                        buf[i] = (byte)(buf[i] * a / 255); buf[i + 1] = (byte)(buf[i + 1] * a / 255); buf[i + 2] = (byte)(buf[i + 2] * a / 255);
                    }
                bs = BitmapSource.Create(w, h, 96, 96, PixelFormats.Pbgra32, null, buf, stride);
            }
            bs.Freeze();
            return bs;
        }
    }
}
