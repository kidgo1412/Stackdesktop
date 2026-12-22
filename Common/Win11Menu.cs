using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;

namespace DesktopStacks
{
    /// One line of the menu. Sub, if set, builds a submenu when hovered. Null entry = separator.
    class MenuItemSpec
    {
        public string Glyph, Text, Shortcut;
        public ImageSource Icon;
        public Action Run;
        public Func<List<MenuItemSpec>> Sub;
    }

    /// A button of the icon row (Cut, Copy, Rename, Share, Delete).
    record RowButton(string Glyph, string Text, Action Run);

    /// Look-alike of the Windows 11 file context menu (the real one is private to Explorer).
    static class Win11Menu
    {
        const string IconFont = "Segoe Fluent Icons, Segoe MDL2 Assets";
        const string TextFont = "Segoe UI Variable Text, Segoe UI";

        static Popup _open;

        class Theme
        {
            public Brush Text, Dim, Hover, Line;
        }

        static Theme CurrentTheme()
        {
            bool light = IsLight();
            Brush B(byte a, byte r, byte g, byte b) { var s = new SolidColorBrush(Color.FromArgb(a, r, g, b)); s.Freeze(); return s; }
            return light
                ? new Theme { Text = B(255, 26, 26, 26), Dim = B(255, 110, 110, 110), Hover = B(15, 0, 0, 0), Line = B(255, 229, 229, 229) }
                : new Theme { Text = B(255, 255, 255, 255), Dim = B(255, 160, 160, 160), Hover = B(22, 255, 255, 255), Line = B(255, 61, 61, 61) };
        }

        public static bool IsOpen => _open != null;

        public static void Close()
        {
            if (_open != null) _open.IsOpen = false;
            _open = null;
        }

        /// Opens the menu at point p (DIPs, relative to target). It flips left/up near the screen edges;
        /// opening upwards puts the icon row at the bottom, like Windows 11.
        public static void Show(FrameworkElement target, Point p, List<RowButton> row, List<MenuItemSpec> items)
        {
            Close();
            var theme = CurrentTheme();
            var popup = new Popup
            {
                Placement = PlacementMode.Relative,
                PlacementTarget = target,
                StaysOpen = false,
            };
            popup.Opened += (s, e) => Acrylic(popup);

            var rowPanel = BuildRow(row, theme, popup);
            var list = BuildList(items, theme, popup);
            var stack = new StackPanel();
            bool hasRow = row.Count > 0;
            if (hasRow) { stack.Children.Add(rowPanel); stack.Children.Add(Separator(theme)); }
            stack.Children.Add(list);
            var frame = Frame(stack, theme);

            frame.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            var size = frame.DesiredSize;
            double x = p.X + size.Width > target.ActualWidth ? p.X - size.Width : p.X;
            double y = p.Y;
            if (p.Y + size.Height > target.ActualHeight)
            {
                y = Math.Max(0, p.Y - size.Height);
            }
            if (hasRow && y < p.Y)
            {
                stack.Children.Clear();
                stack.Children.Add(list);
                stack.Children.Add(Separator(theme));
                stack.Children.Add(rowPanel);
            }
            popup.HorizontalOffset = x;
            popup.VerticalOffset = y;
            Open(popup, frame);
        }

        /// ComboBox style: the list opens over the box, as wide as it, with the chosen item over the box's text.
        /// WPF keeps the popup on screen.
        public static void ShowDropdown(FrameworkElement box, List<MenuItemSpec> items, int selected)
        {
            MenuItemSpec first = null; // first match of the typed text (Enter picks it)
            Close();
            var theme = CurrentTheme();
            var popup = new Popup { Placement = PlacementMode.Relative, PlacementTarget = box, StaysOpen = false };
            popup.Opened += (s, e) => Acrylic(popup);
            const double rowH = 32, pad = 4;
            const int maxRows = 15;
            UIElement list = BuildList(items, theme, popup);
            ScrollViewer scroll = null;
            // A long list (fonts) scrolls and opens below the box instead of over it.
            if (items.Count > maxRows) list = scroll = new ScrollViewer { Content = list, MaxHeight = maxRows * rowH, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
            UIElement content = list;
            Border frame = null;
            if (items.Count > 8)
            {
                // Long list: typing filters it (accents ignored), Backspace edits, Enter picks the first match,
                // Esc clears the text first and closes on the second press.
                string text = "";
                var hint = new TextBlock { FontFamily = new FontFamily(TextFont), FontSize = 13, Foreground = theme.Dim, VerticalAlignment = VerticalAlignment.Center };
                var hintRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(12, 4, 8, 6) };
                hintRow.Children.Add(new TextBlock { Text = "\uE721", FontFamily = new FontFamily(IconFont), FontSize = 13, Foreground = theme.Dim, Margin = new Thickness(0, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center });
                hintRow.Children.Add(hint);
                var shown = new Border { Child = list };
                void Refresh()
                {
                    hint.Text = text.Length == 0 ? AppSettings.L("Gõ để tìm…", "Type to search…") : text;
                    hint.Foreground = text.Length == 0 ? theme.Dim : theme.Text;
                    var found = text.Length == 0 ? items : items.Where(i => i != null && Fold(i.Text).Contains(Fold(text))).ToList();
                    UIElement l = BuildList(found, theme, popup);
                    if (found.Count == 0) l = new TextBlock { Text = AppSettings.L("Không có kết quả", "No results"), FontFamily = new FontFamily(TextFont), FontSize = 14, Foreground = theme.Dim, Margin = new Thickness(12, 6, 8, 8) };
                    if (found.Count > maxRows) l = new ScrollViewer { Content = l, MaxHeight = maxRows * rowH, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
                    shown.Child = l;
                    if (text.Length > 0) first = found.FirstOrDefault(i => i != null);
                }
                Refresh();
                var host = new StackPanel();
                host.Children.Add(hintRow);
                host.Children.Add(shown);
                content = host;
                frame = Frame(content, theme);
                frame.PreviewTextInput += (s, e) =>
                {
                    if (e.Text.Length == 0 || char.IsControl(e.Text[0])) return;
                    text += e.Text; Refresh(); e.Handled = true;
                };
                frame.PreviewKeyDown += (s, e) =>
                {
                    if (e.Key == Key.Back && text.Length > 0) { text = text[..^1]; Refresh(); e.Handled = true; }
                    else if (e.Key == Key.Escape && text.Length > 0) { text = ""; Refresh(); e.Handled = true; }
                    else if (e.Key == Key.Enter && first?.Run != null && text.Length > 0) { var run = first.Run; Run(popup, run); e.Handled = true; }
                };
            }
            frame ??= Frame(content, theme);
            frame.MinWidth = box.ActualWidth + 8; // + the frame's padding on both sides
            popup.HorizontalOffset = -pad;
            popup.VerticalOffset = scroll != null || items.Count > 8 ? box.ActualHeight + 2 : (box.ActualHeight - rowH) / 2 - pad - Math.Max(0, selected) * rowH;
            if (scroll != null) popup.Opened += (s, e) => scroll.ScrollToVerticalOffset(Math.Max(0, selected - maxRows / 2) * rowH);
            Open(popup, frame);
        }

        // Lower case without accents (đ -> d), so "ari" finds "Árial" and "dong" finds "Đồng".
        static string Fold(string t)
        {
            var d = (t ?? "").ToLowerInvariant().Replace('đ', 'd').Normalize(System.Text.NormalizationForm.FormD);
            return new string(d.Where(c => System.Globalization.CharUnicodeInfo.GetUnicodeCategory(c) != System.Globalization.UnicodeCategory.NonSpacingMark).ToArray());
        }

        /// Opens a plain menu (no icon row) at the mouse, e.g. for the tray icon. WPF keeps it on screen.
        public static void ShowAtMouse(FrameworkElement owner, List<MenuItemSpec> items)
        {
            Close();
            var popup = new Popup { Placement = PlacementMode.MousePoint, PlacementTarget = owner, StaysOpen = false };
            popup.Opened += (s, e) => Acrylic(popup);
            Open(popup, Frame(BuildList(items, CurrentTheme(), popup), CurrentTheme()));
        }

        static void Open(Popup popup, Border frame)
        {
            popup.Child = frame;
            popup.Closed += (s, e) => { if (_open == popup) _open = null; };
            _open = popup;
            popup.IsOpen = true;
            frame.Focusable = true;
            frame.KeyDown += (s, e) => { if (e.Key == Key.Escape) Close(); };
            Keyboard.Focus(frame);
        }

        // The blur, border and shadow come from Windows (DWM), see Acrylic(); the tint on top gives the
        // dark / light colour of the real Windows 11 menus (the bare system acrylic is a mid grey).
        static Border Frame(UIElement content, Theme theme) => new Border
        {
            Background = Brushes.Transparent,
            Padding = new Thickness(4),
            MinWidth = 260,
            Child = content,
            SnapsToDevicePixels = true,
        };

        [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);
        [DllImport("dwmapi.dll")] static extern int DwmExtendFrameIntoClientArea(IntPtr hwnd, ref MARGINS m);
        [StructLayout(LayoutKind.Sequential)] struct MARGINS { public int l, r, t, b; }
        [StructLayout(LayoutKind.Sequential)] struct ACCENTPOLICY { public int AccentState, AccentFlags; public uint GradientColor; public int AnimationId; }
        [StructLayout(LayoutKind.Sequential)] struct WINCOMPATTRDATA { public int Attribute; public IntPtr Data; public int SizeOfData; }
        [DllImport("user32.dll")] static extern int SetWindowCompositionAttribute(IntPtr hwnd, ref WINCOMPATTRDATA data);

        // Windows 11 acrylic ("transient window" backdrop), as used by the real menus.
        public static void Acrylic(Popup popup)
        {
            if (PresentationSource.FromVisual(popup.Child) is not HwndSource src) return;
            src.CompositionTarget.BackgroundColor = Colors.Transparent;
            Acrylic(src.Handle);
        }

        public static void Acrylic(IntPtr hwnd) => Acrylic(hwnd, IsLight(), IsLight() ? 0x99F3F3F3u : 0x88202020u);

        public static void Acrylic(IntPtr hwnd, bool light, uint tint)
        {
            var m = new MARGINS { l = -1, r = -1, t = -1, b = -1 };
            DwmExtendFrameIntoClientArea(hwnd, ref m);
            int dark = light ? 0 : 1;
            DwmSetWindowAttribute(hwnd, 20 /*DWMWA_USE_IMMERSIVE_DARK_MODE*/, ref dark, 4);
            int round = 2; // DWMWCP_ROUND
            DwmSetWindowAttribute(hwnd, 33 /*DWMWA_WINDOW_CORNER_PREFERENCE*/, ref round, 4);
            // The system "transient" backdrop is a heavy grey; the accent API blurs what is behind
            // with our own tint (AABBGGRR), which is much closer to the real menu.
            var accent = new ACCENTPOLICY { AccentState = 4 /*ACCENT_ENABLE_ACRYLICBLURBEHIND*/, AccentFlags = 2, GradientColor = tint };
            int size = Marshal.SizeOf(accent);
            IntPtr ptr = Marshal.AllocHGlobal(size);
            try
            {
                Marshal.StructureToPtr(accent, ptr, false);
                var data = new WINCOMPATTRDATA { Attribute = 19 /*WCA_ACCENT_POLICY*/, Data = ptr, SizeOfData = size };
                SetWindowCompositionAttribute(hwnd, ref data);
            }
            finally { Marshal.FreeHGlobal(ptr); }
        }

        public static bool IsLight() => Microsoft.Win32.Registry.GetValue(
            @"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", "AppsUseLightTheme", 1) is int v && v != 0;

        static UIElement Separator(Theme theme) =>
            new Border { Height = 1, Background = theme.Line, Margin = new Thickness(-4, 4, -4, 4) };

        static void Run(Popup owner, Action action)
        {
            owner.IsOpen = false;
            Close();
            // Let the menu close first, so dialogs and focus go where they should.
            Application.Current.Dispatcher.BeginInvoke(action);
        }

        static UIElement BuildRow(List<RowButton> row, Theme theme, Popup owner)
        {
            var panel = new UniformGrid { Rows = 1 };
            foreach (var b in row)
            {
                var content = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center };
                content.Children.Add(new TextBlock { Text = b.Glyph, FontFamily = new FontFamily(IconFont), FontSize = 16, Foreground = theme.Text, HorizontalAlignment = HorizontalAlignment.Center });
                content.Children.Add(new TextBlock { Text = b.Text, FontFamily = new FontFamily(TextFont), FontSize = 12, Foreground = theme.Text, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 4, 0, 0) });
                var cell = new Border { Background = Brushes.Transparent, CornerRadius = new CornerRadius(4), Padding = new Thickness(8, 8, 8, 6), MinWidth = 50, Child = content };
                Hover(cell, theme);
                cell.MouseLeftButtonUp += (s, e) => Run(owner, b.Run);
                panel.Children.Add(cell);
            }
            return panel;
        }

        static StackPanel BuildList(List<MenuItemSpec> items, Theme theme, Popup owner)
        {
            var panel = new StackPanel();
            Popup sub = null;
            foreach (var it in items)
            {
                if (it == null) { panel.Children.Add(Separator(theme)); continue; }

                var grid = new Grid();
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(32) });
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                UIElement icon = it.Icon != null
                    ? new Image { Source = it.Icon, Width = 16, Height = 16 }
                    : new TextBlock { Text = it.Glyph ?? "", FontFamily = new FontFamily(IconFont), FontSize = 16, Foreground = theme.Text };
                ((FrameworkElement)icon).HorizontalAlignment = HorizontalAlignment.Left;
                ((FrameworkElement)icon).VerticalAlignment = VerticalAlignment.Center;
                grid.Children.Add(icon);

                var text = new TextBlock { Text = it.Text, FontFamily = new FontFamily(TextFont), FontSize = 14, Foreground = theme.Text, VerticalAlignment = VerticalAlignment.Center };
                Grid.SetColumn(text, 1);
                grid.Children.Add(text);

                var right = it.Sub != null
                    ? new TextBlock { Text = "", FontFamily = new FontFamily(IconFont), FontSize = 12, Foreground = theme.Text, Margin = new Thickness(24, 0, 4, 0), VerticalAlignment = VerticalAlignment.Center }
                    : new TextBlock { Text = it.Shortcut ?? "", FontFamily = new FontFamily(TextFont), FontSize = 12, Foreground = theme.Dim, Margin = new Thickness(24, 0, 4, 0), VerticalAlignment = VerticalAlignment.Center };
                Grid.SetColumn(right, 2);
                grid.Children.Add(right);

                var cell = new Border { Background = Brushes.Transparent, CornerRadius = new CornerRadius(4), Padding = new Thickness(12, 0, 8, 0), Height = 32, Child = grid };
                Hover(cell, theme);
                panel.Children.Add(cell);

                cell.MouseEnter += (s, e) =>
                {
                    if (sub != null) { sub.IsOpen = false; sub = null; }
                    if (it.Sub == null) return;
                    var subItems = it.Sub();
                    if (subItems.Count == 0) return;
                    sub = new Popup
                    {
                        Placement = PlacementMode.Right,
                        PlacementTarget = cell,
                        HorizontalOffset = 4,
                        VerticalOffset = -5,
                        StaysOpen = true,
                        Child = Frame(BuildList(subItems, theme, owner), theme),
                    };
                    // Inside the item's tree, so clicks in the submenu count as clicks inside the menu.
                    grid.Children.Add(sub);
                    var me = sub;
                    me.Opened += (s2, e2) => Acrylic(me);
                    me.Closed += (s2, e2) => grid.Children.Remove(me);
                    owner.Closed += (s2, e2) => me.IsOpen = false;
                    sub.IsOpen = true;
                };
                if (it.Run != null) cell.MouseLeftButtonUp += (s, e) => Run(owner, it.Run);
            }
            return panel;
        }

        static void Hover(Border b, Theme theme)
        {
            b.MouseEnter += (s, e) => b.Background = theme.Hover;
            b.MouseLeave += (s, e) => b.Background = Brushes.Transparent;
        }
    }
}
