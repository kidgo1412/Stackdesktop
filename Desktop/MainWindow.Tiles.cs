using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Threading;

namespace DesktopStacks
{
    /// File and stack tiles, their icons, opening a stack.
    partial class MainWindow
    {
        // ---- tiles ----

        Tile NewTile(string key, string labelText)
        {
            var t = new Tile
            {
                Key = key,
                Width = BaseW - 8,
                Padding = new Thickness(4),
                CornerRadius = new CornerRadius(6),
                Background = HitBrush,   // alpha 1: keeps the whole tile clickable
                RenderTransformOrigin = new Point(0.5, 0.5),
                // Drawn once into a bitmap: moving it does not redraw the shadows every frame.
                CacheMode = new BitmapCache(VisualTreeHelper.GetDpi(this).DpiScaleX) { SnapsToDevicePixels = true },
            };
            t.RenderTransform = new TransformGroup { Children = { t.Scale, t.Shift } };
            bool right = S.TextRight;
            t.IconHost = new Grid { Width = IconSize + 8, Height = IconSize + 8, HorizontalAlignment = HorizontalAlignment.Center };
            t.Label = new TextBlock
            {
                Text = labelText,
                Foreground = Brushes.White,
                FontSize = S.FontSize,
                FontFamily = S.TextFont == "" ? SystemFonts.MessageFontFamily : new FontFamily(S.TextFont),
                TextAlignment = right ? TextAlignment.Left : TextAlignment.Center,
                TextWrapping = TextWrapping.Wrap,
                TextTrimming = TextTrimming.CharacterEllipsis,
                MaxHeight = LabelMaxH,
                // Icons sit at the bottom of IconHost (IconSize + 8 high): a top margin of 8 centres the name on
                // the icon, not on the host. MakeStack lowers it more for the smaller stack icons.
                Margin = right ? new Thickness(8, 8, 0, 0) : new Thickness(0, 4, 0, 0),
                Width = right ? BaseW - 8 - 8 - (IconSize + 8) - 8 : double.NaN,
                VerticalAlignment = VerticalAlignment.Center,
            };
            // Snapped to pixels: software rendering has no ClearType, and the default (Ideal) looked thin and grey.
            TextOptions.SetTextFormattingMode(t.Label, TextFormattingMode.Display);
            var panel = new StackPanel { Orientation = right ? Orientation.Horizontal : Orientation.Vertical };
            panel.Children.Add(t.IconHost);
            panel.Children.Add(new Border { Child = t.Label }); // carries the second shadow layer above 100%
            SetShadow(t.Label, false);
            panel.IsHitTestVisible = false; // the tile itself takes the mouse: one DragEnter / DragLeave per visit
            t.Child = panel;
            t.ToolTip = labelText;

            t.MouseEnter += (s, e) => { t.Hovered = true; Paint(t); };
            t.MouseLeave += (s, e) => { t.Hovered = false; Paint(t); };
            t.MouseLeftButtonDown += (s, e) => OnTileClick(t, e);
            t.MouseLeftButtonUp += (s, e) =>
            {
                if (_clickKeepsSel && _selected == t) Select(t);
                _clickKeepsSel = false;
                // A stack opens on release, so a press can also start a drag of the whole stack.
                if (t.IsStack && _dragTile == t) { _dragTile = null; if (!_panelWasOpen) ToggleStack(t.Kind); }
                _panelWasOpen = false;
            };
            t.MouseRightButtonUp += (s, e) => OnTileRightClick(t, e);
            t.MouseMove += (s, e) => OnTileMouseMove(t, e);
            return t;
        }

        Tile MakeFile(string key, DItem item)
        {
            var t = NewTile(key, item.Name);
            t.Path = item.Path;
            if (item.Kind == "Thư mục")
            {
                t.AllowDrop = true;
                t.DragOver += (s, e) => { e.Effects = DropEffectFor(t, e); e.Handled = true; };
                t.Drop += (s, e) => OnDropOnFolder(t, e);
                GrowOnDrag(t);
            }
            var img = IconImage();
            t.IconHost.Children.Add(img);
            LoadIcon(img, item);
            // A file new since the last scan: a small dot, shown once (consumed here) when its tile first appears
            // - including the first time its stack is opened, which is how a file hidden inside a stack gets marked.
            if (_new.Remove(item.Path))
                t.IconHost.Children.Add(new Border
                {
                    Width = 10, Height = 10,
                    CornerRadius = new CornerRadius(5),
                    Background = new SolidColorBrush(AppSettings.Badge()),
                    BorderBrush = Brushes.White, BorderThickness = new Thickness(1.2),
                    HorizontalAlignment = HorizontalAlignment.Right,
                    VerticalAlignment = VerticalAlignment.Top,
                    Effect = new DropShadowEffect { BlurRadius = 3, ShadowDepth = 0, Opacity = 0.6 },
                });
            return t;
        }

        static Image IconImage()
        {
            var img = new Image
            {
                Width = IconSize, Height = IconSize, VerticalAlignment = VerticalAlignment.Bottom,
                Effect = new DropShadowEffect { BlurRadius = 6, ShadowDepth = 1, Opacity = 0.5 }, // same as the stack icons
            };
            RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.HighQuality); // 96+ px source shrunk: bilinear looked soft
            return img;
        }

        Tile MakeStack(string key, string kind)
        {
            var t = NewTile(key, Kinds.Label(kind));
            t.IsStack = true;
            t.Kind = kind;
            if (kind == "Thư mục") SpringOpen(t);
            return t;
        }

        // A stack shows its own icon, its newest item or its first three items fanned out, plus a count badge.
        void FillStack(Tile t, List<DItem> group)
        {
            // Rebuild only when what the stack shows changed, so its icons do not blink on every rescan.
            long own = StackIcon.Stamp(t.Kind);
            var shown = AppSettings.Current.StackOneIcon ? new List<DItem> { group.MaxBy(i => Math.Max(i.Stamp, i.Created)) } : group.Take(3).Reverse().ToList();
            string sig = t.Expanded + "|" + group.Count + "|" + own + "|" + string.Join("|", shown.Select(i => i.Path + i.Stamp));
            if (sig == t.StackSig) return;
            t.StackSig = sig;
            var ownIcon = own != 0 && !t.Expanded ? StackIcon.Load(t.Kind) : null;
            t.OneIcon = !t.Expanded && (ownIcon != null || shown.Count == 1);
            if (AppSettings.Current.TextRight) t.Label.Margin = new Thickness(8, 8 + (t.OneIcon ? 0 : IconSize * 0.14), 0, 0); // three icons are 0.86 x IconSize
            t.IconHost.Children.Clear();
            if (t.Expanded)
            {
                // Open stack: a clear white block with one plain symbol of the kind, like macOS.
                // Click it again to close the stack.
                t.IconHost.Children.Add(new Border
                {
                    Width = IconSize * 0.93, Height = IconSize * 0.93,
                    CornerRadius = new CornerRadius(IconSize * 0.18),
                    Background = new SolidColorBrush(Color.FromArgb(70, 255, 255, 255)),
                    BorderBrush = new SolidColorBrush(Color.FromArgb(150, 255, 255, 255)),
                    BorderThickness = new Thickness(1),
                    VerticalAlignment = VerticalAlignment.Bottom,
                    Effect = new DropShadowEffect { BlurRadius = 8, ShadowDepth = 1, Opacity = 0.35 },
                    Child = new TextBlock
                    {
                        Text = Kinds.Glyph(t.Kind),
                        FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
                        FontSize = IconSize * 0.42,
                        Foreground = Brushes.White,
                        HorizontalAlignment = HorizontalAlignment.Center,
                        VerticalAlignment = VerticalAlignment.Center,
                    },
                });
                return;
            }
            if (t.OneIcon)
            {
                var one = IconImage();
                t.IconHost.Children.Add(one);
                if (ownIcon != null) one.Source = ownIcon; else LoadIcon(one, shown[0]);
                t.IconHost.Children.Add(CountBadge(group.Count));
                return;
            }
            // Small tilt only: a strong fan is tiring to look at.
            double[] angle = { -4, 3, 0 };
            double[] dx = { -4, 4, 0 };
            int start = 3 - shown.Count;
            // The three icons, their tilt and the shadow are drawn once into one bitmap at the real pixel size,
            // so the screen shows it 1:1 (live rotation + shadow + scaling in software rendering looked broken up).
            double S = Math.Round(IconSize * 0.86), W = S + 16, H = S + 12; // room for the tilt, and 8 below for the shadow
            var img = new Image { Width = W, Height = H, VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(0, 0, 0, -8), Tag = t.StackSig };
            RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.Fant);
            t.IconHost.Children.Add(img);
            var layers = shown.Select((it, i) => (it, a: angle[start + i], x: dx[start + i])).ToList();
            int missing = 0;
            void Compose()
            {
                if ((string)img.Tag != t.StackSig) return; // the stack changed meanwhile
                double sc = VisualTreeHelper.GetDpi(this).DpiScaleX * 3; // 3x supersampling: tilted edges come out smooth
                var dv = new DrawingVisual { Effect = new DropShadowEffect { BlurRadius = 6, ShadowDepth = 1, Opacity = 0.5 } };
                Transform Place(double a, double x) => new TransformGroup { Children = { new RotateTransform(a, W / 2, H - 8), new TranslateTransform(x, 0) } };
                bool seeThrough = AppSettings.Icons().SeeThrough;
                using (var dc = dv.RenderOpen())
                    for (int i = 0; i < layers.Count; i++)
                    {
                        var l = layers[i];
                        if (!_icons.TryGetValue(IconKey(l.it, true), out var src) || src == null) continue;
                        // See-through frames: the part of an icon under the ones above it is left out, or it would show.
                        Geometry clip = new RectangleGeometry(new Rect(-W, -H, 3 * W, 3 * H));
                        if (seeThrough)
                            foreach (var above in layers.Skip(i + 1))
                            {
                                var g = IconStyle.Outline(new Rect((W - S) / 2, H - 8 - S, S, S)).Clone();
                                g.Transform = Place(above.a, above.x);
                                clip = Geometry.Combine(clip, g, GeometryCombineMode.Exclude, null);
                            }
                        dc.PushClip(clip);
                        dc.PushTransform(Place(l.a, l.x));
                        double ar = (double)((System.Windows.Media.Imaging.BitmapSource)src).PixelWidth / ((System.Windows.Media.Imaging.BitmapSource)src).PixelHeight;
                        double w = ar >= 1 ? S : S * ar, h = ar >= 1 ? S / ar : S; // thumbnails are not square: keep the shape
                        dc.DrawImage(src, new Rect((W - w) / 2, H - 8 - h, w, h));
                        dc.Pop();
                        dc.Pop();
                    }
                var rtb = new System.Windows.Media.Imaging.RenderTargetBitmap((int)Math.Round(W * sc), (int)Math.Round(H * sc), 96 * sc, 96 * sc, PixelFormats.Pbgra32);
                rtb.Render(dv);
                rtb.Freeze();
                img.Source = rtb; // 3x pixels shrunk by WPF's best filter
            }
            foreach (var l in layers)
                if (!_icons.ContainsKey(IconKey(l.it, true))) { missing++; LoadInBackground(l.it, null, true, () => { if (--missing == 0) Compose(); }); }
            if (missing == 0) Compose();
            t.IconHost.Children.Add(CountBadge(group.Count));
        }

        static Border CountBadge(int count) => new()
        {
            Background = new SolidColorBrush(AppSettings.Badge()),
            CornerRadius = new CornerRadius(9),
            MinWidth = 18, Height = 18,
            Padding = new Thickness(5, 0, 5, 0),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Top,
            Child = new TextBlock
            {
                Text = count.ToString(), Foreground = Brushes.White, FontSize = 10, FontWeight = FontWeights.SemiBold,
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
            },
        };

        // Pixels really shown on this screen; smaller sizes share one image.
        int IconPx => Math.Min(256, Math.Max(96, 2 * (int)Math.Round(IconSize * VisualTreeHelper.GetDpi(this).DpiScaleX))); // shell scales its 256 px icon down well; asking a size near the hand-drawn ones gave rough edges

        // Stack icons: asked from the shell at 3x their size and composed at 3x (see FillStack).
        int StackPx => Math.Min(256, 3 * (int)Math.Round(Math.Round(IconSize * 0.86) * VisualTreeHelper.GetDpi(this).DpiScaleX)); // 3x: drawn at 3x, then shrunk (smooth edges)

        string IconKey(DItem item, bool stack = false) => item.Path + "|" + item.Stamp + "|" + (stack ? "s" + StackPx : IconPx.ToString()) + "|" + AppSettings.Icons();

        ImageSource IconOf(DItem item)
        {
            string key = IconKey(item);
            if (!_icons.TryGetValue(key, out var src)) _icons[key] = src = Native.GetShellImage(item.Path, IconPx, false, AppSettings.Icons());
            return src;
        }

        void LoadIcon(Image img, DItem item, bool stack = false)
        {
            if (_icons.TryGetValue(IconKey(item, stack), out var cached)) { img.Source = cached; return; }
            LoadInBackground(item, img, stack);
        }

        volatile int _iconGen; // one up at every change of the icons' look

        // Icons and thumbnails can take seconds: made on the icon thread, so the desktop stays clickable.
        void LoadInBackground(DItem item, Image img, bool stack = false, Action done = null)
        {
            string key = IconKey(item, stack), path = item.Path;
            int px = stack ? StackPx : IconPx;
            var style = AppSettings.Icons();
            int gen = _iconGen;
            Native.OnIconThread(() =>
            {
                if (gen != _iconGen) return; // size or colour changed while waiting: the rebuilt tiles asked again
                var src = Native.GetShellImage(path, px, false, style);
                Dispatcher.BeginInvoke(() =>
                {
                    if (IconKey(item, stack) != key) return; // icon size or colour changed meanwhile: a newer load follows
                    if (!_icons.TryGetValue(key, out var have)) _icons[key] = have = src;
                    if (img != null) img.Source = have;
                    done?.Invoke();
                });
            });
        }

        // Open or close a stack. Icons of the items are loaded first, so the fly-out does not stutter.
        // Returns false when the stack opened as a panel (or the click closed its panel): no tiles were spread.
        bool ToggleStack(string kind, string select = null, bool rename = false, List<string> also = null)
        {
            if (_panelKind == kind) return false; // already open as a panel (e.g. spring-open again)
            _typedKind = _springKind = null;
            if (!_expanded.Contains(kind) && UsePanel(kind)) { OpenPanel(kind, select, rename, also); return false; }
            if (!_expanded.Remove(kind))
            {
                foreach (var it in _items.Where(i => Kinds.GroupOf(i) == kind)) IconOf(it);
                _expanded.Add(kind);
            }
            Layout();
            return true;
        }

        // Settings > Desktop > Open stacks as: 0 spread, 1 panel, 2 auto (panel above PanelOver items). Never the Bin.
        bool UsePanel(string kind)
        {
            if (!_tiles.TryGetValue("s:" + kind, out var t) || t.IsBin) return false;
            int n = _items.Count(i => Kinds.GroupOf(i) == kind);
            return n > 0 && (S.StackOpen == 1 || S.StackOpen == 2 && n > S.PanelOver);
        }

        string _panelKind; // the stack whose panel is open
        int _panelId;      // which opening: a replaced panel's close must not clear the new one
        bool _panelWasOpen; // the press on a stack tile found its panel open

        List<string> PanelPaths(string kind) => Sorted(_items.Where(i => Kinds.GroupOf(i) == kind)).Select(i => i.Path).ToList();

        void OpenPanel(string kind, string select, bool rename, List<string> also = null)
        {
            var t = _tiles["s:" + kind];
            var a = t.PointToScreen(new Point(0, 0)); // physical px, with scrolling and the tile's own shift
            var b = t.PointToScreen(new Point(t.ActualWidth, t.ActualHeight));
            _panelKind = kind;
            int id = ++_panelId;
            Select(t);
            FolderPopup.ShowGroup(UserDesktop, new FolderPopup.Group(kind, Kinds.Label(kind), PanelPaths(kind), new Rect(a, b), !S.AlignLeft,
                () => { if (_panelId != id) return; _panelKind = null; if (_selected == t) Select(null); }), select, rename, also);
        }

        // The desktop changed (rescan, sort, grouping): the open panel follows.
        void UpdatePanel() { if (_panelKind != null) FolderPopup.UpdateGroup(_panelKind, PanelPaths(_panelKind)); }
    }
}
