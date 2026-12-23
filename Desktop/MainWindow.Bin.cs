using System.Collections.Generic;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Effects;

namespace DesktopStacks
{
    /// The Recycle Bin tile.
    partial class MainWindow
    {
        // ---- Recycle Bin tile ----

        const string BinKey = "bin";
        const int WM_BINCHANGED = 0x8000 + 1; // WM_APP + 1, from Shell.WatchBin
        uint _binWatch;
        bool _binQuery, _binAgain;
        ImageSource _binIcon;

        Tile MakeBin()
        {
            var t = NewTile(BinKey, AppSettings.L("Thùng rác", "Recycle Bin"));
            t.IsStack = t.IsBin = true;
            t.AllowDrop = true;
            t.DragOver += (s, e) => { e.Effects = DroppedFiles(e) != null ? DragDropEffects.Move & e.AllowedEffects : DragDropEffects.None; e.Handled = true; };
            t.Drop += (s, e) =>
            {
                e.Handled = true;
                var files = DroppedFiles(e);
                if (files != null && e.AllowedEffects.HasFlag(DragDropEffects.Move)) RunDrop(Shell.FO_DELETE, files, null, t, e);
                else e.Effects = DragDropEffects.None;
            };
            GrowOnDrag(t);
            var binImg = new Image { Width = IconSize, Height = IconSize, VerticalAlignment = VerticalAlignment.Bottom, Source = _binIcon,
                Effect = new DropShadowEffect { BlurRadius = 6, ShadowDepth = 1, Opacity = 0.5 } };
            RenderOptions.SetBitmapScalingMode(binImg, BitmapScalingMode.HighQuality);
            t.IconHost.Children.Add(binImg);
            return t;
        }

        // Empty or full icon. Off the UI thread: a big bin takes time to count.
        async void RefreshBin()
        {
            _binAgain = true;
            if (_binQuery) return; // one at a time; changes come in bursts
            _binQuery = true;
            while (_binAgain)
            {
                await System.Threading.Tasks.Task.Delay(300);
                _binAgain = false;
                _binIcon = Native.BinIcon(await System.Threading.Tasks.Task.Run(Shell.BinHasItems), IconPx);
                _binIcon = AppSettings.Icons().Apply(_binIcon);
                if (_tiles.TryGetValue(BinKey, out var t)) ((Image)t.IconHost.Children[0]).Source = _binIcon;
            }
            _binQuery = false;
        }

        static void OpenBin() => Process.Start(new ProcessStartInfo("explorer.exe", "shell:RecycleBinFolder"));

        void ShowBinMenu(Point p) => Win11Menu.Show(_canvas, p, new List<RowButton>(), new List<MenuItemSpec>
        {
            new() { Glyph = "\uE8E5", Text = AppSettings.L("Mở", "Open"), Shortcut = "Enter", Run = OpenBin },
            new() { Glyph = "\uE74D", Text = AppSettings.L("Dọn sạch Thùng rác", "Empty Recycle Bin"), Run = Shell.EmptyBin },
            null,
            new() { Glyph = "\uE90F", Text = AppSettings.L("Thuộc tính", "Properties"), Run = () => Shell.InvokeVerb(Hwnd, Shell.BinPath, "properties") },
        });
    }
}
