using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Media;

namespace DesktopStacks
{
    /// Bags: taskbar stacks of references. A bag's pinned shortcut points at an empty folder (so the taskbar stack
    /// plumbing works as is: pin, click, hold files on the button); its items are paths in a text file next to that
    /// folder, never copies. Bags live in %LOCALAPPDATA%\DesktopStacks\Bags\<name> (list: <name>.txt, colour:
    /// <name>.color). The first bag, made before there could be several, is DesktopStacks\The Bag with bag.txt.
    static class Bag
    {
        static string Root => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DesktopStacks");
        static string BagsRoot => Path.Combine(Root, "Bags");
        static string Legacy => Path.Combine(Root, "The Bag");

        static string Norm(string folder) => folder?.Trim().Trim('"').TrimEnd('\\') ?? "";

        public static bool Is(string folder)
        {
            string f = Norm(folder);
            return string.Equals(f, Legacy, StringComparison.OrdinalIgnoreCase)
                || string.Equals(Path.GetDirectoryName(f), BagsRoot, StringComparison.OrdinalIgnoreCase);
        }

        /// The bag's name: set with Rename (kept in <folder>.name), else its folder's name. The folder never changes,
        /// because the pinned taskbar button points at it.
        public static string NameOf(string folder)
        {
            folder = Norm(folder);
            try { if (File.Exists(folder + ".name")) { string n = File.ReadAllText(folder + ".name").Trim(); if (n.Length > 0) return n; } } catch (Exception) { }
            return Path.GetFileName(folder);
        }

        /// New name: "Send to" follows it; the pinned button keeps its old tooltip until it is pinned again.
        public static void Rename(string folder, string name)
        {
            folder = Norm(folder);
            name = name.Trim();
            string old = Path.Combine(SendToDir, NameOf(folder) + ".lnk");
            File.WriteAllText(folder + ".name", name);
            try { if (File.Exists(old)) File.Move(old, Path.Combine(SendToDir, name + ".lnk"), true); } catch (Exception) { }
        }

        /// Every bag (its folder), the oldest first.
        public static List<string> All()
        {
            var list = new List<string>();
            if (Directory.Exists(Legacy)) list.Add(Legacy);
            if (Directory.Exists(BagsRoot)) list.AddRange(Directory.GetDirectories(BagsRoot).OrderBy(Directory.GetCreationTime));
            return list;
        }

        static string ListFile(string folder) =>
            string.Equals(Norm(folder), Legacy, StringComparison.OrdinalIgnoreCase) ? Path.Combine(Root, "bag.txt") : Norm(folder) + ".txt";

        public static bool Exists(string p) => File.Exists(p) || Directory.Exists(p);

        /// Its drive or share is not there (USB pulled, network down): the item is kept, shown dimmed.
        public static bool Offline(string p)
        {
            try { string root = Path.GetPathRoot(p); return !string.IsNullOrEmpty(root) && !Directory.Exists(root); }
            catch (Exception) { return true; }
        }

        /// The bag's paths, oldest first. Gone ones (moved by a Shift drag, cut and pasted, deleted) are dropped;
        /// ones on a drive that is not there now are kept.
        public static List<string> Load(string folder)
        {
            string file = ListFile(folder);
            List<string> all;
            try { all = File.Exists(file) ? File.ReadAllLines(file).Where(l => l.Length > 0).ToList() : new List<string>(); }
            catch (IOException) { return new List<string>(); } // briefly locked (antivirus, sync): show nothing rather than fail
            var live = all.Where(p => Exists(p) || Offline(p)).ToList();
            if (live.Count != all.Count)
            {
                Save(folder, live);
                lock (Gone) { var g = Gone.TryGetValue(Norm(folder), out var x) ? x : Gone[Norm(folder)] = new List<string>(); g.AddRange(all.Except(live)); }
            }
            return live;
        }

        // Items whose file was deleted or moved, dropped from the list: the bag tells the user once, next time it shows.
        static readonly Dictionary<string, List<string>> Gone = new(StringComparer.OrdinalIgnoreCase);

        public static List<string> TakeGone(string folder)
        {
            lock (Gone) { if (!Gone.Remove(Norm(folder), out var g)) return new List<string>(); return g; }
        }

        static void Save(string folder, List<string> paths)
        {
            try { File.WriteAllLines(ListFile(folder), paths); }
            catch (IOException) { }
        }

        /// Adds paths not in the bag yet; returns how many were new. The bag's button flashes like a stack's new file.
        public static int Add(string folder, IEnumerable<string> paths)
        {
            var list = Load(folder);
            var added = paths.Select(p => p.TrimEnd('\\'))
                             .Where(p => Exists(p) && !Is(p) && !list.Contains(p, StringComparer.OrdinalIgnoreCase))
                             .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (added.Count == 0) return 0;
            list.AddRange(added);
            Save(folder, list);
            foreach (var p in added) StackNotify.Notify(folder, p);
            return added.Count;
        }

        /// Takes paths out of the bag only: the files themselves stay where they are.
        public static void Remove(string folder, IEnumerable<string> paths)
        {
            var gone = new HashSet<string>(paths, StringComparer.OrdinalIgnoreCase);
            Save(folder, Load(folder).Where(p => !gone.Contains(p)).ToList());
        }

        public static void Clear(string folder) => Save(folder, new List<string>());

        /// Undo of a remove / clear: the list as it was, plus anything added since.
        public static void Restore(string folder, List<string> before)
        {
            var now = Load(folder);
            Save(folder, before.Concat(now.Where(p => !before.Contains(p, StringComparer.OrdinalIgnoreCase))).ToList());
        }

        /// Files dragged out of a bag ask for a copy ("Preferred DropEffect"): our own drop targets copy then,
        /// unless Shift asks for a move, even on the same drive.
        public static bool WantsCopy(IDataObject data, DragDropKeyStates keys)
        {
            if ((keys & DragDropKeyStates.ShiftKey) != 0) return false;
            try { return data.GetData("Preferred DropEffect") is MemoryStream ms && ms.Length >= 4 && (BitConverter.ToInt32(ms.ToArray(), 0) & 2) == 0; }
            catch (Exception) { return false; }
        }

        /// "Add to <bag>" for a file menu: one item for a single bag, a submenu for several; null when there is no bag.
        public static MenuItemSpec AddMenu(IList<string> paths, Action done)
        {
            var bags = All();
            if (bags.Count == 0) return null;
            MenuItemSpec To(string f, string text) => new() { Glyph = "\uE7BF", Text = text, Run = () => { Add(f, paths); done?.Invoke(); } };
            if (bags.Count == 1) return To(bags[0], AppSettings.L($"Thêm vào {NameOf(bags[0])}", $"Add to {NameOf(bags[0])}"));
            return new MenuItemSpec { Glyph = "\uE7BF", Text = AppSettings.L("Thêm vào bag", "Add to bag"), Sub = () => bags.Select(f => To(f, NameOf(f))).ToList() };
        }

        // ---- making, removing ----

        static string TaskbarDir => Path.Combine(Root, "Taskbar");
        static string SendToDir => Environment.GetFolderPath(Environment.SpecialFolder.SendTo);
        static string IconMark => Path.Combine(Root, "bag-icon-1");

        /// Why a name cannot be used, or null.
        public static string BadName(string name, string except = null)
        {
            name = name?.Trim() ?? "";
            if (name.Length == 0) return AppSettings.L("Hãy đặt tên cho bag.", "Give the bag a name.");
            if (name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || name.Trim('.').Length == 0)
                return AppSettings.L("Tên không được có các ký tự \\ / : * ? \" < > |", "A name cannot have \\ / : * ? \" < > |");
            bool self = except != null && (string.Equals(NameOf(except), name, StringComparison.OrdinalIgnoreCase) || string.Equals(Path.GetFileName(Norm(except)), name, StringComparison.OrdinalIgnoreCase));
            if (!self && (All().Any(f => string.Equals(NameOf(f), name, StringComparison.OrdinalIgnoreCase)) || File.Exists(Path.Combine(TaskbarDir, name + ".lnk"))))
                return AppSettings.L("Đã có bag hoặc stack tên này.", "There is a bag or stack with this name already.");
            return null;
        }

        /// A new bag: its folder, its taskbar shortcut (shown in Explorer for the user to pin) and "Send to > <name>".
        public static void Create(string name, int color)
        {
            name = name.Trim();
            string folder = Path.Combine(BagsRoot, name);
            Directory.CreateDirectory(folder);
            try { File.WriteAllText(folder + ".color", color.ToString()); } catch (Exception) { }
            MakeShortcut(folder);
        }

        /// The bag's taskbar shortcut (again, e.g. after it was unpinned and deleted). Send to gets the same shortcut:
        /// the launcher gets the bag's folder, then the chosen files, and hands them to us.
        public static void MakeShortcut(string folder) =>
            FolderPopup.MakeShortcut(folder, lnk => { SetIcon(lnk, folder); File.Copy(lnk, Path.Combine(SendToDir, NameOf(folder) + ".lnk"), true); });

        /// Takes a bag away: its folder, list, shortcuts and Send to entry. The files in it are not touched.
        /// The pinned button stays until the user unpins it (Windows lets only the user do that).
        public static void Delete(string folder, string lnk)
        {
            folder = Norm(folder);
            foreach (var f in new[] { ListFile(folder), folder + ".color", lnk, Path.Combine(SendToDir, NameOf(folder) + ".lnk"), folder + ".name" })
                try { if (f != null && File.Exists(f)) File.Delete(f); } catch (Exception) { }
            if (lnk != null && Directory.Exists(TaskbarDir))
                foreach (var ico in Directory.GetFiles(TaskbarDir, Path.GetFileNameWithoutExtension(lnk) + " *.ico"))
                    try { File.Delete(ico); } catch (Exception) { }
            try { Directory.Delete(folder); } catch (Exception) { }
            StackNotify.Start();
        }

        /// The first bag, made before it had its own icon: give its shortcuts (and the pinned copy) the bag icon, once.
        public static void EnsureIcon()
        {
            string lnk = Path.Combine(TaskbarDir, "The Bag.lnk");
            if (File.Exists(IconMark) || !File.Exists(lnk) || !Directory.Exists(Legacy)) return;
            SetIcon(lnk, Legacy);
            try { File.WriteAllText(IconMark, ""); } catch (Exception) { }
            try { string sendTo = Path.Combine(SendToDir, "The Bag.lnk"); if (File.Exists(sendTo)) File.Copy(lnk, sendTo, true); } catch (Exception) { }
        }

        public static void SetIcon(string lnk, string folder) => FolderPopup.ChangeIcon(lnk, folder, null, Icon(256, ColorOf(folder)));

        public static int ColorOf(string folder)
        {
            try { return int.TryParse(File.ReadAllText(Norm(folder) + ".color"), out int c) ? c % Palette.Length : 0; }
            catch (Exception) { return 0; }
        }

        /// The first colour no bag has yet (the first one again when all are taken).
        public static int NextColor()
        {
            var used = All().Select(ColorOf).ToHashSet();
            for (int i = 0; i < Palette.Length; i++) if (!used.Contains(i)) return i;
            return 0;
        }

        // Light top, deep bottom, handle. Amber first: it stands apart from the blue folders on the taskbar.
        public static readonly (Color top, Color bottom, Color handle)[] Palette =
        {
            (Color.FromRgb(0xFF, 0xC2, 0x4D), Color.FromRgb(0xF2, 0x7A, 0x1A), Color.FromRgb(0x9A, 0x52, 0x10)),
            (Color.FromRgb(0x6C, 0xC4, 0xFF), Color.FromRgb(0x1F, 0x7A, 0xE0), Color.FromRgb(0x14, 0x4C, 0x8F)),
            (Color.FromRgb(0x7E, 0xE0, 0x8A), Color.FromRgb(0x22, 0xA0, 0x4B), Color.FromRgb(0x14, 0x63, 0x2E)),
            (Color.FromRgb(0xFF, 0x8F, 0xB1), Color.FromRgb(0xE5, 0x3D, 0x74), Color.FromRgb(0x8F, 0x20, 0x45)),
            (Color.FromRgb(0xC3, 0x9B, 0xFF), Color.FromRgb(0x84, 0x4C, 0xE8), Color.FromRgb(0x50, 0x2A, 0x93)),
            (Color.FromRgb(0x6F, 0xE3, 0xD9), Color.FromRgb(0x14, 0xA3, 0x9A), Color.FromRgb(0x0C, 0x62, 0x5C)),
        };

        /// A tote bag in one of the bag colours.
        public static System.Windows.Media.Imaging.BitmapSource Icon(int px, int color = 0)
        {
            var (top, bottom, handleColor) = Palette[Math.Clamp(color, 0, Palette.Length - 1)];
            var v = new DrawingVisual();
            using (var g = v.RenderOpen())
            {
                g.PushTransform(new ScaleTransform(px / 256.0, px / 256.0));
                // Handle behind the body.
                var handle = new Pen(new SolidColorBrush(handleColor), 15) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
                g.DrawGeometry(null, handle, Geometry.Parse("M 88,100 L 88,72 A 40,40 0 0 1 168,72 L 168,100"));
                // Body: slightly wider at the bottom, rounded corners.
                var body = Geometry.Parse("M 62,84 L 194,84 Q 204,84 205,94 L 218,212 Q 220,232 200,232 L 56,232 Q 36,232 38,212 L 51,94 Q 52,84 62,84 Z");
                g.DrawGeometry(new LinearGradientBrush(top, bottom, 90), null, body);
                // Top band and a soft shine on the left.
                g.PushClip(body);
                g.DrawRectangle(new SolidColorBrush(Color.FromArgb(0x55, 0xFF, 0xFF, 0xFF)), null, new Rect(30, 84, 200, 22));
                g.DrawRectangle(new SolidColorBrush(Color.FromArgb(0x30, 0x00, 0x00, 0x00)), null, new Rect(30, 106, 200, 3));
                g.DrawGeometry(new SolidColorBrush(Color.FromArgb(0x38, 0xFF, 0xFF, 0xFF)), null, Geometry.Parse("M 56,112 L 78,112 L 70,224 L 46,224 Z"));
                g.Pop();
                // Handle rivets.
                var rivet = new SolidColorBrush(handleColor);
                g.DrawEllipse(rivet, null, new Point(88, 100), 7, 7);
                g.DrawEllipse(rivet, null, new Point(168, 100), 7, 7);
                g.Pop();
            }
            var bmp = new System.Windows.Media.Imaging.RenderTargetBitmap(px, px, 96, 96, PixelFormats.Pbgra32);
            bmp.Render(v);
            bmp.Freeze();
            return bmp;
        }
    }
}
