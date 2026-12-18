using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;

namespace DesktopStacks
{
    /// The icons that follow the mouse during a drag: a small click-through window on top of everything.
    class DragGhost : Window
    {
        readonly Grid _root = new() { RenderTransformOrigin = new Point(0.5, 0.5), Opacity = 0.85 };
        readonly ScaleTransform _scale = new(1, 1);
        IntPtr _hwnd;
        Point _at; // centre, physical pixels

        public DragGhost(List<ImageSource> icons, int count, double size)
        {
            WindowStyle = WindowStyle.None;
            AllowsTransparency = true;
            Background = Brushes.Transparent;
            ShowInTaskbar = false;
            ShowActivated = false;
            Topmost = true;
            ResizeMode = ResizeMode.NoResize;
            IsHitTestVisible = false;
            Width = Height = size + 32;
            Left = Top = -32000;
            _root.RenderTransform = _scale;
            Content = _root;

            // Same fan as a closed stack, so landing on it shows no jump.
            double[] angle = { 0, 3, -4 };
            double[] dx = { 0, 4, -4 };
            for (int i = icons.Count - 1; i >= 0; i--)
                _root.Children.Add(new Image
                {
                    Source = icons[i], Width = size, Height = size,
                    RenderTransformOrigin = new Point(0.5, 1), RenderTransform = new TransformGroup { Children = { new RotateTransform(angle[i]), new TranslateTransform(dx[i], 0) } },
                });
            if (count > 1)
                _root.Children.Add(new Border
                {
                    Background = new SolidColorBrush(AppSettings.Badge()), CornerRadius = new CornerRadius(9),
                    MinWidth = 18, Height = 18, Padding = new Thickness(5, 0, 5, 0),
                    HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top,
                    Child = new TextBlock
                    {
                        Text = count.ToString(), Foreground = Brushes.White, FontSize = 10, FontWeight = FontWeights.SemiBold,
                        HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
                    },
                });

            SourceInitialized += (s, e) =>
            {
                _hwnd = new WindowInteropHelper(this).Handle;
                HwndSource.FromHwnd(_hwnd).CompositionTarget.RenderMode = RenderMode.SoftwareOnly; // as the desktop window
                long ex = (long)Native.GetWindowLongPtr(_hwnd, Native.GWL_EXSTYLE);
                // Transparent to the mouse: the drop target is the window under it.
                Native.SetWindowLongPtr(_hwnd, Native.GWL_EXSTYLE, (IntPtr)(ex | Native.WS_EX_TOOLWINDOW | 0x20 /*WS_EX_TRANSPARENT*/ | 0x08000000 /*WS_EX_NOACTIVATE*/));
            };
        }

        [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr h, out Native.RECT r);

        void Place(Point p)
        {
            _at = p;
            GetWindowRect(_hwnd, out var r);
            Native.SetWindowPos(_hwnd, (IntPtr)(-1) /*HWND_TOPMOST*/, (int)Math.Round(p.X - (r.Right - r.Left) / 2.0), (int)Math.Round(p.Y - (r.Bottom - r.Top) / 2.0), 0, 0,
                Native.SWP_NOACTIVATE | 0x1 /*SWP_NOSIZE*/);
        }

        public void Follow() => Place(Native.CursorPos());

        /// Fly to a screen point (physical pixels), then close. Shrink: disappear into it. Otherwise done() shows
        /// the real icon under the ghost first, and the ghost then fades away: no flicker.
        public void FlyTo(Point to, bool shrink, int ms, Action done)
        {
            var from = _at;
            var clock = Stopwatch.StartNew();
            EventHandler frame = null;
            frame = (s, e) =>
            {
                double t = Math.Min(1, clock.Elapsed.TotalMilliseconds / ms);
                double k = shrink ? t * t : 1 - Math.Pow(1 - t, 3);
                Place(from + (to - from) * k);
                if (shrink) { _scale.ScaleX = _scale.ScaleY = 1 - 0.8 * k; _root.Opacity = 0.85 * (1 - 0.7 * k); }
                else _root.Opacity = 0.85 + 0.15 * k;
                if (t < 1) return;
                CompositionTarget.Rendering -= frame;
                done();
                if (shrink) { Close(); return; }
                var fade = new System.Windows.Media.Animation.DoubleAnimation(0, TimeSpan.FromMilliseconds(120));
                fade.Completed += (s2, e2) => Close();
                _root.BeginAnimation(OpacityProperty, fade);
            };
            CompositionTarget.Rendering += frame;
        }
    }
}
