using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace DesktopStacks
{
    /// Dragging files out and dropping onto tiles.
    partial class MainWindow
    {
        // ---- drag out to Explorer / other apps; drop onto folder tiles ----

        void OnTileMouseMove(Tile t, MouseEventArgs e)
        {
            if (_dragTile != t || e.LeftButton != MouseButtonState.Pressed) return;
            var d = e.GetPosition(this) - _dragStart;
            if (Math.Abs(d.X) < SystemParameters.MinimumHorizontalDragDistance && Math.Abs(d.Y) < SystemParameters.MinimumVerticalDragDistance) return;
            _dragTile = null;
            var files = t.IsStack ? StackPaths(t) : _sel.Contains(t) ? SelectedPaths() : new List<string> { t.Path };
            var data = new DataObject(DataFormats.FileDrop, files.ToArray());

            // The originals are dimmed and their icons follow the mouse.
            var mine = t.IsStack ? _tiles.Values.Where(x => x == t || x.ParentKey == t.Key).ToHashSet()
                : _sel.Contains(t) ? SelectedFiles().ToHashSet() : new HashSet<Tile> { t };
            SetDragging(mine);
            var icons = files.Take(3).Select(f => _items.Find(i => i.Path == f)).Where(i => i != null).Select(IconOf).ToList();
            if (t.OneIcon) icons = new List<ImageSource> { ((System.Windows.Controls.Image)t.IconHost.Children[0]).Source };
            var ghost = new DragGhost(icons, files.Count, IconSize * StackScale(t)); // as drawn on the tile
            ghost.Show();
            ghost.Follow();

            var effect = DragDropEffects.None;
            bool dropped = false;
            GiveFeedbackEventHandler feedback = (s, a) =>
            {
                effect = a.Effects;
                if (!OverDesktop()) return;
                // The files are already on the desktop: nothing to copy or move there, so no such cursor.
                a.UseDefaultCursors = false;
                Mouse.SetCursor(Cursors.Arrow);
                a.Handled = true;
            };
            QueryContinueDragEventHandler query = (s, a) =>
            {
                ghost.Follow();
                if (a.EscapePressed || a.KeyStates.HasFlag(DragDropKeyStates.LeftMouseButton)) return;
                bool desktop = OverDesktop();
                dropped = !desktop && effect != DragDropEffects.None;
                // Explorer would try to move the files onto themselves ("source and destination are the same").
                if (desktop) { a.Action = DragAction.Cancel; a.Handled = true; }
            };
            t.GiveFeedback += feedback;
            t.QueryContinueDrag += query;
            _ownDrag = true;
            _dropTile = null;
            try { DragDrop.DoDragDrop(t, data, DragDropEffects.Copy | DragDropEffects.Move | DragDropEffects.Link); }
            finally
            {
                _ownDrag = false;
                t.GiveFeedback -= feedback;
                t.QueryContinueDrag -= query;
                EndDrag(t, ghost, mine, dropped);
            }
        }

        HashSet<Tile> _dragging = new(); // tiles being dragged, drawn dimmed
        Tile _dropTile;                  // our folder / Recycle Bin tile that took the drop

        void SetDragging(HashSet<Tile> tiles)
        {
            _dragging = tiles;
            foreach (var x in _tiles.Values) Paint(x);
        }

        static bool OverDesktop()
        {
            var p = Native.CursorPos();
            return IsDesktopWindow(WindowFromPoint(new POINT { X = (int)p.X, Y = (int)p.Y }));
        }

        // The three icons of a stack are drawn smaller than a single icon.
        static double StackScale(Tile t) => t.IsStack && !t.IsBin && !t.OneIcon ? 0.86 : 1;

        // Dropped on our tile: the icons vanish into it. Not dropped: they fly back home.
        async void EndDrag(Tile source, DragGhost ghost, HashSet<Tile> mine, bool dropped)
        {
            var goal = _dropTile ?? (dropped ? null : source);
            bool into = _dropTile != null;
            void Done()
            {
                if (into) Bounce(goal);
                else if (!dropped && _dragging == mine) SetDragging(new());
            }
            if (goal == null || PresentationSource.FromVisual(goal) == null) { ghost.Close(); Done(); }
            else
            {
                var host = goal.IconHost;
                ghost.FlyTo(host.PointToScreen(new Point(host.ActualWidth / 2, host.ActualHeight - IconSize * StackScale(goal) / 2)), into, into ? 220 : 280, Done);
            }
            // Moved files disappear with the next rescan: keep them dimmed until then, instead of a flash.
            await System.Threading.Tasks.Task.Delay(1200);
            if (_dragging == mine) SetDragging(new());
            if (!_ownDrag) CloseSpring();
        }

        // A folder or the Recycle Bin swells while files hang over it.
        static void GrowOnDrag(Tile t)
        {
            void Grow(double to)
            {
                t.Scale.BeginAnimation(ScaleTransform.ScaleXProperty, Anim(to));
                t.Scale.BeginAnimation(ScaleTransform.ScaleYProperty, Anim(to));
            }
            t.DragEnter += (s, e) => { if (e.Data.GetDataPresent(DataFormats.FileDrop)) Grow(1.12); };
            t.DragLeave += (s, e) => Grow(1);
        }

        // Hold files over the closed Folders stack: it opens, so they can be dropped on a folder inside.
        string _springKind; // stack opened this way: closed again after the drag

        void SpringOpen(Tile t)
        {
            var wait = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(600) };
            wait.Tick += (s, e) =>
            {
                wait.Stop();
                if (t.Expanded || !Shown(t)) return;
                if (ToggleStack(t.Kind)) _springKind = t.Kind; // a panel closes by itself
            };
            t.AllowDrop = true;
            t.DragEnter += (s, e) => { if (!t.Expanded && !_dragging.Contains(t) && e.Data.GetDataPresent(DataFormats.FileDrop)) wait.Start(); };
            t.DragLeave += (s, e) => wait.Stop();
            t.DragOver += (s, e) => { e.Effects = DragDropEffects.None; e.Handled = true; };
            t.Drop += (s, e) => { wait.Stop(); e.Effects = DragDropEffects.None; e.Handled = true; };
        }

        void CloseSpring()
        {
            if (_springKind != null && _expanded.Remove(_springKind)) Layout();
            _springKind = null;
        }

        static string[] DroppedFiles(DragEventArgs e) =>
            e.Data.GetDataPresent(DataFormats.FileDrop) ? (string[])e.Data.GetData(DataFormats.FileDrop) : null;

        static DragDropEffects DropEffectFor(Tile folder, DragEventArgs e)
        {
            var files = DroppedFiles(e);
            if (files == null || files.Any(f => string.Equals(f, folder.Path, StringComparison.OrdinalIgnoreCase))) return DragDropEffects.None;
            // Like Explorer: move on the same drive, copy from another one; Ctrl = copy, Shift = move.
            bool sameDrive = files.All(f => string.Equals(System.IO.Path.GetPathRoot(f), System.IO.Path.GetPathRoot(folder.Path), StringComparison.OrdinalIgnoreCase));
            var want = e.KeyStates.HasFlag(DragDropKeyStates.ControlKey) || Bag.WantsCopy(e.Data, e.KeyStates) ? DragDropEffects.Copy
                : e.KeyStates.HasFlag(DragDropKeyStates.ShiftKey) || sameDrive ? DragDropEffects.Move
                : DragDropEffects.Copy;
            return e.AllowedEffects.HasFlag(want) ? want : DragDropEffects.Copy & e.AllowedEffects;
        }

        void OnDropOnFolder(Tile folder, DragEventArgs e)
        {
            var effect = DropEffectFor(folder, e);
            e.Handled = true;
            if (effect == DragDropEffects.None) { e.Effects = effect; return; }
            RunDrop(effect == DragDropEffects.Copy ? Shell.FO_COPY : Shell.FO_MOVE, DroppedFiles(e), folder.Path, folder, e);
        }

        bool _ownDrag; // the files being dragged come from this window

        void RunDrop(uint func, string[] files, string to, Tile target, DragEventArgs e)
        {
            // "Move" would tell the source to delete its files; we do the whole move ourselves.
            e.Effects = func == Shell.FO_COPY ? DragDropEffects.Copy : DragDropEffects.None;
            var op = Shell.FileOp(func, files, to, Shell.FOF_ALLOWUNDO);
            if (_ownDrag) { _dropTile = target; return; } // the icons still have to fly into it
            Bounce(target);
            CloseSpring();
            // Another app may delete its temporary files (e.g. 7-Zip) once the drop returns: wait, with the UI alive.
            var frame = new DispatcherFrame();
            op.ContinueWith(_ => frame.Continue = false);
            Dispatcher.PushFrame(frame);
        }
    }
}
