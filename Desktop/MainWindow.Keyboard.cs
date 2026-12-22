using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;

namespace DesktopStacks
{
    /// Keyboard shortcuts, arrow keys, clipboard.
    partial class MainWindow
    {
        // ---- keyboard: F2, Delete, Enter, Ctrl+C / X / V ----

        void OnKey(object sender, KeyEventArgs e)
        {
            if (_renameBox != null) return;
            bool ctrl = Keyboard.Modifiers.HasFlag(ModifierKeys.Control);
            var file = _selected != null && _sel.Contains(_selected) && !_selected.IsStack && !_selected.Removing ? _selected : null;

            if (e.Key == Key.Escape && _typedBox is { IsOpen: true }) { EndTyped(); e.Handled = true; return; } // also "no match" and the select-style box
            if (_spBox is { IsOpen: true } && HandleSearchKey(e)) { e.Handled = true; return; }
            if (ctrl && e.Key == Key.V) { Paste(); e.Handled = true; return; }
            if (e.Key == Key.Escape)
            {
                // Like Explorer, Esc first cancels a pending cut (WM_CLIPBOARDUPDATE then clears the fade); next Esc closes stacks.
                if (_cut.Count > 0) { try { Clipboard.Clear(); } catch (Exception) { } }
                else CloseAllStacks();
                e.Handled = true; return;
            }
            // Keys of the Explorer desktop, which no longer gets them
            bool ctrlOnly = Keyboard.Modifiers == ModifierKeys.Control;
            if (e.Key == Key.F5) { Rescan(); e.Handled = true; return; }
            if (ctrlOnly && e.Key == Key.Z) { Native.DesktopCommand(Native.DesktopUndo); e.Handled = true; return; }
            if (ctrlOnly && e.Key == Key.Y) { Native.DesktopCommand(Native.DesktopRedo); e.Handled = true; return; }
            if (Keyboard.Modifiers == (ModifierKeys.Control | ModifierKeys.Shift) && e.Key == Key.N) { NewFolder(); e.Handled = true; return; }
            if (e.Key == Key.System && e.SystemKey == Key.F4)
            {
                // Alt+F4 on the desktop = the Shut Down Windows dialog; it must not close our window
                dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("Shell.Application"));
                shell.ShutdownWindows();
                e.Handled = true;
                return;
            }
            if (ctrl && e.Key == Key.A)
            {
                // Ctrl+A: every file shown (loose files and open stacks)
                SetSelection(_fileOrder.Select(k => _tiles[k]).Where(x => !x.Removing).ToList(), _selected);
                e.Handled = true;
                return;
            }
            if (!ctrl && e.Key is (Key.Left or Key.Right or Key.Up or Key.Down))
            {
                MoveCursor(e.Key, Keyboard.Modifiers.HasFlag(ModifierKeys.Shift));
                e.Handled = true;
                return;
            }
            if (e.Key == Key.Tab && _typed.Length > 0 && _hits.Count > 1 && (Keyboard.Modifiers & ~ModifierKeys.Shift) == 0)
            {
                // Tab / Shift+Tab: one match at a time (same name, other type)
                bool back = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift);
                _hitAt = _hitAt < 0 ? (back ? _hits.Count - 1 : 0) : (_hitAt + (back ? -1 : 1) + _hits.Count) % _hits.Count;
                ShowTyped($"{_hitAt + 1}/{_hits.Count}");
                SelectHit(_hits[_hitAt]);
                e.Handled = true;
                return;
            }
            if (e.Key == Key.Back && _typed.Length > 0)
            {
                // Vietnamese keyboards (Unikey) send Backspace + the accented letter
                _typed = _typed[..^1];
                ShowTyped("");
                if (SearchPanelOn) UpdateSearchPanel();
                e.Handled = true;
                return;
            }
            if (_selected is { IsStack: true, Removing: false } stack && _sel.Contains(stack))
            {
                if (e.Key == Key.Enter) { if (stack.IsBin) OpenBin(); else ToggleStack(stack.Kind); }
                else if (stack.IsBin) return;
                else if (ctrlOnly && e.Key is (Key.C or Key.X)) CopyToClipboard(StackPaths(stack), cut: e.Key == Key.X);
                else if (e.Key == Key.Delete && Keyboard.Modifiers == ModifierKeys.None) DeleteStack(stack);
                else return;
                e.Handled = true;
                return;
            }
            if (file == null) return;
            var paths = SelectedPaths();
            bool shift = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift);
            // Shortcuts shown in the menu
            if (e.Key == Key.System && e.SystemKey == Key.Enter) Shell.InvokeVerb(Hwnd, paths, "properties");
            else if (ctrl && shift && e.Key == Key.C) Shell.InvokeVerb(Hwnd, paths, "copyaspath");
            else if ((shift && e.Key == Key.F10) || (e.Key == Key.System && e.SystemKey == Key.F10 && shift)) ShowClassicMenu(file, new Point(file.X + 40, file.Y + 40), extended: false);
            else if (e.Key == Key.Apps) ShowMenu(file, new Point(file.X + 40, file.Y + 40));
            else if (e.Key == Key.F2) StartRename(file);
            else if (e.Key == Key.Enter) Open(paths);
            else if (e.Key == Key.Delete)
            {
                // Delete = Recycle Bin, Shift+Delete = permanently (Windows asks to confirm)
                Shell.FileOp(Shell.FO_DELETE, paths, null, shift ? (ushort)0 : Shell.FOF_ALLOWUNDO);
            }
            else if (ctrl && (e.Key == Key.C || e.Key == Key.X)) CopyToClipboard(paths, cut: e.Key == Key.X);
            else return;
            e.Handled = true;
        }

        // Ctrl+Shift+N: new folder on the desktop, ready to be named.
        void NewFolder()
        {
            string name = AppSettings.L("Thư mục mới", "New folder");
            string path = System.IO.Path.Combine(UserDesktop, name);
            for (int n = 2; Directory.Exists(path) || File.Exists(path); n++) path = System.IO.Path.Combine(UserDesktop, $"{name} ({n})");
            Directory.CreateDirectory(path);
            Rescan();
            string key = "f:" + path;
            if (!_fileOrder.Contains(key) && !ToggleStack("Thư mục", select: path, rename: true)) return; // opened as a panel, renamed there
            Select(_tiles[key]);
            EnsureVisible(_tiles[key]);
            // The name box is placed over the label: wait until the tile has stopped moving.
            var wait = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(S.AnimMs + 60) };
            wait.Tick += (s, e) => { wait.Stop(); if (_tiles.TryGetValue(key, out var t) && Shown(t)) StartRename(t); };
            wait.Start();
        }

        bool Shown(Tile t) => t != null && !t.Removing && _tiles.TryGetValue(t.Key, out var cur) && cur == t;

        // Arrow keys: go to the next tile on screen. Shift extends the selection over files (stacks are skipped).
        void MoveCursor(Key key, bool shift)
        {
            var from = Shown(_cursor) ? _cursor : Shown(_selected) ? _selected : null;
            if (from == null)
            {
                Select(_tiles.Values.Where(t => !t.Removing).OrderBy(t => S.AlignLeft ? t.X : -t.X).ThenBy(t => t.Y).FirstOrDefault());
                return;
            }
            bool range = shift && Shown(_selected) && !_selected.IsStack;
            bool vertical = key is Key.Up or Key.Down;
            int dir = key is Key.Down or Key.Right ? 1 : -1;
            var next = _tiles.Values
                .Where(t => !t.Removing && !(range && t.IsStack))
                .Where(t => vertical ? Math.Abs(t.X - from.X) < 1 && (t.Y - from.Y) * dir > 1 : (t.X - from.X) * dir > 1)
                .OrderBy(t => vertical ? 0 : Math.Abs(t.X - from.X)).ThenBy(t => Math.Abs(t.Y - from.Y))
                .FirstOrDefault();
            if (next == null) return;
            if (range) SelectRange(next, add: false);
            else Select(next);
            EnsureVisible(next);
        }

        internal static void CopyToClipboard(IEnumerable<string> paths, bool cut)
        {
            var data = new DataObject();
            var list = new StringCollection();
            foreach (var p in paths) list.Add(p);
            data.SetFileDropList(list);
            // Same marker Explorer uses: 2 = move (cut), 5 = copy
            data.SetData("Preferred DropEffect", new MemoryStream(BitConverter.GetBytes(cut ? 2 : 5)));
            Clipboard.SetDataObject(data, true);
        }

        [DllImport("user32.dll")] static extern bool AddClipboardFormatListener(IntPtr hwnd);

        // Which files are on the clipboard as "cut": their icons are drawn faded.
        void ReadCut()
        {
            var cut = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                if (Clipboard.ContainsFileDropList() && Clipboard.GetData("Preferred DropEffect") is MemoryStream ms
                    && ms.Length >= 4 && (BitConverter.ToInt32(ms.ToArray(), 0) & 2) != 0)
                    foreach (string p in Clipboard.GetFileDropList()) cut.Add(p);
            }
            catch (Exception) { return; } // clipboard busy: keep the faded state as it was
            _cut = cut;
            foreach (var t in _tiles.Values) Paint(t);
        }

        async void Paste()
        {
            if (!Clipboard.ContainsFileDropList()) return;
            var files = Clipboard.GetFileDropList().Cast<string>().ToArray();
            bool cut = Clipboard.GetData("Preferred DropEffect") is MemoryStream ms && ms.Length >= 4
                       && (BitConverter.ToInt32(ms.ToArray(), 0) & 2) != 0;
            uint seq = Native.GetClipboardSequenceNumber();
            bool ok = await Shell.FileOp(cut ? Shell.FO_MOVE : Shell.FO_COPY, files, UserDesktop, Shell.FOF_ALLOWUNDO | Shell.FOF_RENAMEONCOLLISION);
            // Keep the cut when the move failed or was cancelled, or when something else was copied meanwhile.
            if (cut && ok && seq == Native.GetClipboardSequenceNumber()) Clipboard.Clear();
        }
    }
}
