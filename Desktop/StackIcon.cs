using System;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace DesktopStacks
{
    /// A desktop stack's own icon: our copy, %LOCALAPPDATA%\DesktopStacks\StackIcons\<kind>.png. No file = none chosen.
    static class StackIcon
    {
        static string FileOf(string kind) => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DesktopStacks", "StackIcons", kind + ".png");

        /// When the icon was chosen; 0 = none.
        public static long Stamp(string kind) => File.Exists(FileOf(kind)) ? File.GetLastWriteTimeUtc(FileOf(kind)).Ticks : 0;

        /// In the desktop's icon colour, shine and frame; null when the file cannot be read.
        public static ImageSource Load(string kind)
        {
            try
            {
                // From memory: WPF would keep a file's first picture by its path, and hold the file open.
                var png = BitmapFrame.Create(new MemoryStream(File.ReadAllBytes(FileOf(kind))), BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
                return AppSettings.Icons().Apply(png);
            }
            catch (Exception) { return null; }
        }

        /// Asks for a picture, .ico, .exe or .dll. False when cancelled or not readable.
        public static bool Pick(string kind)
        {
            using var dlg = new System.Windows.Forms.OpenFileDialog
            {
                Title = AppSettings.L("Chọn icon cho ", "Pick an icon for ") + Kinds.Label(kind),
                Filter = AppSettings.L("Ảnh, icon, chương trình", "Images, icons, programs") + "|*.png;*.jpg;*.jpeg;*.bmp;*.gif;*.ico;*.exe;*.dll|*.*|*.*",
            };
            return dlg.ShowDialog() == System.Windows.Forms.DialogResult.OK && Set(kind, dlg.FileName);
        }

        public static bool Set(string kind, string source)
        {
            try
            {
                if (Native.GetShellImage(source, 256) is not BitmapSource bmp)
                    throw new IOException(AppSettings.L("Không đọc được icon từ file này.", "Could not read an icon from this file."));
                var enc = new PngBitmapEncoder();
                enc.Frames.Add(BitmapFrame.Create(bmp));
                Directory.CreateDirectory(Path.GetDirectoryName(FileOf(kind)));
                using var f = File.Create(FileOf(kind));
                enc.Save(f);
                return true;
            }
            catch (Exception ex) { MessageBox.Show(ex.Message, "Desktop Stacks"); return false; }
        }

        public static void Clear(string kind)
        {
            try { File.Delete(FileOf(kind)); }
            catch (Exception ex) { MessageBox.Show(ex.Message, "Desktop Stacks"); }
        }
    }
}
