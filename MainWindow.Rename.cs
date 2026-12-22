using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;

namespace DesktopStacks
{
    /// Inline rename.
    partial class MainWindow
    {
        // ---- inline rename ----

        void StartRename(Tile t)
        {
            if (_renameBox != null) return;
            string shown = t.Label.Text;
            string hiddenExt = shown == System.IO.Path.GetFileName(t.Path) ? "" : System.IO.Path.GetExtension(t.Path); // .lnk / .url
            var at = t.Label.TranslatePoint(new Point(0, 0), _canvas); // over the name, wherever it sits
            var box = new TextBox
            {
                Text = shown,
                Width = S.TextRight ? t.Label.ActualWidth : t.ActualWidth,
                FontSize = S.FontSize,
                TextAlignment = S.TextRight ? TextAlignment.Left : TextAlignment.Center,
                TextWrapping = TextWrapping.Wrap,
            };
            Canvas.SetLeft(box, S.TextRight ? at.X : t.X);
            Canvas.SetTop(box, at.Y);
            _canvas.Children.Add(box);
            t.Label.Visibility = Visibility.Hidden; // the box replaces the name while editing
            _renameBox = box;

            bool done = false;
            void Finish(bool commit)
            {
                if (done) return;
                done = true;
                _renameBox = null;
                _finishRename = null;
                Keyboard.Focus(_canvas); // keep keys working for the next F2
                _canvas.Children.Remove(box);
                t.Label.Visibility = Visibility.Visible;
                string name = box.Text.Trim();
                if (!commit || name.Length == 0 || name == shown) return;
                // A name with a backslash or ":" is a path: the rename would move the file away.
                if (name.IndexOfAny(System.IO.Path.GetInvalidFileNameChars()) >= 0 || name.Trim('.').Length == 0)
                {
                    Dispatcher.BeginInvoke(() => MessageBox.Show(AppSettings.L("Tên file không hợp lệ. Không dùng các ký tự:", "Invalid file name. These characters are not allowed:") + "\n\\ / : * ? \" < > |", "Desktop Stacks"));
                    return;
                }
                string target = System.IO.Path.Combine(System.IO.Path.GetDirectoryName(t.Path), name + hiddenExt);
                _renamed = (t.Path, target);
                Shell.FileOp(Shell.FO_RENAME, new[] { t.Path }, target, Shell.FOF_ALLOWUNDO);
            }
            _finishRename = Finish;
            box.KeyDown += (s, e) =>
            {
                if (e.Key == Key.Enter) { Finish(true); e.Handled = true; }
                else if (e.Key == Key.Escape) { Finish(false); e.Handled = true; }
            };
            box.LostKeyboardFocus += (s, e) => Finish(true);

            Activate();
            box.Focus();
            // Select the name without its extension, like Explorer.
            int dot = shown.LastIndexOf('.');
            box.Select(0, hiddenExt == "" && dot > 0 && !Directory.Exists(t.Path) ? dot : shown.Length);
        }
    }
}
