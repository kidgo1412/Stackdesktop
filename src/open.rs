//! DesktopStacksOpen.exe: what the taskbar shortcuts start. Hands the folder, and files dropped on the button, to the running
//! Desktop Stacks beside it (Rust or WPF), or starts it. launcher/open.c of the WPF version, for both programs.
#![windows_subsystem = "windows"]
use windows::{
    core::*,
    Win32::{
        Foundation::*,
        System::{DataExchange::COPYDATASTRUCT, Threading::*},
        UI::WindowsAndMessaging::*,
    },
};

/// The program that owns a window.
fn owner(w: HWND) -> Option<(u32, String)> {
    unsafe {
        let (mut pid, mut n) = (0, 1024u32);
        GetWindowThreadProcessId(w, Some(&mut pid));
        let p = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid).ok()?;
        let mut b = [0u16; 1024];
        let res = QueryFullProcessImageNameW(p, PROCESS_NAME_WIN32, PWSTR(b.as_mut_ptr()), &mut n);
        let _ = CloseHandle(p);
        res.ok()?;
        Some((pid, String::from_utf16_lossy(&b[..n as usize])))
    }
}

fn main() {
    let args: Vec<String> = std::env::args_os().map(|a| a.to_string_lossy().into_owned()).collect();
    let (Some(folder), Ok(me)) = (args.get(2), std::env::current_exe()) else { return };
    let ours = ["stacks-rust.exe", "DesktopStacks.exe"].map(|n| me.with_file_name(n));
    if let Ok(w) = unsafe { FindWindowW(None, w!("DesktopStacks_Ipc")) } {
        // Only a window of the program beside this one is given anything.
        let Some((pid, _)) = owner(w).filter(|o| ours.iter().any(|x| x.to_string_lossy().eq_ignore_ascii_case(&o.1))) else { return };
        let text: Vec<u16> = args[2..].join("\n").encode_utf16().collect();
        let c = COPYDATASTRUCT { dwData: if args.len() > 3 { 2 } else { 1 }, cbData: text.len() as u32 * 2, lpData: text.as_ptr() as _ };
        unsafe {
            let _ = AllowSetForegroundWindow(pid);
            SendMessageW(w, WM_COPYDATA, None, Some(LPARAM(&c as *const _ as isize)));
        }
    } else if let Some(exe) = ours.iter().find(|x| x.exists()) {
        let _ = std::process::Command::new(exe).args(["--folder", folder]).spawn();
    }
}
