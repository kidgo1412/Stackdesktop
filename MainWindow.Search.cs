using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;

namespace DesktopStacks
{
    // The search panel (Settings > Desktop > Type-to-search style): every match of the typed text, whatever stack it is in.
    // Typed text: words must all be in the name; ":xlsx" keeps that extension, ":folder" keeps that kind.
    partial class MainWindow
    {
        // "Select on desktop" only exists with spread stacks; panel / auto stacks always search in the search panel.
        static bool SearchPanelOn => S.StackOpen != 0 || S.SearchStyle == 1;

        Popup _spBox;
        StackPanel _spRows;
        ScrollViewer _spScroll;
        List<DItem> _spItems = new();
        readonly List<string> _spTerms = new();
        readonly List<Border> _spHosts = new();
        readonly List<StackPanel> _spButtons = new();
        readonly HashSet<int> _spSet = new(); // selected rows
        bool _spRecent;
        List<DItem> _spDeep = new();          // files inside the desktop folders (Settings > search inside folders)
        DateTime _spDeepAt = DateTime.MinValue;
        bool _spDeepBusy;
        const int SpDeepMax = 5000, SpDeepShow = 100;

        // Indexes the desktop folders in the background (at most SpDeepMax entries); re-run when it is older than 30 s.
        void SpDeepIndex()
        {
            if (_spDeepBusy || (DateTime.Now - _spDeepAt).TotalSeconds < 30) return;
            _spDeepBusy = true;
            var roots = _items.Where(i => Directory.Exists(i.Path)).Select(i => i.Path).ToList();
            System.Threading.Tasks.Task.Run(() =>
            {
                var list = new List<DItem>();
                var opt = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.Hidden | FileAttributes.System, ReturnSpecialDirectories = false };
                foreach (var root in roots)
                {
                    try
                    {
                        foreach (var f in new DirectoryInfo(root).EnumerateFileSystemInfos("*", opt))
                        {
                            list.Add(new DItem(f.FullName, f.Name, Kinds.Of(f), f.LastWriteTimeUtc.Ticks, f.CreationTimeUtc.Ticks, f is FileInfo fi ? fi.Length : 0));
                            if (list.Count >= SpDeepMax) break;
                        }
                    }
                    catch (Exception) { }
                    if (list.Count >= SpDeepMax) break;
                }
                Dispatcher.BeginInvoke(() =>
                {
                    _spDeep = list; _spDeepAt = DateTime.Now; _spDeepBusy = false;
                    if (_typed.Length > 0 && _typedBox is { IsOpen: true } && SearchPanelOn) UpdateSearchPanel(); // results that were not ready
                });
            });
        }
        int _spSel, _spAnchor, _spHover = -1;
        int _spDownIdx = -1;
        Point _spDownPt;
        bool _spDragging;
        const double SpRow = 52;
        readonly System.Windows.Threading.DispatcherTimer _spBarTimer = new() { Interval = TimeSpan.FromSeconds(1) };

        // Thin scrollbar that only shows while the mouse is over the list or it scrolls.
        Style SpScrollStyle() => (Style)System.Windows.Markup.XamlReader.Parse($@"
<Style TargetType='ScrollBar' xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' xmlns:x='http://schemas.microsoft.com/winfx/2006/xaml'>
  <Setter Property='Width' Value='6'/>
  <Setter Property='MinWidth' Value='6'/>
  <Setter Property='Margin' Value='2,0,0,0'/>
  <Setter Property='Opacity' Value='0'/>
  <Setter Property='Template'>
    <Setter.Value>
      <ControlTemplate TargetType='ScrollBar'>
        <Track x:Name='PART_Track' IsDirectionReversed='True'>
          <Track.Thumb>
            <Thumb>
              <Thumb.Template>
                <ControlTemplate TargetType='Thumb'><Border CornerRadius='3' Background='{(Win11Menu.IsLight() ? "#66000000" : "#77FFFFFF")}'/></ControlTemplate>
              </Thumb.Template>
            </Thumb>
          </Track.Thumb>
        </Track>
      </ControlTemplate>
    </Setter.Value>
  </Setter>
</Style>");

        void SpBar(double to)
        {
            _spScroll.ApplyTemplate();
            if (_spScroll.Template.FindName("PART_VerticalScrollBar", _spScroll) is ScrollBar bar)
                bar.BeginAnimation(OpacityProperty, new System.Windows.Media.Animation.DoubleAnimation(to, TimeSpan.FromMilliseconds(to > 0 ? 100 : 300)));
        }
        static double SpW => Math.Min(S.SearchWidth, 900);
        double SpMaxRows => Math.Max(3, Math.Min(S.SearchRows, Math.Floor((ActualHeight - 44 - 12 - 8 - 24) / SpRow))); // never taller than the screen

        // Actions shown as icons at the end of a row (Settings picks which). Bit = AppSettings.SearchActions.
        record SpAct(int Bit, string Glyph, string Tip, Action<List<DItem>> Run, Func<List<DItem>, bool> Ok);

        // A file inside a desktop folder (not directly on the desktop)
        bool IsInside(DItem i) => !_dirs.Contains(System.IO.Path.GetDirectoryName(i.Path), StringComparer.OrdinalIgnoreCase);

        static bool IsDir(DItem i) => Directory.Exists(i.Path);

        List<SpAct> SpActs() => new()
        {
            new(1, "\uE7EF", AppSettings.L("Chạy với quyền quản trị", "Run as administrator"), l => { foreach (var i in l) RunAs(i.Path); },
                l => l.All(i => System.IO.Path.GetExtension(i.Path).ToLowerInvariant() is ".exe" or ".lnk" or ".bat" or ".cmd" or ".msi")),
            new(2, "\uE838", AppSettings.L("Mở vị trí file", "Open file location"), l => { foreach (var i in l.Take(6)) OpenLocation(i.Path); }, null),
            new(4, "\uE756", AppSettings.L("Mở trong Terminal", "Open in Terminal"), l => OpenTerminal(l[0].Path), null),
            new(8, "\uE8C8", AppSettings.L("Sao chép đường dẫn", "Copy as path"), l => Shell.InvokeVerb(Hwnd, l.Select(i => i.Path).ToList(), "copyaspath"), null),
            new(16, "\uE74D", AppSettings.L("Xoá (Thùng rác)", "Delete (Recycle Bin)"), SpDelete, null),
            new(32, "\uE946", AppSettings.L("Thuộc tính", "Properties"), l => Shell.InvokeVerb(Hwnd, l.Select(i => i.Path).ToList(), "properties"), null),
        };

        static void RunAs(string path)
        {
            try { Process.Start(new ProcessStartInfo(path) { UseShellExecute = true, Verb = "runas" }); }
            catch (System.ComponentModel.Win32Exception) { } // the user declined the UAC prompt
            catch (Exception ex) { MessageBox.Show(ex.Message, "Desktop Stacks"); }
        }

        static void OpenLocation(string path)
        {
            if (path.Contains('"')) return; // a quote would end the argument
            try { Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true }); }
            catch (Exception ex) { MessageBox.Show(ex.Message, "Desktop Stacks"); }
        }

        static void OpenTerminal(string path)
        {
            string dir = Directory.Exists(path) ? path : System.IO.Path.GetDirectoryName(path);
            if (string.IsNullOrEmpty(dir)) return;
            dir = dir.TrimEnd('\\');
            if (dir.Contains('"')) return;
            try { Process.Start(new ProcessStartInfo("wt.exe", $"-d \"{dir}\"") { UseShellExecute = true }); }
            catch (Exception)
            {
                try { Process.Start(new ProcessStartInfo("cmd.exe", $"/k cd /d \"{dir}\"") { UseShellExecute = true }); }
                catch (Exception ex) { MessageBox.Show(ex.Message, "Desktop Stacks"); }
            }
        }

        async void SpDelete(List<DItem> list)
        {
            var paths = list.Select(i => i.Path).ToList();
            await Shell.FileOp(Shell.FO_DELETE, paths, null, Shell.FOF_ALLOWUNDO);
            _spItems.RemoveAll(i => paths.Contains(i.Path) && !File.Exists(i.Path) && !Directory.Exists(i.Path));
            if (_spItems.Count == 0) { EndTyped(); return; }
            _spSet.Clear(); _spSet.Add(0); _spSel = _spAnchor = 0; _spHover = -1;
            SpBuildRows();
            SpResize();
            ShowTyped(AppSettings.L($"{_spItems.Count} tệp", $"{_spItems.Count} files"));
        }

        void UpdateSearchPanel()
        {
            if (_typed.Trim().Length == 0) { if (_spBox != null) _spBox.IsOpen = false; ShowTyped(""); return; }
            var cmp = System.Globalization.CultureInfo.CurrentCulture.CompareInfo;
            const System.Globalization.CompareOptions Loose = System.Globalization.CompareOptions.IgnoreCase | System.Globalization.CompareOptions.IgnoreNonSpace;
            _spTerms.Clear();
            var kinds = new List<string>();
            foreach (var tok in _typed.Trim() == ":" ? Array.Empty<string>() : _typed.Split(' ', StringSplitOptions.RemoveEmptyEntries))
                if (tok.Length > 1 && tok[0] == ':') kinds.Add(tok[1..]);
                else _spTerms.Add(tok);

            var all = Kinds.Groups.SelectMany(k => Sorted(_items.Where(i => Kinds.GroupOf(i) == k))).ToList();
            bool Match(DItem i)
            {
                // ":xlsx" = that extension, ":folder" / ":spread" = that kind
                if (kinds.Count > 0)
                {
                    string g = Kinds.GroupOf(i), label = Kinds.Label(g), ext = System.IO.Path.GetExtension(i.Name).TrimStart('.');
                    foreach (var k in kinds) if (!ext.StartsWith(k, StringComparison.OrdinalIgnoreCase) && cmp.IndexOf(g, k, Loose) < 0 && cmp.IndexOf(label, k, Loose) < 0) return false;
                }
                foreach (var t in _spTerms) if (cmp.IndexOf(i.Name, t, Loose) < 0) return false;
                return true;
            }
            // A lone ":" lists the most recently changed files on the desktop
            _spRecent = _typed.Trim() == ":";
            var found = _spRecent ? all.OrderByDescending(i => i.Stamp).Take(20).ToList() : all.Where(Match).ToList();
            if (S.SearchInFolders && !_spRecent)
            {
                SpDeepIndex();
                found.AddRange(_spDeep.Where(Match).Take(SpDeepShow)); // after the desktop's own files
            }
            // Names that start with the first word come first
            // (desktop files before files inside folders)
            _spItems = _spTerms.Count == 0 ? found
                : found.Where(i => !IsInside(i) && cmp.IsPrefix(i.Name, _spTerms[0], Loose)).Concat(found.Where(i => !IsInside(i) && !cmp.IsPrefix(i.Name, _spTerms[0], Loose)))
                    .Concat(found.Where(IsInside).OrderByDescending(i => cmp.IsPrefix(i.Name, _spTerms[0], Loose))).ToList();
            ShowTyped(_spItems.Count == 0 ? AppSettings.L("không thấy", "no match") : AppSettings.L($"{_spItems.Count} tệp", $"{_spItems.Count} files"));
            if (_spItems.Count == 0) { if (_spBox != null) _spBox.IsOpen = false; return; }

            if (_spBox == null)
            {
                _spRows = new StackPanel();
                _spScroll = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = _spRows, Margin = new Thickness(6) };
                _spScroll.Resources[typeof(ScrollBar)] = SpScrollStyle();
                _spScroll.MouseEnter += (s, e) => SpBar(1);
                _spScroll.MouseLeave += (s, e) => SpBar(0);
                _spScroll.ScrollChanged += (s, e) => { if (e.VerticalChange != 0) { SpBar(1); _spBarTimer.Stop(); _spBarTimer.Start(); } };
                _spBarTimer.Tick += (s, e) => { _spBarTimer.Stop(); if (!_spScroll.IsMouseOver) SpBar(0); };
                var border = new Border { Background = Brushes.Transparent, Child = _spScroll };
                border.MouseMove += (s, e) => { _typedEnd.Stop(); _typedEnd.Start(); };
                _spBox = new Popup { Placement = PlacementMode.Relative, PlacementTarget = _canvas, StaysOpen = true, Child = border };
                System.Windows.Documents.TextElement.SetFontFamily(border, new FontFamily("Segoe UI Variable Text, Segoe UI"));
                _spBox.Opened += (s, e) => Win11Menu.Acrylic(_spBox);
            }
            _spSet.Clear(); _spSet.Add(0); _spSel = _spAnchor = 0; _spHover = -1;
            SpBuildRows();
            SpResize();
            _spScroll.ScrollToTop();
            _spBox.IsOpen = true;
        }

        void SpResize()
        {
            double h = Math.Min(_spItems.Count, SpMaxRows) * SpRow + 12;
            ((FrameworkElement)_spScroll.Parent).Width = SpW;
            _spScroll.Height = h - 12;
            _spBox.HorizontalOffset = (ActualWidth - SpW) / 2;
            _spBox.VerticalOffset = S.SearchTop ? 12 + 44 + 8 : ActualHeight - 44 - 12 - 8 - h;
        }

        // Name with the typed words in bold.
        TextBlock SpName(string name, Brush fg)
        {
            var tb = new TextBlock { Foreground = fg, FontSize = 15, TextTrimming = TextTrimming.CharacterEllipsis };
            var cmp = System.Globalization.CultureInfo.CurrentCulture.CompareInfo;
            var marks = new List<(int s, int e)>();
            foreach (var t in _spTerms)
            {
                int at = cmp.IndexOf(name.AsSpan(), t.AsSpan(), System.Globalization.CompareOptions.IgnoreCase | System.Globalization.CompareOptions.IgnoreNonSpace, out int len);
                if (at >= 0 && len > 0) marks.Add((at, at + len));
            }
            marks.Sort();
            int pos = 0;
            foreach (var (s, e) in marks)
            {
                if (e <= pos) continue;
                int from = Math.Max(s, pos);
                if (from > pos) tb.Inlines.Add(new System.Windows.Documents.Run(name[pos..from]));
                tb.Inlines.Add(new System.Windows.Documents.Run(name[from..e]) { FontWeight = FontWeights.Bold });
                pos = e;
            }
            if (pos < name.Length) tb.Inlines.Add(new System.Windows.Documents.Run(name[pos..]));
            return tb;
        }

        void SpBuildRows()
        {
            var fg = Win11Menu.IsLight() ? Brushes.Black : Brushes.White;
            var acts = SpActs().Where(a => (S.SearchActions & a.Bit) != 0).ToList();
            _spRows.Children.Clear(); _spHosts.Clear(); _spButtons.Clear();
            for (int n = 0; n < _spItems.Count; n++)
            {
                int idx = n;
                var it = _spItems[n];
                var img = new Image { Width = 28, Height = 28, Margin = new Thickness(8, 0, 12, 0), Source = IconOf(it) };
                var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
                text.Children.Add(SpName(it.Name, fg));
                text.Children.Add(new TextBlock { Text = Kinds.Label(Kinds.GroupOf(it)) + (_spRecent ? "  ·  " + new DateTime(it.Stamp, DateTimeKind.Utc).ToLocalTime().ToString("g") : IsInside(it) ? "  ·  " + System.IO.Path.GetRelativePath(UserDesktop, System.IO.Path.GetDirectoryName(it.Path)) : ""), Foreground = fg, Opacity = 0.55, FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis });
                var buttons = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Visibility = Visibility.Collapsed };
                foreach (var a in acts)
                {
                    var act = a;
                    var glyph = new TextBlock { Text = act.Glyph, FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"), FontSize = 15, Foreground = fg, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
                    var btn = new Border { Width = 34, Height = 34, CornerRadius = new CornerRadius(6), Background = Brushes.Transparent, Child = glyph, ToolTip = act.Tip, Tag = act };
                    btn.MouseEnter += (s, e) => btn.Background = new SolidColorBrush(Color.FromArgb(40, 128, 128, 128));
                    btn.MouseLeave += (s, e) => btn.Background = Brushes.Transparent;
                    btn.MouseLeftButtonDown += (s, e) => e.Handled = true;
                    btn.MouseLeftButtonUp += (s, e) =>
                    {
                        e.Handled = true;
                        var list = SpTargets(idx);
                        if (act.Ok != null && !act.Ok(list)) return;
                        act.Run(list);
                        if (act.Bit != 16) EndTyped();
                    };
                    buttons.Children.Add(btn);
                }
                var row = new DockPanel { Height = SpRow };
                DockPanel.SetDock(img, Dock.Left); DockPanel.SetDock(buttons, Dock.Right);
                row.Children.Add(img); row.Children.Add(buttons); row.Children.Add(text);
                var host = new Border { CornerRadius = new CornerRadius(6), Child = row, Background = Brushes.Transparent, ToolTip = it.Path };
                host.MouseEnter += (s, e) => { _spHover = idx; SpPaint(); };
                host.MouseLeave += (s, e) => { if (_spHover == idx) _spHover = -1; SpPaint(); };
                host.MouseLeftButtonDown += (s, e) => { _spDownIdx = idx; _spDownPt = e.GetPosition(_spRows); _spDragging = false; };
                host.MouseMove += (s, e) => SpMaybeDrag(host, idx, e);
                host.MouseLeftButtonUp += (s, e) => SpClick(idx);
                host.MouseRightButtonUp += (s, e) => { SpMenu(idx); e.Handled = true; };
                _spRows.Children.Add(host);
                _spHosts.Add(host);
                _spButtons.Add(buttons);
            }
            SpPaint();
        }

        // Rows an action applies to: the selected rows when this row is one of them, else just this row.
        List<DItem> SpTargets(int idx) =>
            (_spSet.Contains(idx) ? _spSet.OrderBy(i => i) : new[] { idx }.AsEnumerable()).Where(i => i < _spItems.Count).Select(i => _spItems[i]).ToList();

        void SpPaint(bool scroll = false)
        {
            var c = AppSettings.Accent();
            bool light = Win11Menu.IsLight();
            for (int n = 0; n < _spHosts.Count; n++)
            {
                _spHosts[n].Background = _spSet.Contains(n) ? new SolidColorBrush(Color.FromArgb(70, c.R, c.G, c.B))
                    : n == _spHover ? new SolidColorBrush(light ? Color.FromArgb(15, 0, 0, 0) : Color.FromArgb(22, 255, 255, 255)) : Brushes.Transparent;
                var acts = _spButtons[n];
                acts.Visibility = n == _spHover || _spHover < 0 && n == _spSel ? Visibility.Visible : Visibility.Collapsed;
                foreach (Border b in acts.Children) b.Visibility = ((SpAct)b.Tag).Ok == null || ((SpAct)b.Tag).Ok(SpTargets(n)) ? Visibility.Visible : Visibility.Collapsed;
            }
            if (scroll && _spSel < _spHosts.Count) _spHosts[_spSel].BringIntoView();
            _typedEnd.Stop(); _typedEnd.Start();
        }

        // Click: Ctrl toggles, Shift extends, a plain click opens the file.
        void SpClick(int idx)
        {
            bool down = _spDownIdx == idx && !_spDragging;
            _spDownIdx = -1;
            if (!down) return;
            var mod = Keyboard.Modifiers;
            if (mod.HasFlag(ModifierKeys.Control))
            {
                if (!_spSet.Remove(idx)) _spSet.Add(idx);
                if (_spSet.Count == 0) _spSet.Add(idx);
                _spSel = _spAnchor = idx;
                SpPaint();
            }
            else if (mod.HasFlag(ModifierKeys.Shift)) { SpSelectTo(idx, false); }
            else { var path = _spItems[idx].Path; EndTyped(); Open(new[] { path }); }
        }

        void SpSelectTo(int idx, bool scroll)
        {
            _spSet.Clear();
            for (int i = Math.Min(_spAnchor, idx); i <= Math.Max(_spAnchor, idx); i++) _spSet.Add(i);
            _spSel = idx;
            SpPaint(scroll);
        }

        void SpMaybeDrag(Border host, int idx, MouseEventArgs e)
        {
            if (e.LeftButton != MouseButtonState.Pressed || _spDownIdx != idx || _spDragging) return;
            var d = e.GetPosition(_spRows) - _spDownPt;
            if (Math.Abs(d.X) < SystemParameters.MinimumHorizontalDragDistance && Math.Abs(d.Y) < SystemParameters.MinimumVerticalDragDistance) return;
            _spDragging = true;
            if (!_spSet.Contains(idx)) { _spSet.Clear(); _spSet.Add(idx); _spSel = _spAnchor = idx; SpPaint(); }
            var paths = SpTargets(idx).Select(i => i.Path).ToArray();
            DragDrop.DoDragDrop(host, new DataObject(DataFormats.FileDrop, paths), DragDropEffects.Copy | DragDropEffects.Move | DragDropEffects.Link);
            _spDownIdx = -1;
        }

        void SpMove(int d, bool extend)
        {
            int n = _spItems.Count;
            if (n == 0) return;
            int to = (_spSel + d + n) % n;
            if (extend) { SpSelectTo(to, true); return; }
            _spSet.Clear(); _spSet.Add(to); _spSel = _spAnchor = to;
            SpPaint(true);
        }

        // Keys while the panel is open; true = handled.
        bool HandleSearchKey(KeyEventArgs e)
        {
            var mod = Keyboard.Modifiers;
            bool ctrl = mod.HasFlag(ModifierKeys.Control), shift = mod.HasFlag(ModifierKeys.Shift), alt = mod.HasFlag(ModifierKeys.Alt);
            var key = e.Key == Key.System ? e.SystemKey : e.Key;
            var list = SpTargets(_spSel);
            void Run(int bit) { var a = SpActs().First(x => x.Bit == bit); if (a.Ok != null && !a.Ok(list)) return; a.Run(list); if (bit != 16) EndTyped(); }
            switch (key)
            {
                case Key.Up when !ctrl && !alt: SpMove(-1, shift); return true;
                case Key.Down when !ctrl && !alt: SpMove(1, shift); return true;
                case Key.Enter when alt: Run(32); return true;
                case Key.Enter when ctrl && shift: Run(4); return true;
                case Key.Enter when ctrl: Run(2); return true;
                case Key.Enter: { var paths = list.Select(i => i.Path).ToList(); EndTyped(); Open(paths); return true; }
                case Key.Delete when !ctrl && !alt: Run(16); return true;
                case Key.C when ctrl && shift: Run(8); return true;
                case Key.A when ctrl && !shift && !alt:
                    _spSet.Clear(); for (int i = 0; i < _spItems.Count; i++) _spSet.Add(i);
                    _spAnchor = 0; SpPaint(); return true;
            }
            return false;
        }

        // Right-click: the Windows 11 style menu, like on a desktop file.
        void SpMenu(int idx)
        {
            if (!_spSet.Contains(idx)) { _spSet.Clear(); _spSet.Add(idx); _spSel = _spAnchor = idx; SpPaint(); }
            var list = SpTargets(idx);
            var paths = list.Select(i => i.Path).ToList();
            bool multi = paths.Count > 1;
            string first = paths[0];
            bool isFolder = !multi && Directory.Exists(first);
            var row = new List<RowButton>
            {
                new("\uE8C6", AppSettings.L("Cắt", "Cut"), () => { CopyToClipboard(paths, cut: true); EndTyped(); }),
                new("\uE8C8", AppSettings.L("Sao chép", "Copy"), () => { CopyToClipboard(paths, cut: false); EndTyped(); }),
                new("\uE74D", AppSettings.L("Xoá", "Delete"), () => SpDelete(list)),
            };
            if (!isFolder) row.Insert(2, new("\uE72D", AppSettings.L("Chia sẻ", "Share"), () => { Shell.InvokeVerb(Hwnd, paths, "Windows.ModernShare"); EndTyped(); }));
            var items = new List<MenuItemSpec>
            {
                new() { Glyph = "\uE8E5", Text = AppSettings.L("Mở", "Open"), Shortcut = "Enter", Run = () => { EndTyped(); Open(paths); } },
            };
            if (!multi && !isFolder)
                items.Add(new() { Glyph = "\uE7AC", Text = AppSettings.L("Mở bằng", "Open with"), Sub = () =>
                {
                    var apps = Shell.OpenWithApps(first).Select(a => new MenuItemSpec { Icon = a.Icon, Glyph = "", Text = a.Name, Run = () => { EndTyped(); a.Open(first); } }).ToList();
                    if (apps.Count > 0) apps.Add(null);
                    apps.Add(new MenuItemSpec { Text = AppSettings.L("Chọn ứng dụng khác", "Choose another app"), Run = () => Shell.InvokeVerb(Hwnd, paths, "openas") });
                    return apps;
                } });
            if (!multi && SpActs()[0].Ok(list)) items.Add(new() { Glyph = "\uE7EF", Text = SpActs()[0].Tip, Run = () => { EndTyped(); RunAs(first); } });
            if (Bag.AddMenu(paths, null) is MenuItemSpec toBag) items.Add(toBag);
            items.Add(new() { Glyph = "\uE838", Text = AppSettings.L("Mở vị trí file", "Open file location"), Shortcut = "Ctrl+Enter", Run = () => { EndTyped(); foreach (var p in paths.Take(6)) OpenLocation(p); } });
            items.Add(new() { Glyph = "\uE756", Text = AppSettings.L("Mở trong Terminal", "Open in Terminal"), Shortcut = "Ctrl+Shift+Enter", Run = () => { EndTyped(); OpenTerminal(first); } });
            items.Add(new() { Glyph = "\uE8C8", Text = AppSettings.L("Sao chép đường dẫn", "Copy as path"), Shortcut = "Ctrl+Shift+C", Run = () => { Shell.InvokeVerb(Hwnd, paths, "copyaspath"); EndTyped(); } });
            items.Add(null);
            items.Add(new() { Glyph = "\uE90F", Text = AppSettings.L("Thuộc tính", "Properties"), Shortcut = "Alt+Enter", Run = () => { Shell.InvokeVerb(Hwnd, paths, "properties"); EndTyped(); } });
            Win11Menu.Show(_canvas, Mouse.GetPosition(_canvas), row, items);
        }
    }
}
