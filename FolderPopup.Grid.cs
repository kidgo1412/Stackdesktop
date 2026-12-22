using System;
using System.Collections.Generic;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace DesktopStacks
{
    /// The grid / list layout and its open animation.
    partial class FolderPopup
    {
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
    }
}
