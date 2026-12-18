// Tiny native launcher for taskbar stacks: hands the folder to the running Desktop Stacks
// (WM_COPYDATA to its hidden "DesktopStacks_Ipc" window) without starting .NET, which costs ~1 s.
// Files dropped on the taskbar button come after the folder: they are sent as "folder\nfile\n..." (dwData 2).
// If the app is not running, starts DesktopStacks.exe --folder <path> from the same folder.
// Only a window owned by the DesktopStacks.exe next to this launcher is trusted (a look-alike window gets nothing).
#include <windows.h>
#include <shellapi.h>
#include <wchar.h>

static BOOL OwnedByApp(HWND w, LPCWSTR exe)
{
    DWORD pid; GetWindowThreadProcessId(w, &pid);
    HANDLE h = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, FALSE, pid);
    if (!h) return FALSE;
    WCHAR path[MAX_PATH * 2]; DWORD n = MAX_PATH * 2;
    BOOL ok = QueryFullProcessImageNameW(h, 0, path, &n) && lstrcmpiW(path, exe) == 0;
    CloseHandle(h);
    return ok;
}

int WINAPI wWinMain(HINSTANCE h, HINSTANCE p, PWSTR cmd, int show)
{
    int argc; LPWSTR *argv = CommandLineToArgvW(GetCommandLineW(), &argc);
    if (argc < 3) return 1;
    LPWSTR folder = argv[2];
    WCHAR exe[MAX_PATH]; GetModuleFileNameW(NULL, exe, MAX_PATH);
    lstrcpyW(wcsrchr(exe, L'\\') + 1, L"DesktopStacks.exe");
    HWND w = FindWindowW(NULL, L"DesktopStacks_Ipc");
    if (w && OwnedByApp(w, exe)) {
        DWORD pid; GetWindowThreadProcessId(w, &pid); AllowSetForegroundWindow(pid);
        if (argc > 3) {
            size_t len = lstrlenW(folder) + 1;
            for (int i = 3; i < argc; i++) len += lstrlenW(argv[i]) + 1;
            LPWSTR buf = (LPWSTR)LocalAlloc(LPTR, (len + 1) * sizeof(WCHAR)), q = buf;
            if (!buf) return 1;
            lstrcpyW(q, folder); q += lstrlenW(folder);
            for (int i = 3; i < argc; i++) { *q++ = L'\n'; lstrcpyW(q, argv[i]); q += lstrlenW(argv[i]); }
            COPYDATASTRUCT cds = { 2, (DWORD)((q - buf) * sizeof(WCHAR)), buf };
            SendMessageW(w, WM_COPYDATA, 0, (LPARAM)&cds);
            return 0;
        }
        COPYDATASTRUCT cds = { 1, (DWORD)(lstrlenW(folder) * 2), folder };
        SendMessageW(w, WM_COPYDATA, 0, (LPARAM)&cds);
        return 0;
    }
    if (w) return 1; // a window with that title that is not ours: do nothing
    // --folder "<path>", sized to the path (no fixed buffer)
    size_t n = lstrlenW(folder) + 16;
    LPWSTR args = (LPWSTR)LocalAlloc(LPTR, n * sizeof(WCHAR));
    if (!args) return 1;
    lstrcpyW(args, L"--folder \"");
    lstrcatW(args, folder);
    lstrcatW(args, L"\"");
    ShellExecuteW(NULL, NULL, exe, args, NULL, SW_SHOWNORMAL);
    return 0;
}
