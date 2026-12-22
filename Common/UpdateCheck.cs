using System;
using System.Diagnostics;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows.Threading;

namespace DesktopStacks
{
    /// Tells the user a newer release exists on GitHub. It only reports: no download, no install.
    /// One GET to api.github.com (latest release); nothing about the user is sent.
    static class UpdateCheck
    {
        const string Api = "https://api.github.com/repos/kidgo1412/Stackdesktop/releases/latest";
        const string UrlPrefix = "https://github.com/kidgo1412/Stackdesktop/";

        /// A newer release found, or null.
        public static (string Tag, string Url)? Available { get; private set; }
        /// Result of the last manual check, for the Settings page.
        public static string Status { get; private set; } = "";
        public static event Action Changed;

        static readonly HttpClient Http = MakeClient();
        static DispatcherTimer _timer;
        static bool _busy;

        static HttpClient MakeClient()
        {
            var c = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
            c.DefaultRequestHeaders.UserAgent.ParseAdd("DesktopStacks-update-check");
            c.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
            return c;
        }

        public static Version Current => typeof(UpdateCheck).Assembly.GetName().Version ?? new Version(0, 0);

        /// First check 30 s after start (the desktop comes first), then every 24 h.
        public static void Start()
        {
            _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(30) };
            _timer.Tick += async (s, e) =>
            {
                _timer.Interval = TimeSpan.FromHours(24);
                if (AppSettings.Current.CheckUpdates) await Check(false);
            };
            _timer.Start();
        }

        /// manual: from the Settings button; also says "up to date" or why it failed.
        public static async Task Check(bool manual)
        {
            if (_busy) return;
            _busy = true;
            try
            {
                using var doc = JsonDocument.Parse(await Http.GetStringAsync(Api));
                string tag = doc.RootElement.GetProperty("tag_name").GetString() ?? "";
                string url = doc.RootElement.GetProperty("html_url").GetString() ?? "";
                // The link is opened later: only ever our own repository.
                bool ok = url.StartsWith(UrlPrefix, StringComparison.Ordinal) && Version.TryParse(tag.TrimStart('v', 'V'), out _);
                if (ok && Version.Parse(tag.TrimStart('v', 'V')) > Current)
                {
                    Available = (tag, url);
                    Status = AppSettings.L($"Có bản mới {tag}", $"New version {tag} available");
                    if (AppSettings.Current.UpdateNotified != tag)
                    {
                        AppSettings.Update(x => x.UpdateNotified = tag);
                        (System.Windows.Application.Current as App)?.ShowUpdateBalloon(tag);
                    }
                }
                else
                {
                    Available = null;
                    Status = ok ? AppSettings.L("Bạn đang dùng bản mới nhất", "You have the latest version") : AppSettings.L("Không đọc được phiên bản", "Could not read the version");
                }
            }
            catch (Exception)
            {
                if (manual) Status = AppSettings.L("Không kiểm tra được (không có mạng?)", "Could not check (offline?)");
            }
            finally { _busy = false; }
            Changed?.Invoke();
        }

        public static void OpenPage()
        {
            if (Available is { } a)
                try { Process.Start(new ProcessStartInfo(a.Url) { UseShellExecute = true }); } catch (Exception) { }
        }

        /// "Skip this version": no tray item and no balloon for it; a later release shows again.
        public static void Skip()
        {
            if (Available is { } a) AppSettings.Update(x => x.SkipVersion = a.Tag);
            Changed?.Invoke();
        }

        public static bool ShowInMenu => Available is { } a && AppSettings.Current.SkipVersion != a.Tag;
    }
}
