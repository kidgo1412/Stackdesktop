using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace DesktopStacks
{
    /// Items in any layout: icons, selection, drag, rename, menu.
    partial class FolderPopup
    {
        // ---- items ----

        // A desktop stack's panel has the desktop's icon colour, shine and frame; taskbar stacks and bags keep the icons' own.
        IconStyle Style => _group ? AppSettings.Icons() : default;

        // Thumbnails can be slow: draw the window first; a background thread fills the icons in, in screen order.
        // First pass asks only Windows' own thumbnail cache (instant when Explorer has drawn it before);
        // misses go to the back of the queue, so every cached icon shows before any slow one is drawn.
        void LoadIcon(Image img, string path, int px, string key)
        {
            int gen = _gen;
            var style = Style;
            void Load(bool cacheOnly)
            {
                if (_closing || gen != _gen) return; // view rebuilt (navigate, list/grid, sort): skip the old cells' icons
                var src = Native.GetShellImage(path, px, cacheOnly, style);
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
            if (Style.Gloss != 0 || Style.Frame != 0) // thin lines need more pixels to come out clean
            {
                px = Math.Clamp(2 * px, 96, 256);
                RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.HighQuality);
            }
            // Thumbnails can be slow: draw the window first, fill the icons in after.
            string key;
            try { key = $"{path}|{px}|{File.GetLastWriteTimeUtc(path).Ticks}"; } catch (Exception) { key = path + "|" + px; }
            key += "|" + Style;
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

        async void DeleteSelected()
        {
            await Shell.FileOp(Shell.FO_DELETE, Selected(), null, Shell.FOF_ALLOWUNDO);
            if (_isClosed) return;
            if (_fan) Close(); else Refresh();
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
    }
}
