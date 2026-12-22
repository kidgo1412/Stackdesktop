using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace DesktopStacks
{
    /// What only the bag has: remove, undo, rename the bag.
    partial class FolderPopup
    {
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
    }
}
