using System;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace DesktopStacks
{
    /// How the desktop's icons are redrawn: in shades of one colour, with a shine, in a frame of one shape.
    /// Gloss: 0 flat, 1 liquid glass, 2 gel, 3 silk. Frame: 0 none, 1 white, 2 black (both slightly see-through), 3 the icon's colour.
    readonly partial record struct IconStyle(Color? Tint, int Gloss, int Frame)
    {
        public bool Plain => Tint == null && Gloss == 0 && Frame == 0;

        public ImageSource Apply(ImageSource icon)
        {
            if (Plain || icon is not BitmapSource src) return icon;
            if (Frame != 0) return Framed(src);
            var px = Pixels(src, out int w, out int h);
            if (Tint is Color c) Colour(px, c);
            if (Gloss != 0) Shine(px, w, h, Gloss);
            return Picture(px, w, h);
        }

        // Not premultiplied: soft edges keep their colour.
        static byte[] Pixels(BitmapSource src, out int w, out int h)
        {
            w = src.PixelWidth; h = src.PixelHeight;
            var px = new byte[w * 4 * h];
            new FormatConvertedBitmap(src, PixelFormats.Bgra32, null, 0).CopyPixels(px, w * 4, 0);
            return px;
        }

        static BitmapSource Picture(byte[] px, int w, int h)
        {
            var done = new FormatConvertedBitmap(BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgra32, null, px, w * 4), PixelFormats.Pbgra32, null, 0);
            var flat = new WriteableBitmap(done); // plain pixels, no chain of sources kept in memory
            flat.Freeze();
            return flat;
        }

        // By brightness: dark parts become a dark shade, the middle the colour itself, light parts near white.
        static void Colour(byte[] px, Color c)
        {
            var map = new byte[3][];
            byte[] col = { c.B, c.G, c.R };
            for (int j = 0; j < 3; j++)
            {
                map[j] = new byte[256];
                for (int i = 0; i < 256; i++)
                {
                    double l = i / 255.0;
                    map[j][i] = (byte)(l < 0.5 ? col[j] * (0.25 + 1.5 * l) : col[j] + (255 - col[j]) * (l - 0.5) * 1.84);
                }
            }
            for (int i = 0; i < px.Length; i += 4)
            {
                int l = (114 * px[i] + 587 * px[i + 1] + 299 * px[i + 2]) / 1000;
                px[i] = map[0][l]; px[i + 1] = map[1][l]; px[i + 2] = map[2][l];
            }
        }

        // Light and shade follow the icon's outline (its alpha), so every shape gets its own rim.
        static void Shine(byte[] px, int w, int h, int gloss)
        {
            var a = new float[w * h];
            int x0 = w, x1 = 0, y0 = h, y1 = 0; // the drawn part: icons leave empty space around them
            for (int y = 0, i = 0; y < h; y++)
                for (int x = 0; x < w; x++, i++)
                {
                    a[i] = px[i * 4 + 3] / 255f;
                    if (a[i] <= 0.5f) continue;
                    x0 = Math.Min(x0, x); x1 = Math.Max(x1, x); y0 = Math.Min(y0, y); y1 = Math.Max(y1, y);
                }
            // Widths are for a 192 px icon: the same look at every size.
            double scale = Math.Max(w, h) / 192.0;
            int R(double r) => Math.Max(1, (int)Math.Round(r * scale));
            int step = R(1);
            var outline = Blur(a, w, h, step);
            var deep = Blur(Blur(Blur(a, w, h, R(9)), w, h, R(9)), w, h, R(7));
            float At(int x, int y) => x < 0 || y < 0 || x >= w || y >= h ? 0 : outline[y * w + x];
            for (int y = 0; y < h; y++)
                for (int x = 0; x < w; x++)
                {
                    int i = (y * w + x) * 4;
                    if (px[i + 3] == 0) continue;
                    double u = (x - x0) / (double)Math.Max(1, x1 - x0), v = (y - y0) / (double)Math.Max(1, y1 - y0);
                    double inner = Math.Clamp((deep[y * w + x] - 0.45) / 0.55, 0, 1), edge = 1 - inner; // edge: 1 at the outline, 0 deep inside
                    // Thin line of light from the top left; negative on the far side.
                    double line = (At(x + step, y) - At(x - step, y)) * 0.55 + (At(x, y + step) - At(x, y - step)) * 0.83;
                    double white, dark, sat;
                    if (gloss == 1) // liquid glass: a crisp line top left, a weaker one bottom right, soft light inside the edge
                    {
                        white = Math.Clamp(line * 1.5, 0, 0.95) + Math.Clamp(-line * 0.75, 0, 0.5) + edge * edge * 0.22 + 0.16 * (1 - v) * (1 - v);
                        dark = Math.Clamp(inner * 0.10 * v, 0, 0.1);
                        sat = 1.12;
                    }
                    else if (gloss == 2) // gel: a blurred highlight on top, light coming back up from the bottom
                    {
                        double hx = (u - 0.5) / 0.62, hy = (v - 0.17) / 0.24, bx = (u - 0.5) / 0.55, by = (v - 1) / 0.36, m = (v - 0.55) / 0.22;
                        white = Math.Exp(-(hx * hx * hx * hx + hy * hy) * 1.3) * 0.50 * (0.35 + 0.65 * inner) + Math.Exp(-(bx * bx + by * by) * 1.4) * 0.26 + Math.Clamp(line * 0.5, 0, 0.3);
                        dark = edge * 0.20 + 0.13 * Math.Exp(-m * m);
                        sat = 1.25;
                    }
                    else // silk: a soft diagonal band of light
                    {
                        double q = u * 0.55 + v * 0.83, b1 = (q - 0.38) / 0.13, b2 = (q - 0.66) / 0.05;
                        white = Math.Exp(-b1 * b1) * 0.34 + Math.Exp(-b2 * b2) * 0.14 + Math.Clamp(line, 0, 0.7);
                        dark = 0.32 * Math.Clamp(q - 0.6, 0, 1);
                        sat = 1.1;
                    }
                    white = Math.Min(white, 0.92);
                    double grey = 0.114 * px[i] + 0.587 * px[i + 1] + 0.299 * px[i + 2];
                    for (int c = 0; c < 3; c++)
                    {
                        double z = Math.Clamp(grey + (px[i + c] - grey) * sat, 0, 255) * (1 - dark);
                        px[i + c] = (byte)Math.Clamp(z + (255 - z) * white, 0, 255);
                    }
                }
        }

        // Box blur with a running sum: the same time for any radius. Outside the picture counts as empty.
        static float[] Blur(float[] s, int w, int h, int r)
        {
            float[] m = new float[w * h], o = new float[w * h];
            Pass(s, m, w, h, 1, w);
            Pass(m, o, h, w, w, 1);
            return o;

            void Pass(float[] from, float[] to, int n, int lines, int next, int nextLine)
            {
                for (int l = 0; l < lines; l++)
                {
                    int p = l * nextLine;
                    double sum = 0;
                    for (int k = 0; k < Math.Min(r, n); k++) sum += from[p + k * next];
                    for (int k = 0; k < n; k++)
                    {
                        if (k + r < n) sum += from[p + (k + r) * next];
                        if (k - r - 1 >= 0) sum -= from[p + (k - r - 1) * next];
                        to[p + k * next] = (float)(sum / (2 * r + 1));
                    }
                }
            }
        }
    }
}
