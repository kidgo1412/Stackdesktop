using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Effects;

namespace DesktopStacks
{
    /// Selection, highlight and label colours, clicks on tiles.
    partial class MainWindow
    {
        /// Select only this tile (null: nothing).
        void Select(Tile t) => SetSelection(t == null ? Array.Empty<Tile>() : new[] { t }, t);

        void SetSelection(IEnumerable<Tile> tiles, Tile anchor)
        {
            var old = _sel.ToList();
            _sel.Clear();
            foreach (var x in tiles) _sel.Add(x);
            var oldAnchor = _selected;
            _selected = _cursor = anchor;
            foreach (var x in old) Paint(x);
            foreach (var x in _sel) Paint(x);
            if (oldAnchor != null) Paint(oldAnchor);
        }

        /// Selected files (stacks are never part of an action), in screen order.
        List<Tile> SelectedFiles() =>
            _fileOrder.Select(k => _tiles.TryGetValue(k, out var t) ? t : null).Where(t => t != null && _sel.Contains(t) && !t.Removing).ToList();

        List<string> SelectedPaths() => SelectedFiles().Select(t => t.Path).ToList();

        static readonly Brush DarkText = new SolidColorBrush(Color.FromRgb(0x14, 0x14, 0x14));

        // Setting TextAuto: a name is black where the wallpaper under it is light, white where it is dark.
        // The shadow stays dark in both cases, only softer under black text.
        void TintLabels()
        {
            if (PresentationSource.FromVisual(_canvas) == null) return; // window closed meanwhile
            if (S.TextAuto)
            {
                var origin = _canvas.PointToScreen(new Point(0, 0));
                Wallpaper.Update((int)origin.X, (int)origin.Y);
            }
            foreach (var t in _tiles.Values)
            {
                bool dark = false;
                if (S.TextAuto)
                {
                    // Where the tile will be (t.X, t.Y), not where an animation has it now.
                    var off = t.Label.TranslatePoint(new Point(0, 0), t);
                    var a = _canvas.PointToScreen(new Point(t.X + off.X, t.Y + off.Y));
                    var b = _canvas.PointToScreen(new Point(t.X + off.X + t.Label.ActualWidth, t.Y + off.Y + t.Label.ActualHeight));
                    dark = Wallpaper.Brightness(new Rect(a, b)) > 0.6;
                }
                var brush = dark ? DarkText : Brushes.White;
                if (t.Label.Foreground == brush) continue;
                t.Label.Foreground = brush;
                SetShadow(t.Label, dark);
            }
        }

        // Name shadow from the settings; dark names get a lighter one. A shadow is at most fully opaque,
        // so above 50% the Border around the name adds a second layer with the rest.
        static void SetShadow(TextBlock label, bool dark)
        {
            double k = S.ShadowLevel / 50.0 * (dark ? 0.35 : 1);
            DropShadowEffect Layer(double o) => o <= 0 ? null
                : new DropShadowEffect { BlurRadius = S.ShadowBlur, ShadowDepth = 1, Opacity = Math.Min(o, 1), Color = Colors.Black };
            label.Effect = Layer(k);
            ((Border)label.Parent).Effect = Layer(k - 1);
        }

        Border _nameCard;
        Tile _nameTile;

        void ShowNameCard(Tile t, bool show)
        {
            if (!show)
            {
                if (_nameTile == t) { _nameTile = null; if (_nameCard != null) _nameCard.Visibility = Visibility.Collapsed; }
                return;
            }
            var lb = t.Label;
            if (lb.ActualWidth <= 0 || lb.ActualHeight <= 0) return;
            // Measured like the label (a long word breaks by character), without the height limit.
            var probe = new TextBlock { Text = lb.Text, FontSize = lb.FontSize, FontFamily = lb.FontFamily, TextWrapping = TextWrapping.Wrap, Width = lb.ActualWidth };
            TextOptions.SetTextFormattingMode(probe, TextFormattingMode.Display);
            probe.Measure(new Size(lb.ActualWidth, double.PositiveInfinity));
            if (probe.DesiredSize.Height <= lb.ActualHeight + 1) { ShowNameCard(t, false); return; } // the whole name already fits
            if (_nameCard == null)
            {
                _nameCard = new Border
                {
                    CornerRadius = new CornerRadius(6), Padding = new Thickness(8, 4, 8, 5), IsHitTestVisible = false,
                    Background = new SolidColorBrush(Color.FromArgb(235, 32, 32, 32)),
                    BorderBrush = new SolidColorBrush(Color.FromArgb(60, 255, 255, 255)), BorderThickness = new Thickness(1),
                    Child = new TextBlock { Foreground = Brushes.White, TextWrapping = TextWrapping.Wrap },
                };
                Panel.SetZIndex(_nameCard, 300);
                _canvas.Children.Add(_nameCard);
            }
            var tb = (TextBlock)_nameCard.Child;
            tb.Text = lb.Text; tb.FontSize = lb.FontSize; tb.FontFamily = lb.FontFamily;
            _nameCard.MaxWidth = BaseW + 60;
            double x = Canvas.GetLeft(t), y = Canvas.GetTop(t);
            Canvas.SetLeft(_nameCard, double.IsNaN(x) ? t.X : x);
            Canvas.SetTop(_nameCard, (double.IsNaN(y) ? t.Y : y) + t.ActualHeight + 2);
            _nameCard.Visibility = Visibility.Visible;
            _nameTile = t;
        }

        void Paint(Tile t)
        {
            bool sel = _sel.Contains(t);
            t.Background = sel ? SelectBrush
                : t.Hovered ? HoverBrush
                : HitBrush;
            // Selecting must not resize the tile: a cut-off name of a lone selected file shows in a card below it.
            bool full = false;
            ShowNameCard(t, sel && _sel.Count == 1 && !t.IsStack && !t.Removing);
            // Cut files have a faded icon, like Explorer, until the clipboard changes.
            t.IconHost.Opacity = _dragging.Contains(t) ? 0.35 : t.Path != null && _cut.Contains(t.Path) ? 0.5 : 1;
            t.Label.MaxHeight = full ? double.PositiveInfinity : LabelMaxH;
            t.Label.TextTrimming = full ? TextTrimming.None : TextTrimming.CharacterEllipsis;
            Panel.SetZIndex(t, full ? 100 : 0);
        }

        // Keyboard focus must sit inside the window, or F2 / Delete / Ctrl+C never arrive.
        void TakeFocus()
        {
            Unown();
            Activate();
            Keyboard.Focus(_canvas);
        }

        void OnTileClick(Tile t, MouseButtonEventArgs e)
        {
            _finishRename?.Invoke(true); // clicking another file ends a rename in progress, like Explorer
            _panelWasOpen = t.IsStack && _panelKind == t.Kind; // TakeFocus closes the panel: this click only closes it
            TakeFocus();
            _dragTile = t.IsStack ? null : t; // a stack is set below
            _dragStart = e.GetPosition(this);
            _clickKeepsSel = false;

            if (t.IsStack)
            {
                Select(t);
                if (t.IsBin) { if (e.ClickCount == 2) OpenBin(); }
                else if (e.ClickCount == 1) _dragTile = t;
                return;
            }
            if (e.ClickCount == 2) { Select(t); Open(SelectedPaths()); return; }

            bool ctrl = Keyboard.Modifiers.HasFlag(ModifierKeys.Control);
            bool shift = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift);
            if (shift && _selected != null && !_selected.IsStack && _fileOrder.Contains(_selected.Key))
            {
                // Shift = range from the anchor; Ctrl+Shift adds the range to the selection
                SelectRange(t, add: ctrl);
            }
            else if (ctrl)
            {
                var next = _sel.Where(x => !x.IsStack).ToList();
                if (!next.Remove(t)) next.Add(t);
                SetSelection(next, t);
                _dragTile = _sel.Contains(t) ? t : null;
            }
            else if (_sel.Contains(t) && _sel.Count > 1)
            {
                _selected = _cursor = t; // keep the group for a drag; a plain click narrows it on release
                _clickKeepsSel = true;
            }
            else Select(t);
        }

        // Files from the anchor to t, in screen order. The anchor stays, t becomes the moving end.
        void SelectRange(Tile t, bool add)
        {
            int a = _fileOrder.IndexOf(_selected.Key), b = _fileOrder.IndexOf(t.Key);
            var range = _fileOrder.Skip(Math.Min(a, b)).Take(Math.Abs(a - b) + 1).Select(k => _tiles[k]);
            SetSelection(add ? _sel.Union(range).ToList() : range.ToList(), _selected);
            _cursor = t;
        }

        void Open(IEnumerable<string> paths)
        {
            foreach (var path in paths)
            {
                try { Process.Start(new ProcessStartInfo(path) { UseShellExecute = true }); }
                catch (Exception ex) { MessageBox.Show(ex.Message, "Desktop Stacks"); }
            }
        }
    }
}
