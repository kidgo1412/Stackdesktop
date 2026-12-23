using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;

namespace DesktopStacks
{
    /// Pick any colour: a square (saturation across, brightness down), a strip of hues and a hex box.
    /// commit gets "#RRGGBB" when the mouse is released, not while it moves.
    class ColorPanel : Border
    {
        const double W = 256, H = 160, Strip = 14;
        double _h, _s, _v; // kept as they are: worked out again from the colour, the hue would be lost at grey and black
        string _saved;
        readonly Action<string> _commit;
        readonly Border _square = new() { Width = W, Height = H, CornerRadius = new CornerRadius(6) };
        readonly Border _preview = new() { Width = 32, Height = 32, CornerRadius = new CornerRadius(6) };
        readonly Ellipse _knob = Knob(16), _hueKnob = Knob(18);
        readonly TextBox _hex = new() { Width = 84, FontSize = 13, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(12, 0, 0, 0) };

        public ColorPanel(string color, bool light, Action<string> commit)
        {
            _commit = commit;
            Color start;
            try { start = (Color)ColorConverter.ConvertFromString(color); } catch (Exception) { start = Color.FromRgb(0, 122, 255); }
            (_h, _s, _v) = ToHsv(start);
            _saved = Hex;

            Background = new SolidColorBrush(light ? Color.FromRgb(249, 249, 249) : Color.FromRgb(44, 44, 44));
            BorderBrush = new SolidColorBrush(light ? Color.FromArgb(0x29, 0, 0, 0) : Color.FromArgb(0x33, 255, 255, 255));
            BorderThickness = new Thickness(1);
            CornerRadius = new CornerRadius(8);
            Padding = new Thickness(12);

            // White fades out to the right, black fades in to the bottom, over the pure hue.
            var white = new Border { CornerRadius = new CornerRadius(6), Background = new LinearGradientBrush(Colors.White, Color.FromArgb(0, 255, 255, 255), 0) };
            var black = new Border { CornerRadius = new CornerRadius(6), Background = new LinearGradientBrush(Color.FromArgb(0, 0, 0, 0), Colors.Black, 90) };
            var square = new Canvas { Width = W, Height = H, Background = Brushes.Transparent, Cursor = Cursors.Cross };
            white.Width = black.Width = W; white.Height = black.Height = H;
            foreach (UIElement x in new UIElement[] { _square, white, black, _knob }) square.Children.Add(x);
            Drag(square, p => { _s = Math.Clamp(p.X / W, 0, 1); _v = 1 - Math.Clamp(p.Y / H, 0, 1); });

            var hue = new Canvas { Width = W, Height = 18, Background = Brushes.Transparent, Margin = new Thickness(0, 12, 0, 12), Cursor = Cursors.Hand };
            var strip = new Border { Width = W, Height = Strip, CornerRadius = new CornerRadius(Strip / 2), Background = Rainbow(0) };
            Canvas.SetTop(strip, (18 - Strip) / 2);
            hue.Children.Add(strip);
            hue.Children.Add(_hueKnob);
            Drag(hue, p => _h = Math.Clamp(p.X / W, 0, 1) * 360);

            _hex.KeyDown += (s, e) => { if (e.Key == Key.Enter) { Typed(); e.Handled = true; } };
            _hex.LostFocus += (s, e) => Typed();
            var bottom = new StackPanel { Orientation = Orientation.Horizontal };
            bottom.Children.Add(_preview);
            bottom.Children.Add(_hex);

            var all = new StackPanel();
            all.Children.Add(square);
            all.Children.Add(hue);
            all.Children.Add(bottom);
            Child = all;
            Show();
        }

        /// Every hue, for the strip (angle 0) and the round button that opens this panel.
        public static Brush Rainbow(double angle)
        {
            var stops = new GradientStopCollection();
            for (int i = 0; i <= 6; i++) stops.Add(new GradientStop(FromHsv(i * 60, 1, 1), i / 6.0));
            return new LinearGradientBrush(stops, angle);
        }

        static Ellipse Knob(double size) => new()
        {
            Width = size, Height = size, Stroke = Brushes.White, StrokeThickness = 3, IsHitTestVisible = false,
            Effect = new System.Windows.Media.Effects.DropShadowEffect { BlurRadius = 4, ShadowDepth = 0, Opacity = 0.6 },
        };

        string Hex { get { var c = FromHsv(_h, _s, _v); return $"#{c.R:X2}{c.G:X2}{c.B:X2}"; } }

        void Drag(Canvas area, Action<Point> move)
        {
            area.MouseLeftButtonDown += (s, e) => { area.CaptureMouse(); move(e.GetPosition(area)); Show(); e.Handled = true; };
            area.MouseMove += (s, e) => { if (area.IsMouseCaptured) { move(e.GetPosition(area)); Show(); } };
            area.MouseLeftButtonUp += (s, e) => { if (area.IsMouseCaptured) { area.ReleaseMouseCapture(); Commit(); } e.Handled = true; };
        }

        /// Take over what is in the hex box, Enter pressed or not.
        public void Typed()
        {
            string t = _hex.Text.Trim();
            if (t == Hex) return;
            try { (_h, _s, _v) = ToHsv((Color)ColorConverter.ConvertFromString(t.StartsWith("#") ? t : "#" + t)); }
            catch (Exception) { Show(); return; } // not a colour: back to the last one
            Show();
            Commit();
        }

        // Hand over the colour if it changed.
        void Commit()
        {
            if (Hex == _saved) return;
            _saved = Hex;
            _commit(_saved);
        }

        void Show()
        {
            _square.Background = new SolidColorBrush(FromHsv(_h, 1, 1));
            _preview.Background = _knob.Fill = new SolidColorBrush(FromHsv(_h, _s, _v));
            _hueKnob.Fill = _square.Background;
            Canvas.SetLeft(_knob, _s * W - _knob.Width / 2);
            Canvas.SetTop(_knob, (1 - _v) * H - _knob.Height / 2);
            Canvas.SetLeft(_hueKnob, _h / 360 * W - _hueKnob.Width / 2);
            _hex.Text = Hex;
        }

        static Color FromHsv(double h, double s, double v)
        {
            byte F(double n) { double k = (n + h / 60) % 6; return (byte)Math.Round(255 * (v - v * s * Math.Max(0, Math.Min(Math.Min(k, 4 - k), 1)))); }
            return Color.FromRgb(F(5), F(3), F(1));
        }

        static (double h, double s, double v) ToHsv(Color c)
        {
            double r = c.R / 255.0, g = c.G / 255.0, b = c.B / 255.0, max = Math.Max(r, Math.Max(g, b)), d = max - Math.Min(r, Math.Min(g, b));
            double h = d == 0 ? 0 : max == r ? 60 * ((g - b) / d) : max == g ? 60 * ((b - r) / d + 2) : 60 * ((r - g) / d + 4);
            return (h < 0 ? h + 360 : h, max == 0 ? 0 : d / max, max);
        }
    }
}
