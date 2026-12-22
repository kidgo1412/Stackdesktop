using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace DesktopStacks
{
    /// Brightness of the wallpaper as drawn on one monitor, to choose black or white names.
    static class Wallpaper
    {
        [ComImport, Guid("B92B56A9-8B55-4E14-9A89-0199BBB6F93B"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IDesktopWallpaper
        {
            void SetWallpaper([MarshalAs(UnmanagedType.LPWStr)] string monitorId, [MarshalAs(UnmanagedType.LPWStr)] string path);
            [return: MarshalAs(UnmanagedType.LPWStr)] string GetWallpaper([MarshalAs(UnmanagedType.LPWStr)] string monitorId);
            [return: MarshalAs(UnmanagedType.LPWStr)] string GetMonitorDevicePathAt(uint index);
            uint GetMonitorDevicePathCount();
            Native.RECT GetMonitorRECT([MarshalAs(UnmanagedType.LPWStr)] string monitorId);
            void SetBackgroundColor(uint color);
            uint GetBackgroundColor();
            void SetPosition(int position);
            int GetPosition(); // 0 center, 1 tile, 2 stretch, 3 fit, 4 fill, 5 span
        }

        [ComImport, Guid("C2CF3110-460E-4fc1-B9D0-8A1C0C9CC4BD")] class DesktopWallpaperClass { }

        const int Scale = 4; // the map is a quarter of the screen size: enough for an average under a name

        static string _key;
        static byte[] _lum;
        static int _w, _h, _left, _top;

        /// Average brightness 0..1 of the wallpaper under a screen rectangle (physical pixels), or -1 if unknown.
        public static double Brightness(Rect screen)
        {
            if (_lum == null) return -1;
            int x0 = Math.Clamp((int)((screen.Left - _left) / Scale), 0, _w - 1), x1 = Math.Clamp((int)((screen.Right - _left) / Scale), 0, _w - 1);
            int y0 = Math.Clamp((int)((screen.Top - _top) / Scale), 0, _h - 1), y1 = Math.Clamp((int)((screen.Bottom - _top) / Scale), 0, _h - 1);
            long sum = 0, n = 0;
            for (int y = y0; y <= y1; y++)
                for (int x = x0; x <= x1; x++) { sum += _lum[y * _w + x]; n++; }
            return n == 0 ? -1 : sum / (255.0 * n);
        }

        /// Rebuilds the map for the monitor that contains this point, if the wallpaper or its layout changed.
        public static void Update(int screenX, int screenY)
        {
            try
            {
                var dw = (IDesktopWallpaper)new DesktopWallpaperClass();
                string id = null; Native.RECT r = default;
                for (uint i = 0; i < dw.GetMonitorDevicePathCount(); i++)
                {
                    string m = dw.GetMonitorDevicePathAt(i);
                    var mr = dw.GetMonitorRECT(m);
                    if (screenX >= mr.Left && screenX < mr.Right && screenY >= mr.Top && screenY < mr.Bottom) { id = m; r = mr; break; }
                }
                if (id == null) { _lum = null; return; }
                string path = dw.GetWallpaper(id);
                int pos = dw.GetPosition();
                uint bg = dw.GetBackgroundColor();
                // Spotlight and slideshows rewrite the same file: its time is part of the key.
                string stamp = !string.IsNullOrEmpty(path) && File.Exists(path) ? File.GetLastWriteTimeUtc(path).Ticks.ToString() : "";
                string key = $"{r.Left},{r.Top},{r.Right},{r.Bottom}|{path}|{stamp}|{pos}|{bg}";
                if (key == _key) return;
                _key = key;
                Build(path, pos, bg, r);
            }
            catch (Exception) { _lum = null; _key = null; }
        }

        static void Build(string path, int pos, uint bg, Native.RECT r)
        {
            int W = r.Right - r.Left, H = r.Bottom - r.Top;
            _w = Math.Max(1, W / Scale); _h = Math.Max(1, H / Scale);
            _left = r.Left; _top = r.Top;
            var dv = new DrawingVisual();
            using (var dc = dv.RenderOpen())
            {
                dc.DrawRectangle(new SolidColorBrush(Color.FromRgb((byte)bg, (byte)(bg >> 8), (byte)(bg >> 16))), null, new Rect(0, 0, _w, _h));
                if (!string.IsNullOrEmpty(path) && File.Exists(path))
                {
                    var frame = BitmapDecoder.Create(new Uri(path), BitmapCreateOptions.DelayCreation, BitmapCacheOption.None).Frames[0];
                    double iw = frame.PixelWidth, ih = frame.PixelHeight;
                    var img = new BitmapImage();
                    img.BeginInit();
                    img.UriSource = new Uri(path);
                    img.CacheOption = BitmapCacheOption.OnLoad; // file closed at once
                    img.DecodePixelWidth = (int)Math.Max(1, Math.Min(iw, Math.Max(_w, iw * _h / ih * 2)));
                    img.EndInit();
                    double s = 1.0 / Scale; // map pixels per screen pixel
                    Rect dest = pos switch
                    {
                        0 => new Rect((W - iw) / 2 * s, (H - ih) / 2 * s, iw * s, ih * s),
                        2 => new Rect(0, 0, _w, _h),
                        3 => Fit(Math.Min(W / iw, H / ih)),
                        _ => Fit(Math.Max(W / iw, H / ih)), // fill, span (span is taken as fill)
                    };
                    Rect Fit(double k) => new Rect((W - iw * k) / 2 * s, (H - ih * k) / 2 * s, iw * k * s, ih * k * s);
                    if (pos == 1)
                        dc.DrawRectangle(new ImageBrush(img) { TileMode = TileMode.Tile, ViewportUnits = BrushMappingMode.Absolute, Viewport = new Rect(0, 0, iw * s, ih * s), Stretch = Stretch.Fill }, null, new Rect(0, 0, _w, _h));
                    else
                        dc.DrawImage(img, dest);
                }
            }
            var rtb = new RenderTargetBitmap(_w, _h, 96, 96, PixelFormats.Pbgra32);
            rtb.Render(dv);
            var px = new byte[_w * _h * 4];
            rtb.CopyPixels(px, _w * 4, 0);
            _lum = new byte[_w * _h];
            for (int i = 0; i < _lum.Length; i++)
                _lum[i] = (byte)((px[i * 4 + 2] * 54 + px[i * 4 + 1] * 183 + px[i * 4] * 19) >> 8); // Rec. 709 weights
        }
    }
}
