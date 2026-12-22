using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media.Imaging;

namespace DesktopStacks
{
    /// The pinned shortcut, its icon, and the hand-over from the process it starts.
    partial class FolderPopup
    {
        // ---- the pinned shortcut ----

        /// Writes "<folder name>.lnk" (+ an .ico of the folder's own icon) to %LOCALAPPDATA%\DesktopStacks\Taskbar and
        /// shows it in Explorer: Windows lets only the user pin to the taskbar.
        public static void MakeShortcut(string folder, Action<string> saved = null)
        {
            try
            {
                string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DesktopStacks", "Taskbar");
                Directory.CreateDirectory(dir);
                string name = Bag.Is(folder) ? Bag.NameOf(folder) : Path.GetFileName(folder.TrimEnd('\\'));
                if (string.IsNullOrEmpty(name)) name = folder.Replace(":", "").Trim('\\'); // a drive root
                string id = Hash(folder.ToLowerInvariant());
                string ico = Path.Combine(dir, $"{name} {id}.ico");
                string lnk = Path.Combine(dir, name + ".lnk");
                // Another folder with the same name has that file already: add its parent's name.
                if (File.Exists(lnk) && !File.Exists(ico))
                    lnk = Path.Combine(dir, $"{name} ({Path.GetFileName(Path.GetDirectoryName(folder.TrimEnd(Path.DirectorySeparatorChar)) ?? id)}).lnk");
                WriteIcon(folder, ico);

                var link = (IShellLinkW)new CShellLink();
                // The tiny native launcher next to us hands the folder over without starting .NET (~1 s).
                string launcher = Path.Combine(AppContext.BaseDirectory, "DesktopStacksOpen.exe");
                link.SetPath(File.Exists(launcher) ? launcher : Environment.ProcessPath);
                link.SetArguments($"--folder \"{folder.TrimEnd('\\')}\""); // no \ before the closing quote; "C:" is fixed in Toggle
                link.SetDescription(folder);
                if (File.Exists(ico)) link.SetIconLocation(ico, 0);
                // Own app id per folder: without it Windows treats every such shortcut as the same app (one pin only).
                var store = (IPropertyStore)link;
                var key = new PROPERTYKEY { fmtid = new Guid("9F4C2855-9F79-4B39-A8D0-E1D42DE1D5F3"), pid = 5 };
                var pv = new PROPVARIANT { vt = 31 /*VT_LPWSTR*/, p = Marshal.StringToCoTaskMemUni("DesktopStacks.Folder." + id) };
                try { store.SetValue(ref key, ref pv); store.Commit(); }
                finally { Marshal.FreeCoTaskMem(pv.p); }
                ((IPersistFile)link).Save(lnk, true);
                saved?.Invoke(lnk);
                if (Application.Current != null) StackNotify.Start(); // watch the new stack's folder too

                Process.Start("explorer.exe", $"/select,\"{lnk}\"");
                MessageBox.Show(AppSettings.L(
                    $"Đã tạo shortcut \"{name}\".\n\nKéo nó thả vào taskbar, hoặc chuột phải > Show more options > Pin to taskbar.\nBấm vào nút trên taskbar để sổ folder ra.",
                    $"Shortcut \"{name}\" created.\n\nDrag it onto the taskbar, or right-click > Show more options > Pin to taskbar.\nClick the taskbar button to pop the folder open."),
                    "Desktop Stacks");
            }
            catch (Exception ex) { MessageBox.Show(ex.Message, "Desktop Stacks"); }
        }

        // Stable across runs (string.GetHashCode is not).
        static string Hash(string s)
        {
            uint h = 2166136261;
            foreach (char c in s) { h ^= c; h *= 16777619; }
            return h.ToString("x8");
        }

        // One 256 px PNG inside an .ico, the folder's icon as Explorer draws it (custom folder icons included).

        [DllImport("shell32.dll", CharSet = CharSet.Unicode)] static extern void SHChangeNotify(int e, uint flags, string a, IntPtr b);

        /// New icon for a stack's shortcut and its pinned copy: any image, .ico or .exe (its shell image), or null for the
        /// folder's own icon. A new .ico file name each time, so the taskbar's icon cache sees a change.
        public static void ChangeIcon(string lnk, string folder, string source, BitmapSource image = null)
        {
            try
            {
                string dir = Path.GetDirectoryName(lnk), name = Path.GetFileNameWithoutExtension(lnk), id = Hash(folder.ToLowerInvariant());
                string ico = Path.Combine(dir, $"{name} {id} {DateTime.Now.Ticks}.ico");
                if (image != null) WriteIcon(image, ico); else WriteIcon(source ?? folder, ico);
                if (!File.Exists(ico)) { MessageBox.Show(AppSettings.L("Không đọc được icon từ file này.", "Could not read an icon from this file."), "Desktop Stacks"); return; }
                string pinned = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Microsoft", "Internet Explorer", "Quick Launch", "User Pinned", "TaskBar", Path.GetFileName(lnk));
                foreach (var target in new[] { lnk, pinned })
                {
                    if (!File.Exists(target)) continue;
                    var link = new CShellLink();
                    ((IPersistFile)link).Load(target, 0);
                    ((IShellLinkW)link).SetIconLocation(ico, 0);
                    ((IPersistFile)link).Save(target, true);
                    SHChangeNotify(0x2000 /*SHCNE_UPDATEITEM*/, 0x5 /*SHCNF_PATHW*/, target, IntPtr.Zero);
                }
                foreach (var old in Directory.GetFiles(dir, $"{name} {id}*.ico"))
                    if (!old.Equals(ico, StringComparison.OrdinalIgnoreCase)) try { File.Delete(old); } catch (Exception) { }
                SHChangeNotify(0x08000000 /*SHCNE_ASSOCCHANGED*/, 0, null, IntPtr.Zero);
            }
            catch (Exception ex) { MessageBox.Show(ex.Message, "Desktop Stacks"); }
        }

        static void WriteIcon(string folder, string ico)
        {
            if (Native.GetShellImage(folder, 256) is BitmapSource bmp) WriteIcon(bmp, ico);
        }

        static void WriteIcon(BitmapSource bmp, string ico)
        {
            var enc = new PngBitmapEncoder();
            enc.Frames.Add(BitmapFrame.Create(bmp));
            using var png = new MemoryStream();
            enc.Save(png);
            using var f = new BinaryWriter(File.Create(ico));
            f.Write((short)0); f.Write((short)1); f.Write((short)1);           // header: icon, 1 image
            f.Write((byte)0); f.Write((byte)0); f.Write((byte)0); f.Write((byte)0); // 256 x 256, no palette
            f.Write((short)1); f.Write((short)32); f.Write((int)png.Length); f.Write(22);
            f.Write(png.ToArray());
        }

        [ComImport, Guid("00021401-0000-0000-C000-000000000046")] class CShellLink { }

        [ComImport, Guid("000214F9-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IShellLinkW
        {
            void GetPath(IntPtr file, int cch, IntPtr fd, uint flags);
            void GetIDList(out IntPtr pidl);
            void SetIDList(IntPtr pidl);
            void GetDescription(IntPtr name, int cch);
            void SetDescription([MarshalAs(UnmanagedType.LPWStr)] string name);
            void GetWorkingDirectory(IntPtr dir, int cch);
            void SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string dir);
            void GetArguments(IntPtr args, int cch);
            void SetArguments([MarshalAs(UnmanagedType.LPWStr)] string args);
            void GetHotkey(out short key);
            void SetHotkey(short key);
            void GetShowCmd(out int cmd);
            void SetShowCmd(int cmd);
            void GetIconLocation(IntPtr path, int cch, out int index);
            void SetIconLocation([MarshalAs(UnmanagedType.LPWStr)] string path, int index);
            void SetRelativePath([MarshalAs(UnmanagedType.LPWStr)] string path, uint reserved);
            void Resolve(IntPtr hwnd, uint flags);
            void SetPath([MarshalAs(UnmanagedType.LPWStr)] string file);
        }

        [ComImport, Guid("0000010b-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IPersistFile
        {
            void GetClassID(out Guid id);
            [PreserveSig] int IsDirty();
            void Load([MarshalAs(UnmanagedType.LPWStr)] string file, uint mode);
            void Save([MarshalAs(UnmanagedType.LPWStr)] string file, bool remember);
            void SaveCompleted([MarshalAs(UnmanagedType.LPWStr)] string file);
            void GetCurFile(out IntPtr file);
        }

        [StructLayout(LayoutKind.Sequential)] struct PROPERTYKEY { public Guid fmtid; public int pid; }
        [StructLayout(LayoutKind.Sequential)] struct PROPVARIANT { public ushort vt, r1, r2, r3; public IntPtr p, p2; }

        [ComImport, Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IPropertyStore
        {
            void GetCount(out uint n);
            void GetAt(uint i, out PROPERTYKEY key);
            void GetValue(ref PROPERTYKEY key, out PROPVARIANT pv);
            void SetValue(ref PROPERTYKEY key, ref PROPVARIANT pv);
            void Commit();
        }

        // ---- hand-over from the shortcut's process ----

        [StructLayout(LayoutKind.Sequential)] struct COPYDATASTRUCT { public IntPtr dwData; public int cbData; public IntPtr lpData; }
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr FindWindow(string cls, string name);
        [DllImport("user32.dll")] static extern IntPtr SendMessage(IntPtr hwnd, int msg, IntPtr w, ref COPYDATASTRUCT l);
        [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);
        [DllImport("user32.dll")] static extern bool AllowSetForegroundWindow(uint pid);
        const int WM_COPYDATA = 0x4A;

        static HwndSource _ipc;

        /// In the running app: a hidden window the shortcut's process finds by title.
        public static void Listen()
        {
            _ipc = new HwndSource(new HwndSourceParameters(IpcTitle) { WindowStyle = 0, ExtendedWindowStyle = Native.WS_EX_TOOLWINDOW, Width = 0, Height = 0 });
            _ipc.AddHook((IntPtr hwnd, int msg, IntPtr w, IntPtr l, ref bool handled) =>
            {
                if (msg != WM_COPYDATA) return IntPtr.Zero;
                var cds = Marshal.PtrToStructure<COPYDATASTRUCT>(l);
                if (cds.cbData <= 0 || cds.cbData > 65536 || cds.lpData == IntPtr.Zero) return IntPtr.Zero; // not from our launcher
                string text = Marshal.PtrToStringUni(cds.lpData, cds.cbData / 2);
                if (cds.dwData == (IntPtr)2) // "folder\nfile\nfile...": files dropped on the stack's taskbar button
                {
                    var parts = text.Split('\n', StringSplitOptions.RemoveEmptyEntries);
                    if (parts.Length > 1 && IsOurStack(parts[0])) Application.Current.Dispatcher.BeginInvoke(() => DropOnStack(parts[0], parts[1..]));
                }
                else if (text.Length < 1024 && !text.Contains('\n')) Application.Current.Dispatcher.BeginInvoke(() => Toggle(text));
                handled = true;
                return (IntPtr)1;
            });
        }

        /// In the shortcut's process: pass the folder to the running app and let it take the foreground.
        public static void SendToRunning(string folder)
        {
            IntPtr hwnd = IntPtr.Zero;
            // Right after the app starts (e.g. at log-on) its window may not exist yet.
            for (int i = 0; i < 30 && (hwnd = FindWindow(null, IpcTitle)) == IntPtr.Zero; i++) System.Threading.Thread.Sleep(100);
            if (hwnd == IntPtr.Zero) return;
            GetWindowThreadProcessId(hwnd, out uint pid);
            AllowSetForegroundWindow(pid);
            IntPtr mem = Marshal.StringToHGlobalUni(folder);
            try
            {
                var cds = new COPYDATASTRUCT { dwData = (IntPtr)1, cbData = folder.Length * 2, lpData = mem };
                SendMessage(hwnd, WM_COPYDATA, IntPtr.Zero, ref cds);
            }
            finally { Marshal.FreeHGlobal(mem); }
        }
    }
}
