using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows.Threading;

namespace DesktopStacks
{
    /// The desktop folders: watching, scanning, sorting, applying settings.
    partial class MainWindow
    {
        // ---- desktop folder contents ----

        void Watch()
        {
            foreach (var dir in _dirs.Where(Directory.Exists))
            {
                var fw = new FileSystemWatcher(dir)
                {
                    NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Attributes,
                };
                FileSystemEventHandler h = (s, e) => Dispatcher.BeginInvoke(RestartRescan);
                fw.Created += h; fw.Deleted += h; fw.Changed += h;
                fw.Renamed += (s, e) => Dispatcher.BeginInvoke(RestartRescan);
                fw.EnableRaisingEvents = true;
                _watchers.Add(fw);
            }
        }

        // Several events come per change (and files still being written): wait for quiet, then rescan.
        void RestartRescan() { _rescan.Stop(); _rescan.Start(); }

        void Rescan()
        {
            var list = new List<DItem>();
            foreach (var dir in _dirs.Where(Directory.Exists))
            {
                try
                {
                    foreach (var f in new DirectoryInfo(dir).EnumerateFileSystemInfos())
                    {
                        if ((f.Attributes & (FileAttributes.Hidden | FileAttributes.System)) != 0) continue;
                        string ext = f.Extension.ToLowerInvariant();
                        string name = f is FileInfo && (ext == ".lnk" || ext == ".url") ? System.IO.Path.GetFileNameWithoutExtension(f.Name) : f.Name;
                        // The stamp is part of the icon cache key: a changed file gets a fresh icon, others keep theirs.
                        list.Add(new DItem(f.FullName, name, Kinds.Of(f), f.LastWriteTimeUtc.Ticks, f.CreationTimeUtc.Ticks, f is FileInfo fi ? fi.Length : 0));
                    }
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
            if (!_firstScan)
            {
                var oldPaths = _items.Select(i => i.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
                foreach (var it in list) if (!oldPaths.Contains(it.Path)) _new.Add(it.Path);
            }
            _firstScan = false;
            var livePaths = list.Select(i => i.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
            _new.RemoveWhere(p => !livePaths.Contains(p));
            _items = list;
            // Drop icons of deleted files and of older versions of changed files.
            var keys = list.Select(i => IconKey(i)).Concat(list.Select(i => IconKey(i, true))).ToHashSet();
            foreach (var old in _icons.Keys.Where(k => !keys.Contains(k)).ToList()) _icons.Remove(old);
            Layout();
            UpdatePanel();
            RefreshBin();
            // Load every icon at idle time, so opening a stack never waits for icons mid-animation.
            foreach (var it in list) if (!_icons.ContainsKey(IconKey(it))) LoadInBackground(it, null);
        }

        static string Look => $"{S.IconSize}|{S.FontSize}|{S.TextFont}|{S.TextRight}|{S.English}|{AppSettings.Badge()}|{AppSettings.Icons()}";
        string _look = Look;
        string _shadow = $"{S.ShadowLevel}|{S.ShadowBlur}";

        /// After a settings change: rebuild the tiles when their look changed (size, name position, language),
        /// otherwise just move them (side, spacing, speed).
        public void ApplySettings()
        {
            string shadow = $"{S.ShadowLevel}|{S.ShadowBlur}";
            if (shadow != _shadow)
            {
                _shadow = shadow;
                foreach (var t in _tiles.Values) SetShadow(t.Label, t.Label.Foreground == DarkText);
            }
            string look = Look;
            if (look == _look) { Layout(); UpdatePanel(); return; }
            _look = look;
            _iconGen++;
            _finishRename?.Invoke(false);
            _canvas.Children.Clear();
            _nameCard = null; _nameTile = null;
            _tiles.Clear();
            _warm.Clear();
            _sel.Clear();
            _selected = null;
            Layout();
            UpdatePanel();
            RefreshBin(); // its icon in the new size
            RestartRescan(); // drops the icons of the old size or colour, preloads the new ones
        }

        // Order of the items inside a stack, from the settings.
        static List<DItem> Sorted(IEnumerable<DItem> group)
        {
            var cmp = StringComparer.CurrentCultureIgnoreCase;
            var list = (S.SortBy switch
            {
                1 => group.OrderBy(i => i.Stamp),
                2 => group.OrderBy(i => i.Created),
                3 => group.OrderBy(i => i.Size),
                4 => group.OrderBy(i => System.IO.Path.GetExtension(i.Path), cmp),
                _ => group.OrderBy(i => i.Name, cmp),
            }).ThenBy(i => i.Name, cmp).ToList();
            if (S.SortDesc) list.Reverse();
            return list;
        }

        public void CloseAllStacks()
        {
            if (_expanded.Count == 0) return;
            _expanded.Clear();
            Layout();
        }
    }
}
