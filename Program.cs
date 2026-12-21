using System.Linq;
using System;
using System.Collections.Generic;
using System.Threading;
using System.Windows;
using System.Windows.Threading;

namespace DesktopStacks
{
    static class Program
    {
        [STAThread]
        static void Main(string[] args)
        {
            // "--folder <path>": started by a taskbar stack shortcut (FolderPopup).
            string folder = args.Length >= 2 && args[0] == "--folder" ? args[1] : null;
            // "--make-stack <path>": same as the folder menu's "Make taskbar stack", from the command line.
            if (args.Length >= 2 && args[0] == "--make-stack") { AppSettings.Load(); FolderPopup.MakeShortcut(args[1]); return; }
            if (args.Length >= 2 && args[0] == "--make-bag") { AppSettings.Load(); if (Bag.BadName(args[1]) == null) Bag.Create(args[1], Bag.NextColor()); return; }
            // "--restarted <pid>": relaunched after a crash; wait for the dead process to be gone.
            if (args.Length >= 2 && args[0] == "--restarted" && int.TryParse(args[1], out int oldPid))
                try { System.Diagnostics.Process.GetProcessById(oldPid).WaitForExit(10000); } catch { }
            using var mutex = new Mutex(true, "DesktopStacks_SingleInstance", out bool created);
            if (!created)
            {
                if (folder != null) FolderPopup.SendToRunning(folder);
                return;
            }
            new App { StartFolder = folder }.Run();
        }
    }

    class App : Application
    {
        System.Windows.Forms.NotifyIcon _tray;
        MainWindow _win;
        bool _exiting;
        public string StartFolder;

        protected override void OnStartup(StartupEventArgs e)
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            // A bug in one command must not take the whole desktop down: log it and keep running.
            DispatcherUnhandledException += (s, a) =>
            {
                try
                {
                    string dir = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DesktopStacks");
                    System.IO.Directory.CreateDirectory(dir);
                    System.IO.File.AppendAllText(System.IO.Path.Combine(dir, "error.log"), $"{DateTime.Now}\n{a.Exception}\n\n");
                }
                catch { }
                a.Handled = true;
            };
            // A fatal crash would leave the desktop without icons: show them again and start a
            // fresh copy, unless we crashed within a minute of starting (avoid a crash loop).
            AppDomain.CurrentDomain.UnhandledException += (s, a) =>
            {
                try
                {
                    string dir = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DesktopStacks");
                    System.IO.Directory.CreateDirectory(dir);
                    System.IO.File.AppendAllText(System.IO.Path.Combine(dir, "error.log"), $"{DateTime.Now} FATAL\n{a.ExceptionObject}\n\n");
                }
                catch { }
                try { Native.SetDesktopIconsVisible(true); } catch { }
                if (DateTime.Now - System.Diagnostics.Process.GetCurrentProcess().StartTime > TimeSpan.FromMinutes(1))
                    try { System.Diagnostics.Process.Start(Environment.ProcessPath, $"--restarted {Environment.ProcessId}"); } catch { }
            };
            AppSettings.Load();
            Watchdog.Start(Dispatcher);
            System.Threading.Tasks.Task.Run(() => { try { SettingsWindow.MigrateAutostart(); } catch { } });
            AppSettings.Changed +=() => _win?.ApplySettings();
            Native.SetDesktopIconsVisible(false);

            _tray = new System.Windows.Forms.NotifyIcon
            {
                Icon = TrayIcon(),
                Text = "Desktop Stacks",
                Visible = true,
            };
            // Light/dark can change while we run (Settings, or a timed theme switcher): redraw the icon then.
            Microsoft.Win32.SystemEvents.UserPreferenceChanged += (s, a) => Dispatcher.BeginInvoke(() =>
            {
                if (_tray == null || _exiting) return;
                var old = _tray.Icon;
                _tray.Icon = TrayIcon();
                old?.Dispose();
            });
            // Same Windows 11 style menu as the files, instead of the old WinForms one.
            _tray.MouseUp += (s, a) =>
            {
                if (a.Button != System.Windows.Forms.MouseButtons.Right) return;
                Window host = _win;
                if (host == null)
                {
                    if (!_paused) return; // between explorer restart and the new window
                    // Paused: no desktop window, the menu needs a window of ours in front. Tiny one, off screen.
                    _menuHost ??= new Window { WindowStyle = WindowStyle.None, ShowInTaskbar = false, ResizeMode = ResizeMode.NoResize,
                                               Width = 1, Height = 1, Left = -32000, Top = -32000, ShowActivated = true };
                    _menuHost.Show();
                    host = _menuHost;
                }
                host.Activate(); // a popup only closes on outside clicks when its app is in front
                Win11Menu.ShowAtMouse(host, TrayMenu());
            };
            _tray.MouseDoubleClick += (s, a) => { if (a.Button == System.Windows.Forms.MouseButtons.Left) ShowSettings(); };
            ShowMain();
            FolderPopup.Listen();
            StackNotify.Start();
            Bag.EnsureIcon();
            StackDrag.Start();
            _tray.BalloonTipClicked += (s, a) => UpdateCheck.OpenPage();
            UpdateCheck.Start();
            if (StartFolder != null) Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () => FolderPopup.Toggle(StartFolder));
        }

        public void ShowUpdateBalloon(string tag)
        {
            if (_tray == null || _exiting) return;
            _tray.ShowBalloonTip(10000, "Desktop Stacks", AppSettings.L($"Có bản mới {tag}. Bấm để mở trang tải.", $"Version {tag} is available. Click to open the download page."), System.Windows.Forms.ToolTipIcon.Info);
        }

        SettingsWindow _settings;

        void ShowSettings() => ShowSettings(-1);

        /// Settings, on a page (-1: where it was).
        public void ShowSettings(int page)
        {
            if (_settings == null)
            {
                _settings = new SettingsWindow();
                _settings.Closed += (s, a) => _settings = null;
                _settings.Show();
            }
            if (page >= 0) _settings.GoTo(page);
            _settings.Activate();
        }

        // Quick options; the full set is in the settings window.
        List<MenuItemSpec> TrayMenu()
        {
            const string Check = "";
            var s = AppSettings.Current;
            string L(string vn, string en) => AppSettings.L(vn, en);
            MenuItemSpec Choice(string text, bool on, Action<AppSettings> set) =>
                new() { Glyph = on ? Check : "", Text = text, Run = () => AppSettings.Update(set) };
            if (_paused)
                return new List<MenuItemSpec>
                {
                    new() { Glyph = "", Text = L("Chạy lại Desktop Stacks", "Resume Desktop Stacks"), Run = Resume },
                    new() { Glyph = "", Text = L("Cài đặt…", "Settings…"), Run = ShowSettings },
                    null,
                    new() { Glyph = "", Text = L("Thoát", "Exit"), Run = ExitApp },
                };
            var menu = new List<MenuItemSpec>();
            if ((s.TrayGroups & 1) != 0)
            {
                menu.Add(new() { Glyph = "", Text = L("Vị trí icon", "Icon position"), Sub = () => new List<MenuItemSpec>
                {
                    Choice(L("Bên phải", "Right"), !s.AlignLeft, x => x.AlignLeft = false),
                    Choice(L("Bên trái", "Left"), s.AlignLeft, x => x.AlignLeft = true),
                } });
                menu.Add(new() { Glyph = "", Text = L("Cỡ icon", "Icon size"), Sub = () => new List<MenuItemSpec>
                {
                    Choice(L("Rất nhỏ", "Tiny"), s.IconSize == AppSettings.Tiny, x => x.IconSize = AppSettings.Tiny),
                    Choice(L("Nhỏ", "Small"), s.IconSize == AppSettings.Small, x => x.IconSize = AppSettings.Small),
                    Choice(L("Vừa", "Medium"), s.IconSize == AppSettings.Medium, x => x.IconSize = AppSettings.Medium),
                    Choice(L("Lớn", "Large"), s.IconSize == AppSettings.Large, x => x.IconSize = AppSettings.Large),
                } });
                menu.Add(Choice(L("Tên file bên phải icon", "Name right of icon"), s.TextRight, x => x.TextRight = !x.TextRight));
                menu.Add(null);
            }
            if ((s.TrayGroups & 2) != 0)
            {
                menu.Add(new() { Glyph = "", Text = L("Kiểu xem stack", "Stack view"), Sub = () => new List<MenuItemSpec>
                {
                    Choice(L("Lưới", "Grid"), !s.StackList, x => x.StackList = false),
                    Choice(L("Danh sách", "List"), s.StackList, x => x.StackList = true),
                } });
                menu.Add(new() { Glyph = "", Text = L("Cỡ icon trong stack", "Stack icon size"), Sub = () => new[] { 24, 32, 48, 72 }.Select((v, i) =>
                    Choice(new[] { L("Rất nhỏ", "Tiny"), L("Nhỏ", "Small"), L("Vừa", "Medium"), L("Lớn", "Large") }[i], s.StackIconSize == v, x => x.StackIconSize = v)).ToList() });
                menu.Add(new() { Glyph = "", Text = L("Đóng tất cả stack", "Close all stacks"), Run = () => _win?.CloseAllStacks() });
                menu.Add(null);
            }
            if (s.TrayBags)
            {
                foreach (var f in Bag.All())
                {
                    string bag = f;
                    menu.Add(new() { Icon = Bag.Icon(32, Bag.ColorOf(bag)), Text = Bag.NameOf(bag), Shortcut = Bag.Load(bag).Count.ToString(), Run = () => FolderPopup.Toggle(bag) });
                }
                menu.Add(new() { Glyph = "\uE710", Text = L("Tạo bag mới…", "New bag…"), Run = () => { ShowSettings(); _settings?.NewBagFromTray(); } });
                menu.Add(null);
            }
            if ((s.TrayGroups & 4) != 0)
                menu.Add(new() { Glyph = "", Text = L("Tạm dừng (hiện icon Windows)", "Pause (show Windows icons)"), Run = Pause });
            if (UpdateCheck.ShowInMenu)
            {
                string tag = UpdateCheck.Available.Value.Tag;
                menu.Add(new() { Glyph = "\uE896", Text = L($"Có bản mới {tag} – mở trang tải", $"New version {tag} – open download page"), Run = UpdateCheck.OpenPage });
                menu.Add(new() { Glyph = "\uE711", Text = L("Bỏ qua bản này", "Skip this version"), Run = UpdateCheck.Skip });
                menu.Add(null);
            }
            menu.Add(new() { Glyph = "", Text = L("Cài đặt…", "Settings…"), Run = ShowSettings });
            menu.Add(new() { Glyph = "", Text = L("Thoát (hiện lại icon desktop)", "Exit (show desktop icons again)"), Run = ExitApp });
            return menu;
        }

        // Three stacked cards, white on a dark taskbar and black on a light one.
        static System.Drawing.Icon TrayIcon()
        {
            bool lightTaskbar = Microsoft.Win32.Registry.GetValue(
                @"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", "SystemUsesLightTheme", 0) is int v && v != 0;
            var color = lightTaskbar ? System.Drawing.Color.FromArgb(30, 30, 30) : System.Drawing.Color.White;
            // Drawn at the tray's real size (DPI), not shrunk from 32 px, so the lines stay sharp.
            int size = System.Windows.Forms.SystemInformation.SmallIconSize.Width;
            using var bmp = new System.Drawing.Bitmap(size, size);
            using (var g = System.Drawing.Graphics.FromImage(bmp))
            {
                g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                g.ScaleTransform(size / 32f, size / 32f);
                void Card(float x, float y, float w, float h, int alpha, bool fill)
                {
                    using var path = new System.Drawing.Drawing2D.GraphicsPath();
                    float r = 6;
                    path.AddArc(x, y, r, r, 180, 90);
                    path.AddArc(x + w - r, y, r, r, 270, 90);
                    path.AddArc(x + w - r, y + h - r, r, r, 0, 90);
                    path.AddArc(x, y + h - r, r, r, 90, 90);
                    path.CloseFigure();
                    var c = System.Drawing.Color.FromArgb(alpha, color);
                    if (fill) { using var b = new System.Drawing.SolidBrush(c); g.FillPath(b, path); }
                    else { using var p = new System.Drawing.Pen(c, 2.2f); g.DrawPath(p, path); }
                }
                // Dark on a light taskbar reads fainter than white on dark: less see-through there.
                Card(9, 3, 14, 8, lightTaskbar ? 170 : 130, true);   // back card
                Card(6, 7, 20, 9, lightTaskbar ? 220 : 190, true);   // middle card
                Card(3, 12, 26, 17, 255, false); // front card, outlined
            }
            IntPtr h = bmp.GetHicon();
            using var tmp = System.Drawing.Icon.FromHandle(h);
            var icon = (System.Drawing.Icon)tmp.Clone(); // owns its own copy, so the old one can be freed on a redraw
            DestroyIcon(h);
            return icon;
        }

        [System.Runtime.InteropServices.DllImport("user32.dll")] static extern bool DestroyIcon(IntPtr h);

        void ShowMain()
        {
            if (_exiting || _paused || _win != null) return;
            if (!Native.DesktopReady) { ShowMainLater(); return; }
            _win = new MainWindow();
            // The window is owned by explorer's Progman: if explorer restarts, it is destroyed.
            // Recreate it once explorer is back.
            _win.Closed += (s, a) =>
            {
                if (_exiting || _paused) return;
                _win = null;
                ShowMainLater();
            };
            _win.Show();
        }

        // Tries again until explorer's desktop exists.
        void ShowMainLater()
        {
            var t = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
            t.Tick += (s, a) => { t.Stop(); ShowMain(); };
            t.Start();
        }

        bool _paused;
        Window _menuHost;

        // Pause: drop our desktop window (watchers and mouse hook go with it) and give the desktop back to Explorer.
        void Pause()
        {
            _paused = true;
            var w = _win;
            _win = null;
            w?.Close();
            Native.SetDesktopIconsVisible(true);
            _tray.Text = "Desktop Stacks – " + AppSettings.L("Tạm dừng", "Paused");
        }

        void Resume()
        {
            _paused = false;
            _menuHost?.Hide();
            Native.SetDesktopIconsVisible(false);
            _tray.Text = "Desktop Stacks";
            ShowMain();
        }

        void ExitApp()
        {
            _exiting = true;
            // Always restore: icons may have been hidden by an earlier run that was killed.
            Native.SetDesktopIconsVisible(true);
            _tray.Visible = false;
            _tray.Dispose();
            _win?.Close();
            Shutdown();
        }
    }
}
