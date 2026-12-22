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
    /// Type a name to jump to a file.
    partial class MainWindow
    {
        // ---- type a name to jump to a file ----

        string _typed = "";
        List<DItem> _hits = new(); // matches of the current search (Tab steps through them)
        int _hitAt;
        string _typedKind; // stack opened by the current search: closed again when the match moves elsewhere

        void OnType(object sender, TextCompositionEventArgs e)
        {
            if (_renameBox != null || e.Text.Length == 0 || char.IsControl(e.Text[0])) return;
            if (_typed == "" && e.Text == " ") return;
            _typed += e.Text;
            e.Handled = true;
            if (SearchPanelOn) { _hits = new(); UpdateSearchPanel(); return; }

            // Names that start with the text come first, then names that contain it; files on screen before
            // files in closed stacks. Accents are ignored.
            var all = Kinds.Groups.SelectMany(k => Sorted(_items.Where(i => Kinds.GroupOf(i) == k))).ToList();
            var cmp = System.Globalization.CultureInfo.CurrentCulture.CompareInfo;
            const System.Globalization.CompareOptions Loose = System.Globalization.CompareOptions.IgnoreCase | System.Globalization.CompareOptions.IgnoreNonSpace;
            List<DItem> Find(Func<DItem, bool> match)
            {
                var found = all.Where(match).ToList();
                if (_typed.Length > 1) return found; // 2+ letters: every match, also those in closed stacks
                var shown = found.Where(i => _fileOrder.Contains("f:" + i.Path)).ToList();
                return shown.Count > 0 ? shown : found;
            }
            string text = _typed;
            var hits = Find(i => cmp.IsPrefix(i.Name, text, Loose));
            if (hits.Count == 0 && text.Length > 1 && text.All(c => c == text[0]))
            {
                text = text[..1]; // same letter again and again: step through the files, like Explorer
                hits = Find(i => cmp.IsPrefix(i.Name, text, Loose));
            }
            if (hits.Count == 0) hits = Find(i => cmp.IndexOf(i.Name, text, Loose) >= 0);
            if (hits.Count == 0) { ShowTyped(AppSettings.L("không thấy", "no match")); return; }

            // Several files match (same name, other type): select them all; Tab then steps through them one by one.
            _hits = hits;
            if (text.Length > 1 && hits.Count > 1)
            {
                // Matches in closed stacks: spread stacks open all together; of the stacks shown as a panel, the first one opens.
                var byGroup = hits.GroupBy(Kinds.GroupOf).ToList();
                bool opened = false;
                foreach (var g in byGroup)
                    if (!_expanded.Contains(g.Key) && !UsePanel(g.Key))
                    {
                        foreach (var it in _items.Where(i => Kinds.GroupOf(i) == g.Key)) IconOf(it);
                        _expanded.Add(g.Key);
                        opened = true;
                    }
                if (opened) Layout();
                var pg = byGroup.FirstOrDefault(g => !_expanded.Contains(g.Key) && UsePanel(g.Key));
                if (pg != null)
                {
                    var pp = pg.Select(i => i.Path).ToList();
                    if (_panelKind == pg.Key) FolderPopup.SelectGroup(pg.Key, pp);
                    else ToggleStack(pg.Key, pp[0], false, pp);
                }
                var shownTiles = hits.Where(i => _fileOrder.Contains("f:" + i.Path)).Select(i => _tiles["f:" + i.Path]).ToList();
                if (shownTiles.Count > 0)
                {
                    SetSelection(shownTiles, shownTiles[0]);
                    EnsureVisible(shownTiles[0]);
                    foreach (var m in shownTiles) Bounce(m);
                }
                _hitAt = -1;
                ShowTyped(AppSettings.L($"{hits.Count} tệp · Tab", $"{hits.Count} files · Tab"));
                return;
            }

            // One letter moves on to the next match; more letters stay on the current file while it still matches.
            int at = hits.FindIndex(i => i.Path == _selected?.Path);
            at = at < 0 ? 0 : text.Length == 1 ? (at + 1) % hits.Count : at;
            _hitAt = at;
            ShowTyped($"{at + 1}/{hits.Count}");
            SelectHit(hits[at]);
        }

        void SelectHit(DItem hit)
        {
            string key = "f:" + hit.Path;
            string group = Kinds.GroupOf(hit);
            if (_panelKind == group) { FolderPopup.SelectGroup(group, new[] { hit.Path }); return; }
            if (_typedKind != null && _typedKind != group) { _expanded.Remove(_typedKind); _typedKind = null; Layout(); }
            if (!_fileOrder.Contains(key)) { if (!ToggleStack(group, select: hit.Path)) return; _typedKind = group; }
            var t = _tiles[key];
            Select(t);
            EnsureVisible(t);
            Bounce(t);
        }

        // The text being typed and which match is selected, shown until typing stops; then the search starts over.
        // A popup, because acrylic needs a window of its own. It never takes the focus.
        System.Windows.Controls.Primitives.Popup _typedBox;
        readonly TextBlock _typedGlyph = new() { Text = "\uE721", FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"), FontSize = 15, Margin = new Thickness(0, 0, 12, 0), VerticalAlignment = VerticalAlignment.Center };
        readonly TextBlock _typedText = new() { FontSize = 16, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
        readonly TextBlock _typedInfo = new() { FontSize = 12, Opacity = 0.65, Margin = new Thickness(14, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        readonly DispatcherTimer _typedEnd = new() { Interval = TimeSpan.FromSeconds(1.5) };

        /// Centred on the canvas, above the bottom edge (or below the top one). The callback gets the target and the popup
        /// in the same units (device pixels), so a scale mismatch between window and popup cannot shift it
        /// (with offsets worked out from ActualWidth the search box sat in the left corner on another PC).
        System.Windows.Controls.Primitives.CustomPopupPlacementCallback CenterPlacement(double topDip, double bottomDip) => // gaps in DIPs: from the top edge, from the bottom edge
            (popup, target, offset) =>
            {
                double sc = VisualTreeHelper.GetDpi(this).DpiScaleY;
                double y = S.SearchTop ? topDip * sc : target.Height - popup.Height - bottomDip * sc;
                return new[] { new System.Windows.Controls.Primitives.CustomPopupPlacement(new Point((target.Width - popup.Width) / 2, y), System.Windows.Controls.Primitives.PopupPrimaryAxis.None) };
            };

        void ShowTyped(string info)
        {
            const double W = 320, H = 44, Gap = 12;
            if (_typedBox == null)
            {
                var row = new DockPanel { Margin = new Thickness(16, 0, 16, 0) };
                DockPanel.SetDock(_typedGlyph, Dock.Left);
                DockPanel.SetDock(_typedInfo, Dock.Right);
                row.Children.Add(_typedGlyph);
                row.Children.Add(_typedInfo);
                row.Children.Add(_typedText);
                _typedBox = new System.Windows.Controls.Primitives.Popup
                {
                    Placement = System.Windows.Controls.Primitives.PlacementMode.Custom, PlacementTarget = _canvas, StaysOpen = true,
                    CustomPopupPlacementCallback = CenterPlacement(Gap, Gap),
                    Child = new Border { Width = W, Height = H, Background = Brushes.Transparent, Child = row },
                };
                System.Windows.Documents.TextElement.SetFontFamily(_typedBox.Child, new FontFamily("Segoe UI Variable Text, Segoe UI"));
                _typedBox.Opened += (s, e) => Win11Menu.Acrylic(_typedBox);
                _typedEnd.Tick += (s, e) => { if (!Win11Menu.IsOpen) EndTyped(); };
                Closed += (s, e) => EndTyped();
            }
            _typedText.Text = _typed;
            _typedInfo.Text = info;
            _typedText.Foreground = _typedInfo.Foreground = Win11Menu.IsLight() ? Brushes.Black : Brushes.White;
            _typedGlyph.Foreground = new SolidColorBrush(AppSettings.Accent());
            // Our window is the work area, so its bottom edge is the top of a bottom taskbar.
            _typedBox.IsOpen = true;
            _typedEnd.Stop();
            _typedEnd.Interval = TimeSpan.FromSeconds(SearchPanelOn ? 8 : 1.5);
            _typedEnd.Start();
        }

        void EndTyped()
        {
            if (_spBox != null) _spBox.IsOpen = false;
            _typedEnd.Stop();
            _typed = "";
            _typedKind = null;
            _typedBox.IsOpen = false;
        }

        static void Bounce(Tile t)
        {
            var bounce = new DoubleAnimation(1.2, 1, TimeSpan.FromMilliseconds(450)) { EasingFunction = new BounceEase { Bounces = 2, Bounciness = 3 } };
            t.Scale.BeginAnimation(ScaleTransform.ScaleXProperty, bounce);
            t.Scale.BeginAnimation(ScaleTransform.ScaleYProperty, bounce);
        }
    }
}
