using System;
using System.Collections.Generic;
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
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace DesktopStacks
{
    /// Mac-style Dock folder for the taskbar: a pinned shortcut runs "DesktopStacks.exe --folder <path>", which hands
    /// the path to the running app; it pops the folder's files above the taskbar button (fan for up to 10 items on a
    /// bottom taskbar, grid otherwise). One click opens a file.
    class FolderPopup : Window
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

        // ---- fan ----

        const double FanStep = 58, FanIcon = 48, FanR = 1600, FanLabelRoom = 300;
        readonly List<(FrameworkElement row, double rise)> _fanRows = new();

        int _fanMore; // items left out of a full fan (shown as a count on its top row)

        FrameworkElement BuildFan(List<FileSystemInfo> items)
        {
            int n = items.Count + 1; // + "Open in Explorer" on top
            double height = n * FanStep + 40; // top room: the top row is tilted the most
            double Offset(int i) { double y = (i + 1) * FanStep; return FanR - Math.Sqrt(FanR * FanR - y * y); }
            // A button near the screen's left edge has no room for the labels on its left: put them on the right.
            // The arc still leans right, away from the edge.
            bool mirror = _anchor.X - _work.Left < (FanLabelRoom + FanIcon / 2) * Native.SystemScale();
            const double Edge0 = 12; // mirrored: room left of the bottom icon
            double width = FanLabelRoom + FanIcon + Offset(n - 1) + (mirror ? Edge0 : 24);
            var canvas = new Canvas { Width = width, Height = height, Background = Brushes.Transparent, Focusable = true, FocusVisualStyle = null };
            _fanIconX = mirror ? Edge0 + FanIcon / 2 : FanLabelRoom + FanIcon / 2;

            for (int i = 0; i < n; i++)
            {
                bool more = i == n - 1;
                string path = more ? null : items[i].FullName;
                string name = !more ? items[i].Name
                    : _fanMore > 0 ? AppSettings.L($"Mở trong Explorer (+{_fanMore})", $"Open in Explorer (+{_fanMore})")
                    : AppSettings.L("Mở trong Explorer", "Open in Explorer");

                FrameworkElement icon;
                if (more)
                    icon = new Border
                    {
                        Width = FanIcon, Height = FanIcon, CornerRadius = new CornerRadius(FanIcon / 2),
                        Background = new SolidColorBrush(Color.FromArgb(0xE6, 0x3A, 0x3A, 0x3A)),
                        Child = new TextBlock { Text = "\uE8A7", FontFamily = new FontFamily(Glyphs), FontSize = 20, Foreground = Brushes.White,
                                                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center },
                    };
                else icon = ItemIcon(path, FanIcon);

                var label = new Border
                {
                    CornerRadius = new CornerRadius(6),
                    Background = new SolidColorBrush(Color.FromArgb(0xD9, 0x28, 0x28, 0x28)),
                    Padding = new Thickness(9, 3, 9, 4),
                    Margin = mirror ? new Thickness(10, 0, 0, 0) : new Thickness(0, 0, 10, 0),
                    VerticalAlignment = VerticalAlignment.Center,
                    Child = new TextBlock { Text = name, FontFamily = new FontFamily(TextFont), FontSize = 13, Foreground = Brushes.White,
                                            MaxWidth = FanLabelRoom - 80 /* room for the tilt */, TextTrimming = TextTrimming.CharacterEllipsis },
                };
                var row = new StackPanel { Orientation = Orientation.Horizontal, Background = Brushes.Transparent, Cursor = Cursors.Hand };
                if (mirror) { row.Children.Add(icon); row.Children.Add(label); }
                else { row.Children.Add(label); row.Children.Add(icon); }
                row.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                double rowW = row.DesiredSize.Width;

                double rise = (i + 1) * FanStep;                 // above the window bottom
                double iconLeft = (mirror ? Edge0 : FanLabelRoom) + Offset(i);
                Canvas.SetLeft(row, mirror ? iconLeft : iconLeft + FanIcon - rowW);
                Canvas.SetTop(row, height - rise);
                // The arc leans right as it climbs; tilt each row with it, around its icon.
                double angle = Math.Asin(rise / FanR) * 180 / Math.PI * 0.6;
                var tr = new TranslateTransform();
                var tg = new TransformGroup();
                tg.Children.Add(new RotateTransform(angle, mirror ? FanIcon / 2 : rowW - FanIcon / 2, FanIcon / 2));
                tg.Children.Add(tr);
                row.RenderTransform = tg;
                row.Opacity = 0;
                canvas.Children.Add(row);
                _fanRows.Add((row, rise));

                if (more)
                {
                    row.MouseLeftButtonDown += (s, e) => _downPath = _folder;
                    row.MouseLeftButtonUp += (s, e) => { if (_downPath != _folder) return; Run(_folder); Close(); };
                }
                Brush Rest() => new SolidColorBrush(path != null && _sel.Contains(path) ? Color.FromArgb(0xF2, 0x00, 0x4C, 0xA8) : Color.FromArgb(0xD9, 0x28, 0x28, 0x28));
                if (!more) { Hook(row, path, paint: () => label.Background = Rest()); _cells[path] = row; }
                if (!more && Directory.Exists(path)) DropInto(row, path, on => label.Background = on ? new SolidColorBrush(Color.FromArgb(0xF2, 0x0A, 0x5F, 0xD6)) : Rest());
                row.MouseEnter += (s, e) => label.Background = new SolidColorBrush(Color.FromArgb(0xF2, 0x0A, 0x5F, 0xD6));
                row.MouseLeave += (s, e) => label.Background = Rest();
            }
            DropInto(canvas, _folder, _ => { }); // files dropped anywhere else go into the stack's folder
            return canvas;
        }

        // Rows rise out of the button, the nearest first.
        void AnimateFan()
        {
            _root.Opacity = 1;
            var ease = new QuarticEase { EasingMode = EasingMode.EaseOut };
            for (int i = 0; i < _fanRows.Count; i++)
            {
                var (row, rise) = _fanRows[i];
                var tr = (TranslateTransform)((TransformGroup)row.RenderTransform).Children[1];
                var dur = TimeSpan.FromMilliseconds((170 + i * 18) * Speed);
                tr.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(rise - FanStep / 2, 0, dur) { EasingFunction = ease });
                row.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, dur));
            }
        }

        // ---- grid ----

        static double GridIcon => AppSettings.Current.StackIconSize;
        static double CellW => Math.Max(GridIcon + 36, 76); // small icons: the names still need room
        static double CellH => GridIcon + 44;
        const double ListW = 340, ListH = 34, ListIcon = 24;

        FrameworkElement BuildGrid(List<FileSystemInfo> items, int layoutCount = -1)
        {
            Brush text = _light ? new SolidColorBrush(Color.FromRgb(26, 26, 26)) : Brushes.White;
            Brush hover = new SolidColorBrush(_light ? Color.FromArgb(20, 0, 0, 0) : Color.FromArgb(28, 255, 255, 255));
            bool list = AppSettings.Current.StackList;
            if (layoutCount < 0) layoutCount = items.Count;
            _first = items.Count > 0 ? items[0].FullName : null;
            var st0 = AppSettings.Current;
            int cols = list ? 1 : st0.StackCols > 0 ? Math.Min(st0.StackCols, Math.Max(3, layoutCount)) : Math.Clamp((int)Math.Ceiling(Math.Sqrt(layoutCount)), 3, 6);
            int rows = Math.Max(1, (int)Math.Ceiling(items.Count / (double)cols));
            _cols = cols;

            var header = new DockPanel { Margin = new Thickness(6, 2, 2, 8), LastChildFill = true };
            var more = new Border { CornerRadius = new CornerRadius(4), Padding = new Thickness(8, 4, 8, 4), Background = Brushes.Transparent, Cursor = Cursors.Hand };
            var moreText = new StackPanel { Orientation = Orientation.Horizontal };
            moreText.Children.Add(new TextBlock { Text = AppSettings.L("Mở trong Explorer", "Open in Explorer"), FontFamily = new FontFamily(TextFont), FontSize = 12, Foreground = text, VerticalAlignment = VerticalAlignment.Center });
            moreText.Children.Add(new TextBlock { Text = "\uE8A7", FontFamily = new FontFamily(Glyphs), FontSize = 12, Foreground = text, Margin = new Thickness(6, 1, 0, 0), VerticalAlignment = VerticalAlignment.Center });
            more.Child = moreText;
            more.MouseEnter += (s, e) => more.Background = hover;
            more.MouseLeave += (s, e) => more.Background = Brushes.Transparent;
            more.MouseLeftButtonDown += (s, e) => _downPath = _current;
            more.MouseLeftButtonUp += (s, e) =>
            {
                if (_downPath != _current) return;
                if (!_bag) { Run(_current); Close(); return; }
                if (_order.Count == 0) return;
                _dragging = true; // the question box takes the focus: stay open
                bool yes = MessageBox.Show(this, AppSettings.L($"Bỏ {_order.Count} mục khỏi bag?\nFile gốc vẫn giữ nguyên.", $"Take {_order.Count} items out of the bag?\nThe files stay where they are."),
                                           "The Bag", MessageBoxButton.OKCancel) == MessageBoxResult.OK;
                _dragging = false;
                if (yes) { Remember(_order.Count); Bag.Clear(_folder); Refresh(); }
                Activate();
            };
            if (_bag)
            {
                ((TextBlock)moreText.Children[0]).Text = AppSettings.L("Xoá hết", "Clear all");
                ((TextBlock)moreText.Children[1]).Text = "\uE74D";
                more.ToolTip = AppSettings.L("Bỏ hết khỏi bag (file gốc vẫn giữ nguyên)", "Take everything out of the bag (the files stay where they are)");
            }
            DockPanel.SetDock(more, Dock.Right);
            if (!_group) header.Children.Add(more); // desktop group: items come from more than one folder
            // View (grid / list) and sort order, remembered for all taskbar stacks.
            Border HeaderButton(string glyph, string tip, Action<Border> click)
            {
                var b = new Border { CornerRadius = new CornerRadius(4), Padding = new Thickness(7, 5, 7, 5), Background = Brushes.Transparent, Cursor = Cursors.Hand, ToolTip = tip,
                                     Child = new TextBlock { Text = glyph, FontFamily = new FontFamily(Glyphs), FontSize = 13, Foreground = text, VerticalAlignment = VerticalAlignment.Center } };
                b.MouseEnter += (s, e) => b.Background = hover;
                b.MouseLeave += (s, e) => b.Background = Brushes.Transparent;
                b.MouseLeftButtonUp += (s, e) => click(b);
                DockPanel.SetDock(b, Dock.Right);
                header.Children.Add(b);
                return b;
            }
            if (!_fan) HeaderButton("\uE721", AppSettings.L("Tìm (hoặc cứ gõ tên)", "Search (or just type a name)"), b => { _searching = true; Refresh(); });
            HeaderButton("\uE713", AppSettings.L("Cài đặt", "Settings"), b =>
            {
                int page = _group ? 1 : _bag ? 4 : 3; // Desktop / // The Bag / Taskbar stacks
                Close();
                ((App)Application.Current).ShowSettings(page);
            });
            HeaderButton("", AppSettings.L("Sắp xếp", "Sort"), b =>
            {
                var st = AppSettings.Current;
                MenuItemSpec Choice(string t, bool on, Action<AppSettings> set) =>
                    new() { Glyph = on ? "" : "", Text = t, Run = () => { AppSettings.Update(set); if (!_group) Navigate(_current); } }; // group: the desktop sends the new order
                var menu = new List<MenuItemSpec>();
                int by = _group ? st.SortBy : _bag ? st.BagSortBy : st.StackSortBy;
                bool desc = _group ? st.SortDesc : _bag ? st.BagSortDesc : st.StackSortDesc;
                if (_bag) menu.Add(Choice(AppSettings.L("Thứ tự thêm vào", "Order added"), by < 0, x => x.BagSortBy = -1));
                for (int i = 0; i < MainWindow.SortNames.Length; i++)
                {
                    int k = i;
                    menu.Add(Choice(AppSettings.L(MainWindow.SortNames[i].vn, MainWindow.SortNames[i].en), by == k, x => { if (_group) x.SortBy = k; else if (_bag) x.BagSortBy = k; else x.StackSortBy = k; }));
                }
                menu.Add(null);
                menu.Add(Choice(AppSettings.L("Tăng dần", "Ascending"), !desc, x => { if (_group) x.SortDesc = false; else if (_bag) x.BagSortDesc = false; else x.StackSortDesc = false; }));
                menu.Add(Choice(AppSettings.L("Giảm dần", "Descending"), desc, x => { if (_group) x.SortDesc = true; else if (_bag) x.BagSortDesc = true; else x.StackSortDesc = true; }));
                Win11Menu.Show(_root, b.TranslatePoint(new Point(0, b.ActualHeight), _root), new List<RowButton>(), menu);
            });
            if (_bag && items.Count > 0)
            {
                var all = HeaderButton("\uE8B3", AppSettings.L("Kéo nút này để mang tất cả ra (giữ Shift = chuyển)", "Drag this to take everything out (hold Shift = move)"), _ => { });
                all.Cursor = Cursors.SizeAll;
                all.MouseLeftButtonDown += (s, e) => { _downPt = e.GetPosition(this); _downPath = AllItems; e.Handled = true; };
                all.MouseMove += (s, e) =>
                {
                    if (_downPath != AllItems || e.LeftButton != MouseButtonState.Pressed) return;
                    var d = e.GetPosition(this) - _downPt;
                    if (Math.Abs(d.X) < SystemParameters.MinimumHorizontalDragDistance && Math.Abs(d.Y) < SystemParameters.MinimumVerticalDragDistance) return;
                    _downPath = null;
                    StartDrag(all, _order.ToArray());
                };
            }
            HeaderButton(list ? "" : "", list ? AppSettings.L("Xem dạng lưới", "Grid view") : AppSettings.L("Xem dạng danh sách", "List view"),
                         b => { AppSettings.Update(x => x.StackList = !x.StackList); Navigate(_current); });
            if (!Same(_current, _folder))
            {
                var back = new Border { CornerRadius = new CornerRadius(4), Padding = new Thickness(6, 4, 6, 4), Margin = new Thickness(-6, 0, 4, 0), Background = Brushes.Transparent, Cursor = Cursors.Hand,
                                        Child = new TextBlock { Text = "", FontFamily = new FontFamily(Glyphs), FontSize = 14, Foreground = text, VerticalAlignment = VerticalAlignment.Center } };
                back.MouseEnter += (s, e) => back.Background = hover;
                back.MouseLeave += (s, e) => back.Background = Brushes.Transparent;
                back.MouseLeftButtonUp += (s, e) => Navigate(Path.GetDirectoryName(_current.TrimEnd(Path.DirectorySeparatorChar)));
                DockPanel.SetDock(back, Dock.Left);
                header.Children.Add(back);
            }
            _titleBase = _filter.Length > 0 ? "\U0001F50D " + _filter : _searching ? "\U0001F50D " + AppSettings.L("Gõ tên để tìm…", "Type a name to search…") : _group ? $"{_groupTitle} · {_groupPaths.Count}" : _bag ? Bag.NameOf(_current) : Path.GetFileName(_current.TrimEnd(Path.DirectorySeparatorChar));
            header.Children.Add(_title = new TextBlock { Text = _titleBase, FontFamily = new FontFamily(TextFont), FontSize = 15, FontWeight = FontWeights.SemiBold, Foreground = text,
                                                VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis });
            if (_bag && _filter.Length == 0 && !_searching)
            {
                _title.Background = Brushes.Transparent; // hit-testable over its whole width
                _title.ToolTip = AppSettings.L("Nhấp đúp để đổi tên bag", "Double-click to rename the bag");
                _title.MouseLeftButtonDown += (s, e) => { if (e.ClickCount == 2) { RenameBag(_title); e.Handled = true; } };
            }

            _pending.Clear(); // cells of an earlier view (navigate, filter, sort) are gone
            var wrap = new WrapPanel { Width = list ? ListW : cols * CellW };
            void AddCell(FileSystemInfo item)
            {
                string path = item.FullName;
                Border cell;
                TextBlock name;
                if (list)
                {
                    cell = new Border { Width = ListW, Height = ListH, CornerRadius = new CornerRadius(4), Background = Brushes.Transparent, Padding = new Thickness(6, 0, 6, 0) };
                    var line = new StackPanel { Orientation = Orientation.Horizontal };
                    var icon = ItemIcon(path, ListIcon, true, lazy: true);
                    icon.VerticalAlignment = VerticalAlignment.Center;
                    line.Children.Add(icon);
                    line.Children.Add(name = new TextBlock
                    {
                        Text = item.Name, FontFamily = new FontFamily(TextFont), FontSize = 13, Foreground = text, VerticalAlignment = VerticalAlignment.Center,
                        TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = ListW - ListIcon - 24, Margin = new Thickness(10, 0, 0, 0),
                    });
                    cell.Child = line;
                }
                else
                {
                    cell = new Border { Width = CellW, Height = CellH, CornerRadius = new CornerRadius(6), Background = Brushes.Transparent, Padding = new Thickness(4, 6, 4, 2) };
                    var stack = new StackPanel();
                    var icon = ItemIcon(path, GridIcon, true, lazy: true);
                    icon.HorizontalAlignment = HorizontalAlignment.Center;
                    stack.Children.Add(icon);
                    stack.Children.Add(name = new TextBlock
                    {
                        Text = item.Name, FontFamily = new FontFamily(TextFont), FontSize = 12, Foreground = text, TextAlignment = TextAlignment.Center,
                        TextWrapping = TextWrapping.Wrap, TextTrimming = TextTrimming.CharacterEllipsis, MaxHeight = 32, Margin = new Thickness(0, 4, 0, 0),
                    });
                    cell.Child = stack;
                }
                bool offline = _bag && !item.Exists && Bag.Offline(path);
                if (offline) cell.Opacity = 0.45;
                // Bag: the full path (items come from many folders, names can repeat); else the full name when cut off.
                cell.ToolTip = !_bag ? item.Name : offline ? path + "\n" + AppSettings.L("Ổ đĩa đang không truy cập được", "The drive is not available now") : path;
                if (!_bag) cell.ToolTipOpening += (s, e) =>
                {
                    // Lay out an untrimmed copy the same way, so long names without spaces count too.
                    var probe = new TextBlock { Text = name.Text, FontFamily = name.FontFamily, FontSize = name.FontSize, TextWrapping = name.TextWrapping };
                    probe.Measure(new Size(list ? double.PositiveInfinity : name.ActualWidth, double.PositiveInfinity));
                    bool cut = list ? probe.DesiredSize.Width > name.ActualWidth + 0.5 : probe.DesiredSize.Height > name.ActualHeight + 0.5;
                    if (!cut) e.Handled = true;
                };
                Brush Rest() => _sel.Contains(path) ? SelBrush : Brushes.Transparent;
                cell.MouseEnter += (s, e) => cell.Background = _sel.Contains(path) ? SelBrush : hover;
                cell.MouseLeave += (s, e) => cell.Background = Rest();
                Hook(cell, path, navigate: item is DirectoryInfo && !_bag && !_group, paint: () => cell.Background = Rest());
                if (item is DirectoryInfo && !_bag) DropInto(cell, path, on => cell.Background = on ? hover : Rest());
                _cells[path] = cell;
                // The bag keeps paths: a rename would lose the item, so no rename there.
                if (!_bag) _rename[path] = () => StartRename(path, name, list ? name.MaxWidth : CellW - 8);
                else AddRemoveButton(cell, path, text);
                if (_popIn.Contains(path))
                {
                    var sc = new ScaleTransform(0.6, 0.6);
                    cell.RenderTransformOrigin = new Point(0.5, 0.5);
                    cell.RenderTransform = sc;
                    var ease = new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = 0.4 };
                    var d = TimeSpan.FromMilliseconds(260 * Speed);
                    sc.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(0.6, 1, d) { EasingFunction = ease });
                    sc.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(0.6, 1, d) { EasingFunction = ease });
                    cell.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(160 * Speed)));
                }
                wrap.Children.Add(cell);
            }
            // Big folders (Downloads: 1000+ files): show the first screens now, the rest in the background.
            const int First = 60, Chunk = 80;
            for (int i = 0; i < Math.Min(First, items.Count); i++) AddCell(items[i]);
            int next = First;
            string at = _current;
            int gen = _gen;
            void More()
            {
                if (next >= items.Count || _current != at || gen != _gen || _isClosed) return; // a rebuild started over
                for (int end = Math.Min(next + Chunk, items.Count); next < end; next++) AddCell(items[next]);
                if (next < items.Count) Dispatcher.BeginInvoke(DispatcherPriority.Background, More);
            }
            if (next < items.Count) Dispatcher.BeginInvoke(DispatcherPriority.Background, More);
            if (items.Count == 0)
                wrap.Children.Add(new TextBlock { Text = _bag ? AppSettings.L("Bag trống: kéo file thả vào đây", "The bag is empty: drop files here") : AppSettings.L("Thư mục trống", "Empty folder"), FontFamily = new FontFamily(TextFont), FontSize = 13, Foreground = text,
                                                  Opacity = 0.7, Margin = new Thickness(8, 16, 8, 24) });

            var scroll = new ScrollViewer
            {
                Content = wrap,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                MaxHeight = list ? Math.Min(rows, 12.5) * ListH : Math.Min(rows, st0.StackRows > 0 ? st0.StackRows : 4.5) * CellH, // half a row shows there is more
            };
            scroll.Resources[typeof(System.Windows.Controls.Primitives.ScrollBar)] = ScrollBarStyle();
            // Fires on scrolling and when added cells or the first layout change the extent.
            scroll.ScrollChanged += (s, e) => LoadVisible(scroll);
            var panel = new DockPanel();
            DockPanel.SetDock(header, Dock.Top);
            panel.Children.Add(header);
            if (_bag && _undo != null) panel.Children.Add(UndoBar(text, hover));
            else if (_bag && _gone.Count > 0) panel.Children.Add(GoneBar(text, hover));
            panel.Children.Add(scroll);
            var grid = new Grid();
            grid.Children.Add(panel);
            if (!list) grid.Children.Add(ResizeGrip(wrap, scroll, items.Count, layoutCount, text));
            // Alpha 1, not 0: fully clear pixels of a transparent window let the mouse (and the wheel) through.
            var root = new Border { Padding = new Thickness(10), Child = grid, Background = new SolidColorBrush(Color.FromArgb(1, 0, 0, 0)), Focusable = true, FocusVisualStyle = null };
            DropInto(root, _current, _ => { }); // files dropped on empty space go into the folder shown
            return root;
        }

        // Grid size: drag the corner away from the taskbar; columns and rows snap to whole cells (half rows for the
        // "more below" hint). Remembered for all taskbar stacks; double-click the grip = automatic again.
        FrameworkElement ResizeGrip(WrapPanel wrap, ScrollViewer scroll, int count, int layoutCount, Brush text)
        {
            bool top = _edge == Edge.Bottom, left = _edge == Edge.Right;
            var grip = new Border
            {
                Width = 12, Height = 12, Margin = new Thickness(-10), Background = Brushes.Transparent, // in the window's padding, clear of the header buttons
                HorizontalAlignment = left ? HorizontalAlignment.Left : HorizontalAlignment.Right,
                VerticalAlignment = top ? VerticalAlignment.Top : VerticalAlignment.Bottom,
                Cursor = top == left ? Cursors.SizeNWSE : Cursors.SizeNESW, ToolTip = AppSettings.L("Kéo để đổi cỡ lưới (nhấp đúp: tự động)", "Drag to resize the grid (double-click: automatic)"),
                // Two short diagonal strokes in the corner, mirrored to whichever corner the grip sits in.
                Child = new System.Windows.Shapes.Path
                {
                    Data = Geometry.Parse("M 10,3 L 3,10 M 10,7 L 7,10"), Stroke = text, StrokeThickness = 1.2, Opacity = 0.5,
                    RenderTransformOrigin = new Point(0.5, 0.5), RenderTransform = new ScaleTransform(left ? -1 : 1, top ? -1 : 1),
                },
            };
            // Centred popups grow on both sides, so the grip moves half as far as the size changes.
            double kx = (_edge is Edge.Bottom or Edge.Top ? 2 : 1) * (left ? -1 : 1);
            double ky = (_edge is Edge.Left or Edge.Right ? 2 : 1) * (top ? -1 : 1);
            Point start = default;
            double w0 = 0, h0 = 0;
            int cols = _cols;
            double rows = scroll.MaxHeight / CellH;
            grip.MouseLeftButtonDown += (s, e) =>
            {
                e.Handled = true;
                if (e.ClickCount == 2)
                {
                    AppSettings.Update(x => { x.StackCols = 0; x.StackRows = 0; });
                    Refresh();
                    return;
                }
                start = PointToScreen(e.GetPosition(this));
                w0 = wrap.Width; h0 = Math.Min(scroll.MaxHeight, wrap.ActualHeight);
                grip.CaptureMouse();
            };
            grip.MouseMove += (s, e) =>
            {
                if (!grip.IsMouseCaptured) return;
                double k = VisualTreeHelper.GetDpi(this).DpiScaleX;
                var d = PointToScreen(e.GetPosition(this)) - start;
                int c = Math.Clamp((int)Math.Round((w0 + kx * d.X / k) / CellW), 2, 10);
                double r = Math.Clamp(Math.Round((h0 + ky * d.Y / k) / CellH - 0.5) + 0.5, 1.5, 9.5);
                if (c == cols && r == rows) return;
                cols = c; rows = r; _cols = c;
                wrap.Width = c * CellW; // cells reflow at once; the window follows on the next layout pass
                scroll.MaxHeight = r * CellH;
                Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () => { if (!_isClosed) Position(); });
            };
            grip.MouseLeftButtonUp += (s, e) =>
            {
                if (!grip.IsMouseCaptured) return;
                grip.ReleaseMouseCapture();
                AppSettings.Update(x => { x.StackCols = cols; x.StackRows = rows; });
            };
            return grip;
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

        // The acrylic backdrop belongs to the window, so scaling the content inside it showed a full-size grey box first.
        // Slide the whole window out from the taskbar instead (the backdrop moves with it) and fade the content in.
        void AnimateGrid()
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            double dist = 24 * VisualTreeHelper.GetDpi(this).DpiScaleX;
            var edge = _group ? (_placedLeft ? Edge.Right : Edge.Left) : _edge; // a flipped panel slides from the side it opened on
            (double dx, double dy) = edge switch
            {
                Edge.Top => (0.0, -dist), Edge.Left => (-dist, 0.0), Edge.Right => (dist, 0.0), _ => (0.0, dist),
            };
            double ms = 200 * Speed;
            var sw = System.Diagnostics.Stopwatch.StartNew();
            void Step(double t)
            {
                double k = Math.Pow(1 - t, 4); // quartic ease-out remainder
                Native.SetWindowPos(hwnd, IntPtr.Zero, (int)Math.Round(_px + dx * k), (int)Math.Round(_py + dy * k), 0, 0,
                    0x1 /*NOSIZE*/ | Native.SWP_NOZORDER | Native.SWP_NOACTIVATE);
            }
            EventHandler tick = null;
            tick = (s, e) =>
            {
                double t = Math.Min(1, sw.Elapsed.TotalMilliseconds / ms);
                if (_isClosed) t = 1;
                if (!_isClosed) Step(t);
                if (t >= 1) CompositionTarget.Rendering -= tick;
            };
            Step(0);
            CompositionTarget.Rendering += tick;
            _root.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(ms * 0.7)));
        }

        // ---- items ----

        // Thumbnails can be slow: draw the window first; a background thread fills the icons in, in screen order.
        // First pass asks only Windows' own thumbnail cache (instant when Explorer has drawn it before);
        // misses go to the back of the queue, so every cached icon shows before any slow one is drawn.
        void LoadIcon(Image img, string path, int px, string key)
        {
            int gen = _gen;
            void Load(bool cacheOnly)
            {
                if (_closing || gen != _gen) return; // view rebuilt (navigate, list/grid, sort): skip the old cells' icons
                var src = Native.GetShellImage(path, px, cacheOnly);
                if (src == null) { if (cacheOnly) Native.OnIconThread(() => Load(false)); return; }
                if (_iconCache.TryAdd(key, src))
                {
                    _iconOrder.Enqueue(key);
                    long total = System.Threading.Interlocked.Add(ref _iconBytes, Bytes(src));
                    while (total > IconCacheBytes && _iconOrder.TryDequeue(out var old))
                        if (_iconCache.TryRemove(old, out var gone)) total = System.Threading.Interlocked.Add(ref _iconBytes, -Bytes(gone));
                }
                Dispatcher.BeginInvoke(() => img.Source = src);
            }
            Native.OnIconThread(() => Load(true));
        }

        readonly List<(Image img, string path, int px, string key)> _pending = new();

        // Starts loading the icons of cells in (or one screen around) the visible part of the list.
        void LoadVisible(ScrollViewer scroll)
        {
            if (_pending.Count == 0 || scroll.ViewportHeight <= 0) return;
            double top = -scroll.ViewportHeight, bottom = 2 * scroll.ViewportHeight;
            for (int i = 0; i < _pending.Count; i++)
            {
                var p = _pending[i];
                if (PresentationSource.FromVisual(p.img) == null) continue; // not laid out yet
                double y;
                try { y = p.img.TransformToAncestor(scroll).Transform(new Point()).Y; } catch (InvalidOperationException) { continue; }
                if (y < top || y > bottom) continue;
                _pending.RemoveAt(i--);
                LoadIcon(p.img, p.path, p.px, p.key);
            }
        }

        FrameworkElement ItemIcon(string path, double size, bool markNew = false, bool lazy = false)
        {
            var img = new Image { Width = size, Height = size };
            _imgs[path] = img;
            int px = (int)Math.Ceiling(size * Native.ScaleAt(_anchor)); // the target monitor's scale: no bigger than drawn
            // Thumbnails can be slow: draw the window first, fill the icons in after.
            string key;
            try { key = $"{path}|{px}|{File.GetLastWriteTimeUtc(path).Ticks}"; } catch (Exception) { key = path + "|" + px; }
            if (_iconCache.TryGetValue(key, out var hit)) img.Source = hit;
            else if (lazy) _pending.Add((img, path, px, key)); // grid / list: loaded when scrolled into view (LoadVisible)
            else LoadIcon(img, path, px, key);
            // Not removed from _new: this popup instance keeps marking it on every rebuild (grid/list toggle, sort, filter)
            // while it stays open; the next distinct opening starts from a fresh (normally empty) set.
            if (!markNew || !_new.Contains(path)) return img;
            // A file new since the badge: a small dot low on the icon (most shell glyphs leave empty space above,
            // e.g. a folder's tab), like Explorer's own overlay badges (link arrow, sync status).
            var grid = new Grid { Width = size, Height = size };
            grid.Children.Add(img);
            grid.Children.Add(new Border
            {
                Width = 9, Height = 9,
                CornerRadius = new CornerRadius(4.5),
                Background = new SolidColorBrush(AppSettings.Badge()),
                BorderBrush = Brushes.White, BorderThickness = new Thickness(1),
                HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Bottom,
                Margin = new Thickness(0, 0, -1, -1),
            });
            return grid;
        }

        // Icons stay cached between openings (key has the file's write time), so a second click is instant.
        static readonly System.Collections.Concurrent.ConcurrentDictionary<string, ImageSource> _iconCache = new();
        // Capped by pixel memory, oldest loaded first: a big folder (1000+ small list icons) still fits whole,
        // but memory stops growing with every folder ever opened.
        static readonly System.Collections.Concurrent.ConcurrentQueue<string> _iconOrder = new();
        static long _iconBytes;
        const long IconCacheBytes = 8L << 20; // Windows' thumbnail cache does the heavy keeping
        static long Bytes(ImageSource s) => s is BitmapSource b ? (long)b.PixelWidth * b.PixelHeight * 4 : 0;

        // Thin rounded scrollbar in the popup's colours (the default one is a white Win32-style bar).
        Style ScrollBarStyle()
        {
            string thumb = _light ? "#55000000" : "#66FFFFFF";
            return (Style)System.Windows.Markup.XamlReader.Parse($@"
<Style TargetType='ScrollBar' xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' xmlns:x='http://schemas.microsoft.com/winfx/2006/xaml'>
  <Setter Property='Width' Value='6'/>
  <Setter Property='MinWidth' Value='6'/>
  <Setter Property='Margin' Value='4,0,0,0'/>
  <Setter Property='Template'>
    <Setter.Value>
      <ControlTemplate TargetType='ScrollBar'>
        <Track x:Name='PART_Track' IsDirectionReversed='True'>
          <Track.Thumb>
            <Thumb>
              <Thumb.Template>
                <ControlTemplate TargetType='Thumb'><Border CornerRadius='3' Background='{thumb}'/></ControlTemplate>
              </Thumb.Template>
            </Thumb>
          </Track.Thumb>
        </Track>
      </ControlTemplate>
    </Setter.Value>
  </Setter>
</Style>");
        }

        // Click = open (on release, so a press can start a drag), drag = file out, right-click = menu.
        void Hook(FrameworkElement el, string path, bool navigate = false, Action paint = null)
        {
            _order.Add(path);
            if (paint != null) _paint[path] = paint;
            el.MouseLeftButtonDown += (s, e) => { _downPt = e.GetPosition(this); _downPath = path; };
            el.MouseMove += (s, e) =>
            {
                if (_downPath != path || e.LeftButton != MouseButtonState.Pressed) return;
                var d = e.GetPosition(this) - _downPt;
                if (Math.Abs(d.X) < SystemParameters.MinimumHorizontalDragDistance && Math.Abs(d.Y) < SystemParameters.MinimumVerticalDragDistance) return;
                _downPath = null;
                StartDrag(el, _sel.Contains(path) ? Selected().ToArray() : new[] { path });
            };
            el.MouseLeftButtonUp += (s, e) =>
            {
                if (_downPath != path) return;
                _downPath = null;
                var mods = Keyboard.Modifiers;
                if ((mods & ModifierKeys.Shift) != 0 && _selAnchor != null && _order.Contains(_selAnchor))
                {
                    int a = _order.IndexOf(_selAnchor), b = _order.IndexOf(path);
                    if ((mods & ModifierKeys.Control) == 0) _sel.Clear();
                    _sel.UnionWith(_order.GetRange(Math.Min(a, b), Math.Abs(a - b) + 1));
                    _focusPath = path;
                    RepaintAll();
                    return;
                }
                if ((mods & (ModifierKeys.Control | ModifierKeys.Shift)) != 0)
                {
                    if (!_sel.Remove(path)) _sel.Add(path);
                    _selAnchor = _focusPath = path;
                    RepaintAll();
                    return;
                }
                if (navigate) { Navigate(path); return; }
                Run(path);
                Close();
            };
            el.MouseRightButtonUp += (s, e) =>
            {
                e.Handled = true;
                if (!_sel.Contains(path)) { _sel.Clear(); RepaintAll(); } // right-click outside the selection: just this item
                ShowMenu(path, e.GetPosition(_root));
            };
        }

        const string AllItems = "\0all"; // _downPath of the bag's "drag everything" button

        void StartDrag(FrameworkElement el, string[] files)
        {
            if (files.Length == 0) return;
            _dragging = true;
            // The icons (up to 3, with the count) follow the mouse, as on the desktop.
            var icons = files.Take(3).Select(f => _imgs.TryGetValue(f, out var im) ? im.Source : null).Where(x => x != null).ToList();
            DragGhost ghost = null;
            if (icons.Count > 0) { ghost = new DragGhost(icons, files.Length, 48); ghost.Show(); ghost.Follow(); }
            QueryContinueDragEventHandler follow = (s2, a) => ghost?.Follow();
            el.QueryContinueDrag += follow;
            var data = new DataObject(DataFormats.FileDrop, files);
            // The bag: a plain drop copies (the item stays), Shift moves (the item leaves the bag on the next read).
            if (_bag) data.SetData("Preferred DropEffect", new MemoryStream(BitConverter.GetBytes(5 /*COPY | LINK*/)));
            try { DragDrop.DoDragDrop(el, data, DragDropEffects.Copy | DragDropEffects.Move | DragDropEffects.Link); }
            finally { _dragging = false; el.QueryContinueDrag -= follow; ghost?.Close(); }
            // Dropped on a folder inside this popup: stay open, showing the new contents.
            if (_droppedInside) { _droppedInside = false; return; }
            Close();
        }

        List<string> Selected() => _order.Where(_sel.Contains).ToList();

        void RepaintAll()
        {
            foreach (var p in _paint.Values) p();
            if (_title != null)
                _title.Text = _sel.Count == 0 ? _titleBase : $"{_titleBase} · " + AppSettings.L($"{_sel.Count} đã chọn", $"{_sel.Count} selected");
        }

        // Arrows: move to the next item and select it; with Shift, select the range from the anchor.
        void MoveFocus(int step, bool shift)
        {
            if (_order.Count == 0) return;
            int i = _focusPath == null ? -1 : _order.IndexOf(_focusPath);
            int j = i < 0 ? (step > 0 ? 0 : _order.Count - 1) : Math.Clamp(i + step, 0, _order.Count - 1);
            _focusPath = _order[j];
            if (shift && _selAnchor != null && _order.Contains(_selAnchor))
            {
                int a = _order.IndexOf(_selAnchor);
                _sel.Clear();
                _sel.UnionWith(_order.GetRange(Math.Min(a, j), Math.Abs(a - j) + 1));
            }
            else { _sel.Clear(); _sel.Add(_focusPath); _selAnchor = _focusPath; }
            RepaintAll();
            if (_cells.TryGetValue(_focusPath, out var c)) c.BringIntoView();
        }

        // The items shrink and fade out, then the grid closes the gap.
        void RemoveFromBag(List<string> paths)
        {
            Remember(paths.Count);
            Bag.Remove(_folder, paths);
            var d = TimeSpan.FromMilliseconds(150 * Speed);
            foreach (var p in paths)
            {
                if (!_cells.TryGetValue(p, out var cell)) continue;
                cell.IsHitTestVisible = false;
                var sc = new ScaleTransform(1, 1);
                cell.RenderTransformOrigin = new Point(0.5, 0.5);
                cell.RenderTransform = sc;
                sc.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(0.7, d));
                sc.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(0.7, d));
                cell.BeginAnimation(OpacityProperty, new DoubleAnimation(0, d));
            }
            var t = new DispatcherTimer { Interval = d };
            t.Tick += (s, e) => { t.Stop(); if (!_isClosed) Refresh(); };
            t.Start();
        }

        // ---- bag: undo of a remove / clear ----

        List<string> _undo;        // the bag before the last remove / clear
        int _undoCount;
        DispatcherTimer _undoTimer;

        void Remember(int count)
        {
            // Several removes in a row: one undo brings all of them back.
            if (_undo == null) { _undo = Bag.Load(_folder); _undoCount = 0; }
            _undoCount += count;
            _undoTimer?.Stop();
            _undoTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(6) };
            _undoTimer.Tick += (s, e) => { _undoTimer.Stop(); _undo = null; if (!_isClosed) Refresh(); };
            _undoTimer.Start();
        }

        // Files deleted or moved away since the bag last looked: said once, for a few seconds.
        List<string> _gone = new();
        DispatcherTimer _goneTimer;

        FrameworkElement GoneBar(Brush text, Brush hover)
        {
            var bar = new DockPanel { Margin = new Thickness(6, 8, 2, 0), Background = Brushes.Transparent };
            DockPanel.SetDock(bar, Dock.Bottom);
            bar.ToolTip = string.Join("\n", _gone);
            var ok = new Border { CornerRadius = new CornerRadius(4), Padding = new Thickness(8, 3, 8, 3), Background = Brushes.Transparent, Cursor = Cursors.Hand,
                                  Child = new TextBlock { Text = "OK", FontFamily = new FontFamily(TextFont), FontSize = 12, FontWeight = FontWeights.SemiBold, Foreground = new SolidColorBrush(AppSettings.Badge()) } };
            ok.MouseEnter += (s, e) => ok.Background = hover;
            ok.MouseLeave += (s, e) => ok.Background = Brushes.Transparent;
            ok.MouseLeftButtonUp += (s, e) => { _goneTimer?.Stop(); _gone.Clear(); Refresh(); };
            DockPanel.SetDock(ok, Dock.Right);
            bar.Children.Add(ok);
            bar.Children.Add(new TextBlock { Text = AppSettings.L($"{_gone.Count} mục không còn (file gốc đã bị xoá hoặc chuyển đi)", $"{_gone.Count} item(s) are gone (deleted or moved)"),
                                             FontFamily = new FontFamily(TextFont), FontSize = 12, Foreground = text, Opacity = 0.8, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis });
            if (_goneTimer == null)
            {
                _goneTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(8) };
                _goneTimer.Tick += (s, e) => { _goneTimer.Stop(); _gone.Clear(); if (!_isClosed) Refresh(); };
                _goneTimer.Start();
            }
            return bar;
        }

        FrameworkElement UndoBar(Brush text, Brush hover)
        {
            var bar = new DockPanel { Margin = new Thickness(6, 8, 2, 0) };
            DockPanel.SetDock(bar, Dock.Bottom);
            var undo = new Border { CornerRadius = new CornerRadius(4), Padding = new Thickness(8, 3, 8, 3), Background = Brushes.Transparent, Cursor = Cursors.Hand,
                                    Child = new TextBlock { Text = AppSettings.L("Hoàn tác", "Undo"), FontFamily = new FontFamily(TextFont), FontSize = 12, FontWeight = FontWeights.SemiBold,
                                                            Foreground = new SolidColorBrush(AppSettings.Badge()) } };
            undo.MouseEnter += (s, e) => undo.Background = hover;
            undo.MouseLeave += (s, e) => undo.Background = Brushes.Transparent;
            undo.MouseLeftButtonUp += (s, e) =>
            {
                _undoTimer?.Stop();
                Bag.Restore(_folder, _undo);
                _undo = null;
                Refresh();
            };
            DockPanel.SetDock(undo, Dock.Right);
            bar.Children.Add(undo);
            bar.Children.Add(new TextBlock { Text = AppSettings.L($"Đã bỏ {_undoCount} mục khỏi bag", $"Took {_undoCount} item(s) out of the bag"), FontFamily = new FontFamily(TextFont),
                                             FontSize = 12, Foreground = text, Opacity = 0.8, VerticalAlignment = VerticalAlignment.Center });
            return bar;
        }

        // The bag: a small round x at the cell's corner, shown on hover; takes the item out of the bag only.
        void AddRemoveButton(Border cell, string path, Brush text)
        {
            var x = new Border
            {
                Width = 18, Height = 18, CornerRadius = new CornerRadius(9), Cursor = Cursors.Hand, Visibility = Visibility.Hidden,
                HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = AppSettings.Current.StackList ? VerticalAlignment.Center : VerticalAlignment.Top,
                Margin = new Thickness(0, AppSettings.Current.StackList ? 0 : -4, -2, 0),
                Background = new SolidColorBrush(_light ? Color.FromArgb(0xE6, 0xF2, 0xF2, 0xF2) : Color.FromArgb(0xE6, 0x45, 0x45, 0x45)),
                ToolTip = AppSettings.L("Bỏ khỏi bag", "Remove from bag"),
                Child = new TextBlock { Text = "\uE711", FontFamily = new FontFamily(Glyphs), FontSize = 9, Foreground = text,
                                        HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center },
            };
            x.MouseLeftButtonDown += (s, e) => e.Handled = true; // not a click / drag of the item
            x.MouseLeftButtonUp += (s, e) => { e.Handled = true; RemoveFromBag(new List<string> { path }); };
            var g = new Grid();
            var inner = cell.Child;
            cell.Child = null;
            g.Children.Add(inner);
            g.Children.Add(x);
            cell.Child = g;
            cell.MouseEnter += (s, e) => x.Visibility = Visibility.Visible;
            cell.MouseLeave += (s, e) => x.Visibility = Visibility.Hidden;
        }

        async void DeleteSelected()
        {
            await Shell.FileOp(Shell.FO_DELETE, Selected(), null, Shell.FOF_ALLOWUNDO);
            if (_isClosed) return;
            if (_fan) Close(); else Refresh();
        }

        // Grid / list: the name turns into a text box (Enter keeps, Esc cancels), the name part selected, like Explorer.
        // The bag's name, edited in place in the header (Bag.Rename; the folder stays).
        void RenameBag(TextBlock label)
        {
            if (_renaming || label.Parent is not Panel panel) return;
            _renaming = true;
            string old = Bag.NameOf(_folder);
            int at = panel.Children.IndexOf(label);
            // Windows 11 text box: soft fill, rounded, accent line at the bottom, in the popup's own colours.
            bool dark = label.Foreground is SolidColorBrush fg && fg.Color.R > 128;
            var a = AppSettings.Accent();
            string accent = $"#{a.R:X2}{a.G:X2}{a.B:X2}";
            var box = new TextBox
            {
                Text = old, FontFamily = label.FontFamily, FontSize = label.FontSize, FontWeight = label.FontWeight, Margin = new Thickness(-9, 0, 8, 0),
                VerticalAlignment = VerticalAlignment.Center, MinWidth = 140, Foreground = label.Foreground, CaretBrush = label.Foreground,
                SelectionBrush = new SolidColorBrush(a), Padding = new Thickness(8, 3, 8, 4),
                Template = (ControlTemplate)System.Windows.Markup.XamlReader.Parse($@"
<ControlTemplate TargetType='TextBox' xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' xmlns:x='http://schemas.microsoft.com/winfx/2006/xaml'>
  <Border CornerRadius='5' Background='{(dark ? "#22FFFFFF" : "#CCFFFFFF")}' BorderBrush='{(dark ? "#1AFFFFFF" : "#14000000")}' BorderThickness='1'>
    <Grid>
      <ScrollViewer x:Name='PART_ContentHost' Margin='{{TemplateBinding Padding}}' VerticalAlignment='Center'/>
      <Border Height='2' VerticalAlignment='Bottom' Margin='1,0,1,-1' CornerRadius='0,0,4,4' Background='{accent}'/>
    </Grid>
  </Border>
</ControlTemplate>"),
            };
            DockPanel.SetDock(box, DockPanel.GetDock(label));
            panel.Children.RemoveAt(at);
            panel.Children.Insert(at, box);
            bool done = false;
            void Finish(bool commit)
            {
                if (done) return;
                string name = box.Text.Trim();
                if (commit && name != old && Bag.BadName(name, _folder) is string bad)
                {
                    box.ToolTip = new ToolTip { Content = bad, IsOpen = true, PlacementTarget = box };
                    box.Focus();
                    return;
                }
                done = true;
                _renaming = false;
                if (box.ToolTip is ToolTip t) t.IsOpen = false;
                panel.Children.Remove(box);
                panel.Children.Insert(at, label);
                Keyboard.Focus(_root);
                if (!commit || name == old) return;
                Bag.Rename(_folder, name);
                Title = name;
                if (!_isClosed) Refresh();
            }
            box.PreviewKeyDown += (s, e) =>
            {
                if (e.Key == Key.Enter) { Finish(true); e.Handled = true; }
                else if (e.Key == Key.Escape) { Finish(false); e.Handled = true; }
            };
            box.LostKeyboardFocus += (s, e) => Finish(false);
            Dispatcher.BeginInvoke(DispatcherPriority.Input, () => { box.Focus(); box.SelectAll(); });
        }

        void StartRename(string path, TextBlock label, double width)
        {
            if (_renaming || label.Parent is not Panel panel) return;
            _renaming = true;
            string old = Path.GetFileName(path.TrimEnd(Path.DirectorySeparatorChar));
            int at = panel.Children.IndexOf(label);
            var box = new TextBox
            {
                Text = old, FontFamily = label.FontFamily, FontSize = label.FontSize, Width = width, Margin = label.Margin,
                TextAlignment = label.TextAlignment, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center,
            };
            panel.Children.RemoveAt(at);
            panel.Children.Insert(at, box);
            bool done = false;
            async void Finish(bool commit)
            {
                if (done) return;
                done = true;
                _renaming = false;
                panel.Children.Remove(box);
                panel.Children.Insert(at, label);
                Keyboard.Focus(_root);
                if (_groupDirty) { _groupDirty = false; Refresh(); }
                string name = box.Text.Trim();
                if (!commit || name.Length == 0 || name == old || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || name.Trim('.').Length == 0) return;
                await Shell.FileOp(Shell.FO_RENAME, new[] { path }, Path.Combine(Path.GetDirectoryName(path.TrimEnd(Path.DirectorySeparatorChar)), name), Shell.FOF_ALLOWUNDO);
                if (!_isClosed && !_group) Refresh(); // group: the desktop's rescan sends the new name
            }
            box.PreviewKeyDown += (s, e) =>
            {
                if (e.Key == Key.Enter) { Finish(true); e.Handled = true; }
                else if (e.Key == Key.Escape) { Finish(false); e.Handled = true; }
            };
            box.LostKeyboardFocus += (s, e) => Finish(true);
            Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
            {
                box.Focus();
                box.Select(0, Directory.Exists(path) ? old.Length : Path.GetFileNameWithoutExtension(old).Length);
            });
        }

        // A folder in the popup takes files dragged onto it (move on the same drive, copy across drives; Ctrl copies).
        void DropInto(FrameworkElement el, string folder, Action<bool> highlight)
        {
            el.AllowDrop = true;
            bool bag = Bag.Is(folder);
            DragDropEffects Effect(DragEventArgs e)
            {
                if (e.Data.GetData(DataFormats.FileDrop) is not string[] files || files.Length == 0) return DragDropEffects.None;
                if (bag) return _order.Count > 0 && files.All(f => _order.Contains(f.TrimEnd('\\'), StringComparer.OrdinalIgnoreCase)) ? DragDropEffects.None : DragDropEffects.Link;
                foreach (var f in files)
                    if (Same(f, folder) || Same(Path.GetDirectoryName(f) ?? "", folder) || folder.StartsWith(f.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase)) return DragDropEffects.None;
                bool copy = (e.KeyStates & DragDropKeyStates.ControlKey) != 0 || Bag.WantsCopy(e.Data, e.KeyStates) || !string.Equals(Path.GetPathRoot(files[0]), Path.GetPathRoot(folder), StringComparison.OrdinalIgnoreCase);
                return copy ? DragDropEffects.Copy : DragDropEffects.Move;
            }
            el.DragEnter += (s, e) => { e.Effects = Effect(e); highlight(e.Effects != DragDropEffects.None); e.Handled = true; };
            el.DragOver += (s, e) => { e.Effects = Effect(e); e.Handled = true; };
            el.DragLeave += (s, e) => highlight(false);
            el.Drop += async (s, e) =>
            {
                highlight(false);
                var effect = Effect(e);
                if (effect == DragDropEffects.None) return;
                e.Effects = effect;
                e.Handled = true;
                _droppedInside = _dragging; // our own drag: stay open after DoDragDrop returns
                var files = (string[])e.Data.GetData(DataFormats.FileDrop);
                if (bag)
                {
                    _popIn = new HashSet<string>(files.Select(f => f.TrimEnd('\\')).Where(f => !_order.Contains(f, StringComparer.OrdinalIgnoreCase)), StringComparer.OrdinalIgnoreCase);
                    Bag.Add(folder, files);
                    Refresh();
                    _popIn = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    return;
                }
                await Shell.FileOp(effect == DragDropEffects.Copy ? Shell.FO_COPY : Shell.FO_MOVE, files, folder, Shell.FOF_ALLOWUNDO);
                if (_isClosed) return;
                if (_fan) { Close(); return; } // the fan is laid out once; the grid refreshes in place
                Refresh();
            };
        }

        /// Files dropped on a stack's taskbar button (passed on by the launcher): into that folder, like a drop on a folder.
        // Only a folder that has a taskbar stack (or is a bag) takes files from outside: nothing else may be written to by a message.
        static bool IsOurStack(string folder) => Bag.Is(folder) || StackNotify._buttonOf.ContainsKey(folder.TrimEnd('\\'));

        public static void DropOnStack(string folder, string[] files)
        {
            if (Bag.Is(folder)) { Bag.Add(folder, files); return; } // "Send to > <bag>"
            bool copy = files.Length > 0 && !string.Equals(Path.GetPathRoot(files[0]), Path.GetPathRoot(folder), StringComparison.OrdinalIgnoreCase);
            _ = Shell.FileOp(copy ? Shell.FO_COPY : Shell.FO_MOVE, files, folder, Shell.FOF_ALLOWUNDO);
        }

        static void Run(string path)
        {
            try { Process.Start(new ProcessStartInfo(path) { UseShellExecute = true }); }
            catch (Exception ex) { MessageBox.Show(ex.Message, "Desktop Stacks"); }
        }

        void ShowMenu(string path, Point p)
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            var paths = _sel.Count > 1 && _sel.Contains(path) ? Selected() : new List<string> { path };
            bool multi = paths.Count > 1;
            bool isFolder = Directory.Exists(path);
            void Verb(string v) => Shell.InvokeVerb(hwnd, paths, v);
            var row = new List<RowButton>
            {
                new("\uE8C6", AppSettings.L("Cắt", "Cut"), () => { MainWindow.CopyToClipboard(paths, cut: true); Close(); }),
                new("\uE8C8", AppSettings.L("Sao chép", "Copy"), () => { MainWindow.CopyToClipboard(paths, cut: false); Close(); }),
                _bag ? new("\uE711", AppSettings.L("Bỏ khỏi bag", "Remove from bag"), () => RemoveFromBag(paths))
                     : new("\uE74D", AppSettings.L("Xoá", "Delete"), () => { Shell.FileOp(Shell.FO_DELETE, paths, null, Shell.FOF_ALLOWUNDO); Close(); }),
            };
            if (!multi && _rename.TryGetValue(path, out var rename))
                row.Insert(2, new("", AppSettings.L("Đổi tên", "Rename"), () => Dispatcher.BeginInvoke(rename)));
            var items = new List<MenuItemSpec>
            {
                new() { Glyph = "\uE8E5", Text = AppSettings.L("Mở", "Open"), Run = () => { foreach (var x in paths) Run(x); Close(); } },
            };
            if (!isFolder && !multi)
                items.Add(new() { Glyph = "\uE7AC", Text = AppSettings.L("Mở bằng", "Open with"), Sub = () =>
                {
                    var apps = Shell.OpenWithApps(path).Select(a => new MenuItemSpec { Icon = a.Icon, Text = a.Name, Run = () => { a.Open(path); Close(); } }).ToList();
                    if (apps.Count > 0) apps.Add(null);
                    apps.Add(new MenuItemSpec { Text = AppSettings.L("Chọn ứng dụng khác", "Choose another app"), Run = () => Verb("openas") });
                    return apps;
                } });
            items.Add(new() { Glyph = "\uE62F", Text = AppSettings.L("Sao chép đường dẫn", "Copy as path"), Run = () => { Verb("copyaspath"); Close(); } });
            if (isFolder) items.Add(new() { Glyph = "\uE75B", Text = AppSettings.L("Tạo stack cho taskbar", "Make taskbar stack"), Run = () => { Close(); MakeShortcut(path); } });
            if (_bag)
            {
                if (!multi) items.Add(new() { Glyph = "\uE838", Text = AppSettings.L("Mở vị trí file", "Open file location"), Run = () =>
                {
                    if (!path.Contains('"')) System.Diagnostics.Process.Start("explorer.exe", $"/select,\"{path}\"");
                    Close();
                } });
                items.Add(new() { Glyph = "\uE711", Text = AppSettings.L("Bỏ khỏi bag", "Remove from bag"), Shortcut = "Del", Run = () => RemoveFromBag(paths) });
                items.Add(new() { Glyph = "\uE74D", Text = AppSettings.L("Xoá file gốc (vào Thùng rác)", "Delete the files (Recycle Bin)"), Run = () => { Shell.FileOp(Shell.FO_DELETE, paths, null, Shell.FOF_ALLOWUNDO); Close(); } });
            }
            else if (Bag.AddMenu(paths, Close) is MenuItemSpec toBag) items.Add(toBag);
            items.Add(null);
            items.Add(new() { Glyph = "\uE946", Text = AppSettings.L("Thuộc tính", "Properties"), Run = () => Verb("properties") });
            items.Add(null);
            items.Add(new() { Glyph = "\uE712", Text = AppSettings.L("Thêm tuỳ chọn", "Show more options"), Run = () =>
            {
                var pt = _root.PointToScreen(p);
                Shell.ShowContextMenu(hwnd, paths, (int)pt.X, (int)pt.Y, false);
            } });
            Win11Menu.Show(_root, p, row, items);
        }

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
        [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);
        static void Cloak(IntPtr hwnd, bool on) { int v = on ? 1 : 0; DwmSetWindowAttribute(hwnd, 13 /*DWMWA_CLOAK*/, ref v, 4); }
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
