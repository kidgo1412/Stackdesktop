using System;
using System.IO;
using System.Text.Json;

namespace DesktopStacks
{
    /// User options, kept in %LOCALAPPDATA%\DesktopStacks\settings.json.
    class AppSettings
    {
        public const int Tiny = 24, Small = 32, Medium = 48, Large = 72; // Windows: small 32, medium 48
        public static readonly int[] Sizes = { 24, 32, 40, 48, 56, 64, 72, 80, 96 }; // Ctrl+wheel steps

        public bool AlignLeft { get; set; }     // false = columns from the right, like macOS
        public bool TextRight { get; set; }     // false = name under the icon
        public int IconSize { get; set; } = Medium;
        public int AnimMs { get; set; } = 250;  // stack open/close speed
        public int Spacing { get; set; }        // extra gap between tiles, px
        public bool English { get; set; }       // false = Vietnamese
        public bool ShowBin { get; set; } = true; // Recycle Bin tile on the desktop
        public int FontSize { get; set; } = 12; // file names: 12 small, 14 medium, 16 large
        public bool TextAuto { get; set; }     // names black on a light wallpaper, white on a dark one; false = always white
        public string TextFont { get; set; } = ""; // desktop text font; empty = the Windows font
        public int ShadowLevel { get; set; } = 50; // name shadow, % (0 = none, 50 = one full shadow, 100 = two stacked)
        public int ShadowBlur { get; set; } = 3;        // name shadow blur, px (0 = sharp)
        public bool SearchTop { get; set; }    // search box at the top of the screen; false = just above the taskbar
        public int SearchStyle { get; set; } = 1; // typing on the desktop: 0 selects the files on the desktop, 1 lists every match in a search panel
        public int SearchRows { get; set; } = 8;    // rows of the search panel shown before it scrolls
        public bool SearchInFolders { get; set; }  // the search panel also looks inside the folders on the desktop
        public int SearchActions { get; set; } = 1 | 2 | 4 | 16; // icons at the end of a search row (bits: 1 admin, 2 location, 4 terminal, 8 copy path, 16 delete, 32 properties)
        public int SearchWidth { get; set; } = 520; // width of the search panel, DIPs
        public bool GroupByDate { get; set; }   // stacks by date modified instead of by kind
        public int StackOpen { get; set; } = 2; // desktop stacks: 0 spread (Mac), 1 panel, 2 auto (panel above PanelOver items)
        public int PanelOver { get; set; } = 12;
        public int SortBy { get; set; }         // order inside a stack: 0 name, 1 date modified, 2 date created, 3 size, 4 type
        public bool StackOneIcon { get; set; }  // a closed desktop stack shows its newest item only, not three
        public int IconTint { get; set; }       // desktop icons: 0 own colours, 1 one colour from Windows, 2 one colour of choice
        public string IconTintColor { get; set; } = "#007AFF";
        public int IconGloss { get; set; }      // desktop icons: 0 flat, 1 liquid glass, 2 gel, 3 silk
        public int IconFrame { get; set; }      // desktop icons: 0 no frame, 1 white, 2 black, 3 in the icon's colour
        public bool SortDesc { get; set; }      // Z→A, newest / largest first
        public bool StackList { get; set; }     // taskbar stack popup: list (icon left, name beside it) instead of a grid
        public int StackSortBy { get; set; }    // taskbar stack popup order, same values as SortBy
        public bool StackSortDesc { get; set; }
        public int BagSortBy { get; set; } = -1;        // bags: -1 the order items were added, else as StackSortBy
        public bool BagSortDesc { get; set; } = true;   // newest added first
        public int StackFlash { get; set; } = 1;       // new file in a taskbar stack's folder: 0 nothing, 1 glow, 2 ripple around its button
        public bool StackBadge { get; set; } = true;   // and a count of new files on the button until the stack is opened
        public string StackFxColor { get; set; } = ""; // glow, ripple and badge colour; empty = the badge colour (vivid blue if that is greyish)
        public bool StackSpringOpen { get; set; } = true; // hold dragged files over a stack's taskbar button: its popup opens
        public int StackLayout { get; set; }           // taskbar stack popup: 0 auto (fan up to 10 items), 1 always grid, 2 always fan
        public int StackIconSize { get; set; } = 56;   // grid icon size in the taskbar stack popup
        public int StackCols { get; set; }             // taskbar stack grid size set with its resize grip; 0 = automatic
        public double StackRows { get; set; }          // visible rows (x.5 shows there is more); 0 = automatic (4.5)
        public bool TrayBags { get; set; } = true;  // tray menu: the bags group
        public int TrayGroups { get; set; } = 7;  // tray menu groups shown: 1 desktop, 2 taskbar stacks, 4 pause
        public bool CheckUpdates { get; set; } = true; // ask GitHub once a day whether a newer release exists (only reports)
        public string UpdateNotified { get; set; } = ""; // newest version already announced with a tray balloon
        public string SkipVersion { get; set; } = "";    // version the user chose to skip
        public bool BadgeAccent { get; set; }   // count badge in the Windows accent colour
        public string BadgeColor { get; set; } = "#007AFF"; // otherwise this colour

        /// Windows accent colour.
        public static System.Windows.Media.Color Accent()
        {
            // DWM AccentColor is stored as 0xAABBGGRR
            if (Microsoft.Win32.Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\DWM", "AccentColor", null) is int v)
                return System.Windows.Media.Color.FromRgb((byte)v, (byte)(v >> 8), (byte)(v >> 16));
            return System.Windows.SystemParameters.WindowGlassColor;
        }

        /// Colour of the stack count badge.
        public static System.Windows.Media.Color Badge() => Current.BadgeAccent ? Accent() : Parse(Current.BadgeColor);

        /// Colour, shine and frame of the desktop icons.
        public static IconStyle Icons() => new(Current.IconTint switch { 1 => Accent(), 2 => Parse(Current.IconTintColor), _ => null }, Current.IconGloss, Current.IconFrame);

        static System.Windows.Media.Color Parse(string color)
        {
            try { return (System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString(color); }
            catch (Exception) { return System.Windows.Media.Color.FromRgb(0, 122, 255); }
        }

        /// Text in the chosen language.
        public static string L(string vn, string en) => Current.English ? en : vn;

        public static AppSettings Current { get; private set; } = new();
        public static event Action Changed;

        static string FilePath => System.IO.Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DesktopStacks", "settings.json");

        public static void Load()
        {
            try { if (File.Exists(FilePath)) Current = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(FilePath)) ?? new(); }
            catch (Exception) { Current = new(); }
            Current.IconSize = Math.Clamp(Current.IconSize, Sizes[0], Sizes[^1]);
            Current.AnimMs = Math.Clamp(Current.AnimMs, 80, 1000);
            Current.Spacing = Math.Clamp(Current.Spacing, 0, 48);
            Current.FontSize = Math.Clamp(Current.FontSize, 12, 16);
            Current.ShadowLevel = Math.Clamp(Current.ShadowLevel, 0, 100);
            Current.ShadowBlur = Math.Clamp(Current.ShadowBlur, 0, 8);
            Current.StackIconSize = Math.Clamp(Current.StackIconSize, 24, 80);
        }

        /// Change options, save them and tell the desktop to redraw.
        public static void Update(Action<AppSettings> change)
        {
            change(Current);
            try
            {
                Directory.CreateDirectory(System.IO.Path.GetDirectoryName(FilePath));
                File.WriteAllText(FilePath, JsonSerializer.Serialize(Current, new JsonSerializerOptions { WriteIndented = true }));
            }
            catch (Exception) { }
            Changed?.Invoke();
        }
    }
}
