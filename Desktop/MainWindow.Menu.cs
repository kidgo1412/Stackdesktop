using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;

namespace DesktopStacks
{
    /// Right-click menus.
    partial class MainWindow
    {
        // ---- right-click: Explorer's own menu ----

        void OnTileRightClick(Tile t, MouseButtonEventArgs e)
        {
            e.Handled = true; // never let it reach the desktop menu behind
            TakeFocus(); // menus close on outside clicks only while our app is in front
            if (t.IsBin) { Select(t); ShowBinMenu(e.GetPosition(_canvas)); return; }
            if (t.IsStack) { ShowStackMenu(t, e.GetPosition(_canvas)); return; }
            _finishRename?.Invoke(true);
            if (!_sel.Contains(t)) Select(t); // right-click inside a selection keeps it, like Explorer
            else _selected = _cursor = t;
            var p = e.GetPosition(_canvas);
            // Shift+right-click = Explorer's full classic menu, as in Windows 11.
            if (Keyboard.Modifiers.HasFlag(ModifierKeys.Shift)) ShowClassicMenu(t, p, extended: true);
            else ShowMenu(t, p);
        }

        void ShowStackMenu(Tile t, Point p)
        {
            bool open = _expanded.Contains(t.Kind);
            var paths = StackPaths(t);
            var row = new List<RowButton>
            {
                new("\uE8C6", AppSettings.L("Cắt hết", "Cut all"), () => CopyToClipboard(paths, cut: true)),
                new("\uE8C8", AppSettings.L("Chép hết", "Copy all"), () => CopyToClipboard(paths, cut: false)),
                new("\uE74D", AppSettings.L("Xoá hết", "Delete all"), () => DeleteStack(t)),
            };
            var items = new List<MenuItemSpec>
            {
                new() { Glyph = open ? "" : "", Text = open ? AppSettings.L("Đóng stack này", "Close this stack") : AppSettings.L("Mở stack này", "Open this stack"),
                        Run = () => ToggleStack(t.Kind) },
                new() { Glyph = "", Text = AppSettings.L("Đóng tất cả stack", "Close all stacks"), Shortcut = "Esc", Run = CloseAllStacks },
                null,
                new() { Glyph = "", Text = AppSettings.L("Sắp xếp theo", "Sort by"), Sub = SortMenu },
                new() { Glyph = "\uF168", Text = AppSettings.L("Nhóm stack theo", "Group stacks by"), Sub = () => new List<MenuItemSpec>
                {
                    new() { Glyph = S.GroupByDate ? "" : "\uE73E", Text = AppSettings.L("Loại file", "Kind"), Run = () => AppSettings.Update(x => x.GroupByDate = false) },
                    new() { Glyph = S.GroupByDate ? "\uE73E" : "", Text = AppSettings.L("Ngày sửa", "Date modified"), Run = () => AppSettings.Update(x => x.GroupByDate = true) },
                } },
            };
            string kind = t.Kind;
            items.Add(new() { Glyph = "\uE8B9", Text = AppSettings.L("Icon của stack", "Stack icon"), Sub = () => new List<MenuItemSpec>
            {
                new() { Glyph = S.StackOneIcon ? "" : "\uE73E", Text = AppSettings.L("3 icon", "Three icons"), Run = () => AppSettings.Update(x => x.StackOneIcon = false) },
                new() { Glyph = S.StackOneIcon ? "\uE73E" : "", Text = AppSettings.L("1 icon mới nhất", "Newest icon only"), Run = () => AppSettings.Update(x => x.StackOneIcon = true) },
            } });
            items.Add(new() { Glyph = "\uE70F", Text = AppSettings.L("Đổi icon…", "Change icon…"), Run = () => { if (StackIcon.Pick(kind)) Layout(); } });
            if (StackIcon.Stamp(kind) != 0)
                items.Add(new() { Glyph = "\uE7A7", Text = AppSettings.L("Icon mặc định", "Default icon"), Run = () => { StackIcon.Clear(kind); Layout(); } });
            if (Bag.AddMenu(paths, null) is MenuItemSpec toBag) items.Insert(items.IndexOf(null), toBag); // the whole stack into a bag
            Win11Menu.Show(_canvas, p, row, items);
        }

        /// Every file of a stack, open or closed.
        List<string> StackPaths(Tile t) => Sorted(_items.Where(i => Kinds.GroupOf(i) == t.Kind)).Select(i => i.Path).ToList();

        // To the Recycle Bin. Asks first: the files of a closed stack are not all visible.
        void DeleteStack(Tile t)
        {
            var paths = StackPaths(t);
            string ask = AppSettings.L($"Chuyển {paths.Count} mục trong \"{Kinds.Label(t.Kind)}\" vào Thùng rác?",
                                       $"Move {paths.Count} items in \"{Kinds.Label(t.Kind)}\" to the Recycle Bin?");
            if (MessageBox.Show(ask, "Desktop Stacks", MessageBoxButton.OKCancel, MessageBoxImage.Question, MessageBoxResult.Cancel) == MessageBoxResult.OK)
                Shell.FileOp(Shell.FO_DELETE, paths, null, Shell.FOF_ALLOWUNDO);
        }

        /// Sort choices for the items inside stacks (also in the settings window).
        public static List<MenuItemSpec> SortMenu()
        {
            const string Check = "";
            MenuItemSpec Choice(string text, bool on, Action<AppSettings> set) =>
                new() { Glyph = on ? Check : "", Text = text, Run = () => AppSettings.Update(set) };
            var list = new List<MenuItemSpec>();
            for (int i = 0; i < SortNames.Length; i++)
            {
                int k = i;
                list.Add(Choice(AppSettings.L(SortNames[i].vn, SortNames[i].en), S.SortBy == k, x => x.SortBy = k));
            }
            list.Add(null);
            list.Add(Choice(AppSettings.L("Tăng dần", "Ascending"), !S.SortDesc, x => x.SortDesc = false));
            list.Add(Choice(AppSettings.L("Giảm dần", "Descending"), S.SortDesc, x => x.SortDesc = true));
            return list;
        }

        public static readonly (string vn, string en)[] SortNames =
            { ("Tên", "Name"), ("Ngày sửa", "Date modified"), ("Ngày tạo", "Date created"), ("Dung lượng", "Size"), ("Loại file", "Type") };

        void ShowClassicMenu(Tile t, Point p, bool extended)
        {
            var pt = _canvas.PointToScreen(p); // physical pixels
            var paths = _sel.Contains(t) ? SelectedPaths() : new List<string> { t.Path };
            if (Shell.ShowContextMenu(Hwnd, paths, (int)pt.X, (int)pt.Y, extended) == "rename") StartRename(t);
        }

        // Windows 11 style menu. Commands go through Explorer's own verbs, so they behave the same.
        void ShowMenu(Tile t, Point p)
        {
            string path = t.Path;
            var paths = _sel.Contains(t) ? SelectedPaths() : new List<string> { path };
            bool multi = paths.Count > 1;
            bool isFolder = !multi && Directory.Exists(path);
            void Verb(string v) => Shell.InvokeVerb(Hwnd, paths, v);

            var row = new List<RowButton>
            {
                new("", AppSettings.L("Cắt", "Cut"), () => CopyToClipboard(paths, cut: true)),
                new("", AppSettings.L("Sao chép", "Copy"), () => CopyToClipboard(paths, cut: false)),
                new("", AppSettings.L("Đổi tên", "Rename"), () => StartRename(t)),
            };
            if (!isFolder) row.Add(new("", AppSettings.L("Chia sẻ", "Share"), () => Verb("Windows.ModernShare")));
            row.Add(new("", AppSettings.L("Xoá", "Delete"), () => Shell.FileOp(Shell.FO_DELETE, paths, null, Shell.FOF_ALLOWUNDO)));
            if (multi) row.RemoveAll(r => r.Text == AppSettings.L("Đổi tên", "Rename"));

            var items = new List<MenuItemSpec>
            {
                new() { Glyph = "", Text = AppSettings.L("Mở", "Open"), Shortcut = "Enter", Run = () => Open(paths) },
            };
            if (!isFolder && !multi)
                items.Add(new() { Glyph = "", Text = AppSettings.L("Mở bằng", "Open with"), Sub = () =>
                {
                    var apps = Shell.OpenWithApps(path).Select(a => new MenuItemSpec { Icon = a.Icon, Glyph = "", Text = a.Name, Run = () => a.Open(path) }).ToList();
                    if (apps.Count > 0) apps.Add(null);
                    apps.Add(new MenuItemSpec { Text = AppSettings.L("Chọn ứng dụng khác", "Choose another app"), Run = () => Verb("openas") });
                    return apps;
                } });
            items.Add(new() { Glyph = "", Text = AppSettings.L("Tạo shortcut", "Create shortcut"), Run = () => Verb("link") });
            if (isFolder) items.Add(new() { Glyph = "", Text = AppSettings.L("Tạo stack cho taskbar", "Make taskbar stack"), Run = () => FolderPopup.MakeShortcut(path) });
            if (Bag.AddMenu(paths, null) is MenuItemSpec toBag) items.Add(toBag);
            items.Add(new() { Glyph = "", Text = AppSettings.L("Sao chép đường dẫn", "Copy as path"), Shortcut = "Ctrl+Shift+C", Run = () => Verb("copyaspath") });
            items.Add(new() { Glyph = "", Text = AppSettings.L("Nén thành", "Compress to"), Sub = () => new List<MenuItemSpec>
            {
                new() { Glyph = "", Text = AppSettings.L("File ZIP", "ZIP File"), Run = () => CompressToZip(path, paths) },
            } });
            string fav = isFolder ? "pintohome" : "pintohomefile";
            items.Add(new() { Glyph = "", Text = AppSettings.L("Thêm vào Yêu thích", "Add to Favorites"), Run = () => Verb(fav) });
            items.Add(null);
            items.Add(new() { Glyph = "", Text = AppSettings.L("Thuộc tính", "Properties"), Shortcut = "Alt+Enter", Run = () => Verb("properties") });
            items.Add(null);
            items.Add(new() { Glyph = "", Text = AppSettings.L("Thêm tuỳ chọn", "Show more options"), Shortcut = "Shift+F10", Run = () => ShowClassicMenu(t, p, extended: false) });

            if (multi) items.RemoveAll(i => i != null && i.Text == AppSettings.L("Thêm vào Yêu thích", "Add to Favorites")); // one item only
            Win11Menu.Show(_canvas, p, row, items);
        }

        // Same result as Windows 11 "Compress to > ZIP File": all items in one zip next to the clicked item and
        // named after it, "name (2).zip" if taken.
        void CompressToZip(string clicked, List<string> paths)
        {
            string dir = System.IO.Path.GetDirectoryName(clicked);
            string name = Directory.Exists(clicked) ? System.IO.Path.GetFileName(clicked) : System.IO.Path.GetFileNameWithoutExtension(clicked);
            string zip = System.IO.Path.Combine(dir, name + ".zip");
            for (int n = 2; File.Exists(zip); n++) zip = System.IO.Path.Combine(dir, $"{name} ({n}).zip");
            System.Threading.Tasks.Task.Run(() =>
            {
                try { ZipTo(zip, paths); }
                catch (Exception ex)
                {
                    try { File.Delete(zip); } catch (Exception) { } // a half-written zip looks like a good one
                    Dispatcher.BeginInvoke(() => MessageBox.Show(ex.Message, "Desktop Stacks"));
                }
            });
        }

        public static void ZipTo(string zip, List<string> paths)
        {
            using var archive = System.IO.Compression.ZipFile.Open(zip, System.IO.Compression.ZipArchiveMode.Create);
            foreach (var path in paths)
            {
                if (!Directory.Exists(path))
                {
                    System.IO.Compression.ZipFileExtensions.CreateEntryFromFile(archive, path, System.IO.Path.GetFileName(path));
                    continue;
                }
                string root = System.IO.Path.GetDirectoryName(path);
                string Entry(string p) => System.IO.Path.GetRelativePath(root, p).Replace('\\', '/');
                archive.CreateEntry(Entry(path) + "/");
                foreach (var d in Directory.EnumerateDirectories(path, "*", SearchOption.AllDirectories)) archive.CreateEntry(Entry(d) + "/");
                foreach (var f in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
                    System.IO.Compression.ZipFileExtensions.CreateEntryFromFile(archive, f, Entry(f));
            }
        }
    }
}
