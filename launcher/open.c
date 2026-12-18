// Tiny native launcher for taskbar stacks: hands the folder to the running Desktop Stacks
// (WM_COPYDATA to its hidden "DesktopStacks_Ipc" window) without starting .NET, which costs ~1 s.
// Files dropped on the taskbar button come after the folder: they are sent as "folder\nfile\n..." (dwData 2).
// If the app is not running, starts DesktopStacks.exe --folder <path> from the same folder.
#include <windows.h>
#include <shellapi.h>
#include <wchar.h>
int WINAPI wWinMain(HINSTANCE h, HINSTANCE p, PWSTR cmd, int show)
{
    int argc; LPWSTR *argv = CommandLineToArgvW(GetCommandLineW(), &argc);
    if (argc < 3) return 1;
    LPWSTR folder = argv[2];
    HWND w = FindWindowW(NULL, L"DesktopStacks_Ipc");
    if (w) {
        DWORD pid; GetWindowThreadProcessId(w, &pid); AllowSetForegroundWindow(pid);
        if (argc > 3) {
            int len = lstrlenW(folder) + 1;
            for (int i = 3; i < argc; i++) len += lstrlenW(argv[i]) + 1;
            LPWSTR buf = (LPWSTR)LocalAlloc(LPTR, len * sizeof(WCHAR)), q = buf;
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
    WCHAR exe[MAX_PATH]; GetModuleFileNameW(NULL, exe, MAX_PATH);
    lstrcpyW(wcsrchr(exe, L'\\') + 1, L"DesktopStacks.exe");
    WCHAR args[1100]; wsprintfW(args, L"--folder \"%s\"", folder);
    ShellExecuteW(NULL, NULL, exe, args, NULL, SW_SHOWNORMAL);
    return 0;
}
