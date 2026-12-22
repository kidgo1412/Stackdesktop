using System;
using System.Collections.Generic;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace DesktopStacks
{
    /// The fan layout.
    partial class FolderPopup
    {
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
    }
}
