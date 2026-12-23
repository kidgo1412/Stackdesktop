using System;
using System.Collections.Generic;
using System.IO;

namespace DesktopStacks
{
    static class Kinds
    {
        public static readonly string[] Order =
            { "Thư mục", "Lối tắt", "Hình ảnh", "Tài liệu", "PDF", "Bảng tính", "Trình chiếu", "Video", "Âm nhạc", "File nén", "Mã nguồn", "Khác" };

        // Stacks when grouping by date modified; folders and shortcuts keep their own stacks.
        static readonly string[] DateOrder =
            { "Thư mục", "Lối tắt", "Hôm nay", "Hôm qua", "7 ngày qua", "30 ngày qua", "Cũ hơn" };

        /// Stacks in screen order for the chosen grouping.
        public static string[] Groups => AppSettings.Current.GroupByDate ? DateOrder : Order;

        /// The stack an item belongs to.
        public static string GroupOf(DItem i)
        {
            if (!AppSettings.Current.GroupByDate || i.Kind is "Thư mục" or "Lối tắt") return i.Kind;
            int days = (DateTime.Today - new DateTime(i.Stamp, DateTimeKind.Utc).ToLocalTime().Date).Days;
            return days <= 0 ? "Hôm nay" : days == 1 ? "Hôm qua" : days <= 7 ? "7 ngày qua" : days <= 30 ? "30 ngày qua" : "Cũ hơn";
        }

        static readonly Dictionary<string, string> Map = new();

        static Kinds()
        {
            Add("Lối tắt", ".lnk .url");
            Add("Hình ảnh", ".jpg .jpeg .png .gif .bmp .webp .heic .tif .tiff .svg .ico .raw");
            Add("Tài liệu", ".doc .docx .txt .rtf .odt .md");
            Add("PDF", ".pdf");
            Add("Bảng tính", ".xls .xlsx .xlsm .xlsb .csv .ods");
            Add("Trình chiếu", ".ppt .pptx .odp");
            Add("Video", ".mp4 .mkv .avi .mov .wmv .webm .flv");
            Add("Âm nhạc", ".mp3 .wav .flac .aac .m4a .ogg .wma");
            Add("File nén", ".zip .rar .7z .tar .gz .iso");
            Add("Mã nguồn", ".cs .cpp .c .h .py .js .ts .json .xml .html .css .abap .sql .ps1 .bat .vbs");
        }

        static void Add(string kind, string exts)
        {
            foreach (var e in exts.Split(' ')) Map[e] = kind;
        }

        /// Shown name of a kind; the Vietnamese name stays the internal key.
        public static string Label(string kind) => !AppSettings.Current.English ? kind : kind switch
        {
            "Thư mục" => "Folders",
            "Lối tắt" => "Shortcuts",
            "Hình ảnh" => "Images",
            "Tài liệu" => "Documents",
            "Bảng tính" => "Spreadsheets",
            "Trình chiếu" => "Presentations",
            "Video" => "Videos",
            "Âm nhạc" => "Music",
            "File nén" => "Archives",
            "Mã nguồn" => "Source code",
            "Khác" => "Other",
            "Hôm nay" => "Today",
            "Hôm qua" => "Yesterday",
            "7 ngày qua" => "Previous 7 days",
            "30 ngày qua" => "Previous 30 days",
            "Cũ hơn" => "Earlier",
            _ => kind,
        };

        /// Plain symbol for an open stack (Segoe Fluent Icons).
        public static string Glyph(string kind) => kind switch
        {
            "Hôm nay" or "Hôm qua" or "7 ngày qua" or "30 ngày qua" or "Cũ hơn" => "\uE787", // calendar
            "Thư mục" => "",
            "Lối tắt" => "",
            "Hình ảnh" => "",
            "Video" => "",
            "Âm nhạc" => "",
            "File nén" => "",
            "Mã nguồn" => "",
            "Bảng tính" => "",
            "Trình chiếu" => "",
            _ => "", // document
        };

        /// Images and videos: their thumbnail is a picture of the content.
        public static bool HasPicture(string path) =>
            Map.TryGetValue(Path.GetExtension(path).ToLowerInvariant(), out var k) && k is "Hình ảnh" or "Video" && !Directory.Exists(path);

        public static string Of(FileSystemInfo f) =>
            f is DirectoryInfo ? "Thư mục"
            : Map.TryGetValue(f.Extension.ToLowerInvariant(), out var k) ? k : "Khác";
    }
}
