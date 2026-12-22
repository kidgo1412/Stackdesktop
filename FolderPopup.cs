using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;

namespace DesktopStacks
{
    /// Mac-style Dock folder for the taskbar: a pinned shortcut runs "DesktopStacks.exe --folder <path>", which hands
    /// the path to the running app; it pops the folder's files above the taskbar button (fan for up to 10 items on a
    /// bottom taskbar, grid otherwise). One click opens a file.
    partial class FolderPopup : Window
    {
        const string IpcTitle = "DesktopStacks_Ipc";
        const string Glyphs = "Segoe Fluent Icons, Segoe MDL2 Assets";
        const string TextFont = "Segoe UI Variable Text, Segoe UI";
        const int FanMax = 10;

        enum Edge { Bottom, Top, Left, Right }

        static FolderPopup _open;
        static string _closedPath;
        static bool _closedByTaskbarLast;
        static DateTime _closedAt;
        bool _closedByTaskbar, _isClosed;
        volatile int _gen;                    // bumped on each rebuild; queued icon loads of older cells are dropped                // deactivated by a click on the taskbar (maybe our own button)

        readonly string _folder;
        readonly Point _anchor;               // mouse at the click (or the button's centre) on the taskbar button, physical px
        readonly Native.RECT _work;
        readonly Edge _edge;
        readonly bool _fan;
        readonly bool _bag;                   // "The Bag": items are references kept in bag.txt (Bag.cs)
        // Desktop group: a desktop stack opened as a panel beside its tile (MainWindow.ToggleStack). Items are the
        // stack's desktop files in desktop order; _folder / _current are the user's Desktop, so drops land there.
        readonly bool _group;
        readonly string _groupKey, _groupTitle;
        List<string> _groupPaths;
        readonly Rect _tilePx;                // the stack tile, physical px
        bool _placedLeft;                     // panel: the side it really opened on (can differ from _toLeft)
        readonly bool _toLeft;                // open on the tile's left (else right), if there is room
        readonly Action _onClosed;
        bool _groupDirty;                     // new paths came in during a rename: refresh after it

        public record Group(string Key, string Title, IReadOnlyList<string> Paths, Rect TilePx, bool ToLeft, Action Closed);
        HashSet<string> _popIn = new(StringComparer.OrdinalIgnoreCase); // bag: items just dropped in, they pop in once
        readonly bool _light = TaskbarLight();
        FrameworkElement _root;
        string _current;                      // grid: the folder shown (the pinned one or a subfolder of it)
        double _fanIconX;                     // fan: x (DIPs) of the button's column inside the window
        bool _closing, _dragging, _droppedInside;
        string _filter = "";                  // grid: typed name filter
        bool _searching;                      // the search button was pressed: the title asks for a name
        string _first;                        // first item shown (Enter opens it)
        Point _downPt;
        string _downPath;
        // Multi-select (Ctrl+click toggles, Shift+click range, Ctrl+A all): drag, copy, cut and the menu act on all.
        readonly HashSet<string> _sel = new(StringComparer.OrdinalIgnoreCase);
        readonly List<string> _order = new();                 // items in screen order (for Shift ranges)
        readonly Dictionary<string, Action> _paint = new();   // repaints an item after its selection changed
        string _selAnchor;
        string _focusPath;                                    // keyboard: the item the arrows move from
        int _cols = 1;                                        // grid columns (Up/Down step)
        readonly Dictionary<string, FrameworkElement> _cells = new();
        readonly Dictionary<string, Image> _imgs = new();     // for the drag ghost
        readonly HashSet<string> _new;                        // files new since the badge was last shown; marked once, in the root folder only
        readonly Dictionary<string, Action> _rename = new();  // grid: inline rename of an item
        bool _renaming;
        TextBlock _title;                                     // grid header
        string _titleBase;
        Brush SelBrush => new SolidColorBrush(Color.FromArgb((byte)(_light ? 0x40 : 0x66), 0x00, 0x78, 0xD4));

        // ---- open / close ----

        public static void Toggle(string folder)
        {
            try { ToggleCore(folder); }
            catch (Exception ex) { MessageBox.Show(ex.Message, "Desktop Stacks"); } // a bad path must not take the desktop down
        }

        /// Open (never close) a stack: for files held over its taskbar button.
        public static void Open(string folder)
        {
            if (_open != null && !_open._closing && Same(_open._folder, folder.Trim('"'))) return;
            Toggle(folder);
        }

        static void ToggleCore(string folder)
        {
            folder = folder.Trim().Trim('"');
            if (folder.Length == 2 && folder[1] == ':') folder += Path.DirectorySeparatorChar; // drive root
            if (_open != null)
            {
                bool same = Same(_open._folder, folder);
                _open.Close();
                if (same) return;
            }
            // A click on the button while open: the taskbar click closed us (Deactivated) just before this message.
            // Used once: the next click (even a quick one) opens again.
            bool justClosed = _closedPath != null && Same(_closedPath, folder) && _closedByTaskbarLast && (DateTime.Now - _closedAt).TotalMilliseconds < 1000;
            _closedPath = null;
            if (justClosed) return;
            var newFiles = StackNotify.Opened(folder);
            if (!Directory.Exists(folder))
            {
                MessageBox.Show(AppSettings.L($"Không tìm thấy thư mục:\n{folder}", $"Folder not found:\n{folder}"), "Desktop Stacks");
                return;
            }
            _open = new FolderPopup(folder, newFiles);
            _open.Show();
        }

        /// A desktop stack opened as a panel beside its tile. `select`: the item to select (type-to-jump), `rename`: and rename it (New folder).
        public static void ShowGroup(string desktop, Group group, string select = null, bool rename = false, IReadOnlyList<string> also = null)
        {
            _open?.Close();
            var p = new FolderPopup(desktop, null, group);
            _open = p;
            p.Show();
            if (select != null) p.Dispatcher.BeginInvoke(DispatcherPriority.ContextIdle, () => p.SelectOnOpen(select, rename, 0, also));
        }

        /// Select these items of the open panel of this stack (search matches).
        public static void SelectGroup(string key, IReadOnlyList<string> paths)
        {
            var p = _open;
            if (p == null || !p._group || p._groupKey != key || p._closing) return;
            p.SelectOnOpen(paths[0], false, 0, paths);
        }

        /// The desktop rescanned: the open panel of this stack shows the new list (closes when the stack is gone).
        public static void UpdateGroup(string key, IReadOnlyList<string> paths)
        {
            var p = _open;
            if (p == null || !p._group || p._groupKey != key || p._closing || p._groupPaths.SequenceEqual(paths, StringComparer.Ordinal) /* a case-only rename is a change */) return;
            p._groupPaths = paths.ToList();
            if (p._groupPaths.Count == 0) p.Close();
            else if (p._renaming) p._groupDirty = true;
            else p.Refresh();
        }

        List<FileSystemInfo> GroupItems() =>
            _groupPaths.Select(p => Directory.Exists(p) ? new DirectoryInfo(p) : File.Exists(p) ? (FileSystemInfo)new FileInfo(p) : null).Where(i => i != null).ToList();

        // Cells of big lists are added in chunks at Background priority: wait until the item has its cell.
        void SelectOnOpen(string path, bool rename, int tries, IReadOnlyList<string> also = null)
        {
            if (_isClosed) return;
            if (!_cells.TryGetValue(path, out var cell) || also != null && tries < 50 && also.Any(x => !_cells.ContainsKey(x)))
            {
                if (tries < 50) Dispatcher.BeginInvoke(DispatcherPriority.ContextIdle, () => SelectOnOpen(path, rename, tries + 1, also));
                return;
            }
            _sel.Clear(); _sel.Add(path);
            if (also != null) foreach (var x in also) if (_cells.ContainsKey(x)) _sel.Add(x); _selAnchor = _focusPath = path;
            RepaintAll();
            cell.BringIntoView();
            if (rename && _rename.TryGetValue(path, out var start)) start();
        }

        static bool Same(string a, string b) => string.Equals(Path.GetFullPath(a).TrimEnd('\\'), Path.GetFullPath(b).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);

        FolderPopup(string folder, HashSet<string> newFiles = null, Group group = null)
        {
            _folder = _current = folder;
            _new = newFiles ?? new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (group != null)
            {
                _group = true;
                (_groupKey, _groupTitle, _groupPaths, _tilePx, _toLeft, _onClosed) = (group.Key, group.Title, group.Paths.ToList(), group.TilePx, group.ToLeft, group.Closed);
            }
            _anchor = _group ? new Point(_tilePx.X + _tilePx.Width / 2, _tilePx.Y + _tilePx.Height / 2) : Native.CursorPos();
            (_, _work) = Native.MonitorAt(_anchor);
            // Not opened by a click on the taskbar (Win+number, a script): anchor on the stack's button itself.
            var w0 = _work;
            if (!_group && _anchor.X >= w0.Left && _anchor.X < w0.Right && _anchor.Y >= w0.Top && _anchor.Y < w0.Bottom
                && StackNotify._buttonOf.TryGetValue(folder.TrimEnd(Path.DirectorySeparatorChar), out var button))
            {
                var r = StackNotify.FindButton(button);
                if (!r.IsEmpty) { _anchor = new Point(r.X + r.Width / 2, r.Y + r.Height / 2); (_, _work) = Native.MonitorAt(_anchor); }
            }
            _edge = _group ? (_toLeft ? Edge.Right : Edge.Left) // slides in from the tile's side
                  : _anchor.Y >= _work.Bottom ? Edge.Bottom
                  : _anchor.Y < _work.Top ? Edge.Top
                  : _anchor.X < _work.Left ? Edge.Left
                  : _anchor.X >= _work.Right ? Edge.Right
                  : Edge.Bottom; // auto-hide taskbar or started from elsewhere

            _bag = Bag.Is(folder);
            var items = _group ? GroupItems() : ReadItems(folder);
            if (_bag) _gone.AddRange(Bag.TakeGone(folder));
            // Settings > Taskbar > Layout: auto (fan up to 10 items), always grid, always fan (as many items as fit, like the Dock).
            int layout = AppSettings.Current.StackLayout;
            // A taller fan curves and tilts too much (seen with ~20 rows): never more rows than the auto fan.
            int fanFit = Math.Min(FanMax, (int)((_work.Bottom - _work.Top) / (FanStep * Native.SystemScale())) - 2);
            _fan = !_bag && _edge == Edge.Bottom && items.Count > 0 && (layout == 0 ? items.Count <= FanMax : layout == 2);
            if (_fan && items.Count > fanFit) { _fanMore = items.Count - fanFit; items = items.GetRange(0, fanFit); }

            WindowStyle = WindowStyle.None;
            AllowsTransparency = true;
            Background = Brushes.Transparent;
            ResizeMode = ResizeMode.NoResize;
            ShowInTaskbar = false;
            Topmost = true;
            SizeToContent = SizeToContent.WidthAndHeight;
            Left = Top = -32000;
            Title = _group ? _groupTitle : Bag.Is(folder) ? Bag.NameOf(folder) : Path.GetFileName(folder.TrimEnd('\\'));

            _root = _fan ? BuildFan(items) : BuildGrid(items);
            _root.Opacity = 0;
            Content = _root;

            SourceInitialized += (s, e) =>
            {
                var src = (HwndSource)PresentationSource.FromVisual(this);
                // Hidden until Place: the window used to flash at the anchor (spilling down) before jumping into place.
                Cloak(src.Handle, true);
                if (!_fan) { src.CompositionTarget.BackgroundColor = Colors.Transparent; Win11Menu.Acrylic(src.Handle, _light, TaskbarTint(_light)); }
                // Move onto the target monitor first, so WPF takes that monitor's DPI before we measure.
                Native.SetWindowPos(src.Handle, IntPtr.Zero, (int)_anchor.X, (int)_anchor.Y, 0, 0, 0x1 /*NOSIZE*/ | Native.SWP_NOZORDER | Native.SWP_NOACTIVATE);
            };
            Loaded += (s, e) => Dispatcher.BeginInvoke(DispatcherPriority.Loaded, Place);
            Deactivated += (s, e) => { if (_dragging) return; _closedByTaskbar = Native.TaskbarIsForeground(); Close(); };
            // Grid: typing filters by name; Enter opens the first match; Esc / Backspace edit the filter first.
            PreviewTextInput += (s, e) =>
            {
                if (_renaming || _fan || string.IsNullOrEmpty(e.Text) || char.IsControl(e.Text[0])) return;
                _filter += e.Text;
                Refresh();
                e.Handled = true;
            };
            KeyDown += (s, e) =>
            {
                if (_renaming) return;
                bool ctrl = (Keyboard.Modifiers & ModifierKeys.Control) != 0;
                bool shift = (Keyboard.Modifiers & ModifierKeys.Shift) != 0;
                if (e.Key is Key.Left or Key.Right or Key.Up or Key.Down)
                {
                    int step = _fan ? (e.Key == Key.Up ? 1 : e.Key == Key.Down ? -1 : 0) // fan: rows go up from the button
                             : e.Key switch { Key.Left => -1, Key.Right => 1, Key.Up => -_cols, _ => _cols };
                    if (step != 0) MoveFocus(step, shift);
                    e.Handled = true;
                    return;
                }
                if (e.Key == Key.Delete && _sel.Count > 0) { if (_bag) RemoveFromBag(Selected()); else DeleteSelected(); return; }
                if (e.Key == Key.F2 && _sel.Count == 1 && _rename.TryGetValue(_sel.First(), out var rename)) { rename(); return; }
                if (e.Key == Key.Enter && _sel.Count > 0)
                {
                    var sel = Selected();
                    if (sel.Count == 1 && !_fan && !_bag && !_group && Directory.Exists(sel[0])) { Navigate(sel[0]); return; }
                    foreach (var x in sel) Run(x);
                    Close();
                    return;
                }
                if (ctrl && e.Key == Key.A) { _sel.Clear(); _sel.UnionWith(_order); RepaintAll(); e.Handled = true; return; }
                if (ctrl && e.Key is Key.C or Key.X && _sel.Count > 0) { MainWindow.CopyToClipboard(Selected(), cut: e.Key == Key.X); Close(); return; }
                if (e.Key == Key.Escape && _sel.Count > 0) { _sel.Clear(); RepaintAll(); return; }
                if (!_fan && _filter.Length > 0 && e.Key is Key.Escape or Key.Back)
                {
                    _filter = e.Key == Key.Back ? _filter[..^1] : "";
                    Refresh();
                }
                else if (e.Key == Key.Escape && _searching) { _searching = false; Refresh(); }
                else if (e.Key == Key.Escape) Close();
                else if (e.Key == Key.Enter && _first != null)
                {
                    if (Directory.Exists(_first) && !_fan && !_bag && !_group) Navigate(_first);
                    else { Run(_first); Close(); }
                }
                else if (!_fan && (e.Key == Key.Back || (e.Key == Key.System && e.SystemKey == Key.Left)) && !Same(_current, _folder))
                    Navigate(Path.GetDirectoryName(_current.TrimEnd(Path.DirectorySeparatorChar)));
            };
            // Ctrl + wheel: bigger / smaller icons in the grid (remembered, as Settings > Taskbar > Icon size).
            PreviewMouseWheel += (s, e) =>
            {
                if (_fan || AppSettings.Current.StackList || (Keyboard.Modifiers & ModifierKeys.Control) == 0) return;
                e.Handled = true;
                int v = Math.Clamp(AppSettings.Current.StackIconSize + (e.Delta > 0 ? 8 : -8), 24, 80);
                if (v == AppSettings.Current.StackIconSize) return;
                AppSettings.Update(x => x.StackIconSize = v);
                Refresh();
            };
            Closing += (s, e) => _closing = true;
            Closed += (s, e) =>
            {
                if (_open == this) _open = null;
                _isClosed = true;
                if (_group) { _onClosed?.Invoke(); return; } // not a taskbar stack: leave the taskbar re-click guard alone
                _closedPath = _folder;
                _closedAt = DateTime.Now;
                _closedByTaskbarLast = _closedByTaskbar;
            };
        }

        new void Close() { if (!_closing) base.Close(); }

        static List<FileSystemInfo> ReadItems(string folder)
        {
            var list = new List<FileSystemInfo>();
            try
            {
                if (Bag.Is(folder))
                {
                    // Bags have their own sort; -1 = the order the items were added.
                    foreach (var p in Bag.Load(folder)) list.Add(Directory.Exists(p) ? new DirectoryInfo(p) : new FileInfo(p));
                    if (AppSettings.Current.BagSortBy < 0) { if (AppSettings.Current.BagSortDesc) list.Reverse(); return list; }
                    return Sort(list, AppSettings.Current.BagSortBy, AppSettings.Current.BagSortDesc);
                }
                foreach (var i in new DirectoryInfo(folder).EnumerateFileSystemInfos())
                    if ((i.Attributes & (FileAttributes.Hidden | FileAttributes.System)) == 0) list.Add(i);
            }
            catch (Exception) { }
            // Own order, chosen with the sort button in the popup header.
            return Sort(list, AppSettings.Current.StackSortBy, AppSettings.Current.StackSortDesc);
        }

        static List<FileSystemInfo> Sort(List<FileSystemInfo> list, int by, bool desc)
        {
            var cmp = StringComparer.CurrentCultureIgnoreCase;
            var sorted = (by switch
            {
                1 => list.OrderBy(i => i.LastWriteTime),
                2 => list.OrderBy(i => i.CreationTime),
                3 => list.OrderBy(i => i is FileInfo f ? f.Length : 0),
                4 => list.OrderBy(i => i.Extension, cmp),
                _ => list.OrderBy(i => i.Name, cmp),
            }).ThenBy(i => i.Name, cmp).ToList();
            if (desc) sorted.Reverse();
            return sorted;
        }

        // Next to the taskbar button, inside the work area.
        void Place()
        {
            var hwnd = Position();
            Cloak(hwnd, false);
            Activate();
            Native.ForceForeground(hwnd);
            Keyboard.Focus(_root);
            if (_fan) AnimateFan(); else AnimateGrid();
            // Windows may refuse the activation (e.g. during a drag from Explorer) and let the source window come back
            // over us: raise again a moment later.
            var again = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
            int n = 0;
            again.Tick += (s, e) =>
            {
                if (_isClosed || ++n > 4) { again.Stop(); return; }
                Native.SetWindowPos(hwnd, new IntPtr(-1), 0, 0, 0, 0, 0x1 | 0x2 /*NOMOVE*/ | 0x10);
            };
            again.Start();
        }

        IntPtr Position()
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            double k = VisualTreeHelper.GetDpi(this).DpiScaleX;
            double w = ActualWidth * k, h = ActualHeight * k, gap = (_fan ? 0 : 8) * k;
            double x = _anchor.X - (_fan ? _fanIconX * k : w / 2), y = _anchor.Y - h / 2;
            if (_group)
            {
                // Beside the tile, top aligned with it; the other side when there is no room.
                double left = _tilePx.Left - w - gap, right = _tilePx.Right + gap;
                bool toLeft = _toLeft ? left >= _work.Left || right + w > _work.Right : right + w > _work.Right && left >= _work.Left;
                x = toLeft ? left : right;
                _placedLeft = toLeft;
                y = _tilePx.Top;
            }
            else switch (_edge)
            {
                case Edge.Bottom: y = _work.Bottom - h - gap; break;
                case Edge.Top: y = _work.Top + gap; break;
                case Edge.Left: x = _work.Left + gap; break;
                case Edge.Right: x = _work.Right - w - gap; break;
            }
            x = Math.Max(_work.Left, Math.Min(x, _work.Right - w));
            y = Math.Max(_work.Top, Math.Min(y, _work.Bottom - h));
            // Explicitly topmost: the popup was once found under a maximized window when it opened during a drag.
            Native.SetWindowPos(hwnd, new IntPtr(-1) /*HWND_TOPMOST*/, (int)x, (int)y, 0, 0, 0x1 /*NOSIZE*/ | 0x10 /*NOACTIVATE*/);
            _px = (int)x; _py = (int)y;
            return hwnd;
        }

        // Grid: show a subfolder (or go back up) in the same popup, like the Mac Dock.
        void Navigate(string folder)
        {
            _current = folder;
            _filter = ""; _searching = false;
            Refresh();
        }

        // Rebuild the grid for _current and _filter, keeping the column count of the whole folder.
        void Refresh()
        {
            _gen++;
            _sel.Clear(); _order.Clear(); _paint.Clear(); _selAnchor = null;
            _focusPath = null; _cells.Clear(); _imgs.Clear(); _rename.Clear(); _renaming = false;
            var all = _group ? GroupItems() : ReadItems(_current);
            if (_bag) _gone.AddRange(Bag.TakeGone(_folder));
            var shown = _filter.Length == 0 ? all : all.FindAll(i => i.Name.Contains(_filter, StringComparison.CurrentCultureIgnoreCase));
            _root = BuildGrid(shown, all.Count);
            Content = _root;
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () => { Position(); Keyboard.Focus(_root); });
        }

        // The flyout takes the taskbar's colours: its light/dark mode and, if "accent on taskbar" is on, the accent colour.
        static bool TaskbarLight() => Microsoft.Win32.Registry.GetValue(
            @"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", "SystemUsesLightTheme", 0) is int v && v != 0;

        static uint TaskbarTint(bool light)
        {
            if (Microsoft.Win32.Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", "ColorPrevalence", 0) is int p && p != 0
                && Microsoft.Win32.Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\DWM", "AccentColor", null) is int a)
                return 0xCC000000u | ((uint)a & 0xFFFFFF); // AABBGGRR
            return light ? 0xCCEEEEEEu : 0xCC1C1C1Cu;
        }

        int _px, _py; // final window position (physical px)

        // Settings > General > Animation speed, the same for the whole app (250 ms = normal = 1).
        static double Speed => AppSettings.Current.AnimMs / 250.0;

        [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);
        static void Cloak(IntPtr hwnd, bool on) { int v = on ? 1 : 0; DwmSetWindowAttribute(hwnd, 13 /*DWMWA_CLOAK*/, ref v, 4); }
    }
}
