using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;

namespace DesktopStacks
{
    /// Settings window (double-click the tray icon), laid out like Windows 11 Settings: a navigation pane on the left,
    /// one card per setting (icon, name, description, control on the right). Changes apply at once.
    class SettingsWindow : Window
    {
        const string Glyphs = "Segoe Fluent Icons, Segoe MDL2 Assets";
        readonly bool _light = Win11Menu.IsLight();
        Brush TextBrush => _light ? Brushes.Black : Brushes.White;
        Brush DimBrush => new SolidColorBrush(_light ? Color.FromRgb(96, 96, 96) : Color.FromRgb(170, 170, 170));
        // Windows 11 card and control fills (Fluent "card background" / "control fill" / "stroke").
        Brush CardBrush => new SolidColorBrush(_light ? Color.FromArgb(0xB3, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0x0D, 0xFF, 0xFF, 0xFF));
        Brush StrokeBrush => new SolidColorBrush(_light ? Color.FromArgb(0x0F, 0x00, 0x00, 0x00) : Color.FromArgb(0x19, 0x00, 0x00, 0x00));
        Brush ControlBrush => new SolidColorBrush(_light ? Color.FromArgb(0xB3, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0x0F, 0xFF, 0xFF, 0xFF));
        Brush ControlHoverBrush => new SolidColorBrush(_light ? Color.FromArgb(0x80, 0xF9, 0xF9, 0xF9) : Color.FromArgb(0x15, 0xFF, 0xFF, 0xFF));
        Brush ControlStrokeBrush => new SolidColorBrush(_light ? Color.FromArgb(0x29, 0x00, 0x00, 0x00) : Color.FromArgb(0x17, 0xFF, 0xFF, 0xFF));
        Brush NavSelBrush => new SolidColorBrush(_light ? Color.FromArgb(0x0A, 0x00, 0x00, 0x00) : Color.FromArgb(0x0F, 0xFF, 0xFF, 0xFF));

        public SettingsWindow()
        {
            Width = 900; Height = 640; MinWidth = 720; MinHeight = 420;
            MaxHeight = SystemParameters.WorkArea.Height;
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
            Background = Brushes.Transparent; // Mica shows through, see Mica()
            FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI");
            SourceInitialized += (s, e) => Mica();
            Build();
            AppSettings.Changed += OnChanged; // keep in step with the tray menu and Ctrl+wheel
            Closed += (s, e) => AppSettings.Changed -= OnChanged;
        }

        int _page;
        bool _sliding; // the spacing slider is being dragged: rebuilding would drop the drag
        double _scroll; // keep the scroll position when a change rebuilds the page
        ScrollViewer _scroller;
        FrameworkElement _root;

        void OnChanged() { if (!_sliding) Build(); }

        static string L(string vn, string en) => AppSettings.L(vn, en);

        void Build()
        {
            if (_scroller != null) _scroll = _scroller.VerticalOffset;
            Title = "Desktop Stacks – " + L("Cài đặt", "Settings");
            var pages = new (string glyph, string name)[]
            {
                ("", L("Chung", "General")), ("", "Desktop"), ("\uE721", L("Tìm kiếm", "Search")), ("", L("Stack trên taskbar", "Taskbar stacks")),
                ("", "The Bag"), ("", L("Giới thiệu", "About")),
            };

            // Navigation pane.
            var nav = new StackPanel { Margin = new Thickness(12, 16, 8, 12) };
            var app = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(8, 0, 0, 20) };
            app.Children.Add(new Image { Source = AppIcon(), Width = 20, Height = 20, Margin = new Thickness(0, 0, 10, 0) });
            app.Children.Add(new TextBlock { Text = "Desktop Stacks", FontSize = 13, Foreground = TextBrush, VerticalAlignment = VerticalAlignment.Center });
            nav.Children.Add(app);
            for (int i = 0; i < pages.Length; i++) nav.Children.Add(NavItem(pages[i].glyph, pages[i].name, i));

            // The page.
            var page = new StackPanel { Margin = new Thickness(28, 20, 36, 28), MaxWidth = 1000 };
            page.Children.Add(new TextBlock { Text = pages[_page].name, FontSize = 28, FontWeight = FontWeights.SemiBold, Foreground = TextBrush, Margin = new Thickness(0, 0, 0, 20) });
            switch (_page)
            {
                case 0: General(page); break;
                case 1: Desktop(page); break;
                case 2: SearchPage(page); break;
                case 3: Taskbar(page); break;
                case 4: BagPage(page); break;
                default: About(page, L); break;
            }
            _scroller = new ScrollViewer { Content = page, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
            _scroller.Resources[typeof(ScrollBar)] = Xaml($@"
<Style TargetType='ScrollBar' {Ns}>
  <Setter Property='Width' Value='6'/><Setter Property='MinWidth' Value='6'/><Setter Property='Margin' Value='0,4,4,4'/>
  <Setter Property='Template'><Setter.Value><ControlTemplate TargetType='ScrollBar'>
    <Track x:Name='PART_Track' IsDirectionReversed='True'><Track.Thumb><Thumb><Thumb.Template>
      <ControlTemplate TargetType='Thumb'><Border CornerRadius='3' Background='{(_light ? "#55000000" : "#66FFFFFF")}'/></ControlTemplate>
    </Thumb.Template></Thumb></Track.Thumb></Track>
  </ControlTemplate></Setter.Value></Setter>
</Style>");
            double keep = _scroll;
            _scroller.Loaded += (s, e) => _scroller.ScrollToVerticalOffset(keep);

            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(260) });
            grid.ColumnDefinitions.Add(new ColumnDefinition());
            grid.Children.Add(nav);
            Grid.SetColumn(_scroller, 1);
            grid.Children.Add(_scroller);
            Content = _root = grid;
        }

        static ImageSource AppIcon()
        {
            try { using var ico = System.Drawing.Icon.ExtractAssociatedIcon(Environment.ProcessPath); return Imaging.CreateBitmapSourceFromHIcon(ico.Handle, Int32Rect.Empty, System.Windows.Media.Imaging.BitmapSizeOptions.FromEmptyOptions()); }
            catch (Exception) { return null; }
        }

        // Like NavigationView: a pill in the accent colour marks the page shown.
        UIElement NavItem(string glyph, string text, int index)
        {
            bool on = index == _page;
            var g = new Grid { Height = 36 };
            g.Children.Add(new Border
            {
                Width = 3, Height = 16, CornerRadius = new CornerRadius(1.5), HorizontalAlignment = HorizontalAlignment.Left,
                Background = new SolidColorBrush(AppSettings.Accent()), Visibility = on ? Visibility.Visible : Visibility.Hidden,
            });
            var line = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(14, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
            line.Children.Add(new TextBlock { Text = glyph, FontFamily = new FontFamily(Glyphs), FontSize = 16, Foreground = TextBrush, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 14, 0) });
            line.Children.Add(new TextBlock { Text = text, FontSize = 14, Foreground = TextBrush, VerticalAlignment = VerticalAlignment.Center });
            g.Children.Add(line);
            var b = new Border { CornerRadius = new CornerRadius(4), Margin = new Thickness(0, 1, 0, 1), Background = on ? NavSelBrush : Brushes.Transparent, Child = g, Cursor = Cursors.Hand };
            b.MouseEnter += (s, e) => { if (!on) b.Background = NavSelBrush; };
            b.MouseLeave += (s, e) => { if (!on) b.Background = Brushes.Transparent; };
            b.MouseLeftButtonUp += (s, e) => { if (on) return; _page = index; _scroll = 0; _scroller = null; Build(); };
            return b;
        }

        // ---- pages ----

        void General(StackPanel p)
        {
            var s = AppSettings.Current;
            p.Children.Add(Setting("", L("Khởi động cùng Windows", "Start with Windows"), L("Mở Desktop Stacks khi đăng nhập", "Open Desktop Stacks when you sign in"),
                Toggle(Autostart, on => { Autostart = on; Build(); })));
            p.Children.Add(Setting("", L("Ngôn ngữ", "Language"), null,
                Dropdown(new[] { "Tiếng Việt", "English" }, s.English ? 1 : 0, i => AppSettings.Update(x => x.English = i == 1))));

            p.Children.Add(Setting("\uE895", L("Kiểm tra bản cập nhật", "Check for updates"),
                string.IsNullOrEmpty(UpdateCheck.Status) ? L("Mỗi ngày hỏi GitHub một lần; chỉ báo, không tự cài", "Asks GitHub once a day; only tells you, never installs") : UpdateCheck.Status,
                Toggle(s.CheckUpdates, on => AppSettings.Update(x => x.CheckUpdates = on)),
                Button(L("Kiểm tra ngay", "Check now"), false, async () => { await UpdateCheck.Check(true); Build(); })));
            if (UpdateCheck.Available != null)
                p.Children.Add(Setting("\uE896", L("Có bản mới", "Update available") + " " + UpdateCheck.Available.Value.Tag, null,
                    Button(L("Mở trang tải", "Open download page"), true, UpdateCheck.OpenPage)));

            int[] speeds = { 420, 250, 150 };
            p.Children.Add(Setting("\uE916", L("Tốc độ hiệu ứng", "Animation speed"), L("Dùng chung cho stack trên desktop, stack trên taskbar và bag", "For desktop stacks, taskbar stacks and bags alike"),
                Dropdown(new[] { L("Chậm", "Slow"), L("Vừa", "Normal"), L("Nhanh", "Fast") }, Array.IndexOf(speeds, speeds.MinBy(v => Math.Abs(v - s.AnimMs))), i => AppSettings.Update(x => x.AnimMs = speeds[i]))));

            Header(p, L("Menu chuột phải ở khay hệ thống", "System tray right-click menu"));
            void Group(string glyph, int bit, string title, string desc) =>
                p.Children.Add(Setting(glyph, title, desc, Toggle((s.TrayGroups & bit) != 0, on => AppSettings.Update(x => x.TrayGroups = on ? x.TrayGroups | bit : x.TrayGroups & ~bit))));
            Group("\uE7F4", 1, L("Desktop", "Desktop"), L("Vị trí icon, cỡ icon, tên file bên phải icon", "Icon position, icon size, name beside the icon"));
            Group("\uE75B", 2, L("Stack trên taskbar", "Taskbar stacks"), L("Kiểu xem, cỡ icon trong lưới, đóng tất cả stack", "View, grid icon size, close all stacks"));
            p.Children.Add(Setting(new Image { Source = Bag.Icon(48), Width = 20, Height = 20 }, L("The Bag", "The Bag"), L("Mở từng bag, tạo bag mới", "Open each bag, make a new one"),
                Toggle(s.TrayBags, on => AppSettings.Update(x => x.TrayBags = on))));
            Group("\uE769", 4, L("Tạm dừng", "Pause"), L("Tạm dừng app và hiện lại icon của Windows", "Pause the app and show the Windows icons"));
            p.Children.Add(new TextBlock { Text = L("Chọn nhóm nào hiện trong menu. Cài đặt… và Thoát luôn có.", "Pick the groups the menu shows. Settings… and Exit are always there."), FontSize = 12, Foreground = DimBrush, Margin = new Thickness(2, 6, 0, 0) });
        }

        void Desktop(StackPanel p)
        {
            var s = AppSettings.Current;
            int[] sizes = { AppSettings.Tiny, AppSettings.Small, AppSettings.Medium, AppSettings.Large };
            string[] smallLarge = { L("Nhỏ", "Small"), L("Vừa", "Medium"), L("Lớn", "Large") };
            Header(p, L("Bố cục", "Layout"));
            p.Children.Add(Setting("", L("Vị trí icon", "Icon position"), L("Xếp icon từ bên trái hoặc bên phải màn hình", "Line the icons up from the left or the right"),
                Dropdown(new[] { L("Bên trái", "Left"), L("Bên phải", "Right") }, s.AlignLeft ? 0 : 1, i => AppSettings.Update(x => x.AlignLeft = i == 0))));
            p.Children.Add(Setting("", L("Vị trí chữ", "Text position"), null,
                Dropdown(new[] { L("Dưới icon", "Below the icon"), L("Bên phải icon", "Beside the icon") }, s.TextRight ? 1 : 0, i => AppSettings.Update(x => x.TextRight = i == 1))));
            p.Children.Add(Setting("", L("Cỡ icon", "Icon size"), L("Ctrl + lăn chuột trên desktop cũng đổi được", "Ctrl + scroll on the desktop changes it too"),
                Dropdown(new[] { L("Rất nhỏ", "Tiny") }.Concat(smallLarge).ToArray(), Array.IndexOf(sizes, sizes.MinBy(v => Math.Abs(v - s.IconSize))) /* Ctrl+wheel sets sizes in between */, i => AppSettings.Update(x => x.IconSize = sizes[i]))));
            p.Children.Add(Setting("", L("Khoảng cách", "Spacing"), L("Khoảng trống thêm giữa các icon", "Extra room between the icons"), SpacingSlider()));
            p.Children.Add(Setting("\uE790", L("Màu icon", "Icon colour"), L("Một màu cho mọi icon trên desktop; ảnh và video giữ màu gốc", "One colour for every desktop icon; pictures and videos keep theirs"),
                Dropdown(new[] { L("Gốc", "Original"), L("Theo Windows", "Windows accent"), L("Tự chọn", "Custom") }, s.IconTint, i => AppSettings.Update(x => x.IconTint = i)),
                s.IconTint == 2 ? ColorPicker(() => AppSettings.Current.IconTintColor, (x, v) => x.IconTintColor = v) : null));
            p.Children.Add(Setting("\uE706", L("Hiệu ứng icon", "Icon effect"), L("Dùng được cả khi giữ màu gốc", "Works with the original colours too"),
                Dropdown(new[] { L("Phẳng", "Flat"), L("Kính lỏng", "Liquid glass"), L("Gel mọng", "Gel"), L("Vệt lụa", "Silk") }, s.IconGloss, i => AppSettings.Update(x => x.IconGloss = i))));
            p.Children.Add(Setting("\uE91B", L("Khung icon", "Icon frame"), L("Mọi icon cùng một hình bo góc; trắng và đen hơi trong", "Every icon in the same rounded shape; white and black are slightly see-through"),
                Dropdown(new[] { L("Không", "None"), L("Trắng", "White"), L("Đen", "Black"), L("Màu", "Colour") }, s.IconFrame, i => AppSettings.Update(x => x.IconFrame = i))));

            Header(p, L("Chữ và badge", "Text and badges"));
            var fonts = Fonts.SystemFontFamilies.Select(f => f.Source).Where(n => !n.Contains('#')).Distinct().OrderBy(n => n).ToArray();
            p.Children.Add(Setting("", L("Font chữ", "Text font"), L("Nên chọn font có dấu tiếng Việt, như Segoe UI, Arial, Tahoma", "Pick a font with Vietnamese accents, e.g. Segoe UI, Arial, Tahoma"),
                Dropdown(fonts.Prepend(L("Mặc định (Windows)", "Default (Windows)")).ToArray(), s.TextFont == "" ? 0 : Array.IndexOf(fonts, s.TextFont) + 1,
                    i => AppSettings.Update(x => x.TextFont = i == 0 ? "" : fonts[i - 1]))));
            p.Children.Add(Setting("", L("Cỡ chữ", "Text size"), null,
                Dropdown(smallLarge, (s.FontSize - 12) / 2, i => AppSettings.Update(x => x.FontSize = 12 + i * 2))));
            p.Children.Add(Setting("", L("Màu chữ", "Text colour"), L("Theo hình nền: chữ tối trên nền sáng", "Auto: dark text on a light wallpaper"),
                Dropdown(new[] { L("Trắng", "White"), L("Theo hình nền", "Auto") }, s.TextAuto ? 1 : 0, i => AppSettings.Update(x => x.TextAuto = i == 1))));
            p.Children.Add(Setting("", L("Độ đậm bóng chữ", "Text shadow"),L("0% là không có bóng", "0% means no shadow"),
                ShadowSlider(0, 100, 5, s.ShadowLevel, "%", v => AppSettings.Update(x => x.ShadowLevel = v))));
            p.Children.Add(Setting("", L("Độ nhòe bóng chữ", "Text shadow softness"),L("0 px là bóng sắc nét", "0 px gives a sharp shadow"),
                ShadowSlider(0, 8, 1, s.ShadowBlur, " px", v => AppSettings.Update(x => x.ShadowBlur = v))));
            p.Children.Add(Setting("", L("Màu badge số lượng", "Count badge colour"), null,
                Dropdown(new[] { L("Theo Windows", "Windows accent"), L("Tự chọn", "Custom") }, s.BadgeAccent ? 0 : 1, i => AppSettings.Update(x => x.BadgeAccent = i == 0)),
                s.BadgeAccent ? null : BadgeColors()));

            Header(p, "Stacks");
            p.Children.Add(Setting("", L("Nhóm theo", "Group by"), null,
                Dropdown(new[] { L("Loại file", "Kind"), L("Ngày sửa", "Date modified") }, s.GroupByDate ? 1 : 0, i => AppSettings.Update(x => x.GroupByDate = i == 1))));
            p.Children.Add(Setting("", L("Sắp xếp theo", "Sort by"), null, SortChoice(s.SortBy, s.SortDesc,
                i => AppSettings.Update(x => x.SortBy = i), d => AppSettings.Update(x => x.SortDesc = d))));
            p.Children.Add(Setting("\uE8B9", L("Icon của stack", "Stack icon"), L("Chuột phải vào một stack để đổi icon riêng cho nó", "Right-click a stack to give it its own icon"),
                Dropdown(new[] { L("3 icon", "Three icons"), L("1 icon mới nhất", "Newest icon only") }, s.StackOneIcon ? 1 : 0, i => AppSettings.Update(x => x.StackOneIcon = i == 1))));
            p.Children.Add(Setting("\uE8A9", L("Mở stack kiểu", "Open stacks as"), L("Bảng: một khung lưới cạnh stack, đóng như menu", "Panel: a grid beside the stack that closes like a menu"),
                Dropdown(new[] { L("Xoè ra", "Spread"), L("Bảng", "Panel"), L("Tự động", "Auto") }, s.StackOpen, i => AppSettings.Update(x => x.StackOpen = i))));
            if (s.StackOpen == 2)
                p.Children.Add(Setting("\uE8CB", L("Bảng khi stack có hơn", "Panel when a stack has more than"), null,
                    ShadowSlider(4, 50, 1, s.PanelOver, L(" mục", " items"), v => AppSettings.Update(x => x.PanelOver = v))));

            Header(p, L("Khác", "Other"));
            p.Children.Add(Setting("", L("Hiện Thùng rác", "Show Recycle Bin"), null, Toggle(s.ShowBin, on => AppSettings.Update(x => x.ShowBin = on))));
        }

        // Everything about typing on the desktop to search.
        void SearchPage(StackPanel p)
        {
            var s = AppSettings.Current;
            bool panelOn = s.StackOpen != 0 || s.SearchStyle == 1;
            Header(p, L("Gõ để tìm trên desktop", "Type to search on the desktop"));
            if (s.StackOpen == 0) // select-on-desktop only works when stacks spread open
                p.Children.Add(Setting("\uE721", L("Kiểu tìm kiếm", "Search style"), L("Bảng tìm kiếm: liệt kê mọi file khớp, desktop giữ nguyên", "Search panel: lists every match, the desktop stays as it is"),
                    Dropdown(new[] { L("Chọn trên desktop", "Select on desktop"), L("Bảng tìm kiếm", "Search panel") }, s.SearchStyle, i => AppSettings.Update(x => x.SearchStyle = i))));
            else
                p.Children.Add(Setting("\uE721", L("Kiểu tìm kiếm", "Search style"), L("Stack kiểu Bảng / Tự động luôn dùng bảng tìm kiếm (đổi ở Desktop > Mở stack kiểu)", "Panel / Auto stacks always use the search panel (change under Desktop > Open stacks as)"),
                    new TextBlock { Text = L("Bảng tìm kiếm", "Search panel"), FontSize = 13, Foreground = TextBrush, VerticalAlignment = VerticalAlignment.Center }));
            p.Children.Add(Setting("\uE8A1", L("Vị trí ô tìm kiếm", "Search box position"), L("Gõ tên trên desktop để tìm file", "Type a name on the desktop to find a file"),
                Dropdown(new[] { L("Phía trên", "Top"), L("Phía dưới", "Bottom") }, s.SearchTop ? 0 : 1, i => AppSettings.Update(x => x.SearchTop = i == 0))));
            if (!panelOn) return;

            Header(p, L("Bảng tìm kiếm", "Search panel"));
            p.Children.Add(Setting("\uE746", L("Độ rộng", "Width"), L("Rộng hơn để vừa tên file dài", "Wider to fit long file names"),
                ShadowSlider(320, 900, 20, s.SearchWidth, " px", v => AppSettings.Update(x => x.SearchWidth = v))));
            p.Children.Add(Setting("\uE8CB", L("Chiều dài", "Length"), L("Số kết quả hiện trước khi cuộn", "Results shown before it scrolls"),
                ShadowSlider(4, 24, 1, s.SearchRows, L(" dòng", " rows"), v => AppSettings.Update(x => x.SearchRows = v))));
            p.Children.Add(Setting("\uE838", L("Tìm cả trong thư mục trên desktop", "Search inside desktop folders"), L("Liệt kê cả file nằm trong các thư mục (tối đa 5000 mục)", "Also lists files inside the folders (up to 5000 items)"),
                Toggle(s.SearchInFolders, on => AppSettings.Update(x => x.SearchInFolders = on))));

            Header(p, L("Nút ở cuối mỗi kết quả", "Buttons at the end of a result"));
            (int bit, string glyph, string vi, string en)[] acts =
            {
                (1, "\uE7EF", "Chạy với quyền quản trị", "Run as administrator"), (2, "\uE838", "Mở vị trí file", "Open file location"),
                (4, "\uE756", "Mở trong Terminal", "Open in Terminal"), (8, "\uE8C8", "Sao chép đường dẫn", "Copy as path"),
                (16, "\uE74D", "Xoá (Thùng rác)", "Delete (Recycle Bin)"), (32, "\uE946", "Thuộc tính", "Properties"),
            };
            foreach (var a in acts)
            {
                int bit = a.bit;
                p.Children.Add(Setting(a.glyph, L(a.vi, a.en), null, Toggle((s.SearchActions & bit) != 0, on => AppSettings.Update(x => x.SearchActions = on ? x.SearchActions | bit : x.SearchActions & ~bit))));
            }
        }

        void Taskbar(StackPanel p)
        {
            var s = AppSettings.Current;
            int[] stackSizes = { 24, 32, 48, 72 };
            Header(p, L("Hiển thị", "Display"));
            p.Children.Add(Setting("\uE8FD", L("Kiểu xem", "View"), null,
                Dropdown(new[] { L("Lưới", "Grid"), L("Danh sách", "List") }, s.StackList ? 1 : 0, i => AppSettings.Update(x => x.StackList = i == 1))));
            p.Children.Add(Setting("", L("Kiểu hiện", "Layout"), L("Quạt chỉ có khi taskbar ở dưới", "The fan needs a bottom taskbar"),
                Dropdown(new[] { L("Tự động", "Auto"), L("Luôn lưới", "Always grid"), L("Luôn quạt", "Always fan") }, s.StackLayout, i => AppSettings.Update(x => x.StackLayout = i))));
            p.Children.Add(Setting("", L("Cỡ icon (dạng lưới)", "Icon size (grid)"), L("Ctrl + lăn chuột trong stack cũng đổi được", "Ctrl + scroll in a stack changes it too"),
                Dropdown(new[] { L("Rất nhỏ", "Tiny"), L("Nhỏ", "Small"), L("Vừa", "Medium"), L("Lớn", "Large") }, Array.IndexOf(stackSizes, stackSizes.MinBy(v => Math.Abs(v - s.StackIconSize))) /* Ctrl+wheel sets sizes in between */,
                    i => AppSettings.Update(x => x.StackIconSize = stackSizes[i]))));
            p.Children.Add(Setting("", L("Sắp xếp theo", "Sort by"), null, SortChoice(s.StackSortBy, s.StackSortDesc,
                i => AppSettings.Update(x => x.StackSortBy = i), d => AppSettings.Update(x => x.StackSortDesc = d))));

            Header(p, L("Khi có file mới", "New files"));
            p.Children.Add(Setting("", L("Hiệu ứng trên nút", "Button effect"), null,
                Dropdown(new[] { L("Không", "None"), L("Vầng sáng", "Glow"), L("Gợn sóng", "Ripple") }, s.StackFlash, i => AppSettings.Update(x => x.StackFlash = i))));
            p.Children.Add(Setting("", L("Màu hiệu ứng", "Effect colour"), null,
                Dropdown(new[] { L("Tự động", "Auto"), L("Tự chọn", "Custom") }, string.IsNullOrEmpty(s.StackFxColor) ? 0 : 1, i => AppSettings.Update(x => x.StackFxColor = i == 0 ? "" : "#007AFF")),
                string.IsNullOrEmpty(s.StackFxColor) ? null : ColorPicker(() => AppSettings.Current.StackFxColor, (x, v) => x.StackFxColor = v)));
            p.Children.Add(Setting("", L("Badge số file mới", "New-file count badge"), L("Hiện tới khi mở stack", "Shown until you open the stack"),
                Toggle(s.StackBadge, on => AppSettings.Update(x => x.StackBadge = on))));
            p.Children.Add(Setting("", L("Giữ file trên nút để mở stack", "Hold files on the button to open"), L("Kéo file tới nút taskbar, chờ một chút rồi thả vào", "Drag files onto the button, wait a moment, then drop them in"),
                Toggle(s.StackSpringOpen, on => AppSettings.Update(x => x.StackSpringOpen = on))));

            Header(p, L("Stack của bạn", "Your stacks"));
            p.Children.Add(Setting("", L("Thêm stack mới", "New stack"), L("Chọn một thư mục, rồi kéo shortcut vừa tạo vào taskbar để ghim", "Pick a folder, then drag the new shortcut onto the taskbar to pin it"),
                Button(L("Chọn thư mục…", "Choose folder…"), true, () =>
                {
                    using var dlg = new System.Windows.Forms.FolderBrowserDialog();
                    if (dlg.ShowDialog() == System.Windows.Forms.DialogResult.OK) FolderPopup.MakeShortcut(dlg.SelectedPath);
                })));
            foreach (var (name, lnk, folder) in StackNotify.Stacks.Where(x => !Bag.Is(x.Folder)))
                p.Children.Add(StackIconSetting(name, lnk, folder));
        }

        void BagPage(StackPanel p)
        {
            var icon = new Image { Source = Bag.Icon(96), Width = 48, Height = 48, Margin = new Thickness(0, 0, 16, 0), VerticalAlignment = VerticalAlignment.Top };
            var text = new StackPanel();
            text.Children.Add(new TextBlock { Text = L("Chỗ để tạm file trên taskbar", "Shelves for files on the taskbar"), FontSize = 14, FontWeight = FontWeights.SemiBold, Foreground = TextBrush });
            text.Children.Add(new TextBlock
            {
                Text = L("Bỏ file / thư mục vào bag để mở nhanh hoặc mang sang chỗ khác sau. Bag chỉ nhớ đường dẫn, không chép file. Có thể tạo nhiều bag, mỗi bag một tên và một màu.",
                         "Put files and folders in a bag to open them quickly or take them somewhere else later. A bag keeps paths only, it copies nothing. Make as many bags as you like, each with a name and a colour."),
                FontSize = 12, Foreground = DimBrush, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 0),
            });
            var intro = new DockPanel();
            intro.Children.Add(icon);
            intro.Children.Add(text);
            p.Children.Add(Panel(intro));
            p.Children.Add(new Border { Height = 4 });
            p.Children.Add(Setting("", L("Tạo bag mới", "New bag"), L("Đặt tên, chọn màu, rồi kéo shortcut vừa tạo vào taskbar để ghim", "Name it, pick a colour, then drag the new shortcut onto the taskbar to pin it"),
                Button(L("Tạo bag…", "New bag…"), true, NewBag)));
            var st = AppSettings.Current;
            p.Children.Add(Setting("\uE8CB", L("Sắp xếp trong bag", "Sort in bags"), L("Dùng chung cho mọi bag; nút Sắp xếp trong bag cũng đổi được", "Shared by all bags; the Sort button in a bag changes it too"),
                SortChoice(st.BagSortBy + 1, st.BagSortDesc, i => AppSettings.Update(x => x.BagSortBy = i - 1), d => AppSettings.Update(x => x.BagSortDesc = d), L("Thứ tự thêm vào", "Order added"))));

            var bags = Bag.All();
            if (bags.Count == 0) return;
            Header(p, L("Bag của bạn", "Your bags"));
            foreach (var folder in bags)
            {
                string name = Bag.NameOf(folder);
                string lnk = StackNotify.Stacks.FirstOrDefault(x => string.Equals(x.Folder.TrimEnd('\\'), folder, StringComparison.OrdinalIgnoreCase)).Lnk;
                int n = Bag.Load(folder).Count;
                var more = Button("", false, null);
                ((TextBlock)((Border)more).Child).FontFamily = new FontFamily(Glyphs);
                ((Border)more).MinWidth = 0;
                ((Border)more).ToolTip = L("Thêm tuỳ chọn", "More options");
                ((Border)more).MouseLeftButtonUp += (s, e) =>
                {
                    var b = (Border)more;
                    var menu = new List<MenuItemSpec>
                    {
                        new() { Glyph = "\uE8AC", Text = L("Đổi tên…", "Rename…"), Run = () => RenameBag(folder) },
                        new() { Glyph = "", Text = L("Tạo lại shortcut để ghim", "Make the shortcut to pin again"), Run = () => Bag.MakeShortcut(folder) },
                        new() { Glyph = "", Text = L("Đổi màu", "Colour"), Sub = () => Enumerable.Range(0, Bag.Palette.Length).Select(i => new MenuItemSpec
                        {
                            Icon = Bag.Icon(32, i), Text = ColorName(i),
                            Run = () => { System.IO.File.WriteAllText(folder + ".color", i.ToString()); if (lnk != null) Bag.SetIcon(lnk, folder); Build(); },
                        }).ToList() },
                    };
                    if (lnk != null)
                        menu.Add(new() { Glyph = "", Text = L("Đổi icon bằng ảnh…", "Use a picture as the icon…"), Run = () =>
                        {
                            using var dlg = new System.Windows.Forms.OpenFileDialog
                            {
                                Title = L("Chọn icon cho ", "Pick an icon for ") + name,
                                Filter = L("Ảnh, icon, chương trình", "Images, icons, programs") + "|*.png;*.jpg;*.jpeg;*.bmp;*.gif;*.ico;*.exe;*.dll|*.*|*.*",
                            };
                            if (dlg.ShowDialog() == System.Windows.Forms.DialogResult.OK) FolderPopup.ChangeIcon(lnk, folder, dlg.FileName);
                        } });
                    menu.Add(null);
                    menu.Add(new() { Glyph = "", Text = L("Bỏ hết mục khỏi bag", "Empty the bag"), Run = () =>
                    {
                        if (n == 0 || MessageBox.Show(this, L($"Bỏ {n} mục khỏi \"{name}\"? File gốc vẫn giữ nguyên.", $"Take {n} items out of \"{name}\"? The files stay where they are."), name, MessageBoxButton.OKCancel) != MessageBoxResult.OK) return;
                        Bag.Clear(folder);
                        Build();
                    } });
                    menu.Add(new() { Glyph = "", Text = L("Xoá bag này", "Delete this bag"), Run = () =>
                    {
                        if (MessageBox.Show(this, L($"Xoá bag \"{name}\"? File gốc không bị đụng tới.\nSau đó hãy bỏ ghim nút của nó trên taskbar (chuột phải > Unpin).",
                                                    $"Delete the bag \"{name}\"? The files are not touched.\nThen unpin its taskbar button (right-click > Unpin)."), name, MessageBoxButton.OKCancel) != MessageBoxResult.OK) return;
                        Bag.Delete(folder, lnk);
                        Build();
                    } });
                    Win11Menu.Show(_root, b.TranslatePoint(new Point(0, b.ActualHeight + 4), _root), new(), menu);
                };
                string desc = L($"{n} mục", $"{n} item(s)") + (lnk == null ? L(" · chưa có shortcut (⋯ > Tạo lại shortcut)", " · no shortcut (⋯ > Make the shortcut)") : L($" · Send to > {name}", $" · Send to > {name}"));
                p.Children.Add(Setting(new Image { Source = Bag.Icon(48, Bag.ColorOf(folder)), Width = 24, Height = 24 }, name, desc, more));
            }
        }

        static string ColorName(int i) => i switch
        {
            0 => L("Cam", "Amber"), 1 => L("Xanh dương", "Blue"), 2 => L("Xanh lá", "Green"),
            3 => L("Hồng", "Pink"), 4 => L("Tím", "Purple"), _ => L("Xanh ngọc", "Teal"),
        };

        void RenameBag(string folder) =>
            BagDialog(L("Đổi tên bag", "Rename bag"), L("Lưu", "Save"), Bag.NameOf(folder), -1, folder,
                L("Tên mới hiện ngay trong bag, Send to và các menu. Chữ hiện khi rê chuột lên nút trên taskbar chỉ đổi khi ghim lại (⋯ > Tạo lại shortcut để ghim).",
                  "The new name shows at once in the bag, Send to and menus. The taskbar button's tooltip changes only when you pin it again (⋯ > Make the shortcut to pin again)."),
                (name, _) => Bag.Rename(folder, name));

        public void GoTo(int page) { _page = page; Build(); }

        /// From the tray menu: the bag page, then the new-bag dialog.
        public void NewBagFromTray()
        {
            _page = 3;
            Build();
            Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.ApplicationIdle, NewBag);
        }

        void NewBag()
        {
            int k = Bag.All().Count + 1;
            string suggest = k == 1 ? "The Bag" : $"Bag {k}";
            while (Bag.BadName(suggest) != null) suggest = $"Bag {++k}";
            BagDialog(L("Bag mới", "New bag"), L("Tạo", "Create"), suggest, Bag.NextColor(), null, null, (name, color) => { Bag.Create(name, color); StackNotify.Start(); });
        }

        // The bag's name (and, for a new bag, its colour) in a small Windows 11 dialog. color < 0: no colour row.
        void BagDialog(string title, string okText, string name, int color, string self, string note, Action<string, int> done)
        {
            var dlg = new Window
            {
                Owner = this, Title = title, Width = 420, SizeToContent = SizeToContent.Height, ResizeMode = ResizeMode.NoResize,
                WindowStartupLocation = WindowStartupLocation.CenterOwner, ShowInTaskbar = false, Background = Brushes.Transparent, FontFamily = FontFamily,
            };
            dlg.SourceInitialized += (s, e) => Mica(dlg);
            var root = new StackPanel { Margin = new Thickness(24, 20, 24, 20) };
            root.Children.Add(new TextBlock { Text = title, FontSize = 20, FontWeight = FontWeights.SemiBold, Foreground = TextBrush, Margin = new Thickness(0, 0, 0, 16) });
            root.Children.Add(new TextBlock { Text = L("Tên", "Name"), FontSize = 14, Foreground = TextBrush, Margin = new Thickness(0, 0, 0, 6) });
            var box = new TextBox
            {
                Text = name, FontSize = 14, Padding = new Thickness(8, 5, 8, 6), Background = ControlBrush, Foreground = TextBrush, CaretBrush = TextBrush,
                BorderBrush = new SolidColorBrush(AppSettings.Accent()), BorderThickness = new Thickness(0, 0, 0, 2),
            };
            root.Children.Add(box);
            var error = new TextBlock { FontSize = 12, Foreground = new SolidColorBrush(Color.FromRgb(0xFF, 0x63, 0x63)), Margin = new Thickness(0, 6, 0, 0), Visibility = Visibility.Collapsed, TextWrapping = TextWrapping.Wrap };
            root.Children.Add(error);
            if (note != null)
                root.Children.Add(new TextBlock { Text = note, FontSize = 12, Foreground = DimBrush, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 10, 0, 0) });
            if (color >= 0)
            {
                root.Children.Add(new TextBlock { Text = L("Màu", "Colour"), FontSize = 14, Foreground = TextBrush, Margin = new Thickness(0, 16, 0, 6) });
                var swatches = new WrapPanel();
                var rings = new List<Border>();
                for (int i = 0; i < Bag.Palette.Length; i++)
                {
                    int index = i;
                    var ring = new Border
                    {
                        Width = 52, Height = 52, CornerRadius = new CornerRadius(8), Margin = new Thickness(0, 0, 6, 0), Cursor = Cursors.Hand, ToolTip = ColorName(i),
                        BorderThickness = new Thickness(2), BorderBrush = i == color ? new SolidColorBrush(AppSettings.Accent()) : Brushes.Transparent, Background = Brushes.Transparent,
                        Child = new Image { Source = Bag.Icon(80, i), Width = 40, Height = 40 },
                    };
                    ring.MouseLeftButtonUp += (s, e) =>
                    {
                        color = index;
                        for (int j = 0; j < rings.Count; j++) rings[j].BorderBrush = j == index ? new SolidColorBrush(AppSettings.Accent()) : Brushes.Transparent;
                    };
                    rings.Add(ring);
                    swatches.Children.Add(ring);
                }
                root.Children.Add(swatches);
            }
            void Ok()
            {
                string text = box.Text.Trim();
                if (self != null && text == Bag.NameOf(self)) { dlg.Close(); return; }
                string bad = Bag.BadName(text, self);
                if (bad != null) { error.Text = bad; error.Visibility = Visibility.Visible; return; }
                dlg.Close();
                done(text, color);
                Build();
            }
            var buttons = new UniformGrid { Rows = 1, Margin = new Thickness(0, 24, 0, 0) };
            var ok = Button(okText, true, Ok);
            ((FrameworkElement)ok).Margin = new Thickness(0, 0, 4, 0);
            var cancel = Button(L("Huỷ", "Cancel"), false, dlg.Close);
            ((FrameworkElement)cancel).Margin = new Thickness(4, 0, 0, 0);
            buttons.Children.Add(ok);
            buttons.Children.Add(cancel);
            root.Children.Add(buttons);
            box.KeyDown += (s, e) => { if (e.Key == Key.Enter) Ok(); else if (e.Key == Key.Escape) dlg.Close(); };
            dlg.Content = root;
            dlg.Loaded += (s, e) => { box.Focus(); box.SelectAll(); };
            dlg.ShowDialog();
        }

        // About tab: what the app is and how to use it (each line: what you do, what it does).
        void About(StackPanel root, Func<string, string, string> L)
        {
            var exe = Environment.ProcessPath;
            string ver = (System.Reflection.Assembly.GetExecutingAssembly().GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
                .FirstOrDefault() as System.Reflection.AssemblyInformationalVersionAttribute)?.InformationalVersion?.Split('+')[0] ?? "";
            string built = exe != null && System.IO.File.Exists(exe) ? System.IO.File.GetLastWriteTime(System.IO.Path.ChangeExtension(exe, ".dll")).ToString("yyyy-MM-dd") : "";
            var intro = new StackPanel { Margin = new Thickness(0, 6, 0, 6) };
            intro.Children.Add(new TextBlock { Text = "Desktop Stacks", Foreground = TextBrush, FontSize = 20, FontWeight = FontWeights.SemiBold });
            intro.Children.Add(new TextBlock { Text = L("Phiên bản ", "Version ") + ver + L(" · build ", " · build ") + built, Foreground = DimBrush, FontSize = 12, Margin = new Thickness(0, 2, 0, 0) });
            intro.Children.Add(new TextBlock { Text = L("Người tạo: ", "Created by ") + "Nguyen Duc", Foreground = DimBrush, FontSize = 12, Margin = new Thickness(0, 2, 0, 8) });
            intro.Children.Add(new TextBlock
            {
                Text = L("Gom các file trên desktop thành từng chồng (stack) theo loại hoặc theo ngày để desktop luôn gọn gàng, và tìm file chỉ bằng cách gõ tên. "
                       + "Ngoài ra có thể ghim một thư mục bất kỳ lên taskbar: bấm vào là thư mục sổ ra dạng lưới, danh sách hoặc hình quạt.",
                         "Groups the files on your desktop into stacks by kind or by date so the desktop stays tidy, and finds any file as you type. "
                       + "You can also pin any folder to the taskbar: click it and the folder pops up as a grid, a list or a fan."),
                Foreground = TextBrush, FontSize = 13, TextWrapping = TextWrapping.Wrap,
            });
            root.Children.Add(intro);

            UIElement Guide(params (string what, string does)[] lines)
            {
                var p = new StackPanel { Margin = new Thickness(0, 6, 0, 6) };
                foreach (var (what, does) in lines)
                {
                    var g = new Grid { Margin = new Thickness(0, 4, 0, 4) };
                    g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(170) });
                    g.ColumnDefinitions.Add(new ColumnDefinition());
                    g.Children.Add(new TextBlock { Text = what, Foreground = TextBrush, FontSize = 13, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 12, 0) });
                    var t = new TextBlock { Text = does, Foreground = TextBrush, FontSize = 13, TextWrapping = TextWrapping.Wrap };
                    Grid.SetColumn(t, 1);
                    g.Children.Add(t);
                    p.Children.Add(g);
                }
                return p;
            }

            root.Children.Add(Card(L("Trên desktop", "On the desktop"), Guide(
                (L("Bấm vào stack", "Click a stack"), L("Mở / đóng stack. Esc đóng tất cả.", "Open / close it. Esc closes all stacks.")),
                (L("Bấm vào stack lớn", "Click a big stack"), L("Mở thành bảng lưới cạnh stack; bấm ra ngoài hoặc Esc để đóng (Cài đặt > Desktop > Mở stack kiểu).", "Opens as a grid panel beside it; click outside or Esc closes it (Settings > Desktop > Open stacks as).")),
                (L("Bấm / bấm đúp file", "Click / double-click"), L("Chọn / mở file. Enter cũng mở.", "Select / open the file. Enter opens too.")),
                (L("Ctrl / Shift + bấm", "Ctrl / Shift + click"), L("Chọn nhiều file. Ctrl+A chọn tất cả; kéo trên chỗ trống để quét chọn.", "Select several files. Ctrl+A selects all; drag on empty space to select an area.")),
                (L("Kéo file", "Drag files"), L("Kéo ra app khác, hoặc thả vào thư mục / Thùng rác. Giữ Ctrl để copy.", "Drag into another app, or onto a folder / the Recycle Bin. Hold Ctrl to copy.")),
                (L("Gõ tên file", "Type a name"), L("Mở bảng tìm kiếm (xem phần Tìm kiếm).", "Opens the search panel (see Search below).")),
                (L("Phím", "Keys"), L("Mũi tên di chuyển, F2 đổi tên, Delete xóa, Ctrl+C / X / V, Alt+Enter thuộc tính.", "Arrows move, F2 renames, Delete deletes, Ctrl+C / X / V, Alt+Enter properties.")),
                (L("Ctrl + lăn chuột", "Ctrl + scroll"), L("Đổi cỡ icon.", "Changes the icon size.")),
                (L("Chuột phải", "Right-click"), L("Menu file kiểu Windows 11; trên stack: sắp xếp, nhóm theo, cắt / copy / xóa cả stack.", "Windows 11 style file menu; on a stack: sort, group by, cut / copy / delete the whole stack.")))));

            root.Children.Add(Card(L("Tìm kiếm", "Search"), Guide(
                (L("Gõ trên desktop", "Type on the desktop"), L("Liệt kê mọi file khớp từ tất cả stack. ↑ ↓ chọn, Enter mở, Esc đóng.", "Lists every match from all stacks. Up / Down choose, Enter opens, Esc closes.")),
                (L("Lọc", "Filter"), L("Gõ : rồi tên đuôi file hoặc loại (pdf, docx, folder…) để thu hẹp kết quả; kết hợp được với từ khoá. Chỉ gõ : để xem file mới sửa gần đây.", "Type : then a file type or kind (pdf, docx, folder…) to narrow the results; combine it with words. Just : shows recent files.")),
                (L("Nút cuối dòng", "Row buttons"), L("Các thao tác nhanh trên từng kết quả (chọn nút nào ở Cài đặt > Tìm kiếm). Chuột phải: menu đầy đủ. Kéo kết quả ra ngoài để copy.", "Quick actions on each result (pick which in Settings > Search). Right-click for the full menu. Drag a result out to copy it.")),
                (L("Chọn nhiều", "Select several"), L("Ctrl / Shift + bấm hoặc Shift + ↑ ↓; thao tác áp dụng cho tất cả file đã chọn.", "Ctrl / Shift + click or Shift + Up / Down; actions then apply to all selected.")))));

            root.Children.Add(Card(L("Stack trên taskbar", "Taskbar stacks"), Guide(
                (L("Tạo stack", "Make a stack"), L("Tab Taskbar > Chọn folder…, hoặc chuột phải một thư mục trên desktop > Make taskbar stack. Rồi kéo shortcut vừa tạo thả vào taskbar để ghim.",
                                                  "Taskbar tab > Choose folder…, or right-click a folder on the desktop > Make taskbar stack. Then drag the new shortcut onto the taskbar to pin it.")),
                (L("Bấm nút trên taskbar", "Click the button"), L("Sổ thư mục ra; bấm lại hoặc Esc để đóng. Bấm thư mục con để vào trong, Backspace để lùi.", "Pops the folder open; click again or Esc to close. Click a subfolder to go in, Backspace to go back.")),
                (L("Chọn nhiều", "Select several"), L("Ctrl / Shift + bấm, Ctrl+A, hoặc Shift + mũi tên. Tiêu đề hiện số file đã chọn.", "Ctrl / Shift + click, Ctrl+A, or Shift + arrows. The title shows how many are selected.")),
                (L("Kéo / copy / cắt", "Drag / copy / cut"), L("Kéo các file đã chọn ra ngoài, hoặc Ctrl+C / Ctrl+X, hoặc chuột phải.", "Drag the selected files out, or Ctrl+C / Ctrl+X, or right-click.")),
                (L("Phím", "Keys"), L("Mũi tên chọn, Enter mở, Delete xóa, F2 đổi tên, gõ chữ để lọc theo tên.", "Arrows select, Enter opens, Delete deletes, F2 renames, type to filter by name.")),
                (L("Đổi cỡ", "Resize"), L("Ctrl + lăn chuột đổi cỡ icon. Kéo góc xa taskbar để đổi số cột / hàng; bấm đúp góc đó để về tự động.", "Ctrl + scroll changes the icon size. Drag the corner away from the taskbar to change columns / rows; double-click it for automatic.")),
                (L("Thả file vào stack", "Drop files in"), L("Giữ file đang kéo trên nút taskbar một lúc: stack mở ra để thả vào.", "Hold dragged files over the taskbar button for a moment: the stack opens so you can drop them in.")),
                (L("File mới", "New files"), L("Nút sáng lên và hiện số file mới cho tới khi mở stack.", "The button glows and shows a count of new files until you open the stack.")))));

            root.Children.Add(Card("The Bag", Guide(
                (L("Tạo bag", "Make the bag"), L("Trang The Bag > Tạo bag…: đặt tên, chọn màu, rồi kéo shortcut vừa tạo vào taskbar để ghim. Có thể có nhiều bag. Bag chỉ nhớ đường dẫn, không chép file.",
                                                "The Bag page > New bag…: name it, pick a colour, then drag the new shortcut onto the taskbar to pin it. You can have several bags. A bag keeps paths only, it copies nothing.")),
                (L("Thêm vào bag", "Add to the bag"), L("Giữ file đang kéo trên nút bag rồi thả vào; hoặc chuột phải > Send to > tên bag; hoặc chuột phải trên desktop / stack > Thêm vào bag.",
                                                        "Hold dragged files over the bag button and drop them in; or right-click > Send to > the bag's name; or right-click on the desktop / a stack > Add to bag.")),
                (L("Kéo ra", "Drag out"), L("Kéo thường = copy, file vẫn ở trong bag. Giữ Shift = move, file rời khỏi bag.", "Plain drag = copy, the item stays in the bag. Hold Shift = move, the item leaves the bag.")),
                (L("Kéo tất cả", "Drag everything"), L("Kéo nút bốn mũi tên ở đầu bag để mang hết ra một lần.", "Drag the four-arrow button at the top of the bag to take everything out at once.")),
                (L("Copy / Cut", "Copy / Cut"), L("Ctrl+C hoặc chuột phải > Copy: vẫn giữ trong bag. Cut rồi dán: rời khỏi bag.", "Ctrl+C or right-click > Copy: stays in the bag. Cut and paste: leaves the bag.")),
                (L("Bỏ khỏi bag", "Remove"), L("Nút × khi rê chuột, chuột phải > Bỏ khỏi bag, phím Delete, hoặc Xoá hết. File gốc vẫn nguyên; bấm Hoàn tác trong 6 giây nếu bỏ nhầm.", "The × on hover, right-click > Remove from bag, Delete, or Clear all. The files stay where they are; Undo within 6 seconds.")),
                (L("Thứ tự, ổ ngoài", "Order, drives"), L("Mục mới thêm hiện trước. File trên USB / ổ mạng đang rút ra vẫn được giữ, hiện mờ. Rê chuột để xem đường dẫn đầy đủ.",
                                                            "Newest first. Items on a USB / network drive that is not there stay, dimmed. Hover to see the full path.")))));

            root.Children.Add(Card(L("Khác", "Other"), Guide(
                (L("Icon ở khay hệ thống", "Tray icon"), L("Bấm đúp mở Cài đặt; chuột phải có tùy chọn nhanh, Tạm dừng (hiện lại icon của Windows) và Thoát.", "Double-click opens Settings; right-click has quick options, Pause (shows the Windows icons again) and Exit.")))));
        }

        // Name shadow sliders; the desktop follows while dragging.
        UIElement ShadowSlider(int min, int max, int step, int current, string unit, Action<int> set)
        {
            var value = new TextBlock { Foreground = TextBrush, FontSize = 13, Width = 76, Margin = new Thickness(10, 0, 0, 0), TextAlignment = TextAlignment.Right, VerticalAlignment = VerticalAlignment.Center, Text = current + unit };
            var slider = new Slider
            {
                Minimum = min, Maximum = max, TickFrequency = step, IsSnapToTickEnabled = true,
                Value = current, VerticalAlignment = VerticalAlignment.Center,
                Width = 200, IsMoveToPointEnabled = true, Style = SliderStyle(),
            };
            slider.ValueChanged += (s, e) =>
            {
                int v = (int)e.NewValue;
                value.Text = v + unit;
                _sliding = true;
                set(v);
                _sliding = false;
            };
            var dock = new DockPanel();
            DockPanel.SetDock(value, Dock.Right);
            dock.Children.Add(value);
            dock.Children.Add(slider);
            return dock;
        }

        // 0–48 px extra gap; the desktop follows while dragging.
        UIElement SpacingSlider()
        {
            var value = new TextBlock { Foreground = TextBrush, FontSize = 13, Width = 44, TextAlignment = TextAlignment.Right, VerticalAlignment = VerticalAlignment.Center };
            var slider = new Slider
            {
                Minimum = 0, Maximum = 48, TickFrequency = 4, IsSnapToTickEnabled = true,
                Value = AppSettings.Current.Spacing, VerticalAlignment = VerticalAlignment.Center,
                Width = 200, IsMoveToPointEnabled = true, Style = SliderStyle(),
            };
            value.Text = $"{AppSettings.Current.Spacing} px";
            slider.ValueChanged += (s, e) =>
            {
                int v = (int)e.NewValue;
                value.Text = $"{v} px";
                _sliding = true;
                AppSettings.Update(x => x.Spacing = v);
                _sliding = false;
            };
            var dock = new DockPanel();
            DockPanel.SetDock(value, Dock.Right);
            dock.Children.Add(value);
            dock.Children.Add(slider);
            return dock;
        }

        // Autostart is a logon scheduled task (the task itself is the setting): Windows delays
        // HKCU Run entries until after the desktop is up, a logon task starts right away.
        const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        const string TaskName = "DesktopStacks";
        static bool Autostart
        {
            get => Schtasks($"/query /tn {TaskName}") == 0;
            set
            {
                if (value) CreateTask();
                else Schtasks($"/delete /tn {TaskName} /f");
            }
        }

        // Old builds used the Run key: move such an entry to the task once.
        public static void MigrateAutostart()
        {
            using var k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(RunKey, true);
            if (k?.GetValue("DesktopStacks") == null) return;
            if (CreateTask()) k.DeleteValue("DesktopStacks", false);
        }

        static bool CreateTask()
        {
            string user = System.Security.Principal.WindowsIdentity.GetCurrent().Name;
            string esc(string s) => System.Security.SecurityElement.Escape(s);
            string xml = $@"<?xml version=""1.0"" encoding=""UTF-16""?>
<Task version=""1.2"" xmlns=""http://schemas.microsoft.com/windows/2004/02/mit/task"">
  <Triggers><LogonTrigger><Enabled>true</Enabled><UserId>{esc(user)}</UserId></LogonTrigger></Triggers>
  <Principals><Principal id=""Author""><UserId>{esc(user)}</UserId><LogonType>InteractiveToken</LogonType><RunLevel>LeastPrivilege</RunLevel></Principal></Principals>
  <Settings>
    <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
    <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
    <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
    <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>
    <Priority>4</Priority>
  </Settings>
  <Actions Context=""Author""><Exec><Command>""{esc(Environment.ProcessPath)}""</Command></Exec></Actions>
</Task>";
            string file = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "DesktopStacksTask.xml");
            System.IO.File.WriteAllText(file, xml, System.Text.Encoding.Unicode);
            try { return Schtasks($"/create /tn {TaskName} /xml \"{file}\" /f") == 0; }
            finally { try { System.IO.File.Delete(file); } catch { } }
        }

        static int Schtasks(string args)
        {
            var psi = new System.Diagnostics.ProcessStartInfo("schtasks.exe", args) { CreateNoWindow = true, UseShellExecute = false };
            using var p = System.Diagnostics.Process.Start(psi);
            p.WaitForExit();
            return p.ExitCode;
        }

        // Colour swatches plus a hex box for any other colour.
        UIElement BadgeColors() => ColorPicker(() => AppSettings.Current.BadgeColor, (x, v) => x.BadgeColor = v);

        UIElement ColorPicker(Func<string> get, Action<AppSettings, string> set)
        {
            string[] colors = { "#007AFF", "#FF3B30", "#FF9500", "#FFCC00", "#34C759", "#AF52DE", "#FF2D55", "#8E8E93" };
            var row = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 4, 0, 8) };
            foreach (var c in colors)
            {
                bool on = string.Equals(c, get(), StringComparison.OrdinalIgnoreCase);
                var dot = new Border
                {
                    Width = 24, Height = 24, CornerRadius = new CornerRadius(12), Margin = new Thickness(0, 0, 8, 0),
                    Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString(c)),
                    BorderBrush = TextBrush, BorderThickness = new Thickness(on ? 2 : 0),
                    Cursor = System.Windows.Input.Cursors.Hand, VerticalAlignment = VerticalAlignment.Center,
                };
                dot.MouseLeftButtonUp += (s, e) => AppSettings.Update(x => set(x, c));
                row.Children.Add(dot);
            }
            var hex = new TextBox { Text = get(), Width = 80, FontSize = 13, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(4, 0, 0, 0) };
            // Any other colour: a panel to pick it by eye.
            var more = new Border
            {
                Width = 24, Height = 24, CornerRadius = new CornerRadius(12), Margin = new Thickness(0, 0, 8, 0), ToolTip = L("Màu khác…", "More colours…"),
                Background = ColorPanel.Rainbow(45),
                BorderBrush = TextBrush, BorderThickness = new Thickness(colors.Contains(get(), StringComparer.OrdinalIgnoreCase) ? 0 : 2),
                Cursor = System.Windows.Input.Cursors.Hand, VerticalAlignment = VerticalAlignment.Center,
            };
            more.MouseLeftButtonUp += (s, e) =>
            {
                var panel = new ColorPanel(get(), _light, v =>
                {
                    hex.Text = v; // else this box, losing the focus later, would put its old colour back
                    _sliding = true; // no rebuild while the panel is open: it hangs on this row
                    AppSettings.Update(x => set(x, v));
                    _sliding = false;
                });
                var popup = new System.Windows.Controls.Primitives.Popup
                {
                    Child = panel, PlacementTarget = more, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom,
                    VerticalOffset = 6, StaysOpen = false, AllowsTransparency = true,
                };
                popup.Closed += (s2, e2) => { panel.Typed(); Build(); };
                popup.IsOpen = true;
            };
            row.Children.Add(more);
            void Apply()
            {
                string v = hex.Text.Trim();
                if (!v.StartsWith("#")) v = "#" + v;
                try { ColorConverter.ConvertFromString(v); } catch (Exception) { return; } // not a colour: ignore
                if (v != get()) AppSettings.Update(x => set(x, v));
            }
            hex.LostFocus += (s, e) => Apply();
            hex.KeyDown += (s, e) => { if (e.Key == System.Windows.Input.Key.Enter) Apply(); };
            row.Children.Add(hex);
            return row;
        }

        // ---- building blocks, after the Windows 11 Settings app ----

        const string Ns = "xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' xmlns:x='http://schemas.microsoft.com/winfx/2006/xaml'";
        static Style Xaml(string xaml) => (Style)System.Windows.Markup.XamlReader.Parse(xaml);

        // Fluent slider: thin track, accent part on the left, round thumb with an accent dot.
        Style SliderStyle()
        {
            var a = AppSettings.Accent();
            string accent = $"#{a.R:X2}{a.G:X2}{a.B:X2}";
            string rest = _light ? "#72000000" : "#8BFFFFFF", knob = _light ? "#FFFFFFFF" : "#FF454545", stroke = _light ? "#1A000000" : "#18FFFFFF";
            string Bar(string fill) => $"<RepeatButton Focusable='False'><RepeatButton.Template><ControlTemplate TargetType='RepeatButton'><Border Background='Transparent'><Border Height='4' CornerRadius='2' Background='{fill}'/></Border></ControlTemplate></RepeatButton.Template></RepeatButton>";
            return Xaml($@"
<Style TargetType='Slider' {Ns}>
  <Setter Property='Template'><Setter.Value><ControlTemplate TargetType='Slider'>
    <Grid Height='24' Background='Transparent'>
      <Track x:Name='PART_Track'>
        <Track.DecreaseRepeatButton>{Bar(accent)}</Track.DecreaseRepeatButton>
        <Track.IncreaseRepeatButton>{Bar(rest)}</Track.IncreaseRepeatButton>
        <Track.Thumb><Thumb><Thumb.Template><ControlTemplate TargetType='Thumb'>
          <Grid Width='20' Height='20'><Ellipse Fill='{knob}' Stroke='{stroke}' StrokeThickness='1'/><Ellipse Width='12' Height='12' Fill='{accent}'/></Grid>
        </ControlTemplate></Thumb.Template></Thumb></Track.Thumb>
      </Track>
    </Grid>
  </ControlTemplate></Setter.Value></Setter>
</Style>");
        }

        void Header(StackPanel p, string text) =>
            p.Children.Add(new TextBlock { Text = text, FontSize = 14, FontWeight = FontWeights.SemiBold, Foreground = TextBrush, Margin = new Thickness(2, p.Children.Count > 1 ? 24 : 0, 0, 8) });

        Border Panel(UIElement child) => new Border
        {
            Background = CardBrush, BorderBrush = StrokeBrush, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(6),
            Padding = new Thickness(16, 14, 16, 14), Child = child,
        };

        // One setting: icon, name and description on the left, the control on the right; "more" (a colour picker)
        // shows inside the same card, under a divider, like an expanded SettingsExpander.
        UIElement Setting(string glyph, string title, string description, UIElement control, UIElement more = null) =>
            Setting(new TextBlock { Text = glyph, FontFamily = new FontFamily(Glyphs), FontSize = 18, Foreground = TextBrush }, title, description, control, more);

        UIElement Setting(FrameworkElement icon, string title, string description, UIElement control, UIElement more = null)
        {
            var g = new Grid { MinHeight = 38 };
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            g.ColumnDefinitions.Add(new ColumnDefinition());
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            icon.VerticalAlignment = VerticalAlignment.Center;
            icon.Margin = new Thickness(2, 0, 18, 0);
            g.Children.Add(icon);
            var words = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 16, 0) };
            words.Children.Add(new TextBlock { Text = title, FontSize = 14, Foreground = TextBrush, TextWrapping = TextWrapping.Wrap });
            if (!string.IsNullOrEmpty(description))
                words.Children.Add(new TextBlock { Text = description, FontSize = 12, Foreground = DimBrush, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 1, 0, 0) });
            Grid.SetColumn(words, 1);
            g.Children.Add(words);
            ((FrameworkElement)control).VerticalAlignment = VerticalAlignment.Center;
            Grid.SetColumn(control, 2);
            g.Children.Add(control);
            UIElement body = g;
            if (more != null)
            {
                var stack = new StackPanel();
                stack.Children.Add(g);
                stack.Children.Add(new Border { Height = 1, Background = StrokeBrush, Margin = new Thickness(-16, 12, -16, 10) });
                ((FrameworkElement)more).HorizontalAlignment = HorizontalAlignment.Right;
                stack.Children.Add(more);
                body = stack;
            }
            var card = Panel(body);
            card.Margin = new Thickness(0, 0, 0, 4);
            card.Padding = new Thickness(16, 10, 16, 10);
            return card;
        }

        // A titled group of text (About page).
        UIElement Card(string title, params UIElement[] rows)
        {
            var p = new StackPanel { Margin = new Thickness(0, 16, 0, 0) };
            p.Children.Add(new TextBlock { Text = title, Foreground = TextBrush, FontSize = 14, FontWeight = FontWeights.SemiBold, Margin = new Thickness(2, 0, 0, 8) });
            var body = new StackPanel();
            foreach (var r in rows) body.Children.Add(r);
            p.Children.Add(Panel(body));
            return p;
        }

        // ToggleSwitch: "On" / "Off" on its left, like Settings.
        UIElement Toggle(bool on, Action<bool> set)
        {
            var accent = new SolidColorBrush(AppSettings.Accent());
            var knob = new System.Windows.Shapes.Ellipse
            {
                Width = 12, Height = 12, Fill = on ? Brushes.White : DimBrush, Margin = new Thickness(4, 0, 4, 0),
                HorizontalAlignment = on ? HorizontalAlignment.Right : HorizontalAlignment.Left,
            };
            var track = new Border
            {
                Width = 40, Height = 20, CornerRadius = new CornerRadius(10),
                Background = on ? accent : Brushes.Transparent, BorderBrush = on ? accent : DimBrush, BorderThickness = new Thickness(1), Child = knob,
            };
            var line = new StackPanel { Orientation = Orientation.Horizontal, Background = Brushes.Transparent, Cursor = Cursors.Hand };
            line.Children.Add(new TextBlock { Text = on ? L("Bật", "On") : L("Tắt", "Off"), FontSize = 14, Foreground = TextBrush, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 12, 0) });
            line.Children.Add(track);
            line.MouseEnter += (s, e) => knob.Width = knob.Height = 14;
            line.MouseLeave += (s, e) => knob.Width = knob.Height = 12;
            line.MouseLeftButtonUp += (s, e) => set(!on);
            return line;
        }

        // ComboBox look: the chosen value and a chevron; a click opens the choices in the app's own menu.
        UIElement Dropdown(string[] labels, int selected, Action<int> pick)
        {
            var dock = new DockPanel { MinWidth = 150 };
            var arrow = new TextBlock { Text = "", FontFamily = new FontFamily(Glyphs), FontSize = 10, Foreground = DimBrush, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(16, 0, 0, 0) };
            DockPanel.SetDock(arrow, Dock.Right);
            dock.Children.Add(arrow);
            dock.Children.Add(new TextBlock { Text = selected >= 0 && selected < labels.Length ? labels[selected] : "", FontSize = 14, Foreground = TextBrush, VerticalAlignment = VerticalAlignment.Center });
            var b = ControlBox(dock, new Thickness(11, 5, 11, 6));
            b.MouseLeftButtonUp += (s, e) =>
                Win11Menu.ShowDropdown(b, labels.Select((text, i) => new MenuItemSpec { Glyph = i == selected ? "\uE73E" : "", Text = text, Run = () => pick(i) }).ToList(), selected);
            return b;
        }

        // Sort field and direction in one dropdown (as in Explorer's Sort menu).
        UIElement SortChoice(int by, bool desc, Action<int> setBy, Action<bool> setDesc, string first = null)
        {
            var names = MainWindow.SortNames.Select(n => L(n.vn, n.en)).ToArray();
            if (first != null) names = names.Prepend(first).ToArray();
            var dock = new DockPanel { MinWidth = 150 };
            var arrow = new TextBlock { Text = "", FontFamily = new FontFamily(Glyphs), FontSize = 10, Foreground = DimBrush, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(16, 0, 0, 0) };
            DockPanel.SetDock(arrow, Dock.Right);
            dock.Children.Add(arrow);
            dock.Children.Add(new TextBlock { Text = names[by] + (desc ? "  ↓" : "  ↑"), FontSize = 14, Foreground = TextBrush, VerticalAlignment = VerticalAlignment.Center });
            var b = ControlBox(dock, new Thickness(11, 5, 11, 6));
            b.MouseLeftButtonUp += (s, e) =>
            {
                var menu = names.Select((text, i) => new MenuItemSpec { Glyph = i == by ? "" : "", Text = text, Run = () => setBy(i) }).ToList();
                menu.Add(null);
                menu.Add(new MenuItemSpec { Glyph = !desc ? "" : "", Text = L("Tăng dần", "Ascending"), Run = () => setDesc(false) });
                menu.Add(new MenuItemSpec { Glyph = desc ? "" : "", Text = L("Giảm dần", "Descending"), Run = () => setDesc(true) });
                Win11Menu.ShowDropdown(b, menu, by);
            };
            return b;
        }

        // Standard button; accent = the page's main action.
        UIElement Button(string text, bool accent, Action click)
        {
            var label = new TextBlock { Text = text, FontSize = 14, Foreground = accent ? Brushes.White : TextBrush, HorizontalAlignment = HorizontalAlignment.Center };
            if (!accent)
            {
                var b0 = ControlBox(label, new Thickness(14, 5, 14, 6));
                b0.MinWidth = 110;
                b0.MouseLeftButtonUp += (s, e) => click?.Invoke();
                return b0;
            }
            var c = AppSettings.Accent();
            var fill = new SolidColorBrush(c);
            var hover = new SolidColorBrush(Color.FromRgb((byte)(c.R * 0.9), (byte)(c.G * 0.9), (byte)(c.B * 0.9)));
            var b = new Border { Background = fill, CornerRadius = new CornerRadius(4), Padding = new Thickness(14, 5, 14, 6), MinWidth = 110, Cursor = Cursors.Hand, Child = label };
            b.MouseEnter += (s, e) => b.Background = hover;
            b.MouseLeave += (s, e) => b.Background = fill;
            b.MouseLeftButtonUp += (s, e) => click();
            return b;
        }

        Border ControlBox(UIElement child, Thickness padding)
        {
            var b = new Border
            {
                Background = ControlBrush, BorderBrush = ControlStrokeBrush, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(4),
                Padding = padding, Cursor = Cursors.Hand, Child = child,
            };
            b.MouseEnter += (s, e) => b.Background = ControlHoverBrush;
            b.MouseLeave += (s, e) => b.Background = ControlBrush;
            return b;
        }

        // A taskbar stack's pinned icon: change it (image, .ico or .exe) or go back to the default one.
        UIElement StackIconSetting(string name, string lnk, string folder)
        {
            bool bag = Bag.Is(folder);
            var buttons = new StackPanel { Orientation = Orientation.Horizontal };
            var reset = Button(L("Mặc định", "Default"), false, () =>
            {
                if (bag) FolderPopup.ChangeIcon(lnk, folder, null, Bag.Icon(256)); else FolderPopup.ChangeIcon(lnk, folder, null);
            });
            ((FrameworkElement)reset).Margin = new Thickness(0, 0, 8, 0);
            buttons.Children.Add(reset);
            buttons.Children.Add(Button(L("Đổi icon…", "Change icon…"), false, () =>
            {
                using var dlg = new System.Windows.Forms.OpenFileDialog
                {
                    Title = L("Chọn icon cho ", "Pick an icon for ") + name,
                    Filter = L("Ảnh, icon, chương trình", "Images, icons, programs") + "|*.png;*.jpg;*.jpeg;*.bmp;*.gif;*.ico;*.exe;*.dll|*.*|*.*",
                };
                if (dlg.ShowDialog() == System.Windows.Forms.DialogResult.OK) FolderPopup.ChangeIcon(lnk, folder, dlg.FileName);
            }));
            return Setting(bag ? "" : "", bag ? L("Icon của bag", "The bag's icon") : name, bag ? null : folder, buttons);
        }

        // Windows 11 Mica background and a title bar that follows the dark / light theme.
        void Mica() => Mica(this);

        void Mica(Window w)
        {
            var src = HwndSource.FromHwnd(new WindowInteropHelper(w).Handle);
            src.CompositionTarget.BackgroundColor = Colors.Transparent;
            var m = new Native.MARGINS { l = -1, r = -1, t = -1, b = -1 };
            Native.DwmExtendFrameIntoClientArea(src.Handle, ref m);
            int dark = _light ? 0 : 1;
            Native.DwmSetWindowAttribute(src.Handle, 20 /*DWMWA_USE_IMMERSIVE_DARK_MODE*/, ref dark, 4);
            int mica = 2; // DWMSBT_MAINWINDOW
            Native.DwmSetWindowAttribute(src.Handle, 38 /*DWMWA_SYSTEMBACKDROP_TYPE*/, ref mica, 4);
        }
    }
}
