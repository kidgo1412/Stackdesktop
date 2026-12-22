using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace DesktopStacks
{
    /// Columns of tiles, scrolling, tiles made ahead of time, move animations.
    partial class MainWindow
    {
        // Ctrl + mouse wheel resizes the icons, like the Windows desktop.
        void OnWheel(object sender, MouseWheelEventArgs e)
        {
            if (!Keyboard.Modifiers.HasFlag(ModifierKeys.Control)) { ScrollBy(-Math.Sign(e.Delta)); return; }
            e.Handled = true;
            int i = Array.IndexOf(AppSettings.Sizes, S.IconSize);
            if (i < 0) i = Array.IndexOf(AppSettings.Sizes, AppSettings.Medium);
            int next = Math.Clamp(i + (e.Delta > 0 ? 1 : -1), 0, AppSettings.Sizes.Length - 1);
            if (next != i) AppSettings.Update(s => s.IconSize = AppSettings.Sizes[next]);
        }

        // ---- more columns than fit on the screen: the wheel or the edge arrows scroll by column ----

        int _scroll, _maxScroll, _visibleCols;
        Border _moreArrow, _backArrow;

        void ScrollBy(int cols)
        {
            int next = Math.Clamp(_scroll + cols, 0, _maxScroll);
            if (next == _scroll) return;
            _finishRename?.Invoke(true);
            _scroll = next;
            Layout();
        }

        void EnsureVisible(Tile t)
        {
            if (t.Col < _scroll) ScrollBy(t.Col - _scroll);
            else if (t.Col >= _scroll + _visibleCols) ScrollBy(t.Col - _scroll - _visibleCols + 1);
        }

        void ShowArrows()
        {
            _moreArrow ??= Arrow(1);
            _backArrow ??= Arrow(-1);
            Place(_moreArrow, _scroll < _maxScroll, S.AlignLeft);
            Place(_backArrow, _scroll > 0, !S.AlignLeft);

            Border Arrow(int dir)
            {
                var b = new Border
                {
                    Width = 28, Height = 56, CornerRadius = new CornerRadius(8),
                    Background = new SolidColorBrush(Color.FromArgb(170, 32, 32, 32)),
                    Child = new TextBlock
                    {
                        FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"), FontSize = 14, Foreground = Brushes.White,
                        HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
                    },
                };
                Panel.SetZIndex(b, 150);
                b.MouseLeftButtonDown += (s, e) => { e.Handled = true; ScrollBy(dir * Math.Max(1, _visibleCols - 1)); };
                return b;
            }

            void Place(Border b, bool show, bool onRight)
            {
                _canvas.Children.Remove(b);
                if (!show) return;
                ((TextBlock)b.Child).Text = onRight ? "\uE76C" : "\uE76B";
                Canvas.SetLeft(b, onRight ? ActualWidth - 32 : 4);
                Canvas.SetTop(b, (ActualHeight - 56) / 2);
                _canvas.Children.Add(b);
            }
        }

        // ---- layout: columns from the top-right (macOS) or top-left (Windows) ----

        void Layout()
        {
            var order = new List<(string key, string parent, DItem item, string stackKind, List<DItem> group)>();
            foreach (var kind in Kinds.Groups)
            {
                var group = Sorted(_items.Where(i => Kinds.GroupOf(i) == kind));
                if (group.Count == 0) continue;
                if (group.Count == 1) { order.Add(("f:" + group[0].Path, null, group[0], null, null)); continue; }
                string sk = "s:" + kind;
                order.Add((sk, null, null, kind, group));
                if (_expanded.Contains(kind))
                    foreach (var it in group) order.Add(("f:" + it.Path, sk, it, null, null));
            }

            if (S.ShowBin) order.Add((BinKey, null, null, null, null)); // last, like the macOS Trash

            _fileOrder = order.Where(o => o.item != null).Select(o => o.key).ToList();
            int rows = Math.Max(1, (int)((ActualHeight - 2 * Pad) / CellH));
            _visibleCols = Math.Max(1, (int)((ActualWidth - 2 * Pad) / CellW));
            _maxScroll = Math.Max(0, (order.Count + rows - 1) / rows - _visibleCols);
            _scroll = Math.Min(_scroll, _maxScroll);
            ShowArrows();
            var keep = new HashSet<string>();
            for (int i = 0; i < order.Count; i++)
            {
                var o = order[i];
                keep.Add(o.key);
                int col = i / rows - _scroll;
                double x = S.AlignLeft ? Pad + col * CellW : ActualWidth - Pad - (col + 1) * CellW;
                double y = Pad + (i % rows) * CellH;

                bool isNew = !_tiles.TryGetValue(o.key, out var t) || t.Removing;
                // A file we just renamed keeps its tile and slides to its new place instead of blinking.
                if (isNew && _renamed.HasValue && o.item?.Path == _renamed.Value.to
                    && _tiles.TryGetValue("f:" + _renamed.Value.from, out var old) && !old.Removing)
                {
                    if (t != null) _canvas.Children.Remove(t);
                    _tiles.Remove(old.Key);
                    old.Key = o.key; old.Path = o.item.Path;
                    old.Label.Text = o.item.Name; old.ToolTip = o.item.Name;
                    _tiles[o.key] = t = old;
                    isNew = false;
                }
                if (isNew)
                {
                    // Reopened while it was still flying back: reuse it rather than make a new one.
                    if (t != null && !(t.Removing && _tiles.Remove(o.key) && Rewarm(t))) _canvas.Children.Remove(t);
                    t = o.key == BinKey ? MakeBin() : o.stackKind != null ? MakeStack(o.key, o.stackKind) : TakeWarm(o.key, o.item) ?? MakeFile(o.key, o.item);
                    t.ParentKey = o.parent;
                    _tiles[o.key] = t;
                    if (t.Parent == null) _canvas.Children.Add(t);
                    // children fly out of their stack: start drawn on the stack, MoveTo slides them out
                    var from = o.parent != null && _tiles.TryGetValue(o.parent, out var p) ? p : null;
                    Canvas.SetLeft(t, x);
                    Canvas.SetTop(t, y);
                    if (from != null) { t.Shift.X = from.X - x; t.Shift.Y = from.Y - y; }
                    t.Opacity = 0;
                    t.BeginAnimation(OpacityProperty, Anim(1));
                    t.Scale.BeginAnimation(ScaleTransform.ScaleXProperty, Anim(1, 0.6));
                    t.Scale.BeginAnimation(ScaleTransform.ScaleYProperty, Anim(1, 0.6));
                }
                t.Col = i / rows;
                t.ParentKey = o.parent;
                t.Expanded = o.stackKind != null && _expanded.Contains(o.stackKind);
                if (o.stackKind != null) FillStack(t, o.group);
                Paint(t);
                MoveTo(t, x, y);
            }
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, TintLabels); // after layout: names need their size
            if (_renamed.HasValue && _tiles.TryGetValue("f:" + _renamed.Value.to, out var renamedTile)) Select(renamedTile);
            _renamed = null;

            foreach (var t in _tiles.Values.Where(t => !keep.Contains(t.Key) && !t.Removing).ToList())
            {
                t.Removing = true;
                if (_selected == t) _selected = null;
                _sel.Remove(t);
                // children fly back into their stack
                if (t.ParentKey != null && _tiles.TryGetValue(t.ParentKey, out var p) && !p.Removing)
                {
                    t.Shift.BeginAnimation(TranslateTransform.XProperty, Anim(p.X - Canvas.GetLeft(t)));
                    t.Shift.BeginAnimation(TranslateTransform.YProperty, Anim(p.Y - Canvas.GetTop(t)));
                    t.Scale.BeginAnimation(ScaleTransform.ScaleXProperty, Anim(0.6));
                    t.Scale.BeginAnimation(ScaleTransform.ScaleYProperty, Anim(0.6));
                }
                var fade = Anim(0);
                fade.Completed += (s, e) =>
                {
                    if (!t.Removing) return;
                    if (_tiles.TryGetValue(t.Key, out var cur) && cur == t) _tiles.Remove(t.Key);
                    if (!Rewarm(t)) _canvas.Children.Remove(t);
                };
                t.BeginAnimation(OpacityProperty, fade);
            }
            _warmTimer.Stop(); _warmTimer.Interval = TimeSpan.FromMilliseconds(S.AnimMs + 400); _warmTimer.Start(); // after the moves settle
        }

        // ---- files of closed stacks, made ahead of time ----
        // A new tile's first frame draws its shadows (software rendering): 24 of them took ~400 ms and ate the
        // fly-out. So the tiles of closed stacks are made at idle, one at a time, and kept invisible behind their
        // stack; opening a stack takes them instead of making new ones.

        readonly Dictionary<string, Tile> _warm = new();
        readonly DispatcherTimer _warmTimer = new(DispatcherPriority.ApplicationIdle);

        string WarmSig(DItem item) => $"{_look}|{_shadow}|{item.Name}|{item.Stamp}";

        Tile TakeWarm(string key, DItem item)
        {
            if (!_warm.Remove(key, out var t)) return null;
            if (t.WarmSig == WarmSig(item)) { t.IsHitTestVisible = true; return t; }
            _canvas.Children.Remove(t);
            return null;
        }

        // A file tile that flew back into its closed stack is kept, hidden, for the next opening: rebuilding
        // all of them took ~1.5 s, and reopening sooner held the fly-out up to half a second.
        bool Rewarm(Tile t)
        {
            var item = t.ParentKey != null && !t.IsStack ? _items.Find(i => i.Path == t.Path) : null;
            if (item == null || _warm.ContainsKey(t.Key) || _tiles.ContainsKey(t.Key)) return false;
            t.Removing = t.Hovered = false;
            t.IsHitTestVisible = false;
            t.BeginAnimation(OpacityProperty, null); t.Opacity = 0;
            t.Shift.BeginAnimation(TranslateTransform.XProperty, null); t.Shift.BeginAnimation(TranslateTransform.YProperty, null);
            t.Shift.X = t.Shift.Y = 0;
            t.Scale.BeginAnimation(ScaleTransform.ScaleXProperty, null); t.Scale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
            t.Scale.ScaleX = t.Scale.ScaleY = 1;
            while (t.IconHost.Children.Count > 1) t.IconHost.Children.RemoveAt(1); // the "new" dot is shown once
            Paint(t);
            t.WarmSig = WarmSig(item);
            _warm[t.Key] = t;
            return true;
        }

        void WarmNext(object sender, EventArgs e)
        {
            _warmTimer.Interval = TimeSpan.FromMilliseconds(40); // one tile per tick: the desktop stays responsive
            var want = new Dictionary<string, (DItem item, Tile stack)>();
            foreach (var kind in Kinds.Groups)
            {
                if (_expanded.Contains(kind) || !_tiles.TryGetValue("s:" + kind, out var stack) || stack.Removing) continue;
                foreach (var it in _items.Where(i => Kinds.GroupOf(i) == kind)) want["f:" + it.Path] = (it, stack);
            }
            foreach (var k in _warm.Keys.Where(k => !want.TryGetValue(k, out var w) || _warm[k].WarmSig != WarmSig(w.item)).ToList())
            {
                _canvas.Children.Remove(_warm[k]);
                _warm.Remove(k);
            }
            var next = want.FirstOrDefault(w => !_warm.ContainsKey(w.Key) && !_tiles.ContainsKey(w.Key));
            if (next.Key == null) { _warmTimer.Stop(); return; }
            var t = MakeFile(next.Key, next.Value.item);
            t.WarmSig = WarmSig(next.Value.item);
            t.IsHitTestVisible = false;
            t.Opacity = 0.01; // drawn once (fills its bitmap cache), then hidden below; off screen it is never drawn
            Panel.SetZIndex(t, -1);
            Canvas.SetLeft(t, next.Value.stack.X);
            Canvas.SetTop(t, next.Value.stack.Y);
            _canvas.Children.Add(t);
            _warm[next.Key] = t;
            // Once drawn, fully transparent: it keeps its bitmap but costs nothing in other animations' frames.
            // (At 0.01 it stayed faintly visible: 27 of them stacked behind a stack showed as ghost names and icons.)
            string key = next.Key;
            Dispatcher.InvokeAsync(async () =>
            {
                await System.Threading.Tasks.Task.Delay(200); // let the first frame draw it
                if (_warm.TryGetValue(key, out var w) && w == t) t.Opacity = 0;
            }, DispatcherPriority.ApplicationIdle);
        }

        static readonly IEasingFunction Ease = new QuarticEase { EasingMode = EasingMode.EaseOut };

        static DoubleAnimation Anim(double to, double? from = null) =>
            new DoubleAnimation { To = to, From = from, Duration = TimeSpan.FromMilliseconds(S.AnimMs), EasingFunction = Ease };

        // Put the tile at its new place at once and slide its picture there from where it is now drawn.
        static void MoveTo(Tile t, double x, double y)
        {
            double left = Canvas.GetLeft(t), top = Canvas.GetTop(t);
            double dx = (double.IsNaN(left) ? x : left) + t.Shift.X - x;
            double dy = (double.IsNaN(top) ? y : top) + t.Shift.Y - y;
            t.X = x; t.Y = y;
            if (left != x) Canvas.SetLeft(t, x);
            if (top != y) Canvas.SetTop(t, y);
            Slide(t.Shift, TranslateTransform.XProperty, dx);
            Slide(t.Shift, TranslateTransform.YProperty, dy);
        }

        static void Slide(TranslateTransform tr, DependencyProperty p, double from)
        {
            tr.SetValue(p, 0.0);
            tr.BeginAnimation(p, Math.Abs(from) < 0.5 ? null : Anim(0, from));
        }
    }
}
