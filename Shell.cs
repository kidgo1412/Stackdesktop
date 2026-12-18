using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace DesktopStacks
{
    /// Windows shell helpers: the real Explorer right-click menu and file operations (with undo / Recycle Bin).
    static class Shell
    {
        [ComImport, Guid("000214E6-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IShellFolder
        {
            // Only the vtable slots up to GetUIObjectOf are declared; order matters.
            [PreserveSig] int ParseDisplayName(IntPtr hwnd, IntPtr pbc, IntPtr name, IntPtr eaten, out IntPtr pidl, IntPtr attrs);
            [PreserveSig] int EnumObjects(IntPtr hwnd, int flags, out IntPtr e);
            [PreserveSig] int BindToObject(IntPtr pidl, IntPtr pbc, ref Guid riid, out IntPtr ppv);
            [PreserveSig] int BindToStorage(IntPtr pidl, IntPtr pbc, ref Guid riid, out IntPtr ppv);
            [PreserveSig] int CompareIDs(IntPtr l, IntPtr p1, IntPtr p2);
            [PreserveSig] int CreateViewObject(IntPtr hwnd, ref Guid riid, out IntPtr ppv);
            [PreserveSig] int GetAttributesOf(uint c, IntPtr apidl, ref uint attrs);
            [PreserveSig] int GetUIObjectOf(IntPtr hwnd, uint c, [MarshalAs(UnmanagedType.LPArray)] IntPtr[] apidl, ref Guid riid, IntPtr reserved, out IntPtr ppv);
        }

        [ComImport, Guid("000214E4-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IContextMenu
        {
            [PreserveSig] int QueryContextMenu(IntPtr hmenu, uint index, uint first, uint last, uint flags);
            [PreserveSig] int InvokeCommand(ref CMINVOKECOMMANDINFO ici);
            [PreserveSig] int GetCommandString(UIntPtr cmd, uint type, IntPtr reserved, [MarshalAs(UnmanagedType.LPWStr)] StringBuilder name, uint cch);
        }

        [ComImport, Guid("000214F4-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IContextMenu2
        {
            [PreserveSig] int QueryContextMenu(IntPtr hmenu, uint index, uint first, uint last, uint flags);
            [PreserveSig] int InvokeCommand(ref CMINVOKECOMMANDINFO ici);
            [PreserveSig] int GetCommandString(UIntPtr cmd, uint type, IntPtr reserved, [MarshalAs(UnmanagedType.LPWStr)] StringBuilder name, uint cch);
            [PreserveSig] int HandleMenuMsg(uint msg, IntPtr w, IntPtr l);
        }

        [ComImport, Guid("BCFCE0A0-EC17-11D0-8D10-00A0C90F2719"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IContextMenu3
        {
            [PreserveSig] int QueryContextMenu(IntPtr hmenu, uint index, uint first, uint last, uint flags);
            [PreserveSig] int InvokeCommand(ref CMINVOKECOMMANDINFO ici);
            [PreserveSig] int GetCommandString(UIntPtr cmd, uint type, IntPtr reserved, [MarshalAs(UnmanagedType.LPWStr)] StringBuilder name, uint cch);
            [PreserveSig] int HandleMenuMsg(uint msg, IntPtr w, IntPtr l);
            [PreserveSig] int HandleMenuMsg2(uint msg, IntPtr w, IntPtr l, out IntPtr result);
        }

        [StructLayout(LayoutKind.Sequential)]
        struct CMINVOKECOMMANDINFO
        {
            public int cbSize; public uint fMask; public IntPtr hwnd, lpVerb, lpParameters, lpDirectory;
            public int nShow; public uint dwHotKey; public IntPtr hIcon;
        }

        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        static extern int SHParseDisplayName(string name, IntPtr bc, out IntPtr pidl, uint sfgaoIn, out uint sfgaoOut);
        [DllImport("shell32.dll")]
        static extern int SHBindToParent(IntPtr pidl, [MarshalAs(UnmanagedType.LPStruct)] Guid riid, out IntPtr ppv, out IntPtr ppidlLast);
        [DllImport("user32.dll")] static extern IntPtr CreatePopupMenu();
        [DllImport("user32.dll")] static extern bool DestroyMenu(IntPtr h);
        [DllImport("user32.dll")] static extern int TrackPopupMenuEx(IntPtr h, uint flags, int x, int y, IntPtr hwnd, IntPtr tpm);
        [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr hwnd);

        // Undocumented uxtheme exports (by ordinal) that Explorer itself uses so menus follow the dark/light theme.
        [DllImport("uxtheme.dll", EntryPoint = "#135")] static extern int SetPreferredAppMode(int mode);
        [DllImport("uxtheme.dll", EntryPoint = "#133")] static extern bool AllowDarkModeForWindow(IntPtr hwnd, bool allow);
        [DllImport("uxtheme.dll", EntryPoint = "#136")] static extern void FlushMenuThemes();

        public static void FollowSystemThemeForMenus(IntPtr hwnd)
        {
            try
            {
                SetPreferredAppMode(1); // AllowDark: dark when Windows app mode is dark
                AllowDarkModeForWindow(hwnd, true);
                FlushMenuThemes();
            }
            catch (EntryPointNotFoundException) { }
        }

        static object _activeMenu; // set while a menu is open, for owner-drawn submenus (Open with, Send to)

        /// Forward menu messages to the open shell menu. Returns true if handled.
        public static bool HandleMenuMsg(int msg, IntPtr w, IntPtr l, out IntPtr result)
        {
            result = IntPtr.Zero;
            if (_activeMenu == null) return false;
            if (msg != 0x117 /*WM_INITMENUPOPUP*/ && msg != 0x2B /*WM_DRAWITEM*/ && msg != 0x2C /*WM_MEASUREITEM*/ && msg != 0x120 /*WM_MENUCHAR*/) return false;
            if (_activeMenu is IContextMenu3 m3) return m3.HandleMenuMsg2((uint)msg, w, l, out result) == 0;
            if (_activeMenu is IContextMenu2 m2) return m2.HandleMenuMsg((uint)msg, w, l) == 0;
            return false;
        }

        // Builds Explorer's menu for one or more files and hands it to body; releases everything afterwards.
        // One menu needs one parent folder: files in another folder than the first (Public Desktop) are left out.
        static T WithMenu<T>(IntPtr hwnd, IList<string> paths, bool extended, Func<IContextMenu, object, IntPtr, T> body)
        {
            var pidls = new List<IntPtr>();
            IntPtr folderPtr = IntPtr.Zero, menu = IntPtr.Zero;
            object cm = null;
            try
            {
                string dir = System.IO.Path.GetDirectoryName(paths[0]);
                var children = new List<IntPtr>();
                foreach (var path in paths)
                {
                    if (!string.Equals(System.IO.Path.GetDirectoryName(path), dir, StringComparison.OrdinalIgnoreCase)) continue;
                    if (SHParseDisplayName(path, IntPtr.Zero, out IntPtr pidl, 0, out _) != 0) continue;
                    pidls.Add(pidl);
                    IntPtr fp;
                    if (SHBindToParent(pidl, typeof(IShellFolder).GUID, out fp, out IntPtr child) != 0) continue;
                    if (folderPtr == IntPtr.Zero) folderPtr = fp; else Marshal.Release(fp);
                    children.Add(child);
                }
                if (folderPtr == IntPtr.Zero) return default;
                var folder = (IShellFolder)Marshal.GetObjectForIUnknown(folderPtr);
                var iid = typeof(IContextMenu).GUID;
                if (folder.GetUIObjectOf(hwnd, (uint)children.Count, children.ToArray(), ref iid, IntPtr.Zero, out IntPtr cmPtr) != 0) return default;
                cm = Marshal.GetObjectForIUnknown(cmPtr);
                Marshal.Release(cmPtr);
                var ctx = (IContextMenu)cm;

                menu = CreatePopupMenu();
                const uint CMF_NORMAL = 0, CMF_CANRENAME = 0x10, CMF_EXTENDEDVERBS = 0x100;
                ctx.QueryContextMenu(menu, 0, 1, 0x7FFF, CMF_NORMAL | CMF_CANRENAME | (extended ? CMF_EXTENDEDVERBS : 0));
                return body(ctx, cm, menu);
            }
            catch (COMException) { return default; }
            finally
            {
                _activeMenu = null;
                if (menu != IntPtr.Zero) DestroyMenu(menu);
                if (cm != null) Marshal.ReleaseComObject(cm);
                if (folderPtr != IntPtr.Zero) Marshal.Release(folderPtr);
                foreach (var pidl in pidls) Marshal.FreeCoTaskMem(pidl);
            }
        }

        static string VerbOf(IContextMenu ctx, int cmd)
        {
            var sb = new StringBuilder(256);
            ctx.GetCommandString((UIntPtr)(uint)(cmd - 1), 4 /*GCS_VERBW*/, IntPtr.Zero, sb, 256);
            return sb.ToString();
        }

        static void Invoke(IContextMenu ctx, IntPtr hwnd, IntPtr verb)
        {
            var ici = new CMINVOKECOMMANDINFO
            {
                cbSize = Marshal.SizeOf<CMINVOKECOMMANDINFO>(),
                hwnd = hwnd,
                lpVerb = verb,
                nShow = 1, // SW_SHOWNORMAL
            };
            ctx.InvokeCommand(ref ici);
        }

        /// Shows Explorer's classic menu for a file at screen point (x, y). Runs the chosen command,
        /// except "rename", which is returned for the caller to do inline.
        public static string ShowContextMenu(IntPtr hwnd, IList<string> paths, int x, int y, bool extended) =>
            WithMenu(hwnd, paths, extended, (ctx, cm, menu) =>
            {
                _activeMenu = cm;
                SetForegroundWindow(hwnd); // so the menu closes when clicking elsewhere
                int cmd = TrackPopupMenuEx(menu, 0x100 /*TPM_RETURNCMD*/ | 0x2 /*TPM_RIGHTBUTTON*/, x, y, hwnd, IntPtr.Zero);
                _activeMenu = null;
                if (cmd <= 0) return null;
                string verb = VerbOf(ctx, cmd);
                if (verb != "rename") Invoke(ctx, hwnd, (IntPtr)(cmd - 1));
                return verb;
            });

        /// Runs a classic-menu command by its canonical verb, as if it had been picked from the menu.
        public static void InvokeVerb(IntPtr hwnd, string path, string verb) => InvokeVerb(hwnd, new[] { path }, verb);

        public static void InvokeVerb(IntPtr hwnd, IList<string> paths, string verb) =>
            WithMenu(hwnd, paths, false, (ctx, cm, menu) =>
            {
                IntPtr ansi = Marshal.StringToHGlobalAnsi(verb);
                try { Invoke(ctx, hwnd, ansi); }
                finally { Marshal.FreeHGlobal(ansi); }
                return true;
            });

        // ---- file operations: same dialogs, undo and Recycle Bin as Explorer ----

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct SHFILEOPSTRUCT
        {
            public IntPtr hwnd; public uint wFunc; public string pFrom, pTo; public ushort fFlags;
            public bool fAnyOperationsAborted; public IntPtr hNameMappings; public string lpszProgressTitle;
        }
        [DllImport("shell32.dll", CharSet = CharSet.Unicode)] static extern int SHFileOperation(ref SHFILEOPSTRUCT op);

        public const uint FO_MOVE = 1, FO_COPY = 2, FO_DELETE = 3, FO_RENAME = 4;
        public const ushort FOF_RENAMEONCOLLISION = 0x8, FOF_ALLOWUNDO = 0x40;

        /// Runs on its own thread, so a long copy does not block the desktop. The result is true when all was done
        /// (false: failed or cancelled). No owner window: the shell would disable it until the end.
        public static Task<bool> FileOp(uint func, IEnumerable<string> from, string to, ushort flags)
        {
            var list = new List<string>(from);
            return OnOwnThread(() => DoFileOp(func, list, to, flags));
        }

        // A foreground thread: leaving the app lets a running copy finish.
        static Task<bool> OnOwnThread(Func<bool> work)
        {
            var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var th = new Thread(() =>
            {
                try { done.SetResult(work()); }
                catch (Exception) { done.SetResult(false); }
            });
            th.SetApartmentState(ApartmentState.STA);
            th.Start();
            return done.Task;
        }

        static bool DoFileOp(uint func, List<string> from, string to, ushort flags)
        {
            var op = new SHFILEOPSTRUCT
            {
                wFunc = func,
                pFrom = string.Join("\0", from) + "\0\0",
                pTo = to == null ? null : to + "\0\0",
                fFlags = flags,
            };
            return SHFileOperation(ref op) == 0 && !op.fAnyOperationsAborted;
        }

        // ---- Recycle Bin ----

        public const string BinPath = "::{645FF040-5081-101B-9F08-00AA002F954E}";
        [StructLayout(LayoutKind.Sequential)] struct SHQUERYRBINFO { public int cbSize; public long size, items; }
        [StructLayout(LayoutKind.Sequential)] struct SHChangeNotifyEntry { public IntPtr pidl; public bool recursive; }
        [DllImport("shell32.dll", CharSet = CharSet.Unicode)] static extern int SHQueryRecycleBin(string root, ref SHQUERYRBINFO info);
        [DllImport("shell32.dll", CharSet = CharSet.Unicode)] static extern int SHEmptyRecycleBin(IntPtr hwnd, string root, uint flags);
        [DllImport("shell32.dll")] static extern uint SHChangeNotifyRegister(IntPtr hwnd, int sources, int events, uint msg, int count, ref SHChangeNotifyEntry entry);
        [DllImport("shell32.dll")] public static extern bool SHChangeNotifyDeregister(uint id);

        public static bool BinHasItems()
        {
            var info = new SHQUERYRBINFO { cbSize = Marshal.SizeOf<SHQUERYRBINFO>() };
            return SHQueryRecycleBin(null, ref info) == 0 && info.items > 0;
        }

        /// Windows asks to confirm.
        public static void EmptyBin() => OnOwnThread(() => SHEmptyRecycleBin(IntPtr.Zero, null, 0) == 0);

        /// Sends msg to the window when the Recycle Bin changes.
        public static uint WatchBin(IntPtr hwnd, uint msg)
        {
            if (SHParseDisplayName(BinPath, IntPtr.Zero, out IntPtr pidl, 0, out _) != 0) return 0;
            var entry = new SHChangeNotifyEntry { pidl = pidl, recursive = true };
            uint id = SHChangeNotifyRegister(hwnd, 0x1 | 0x2 /*interrupt + shell level*/, 0x7FFFFFFF /*SHCNE_ALLEVENTS*/, msg, 1, ref entry);
            Marshal.FreeCoTaskMem(pidl);
            return id;
        }

        // ---- "Open with" apps, the same list Explorer shows ----

        [ComImport, Guid("F04061AC-1659-4a3f-A954-775AA57FC083"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IAssocHandler
        {
            [PreserveSig] int GetName([MarshalAs(UnmanagedType.LPWStr)] out string name);
            [PreserveSig] int GetUIName([MarshalAs(UnmanagedType.LPWStr)] out string name);
            [PreserveSig] int GetIconLocation([MarshalAs(UnmanagedType.LPWStr)] out string path, out int index);
            [PreserveSig] int IsRecommended();
            [PreserveSig] int MakeDefault([MarshalAs(UnmanagedType.LPWStr)] string description);
            [PreserveSig] int Invoke(IntPtr dataObject);
        }

        [ComImport, Guid("973810ae-9599-4b88-9e4d-6ee98c9552da"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IEnumAssocHandlers
        {
            [PreserveSig] int Next(uint celt, [Out, MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 0)] IAssocHandler[] items, out uint fetched);
        }

        [ComImport, Guid("43826d1e-e718-42ee-bc55-a1e261c37bfe"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IShellItem
        {
            [PreserveSig] int BindToHandler(IntPtr pbc, ref Guid bhid, ref Guid riid, out IntPtr ppv);
        }

        [DllImport("shell32.dll", CharSet = CharSet.Unicode)] static extern int SHAssocEnumHandlers(string ext, int filter, out IEnumAssocHandlers e);
        [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = false)]
        static extern void SHCreateItemFromParsingName(string path, IntPtr pbc, [MarshalAs(UnmanagedType.LPStruct)] Guid riid, out IShellItem item);
        [DllImport("shell32.dll", CharSet = CharSet.Unicode)] static extern uint ExtractIconEx(string file, int index, IntPtr[] large, IntPtr[] small, uint n);
        [DllImport("user32.dll")] static extern bool DestroyIcon(IntPtr h);

        public record OpenWithApp(string Name, System.Windows.Media.ImageSource Icon, Action<string> Open);

        /// Recommended apps for this file type. Open(path) launches the app with the file.
        public static List<OpenWithApp> OpenWithApps(string path)
        {
            var list = new List<OpenWithApp>();
            string ext = System.IO.Path.GetExtension(path);
            if (ext.Length == 0 || SHAssocEnumHandlers(ext, 1 /*ASSOC_FILTER_RECOMMENDED*/, out var e) != 0) return list;
            var one = new IAssocHandler[1];
            while (e.Next(1, one, out uint got) == 0 && got == 1)
            {
                var h = one[0];
                if (h == null) continue; // some handlers come back empty: skipping them avoids a crash on "Open with"
                if (h.GetUIName(out string name) != 0) continue;
                System.Windows.Media.ImageSource icon = null;
                if (h.GetIconLocation(out string iconPath, out int index) == 0 && !string.IsNullOrEmpty(iconPath))
                {
                    var small = new IntPtr[1];
                    if (ExtractIconEx(iconPath, index, null, small, 1) > 0 && small[0] != IntPtr.Zero)
                    {
                        var src = System.Windows.Interop.Imaging.CreateBitmapSourceFromHIcon(small[0], System.Windows.Int32Rect.Empty,
                            System.Windows.Media.Imaging.BitmapSizeOptions.FromEmptyOptions());
                        src.Freeze();
                        icon = src;
                        DestroyIcon(small[0]);
                    }
                }
                list.Add(new OpenWithApp(name, icon, file =>
                {
                    SHCreateItemFromParsingName(file, IntPtr.Zero, typeof(IShellItem).GUID, out var item);
                    var bhid = new Guid("b8c0bd9f-ed24-455c-83e6-d5390c4fe8c4"); // BHID_DataObject
                    var iid = new Guid("0000010e-0000-0000-C000-000000000046");  // IDataObject
                    if (item.BindToHandler(IntPtr.Zero, ref bhid, ref iid, out IntPtr data) != 0) return;
                    try { h.Invoke(data); }
                    finally { Marshal.Release(data); }
                }));
            }
            return list;
        }
    }
}
