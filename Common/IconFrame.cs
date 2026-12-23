using System;
using System.Collections.Concurrent;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace DesktopStacks
{
    /// The frame around an icon: every icon gets the same rounded shape.
    readonly partial record struct IconStyle
    {
        const double Inner = 0.66;  // the icon's share of the frame
        const double Margin = 0.01; // room for the soft edge
        const double Narrow = 2.5;  // a longer picture is shown whole inside the frame, not cut to fill it

        /// How much of the frame covers the wallpaper; the icon itself stays solid.
        double Cover => Frame switch { 1 => 0.90, 2 => 0.74, _ => 1 };
        public bool SeeThrough => Frame is 1 or 2;

        /// The frame's outline in a square.
        public static Geometry Outline(Rect r)
        {
            double a = r.Width * (0.5 - Margin), cx = r.X + r.Width / 2, cy = r.Y + r.Height / 2;
            var g = new StreamGeometry();
            using (var c = g.Open())
                for (int i = 0; i < 120; i++)
                {
                    double t = i * Math.PI / 60, x = Math.Cos(t), y = Math.Sin(t);
                    var p = new Point(cx + a * Math.Sign(x) * Math.Pow(Math.Abs(x), 0.4), cy + a * Math.Sign(y) * Math.Pow(Math.Abs(y), 0.4));
                    if (i == 0) c.BeginFigure(p, true, true); else c.LineTo(p, false, true);
                }
            g.Freeze();
            return g;
        }

        /// The thumbnail size to ask for, so that a picture cut to a square still has enough pixels.
        public static int PhotoPx(ImageSource thumb, int px)
        {
            if (thumb is not BitmapSource b) return px;
            double ratio = Ratio(b);
            return ratio is > 1.1 and <= Narrow ? (int)Math.Ceiling(px * ratio) : px;
        }

        static double Ratio(BitmapSource b) => (double)Math.Max(b.PixelWidth, b.PixelHeight) / Math.Min(b.PixelWidth, b.PixelHeight);

        /// A picture or video thumbnail, in its own colours: fills the frame. A very long one, or a drawing with a
        /// see-through background, is shown whole on it.
        public ImageSource Photo(ImageSource thumb)
        {
            if (Frame == 0 || thumb is not BitmapSource b) return thumb;
            var part = Drawn(b, out bool solid);
            return !solid ? part == null ? thumb : OnFrame(part, Inner, true) : Ratio(b) > Narrow ? OnFrame(b, 0.84, true) : Fill(b);
        }

        // The icon without the empty space around it, or null when nothing is drawn. solid: a picture without any.
        static BitmapSource Drawn(BitmapSource icon, out bool solid)
        {
            var px = Pixels(icon, out int w, out int h);
            int full = 0, x0 = w, x1 = -1, y0 = h, y1 = -1;
            for (int y = 0, i = 3; y < h; y++)
                for (int x = 0; x < w; x++, i += 4)
                {
                    if (px[i] == 255) full++;
                    if (px[i] <= 40) continue;
                    x0 = Math.Min(x0, x); x1 = Math.Max(x1, x); y0 = Math.Min(y0, y); y1 = Math.Max(y1, y);
                }
            solid = full > 0.98 * w * h;
            return x1 < 0 ? null : new CroppedBitmap(icon, new Int32Rect(x0, y0, x1 - x0 + 1, y1 - y0 + 1));
        }

        ImageSource Framed(BitmapSource icon)
        {
            var part = Drawn(icon, out bool solid);
            if (part == null) return icon;
            // A stack's own icon can be a picture: it fills the frame, not a rectangle inside it.
            if (solid && Ratio(icon) <= Narrow) return new IconStyle(Tint, Gloss, 0).Apply(Fill(icon));
            return OnFrame(part, Inner, false);
        }

        // The middle square of a picture, cut to the outline.
        static BitmapSource Fill(BitmapSource b)
        {
            int n = Math.Min(b.PixelWidth, b.PixelHeight);
            var px = Pixels(new CroppedBitmap(b, new Int32Rect((b.PixelWidth - n) / 2, (b.PixelHeight - n) / 2, n, n)), out _, out _);
            var shape = Mask(n);
            for (int i = 0; i < shape.Length; i++) px[i * 4 + 3] = (byte)(px[i * 4 + 3] * shape[i]);
            return Picture(px, n, n);
        }

        BitmapSource OnFrame(BitmapSource icon, double share, bool photo)
        {
            int n = Math.Clamp((int)Math.Round(Math.Max(icon.PixelWidth, icon.PixelHeight) / share), 32, 256);
            double k = n * share / Math.Max(icon.PixelWidth, icon.PixelHeight);
            // Resized premultiplied (no dark fringe), then worked on with plain colours.
            var fit = new TransformedBitmap(new FormatConvertedBitmap(icon, PixelFormats.Pbgra32, null, 0), new ScaleTransform(k, k));
            var ic = Pixels(fit, out int w, out int h);
            bool white = Frame == 1 || Frame == 3 && photo; // a picture on its own colour would be hard to see
            var main = Tint ?? (Frame == 3 ? MainColour(ic) : Colors.White);
            if (!photo)
            {
                if (Frame == 3) OnColour(ic, main); else if (Tint is Color c) Colour(ic, c);
            }

            Color top, bottom;
            if (white) { top = Colors.White; bottom = Tint == null ? Color.FromRgb(236, 239, 244) : Mix(Colors.White, main, 0.13); }
            else if (Frame == 2) { top = Color.FromRgb(58, 61, 68); bottom = Color.FromRgb(26, 28, 33); }
            else { top = Mix(main, Colors.White, 0.22); bottom = Mix(main, Colors.Black, 0.18); }

            // Drawn solid first: the shine reads the outline from the alpha. The see-through part comes last.
            var shape = Mask(n);
            var px = new byte[n * n * 4];
            var cover = new float[n * n]; // where the icon is
            int left = (n - w) / 2, up = (n - h) / 2, rim = Math.Max(1, n / 96);
            for (int y = 0, i = 0; y < n; y++)
            {
                var bg = Mix(top, bottom, y / (double)n);
                for (int x = 0; x < n; x++, i++)
                {
                    if (shape[i] == 0) continue;
                    double b = bg.B, g = bg.G, r = bg.R;
                    if (Frame == 2) // a faint light edge keeps the black frame visible on a dark wallpaper
                    {
                        double far = Math.Min(Math.Min(At(x - rim, y), At(x + rim, y)), Math.Min(At(x, y - rim), At(x, y + rim)));
                        double e = 0.22 * (1 - far);
                        b += (255 - b) * e; g += (255 - g) * e; r += (255 - r) * e;
                    }
                    int ix = x - left, iy = y - up;
                    if (ix >= 0 && iy >= 0 && ix < w && iy < h)
                    {
                        int j = (iy * w + ix) * 4;
                        float a = cover[i] = ic[j + 3] / 255f;
                        b += (ic[j] - b) * a; g += (ic[j + 1] - g) * a; r += (ic[j + 2] - r) * a;
                    }
                    px[i * 4] = (byte)b; px[i * 4 + 1] = (byte)g; px[i * 4 + 2] = (byte)r; px[i * 4 + 3] = (byte)(255 * shape[i]);
                }
            }
            if (Gloss != 0 && !photo) Shine(px, n, n, Gloss);
            if (SeeThrough)
                for (int i = 0; i < shape.Length; i++) px[i * 4 + 3] = (byte)(255 * shape[i] * (Cover + (1 - Cover) * cover[i]));
            return Picture(px, n, n);

            float At(int x, int y) => x < 0 || y < 0 || x >= n || y >= n ? 0 : shape[y * n + x];
        }

        static Color Mix(Color a, Color b, double t) =>
            Color.FromRgb((byte)(a.R + (b.R - a.R) * t), (byte)(a.G + (b.G - a.G) * t), (byte)(a.B + (b.B - a.B) * t));

        // The colour an icon is known by: the average of its strongest hue (averaging all of them, a yellow and
        // blue icon came out olive). Grey icons give a neutral grey.
        static Color MainColour(byte[] px)
        {
            const int Hues = 24;
            var sum = new double[Hues, 4]; // b, g, r, weight
            for (int i = 0; i < px.Length; i += 4)
            {
                int b = px[i], g = px[i + 1], r = px[i + 2], max = Math.Max(b, Math.Max(g, r)), d = max - Math.Min(b, Math.Min(g, r));
                if (d == 0) continue;
                double h = max == r ? (g - b) / (double)d : max == g ? (b - r) / (double)d + 2 : (r - g) / (double)d + 4; // -1..5
                double m = d / 255.0 * d / 255.0 * px[i + 3] / 255.0;
                int k = (int)((h + 6) % 6 / 6 * Hues) % Hues;
                sum[k, 0] += b * m; sum[k, 1] += g * m; sum[k, 2] += r * m; sum[k, 3] += m;
            }
            double Near(int k, int c) => sum[(k + Hues - 1) % Hues, c] + sum[k, c] + sum[(k + 1) % Hues, c];
            int best = 0;
            for (int k = 1; k < Hues; k++) if (Near(k, 3) > Near(best, 3)) best = k;
            double w = Near(best, 3);
            return w < px.Length / 4 * 0.004 ? Color.FromRgb(128, 134, 143) : Color.FromRgb((byte)(Near(best, 2) / w), (byte)(Near(best, 1) / w), (byte)(Near(best, 0) / w));
        }

        // On a coloured frame the icon goes from a dark shade of that colour to white, so letters stay readable.
        static void OnColour(byte[] px, Color main)
        {
            var dark = Mix(main, Colors.Black, 0.5);
            for (int i = 0; i < px.Length; i += 4)
            {
                double l = (0.114 * px[i] + 0.587 * px[i + 1] + 0.299 * px[i + 2]) / 255;
                var c = Mix(dark, Colors.White, Math.Clamp((l - 0.18) / 0.44, 0, 1));
                px[i] = c.B; px[i + 1] = c.G; px[i + 2] = c.R;
            }
        }

        // How much of each pixel lies inside the outline.
        static float[] Mask(int n) => _masks.GetOrAdd(n, MakeMask);
        static readonly ConcurrentDictionary<int, float[]> _masks = new();

        static float[] MakeMask(int n)
        {
            const int Sub = 4;
            var p = new double[n * Sub]; // |x|^5 at each sample: the outline is |x|^5 + |y|^5 = 1
            for (int i = 0; i < p.Length; i++) p[i] = Math.Pow(Math.Abs(((i + 0.5) / Sub - n / 2.0) / (n * (0.5 - Margin))), 5);
            var m = new float[n * n];
            for (int y = 0; y < n * Sub; y++)
                for (int x = 0; x < n * Sub; x++)
                    if (p[x] + p[y] <= 1) m[y / Sub * n + x / Sub] += 1f / (Sub * Sub);
            return m;
        }
    }
}
