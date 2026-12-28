//! Living on the desktop: Explorer's own icons, the place in the window order, the mouse on the empty desktop.
//! The order of steps around clicks and Win+D is the one that proved right in the WPF version (MainWindow.Layer.cs, .Mouse.cs).
use std::sync::atomic::{AtomicBool, AtomicIsize, Ordering::*};
use windows::{
    core::*,
    Win32::{
        Foundation::*,
        Graphics::Gdi::*,
        System::{LibraryLoader::GetModuleHandleW, Threading::*},
        UI::{Accessibility::*, Input::KeyboardAndMouse::*, WindowsAndMessaging::*},
    },
};

/// Sent by the hook thread. lparam: mouse position in the window; WM_DOWN wparam: Ctrl is held.
pub const WM_DOWN: u32 = WM_APP + 10;
pub const WM_MOVE: u32 = WM_APP + 11;
pub const WM_UP: u32 = WM_APP + 12;
pub const WM_OWNED: u32 = WM_APP + 13;
/// The foreground window changed.
pub const WM_FRONT: u32 = WM_APP + 14;
/// The wheel over the empty desktop; wparam: 1 down, 0 up.
pub const WM_WHEEL: u32 = WM_APP + 15;
/// Something is being dragged over the taskbar (wparam 1), or the button was let go after that (0).
pub const WM_OVER_BAR: u32 = WM_APP + 16;

/// There is more than fits on the screen: the wheel is wanted.
pub static SCROLLS: AtomicBool = AtomicBool::new(false);
/// Explorer has its desktop back for now.
pub static PAUSED: AtomicBool = AtomicBool::new(false);
static DOWN_AT: AtomicIsize = AtomicIsize::new(-1); // where the left button went down
static OVER_BAR: AtomicBool = AtomicBool::new(false);

static WINDOW: AtomicIsize = AtomicIsize::new(0);
static PRESSED: AtomicBool = AtomicBool::new(false); // the left button went down on the empty desktop
static SWALLOWED: AtomicBool = AtomicBool::new(false); // Explorer did not get that press, so it must not get the release
static MOVE_POSTED: AtomicBool = AtomicBool::new(false);

fn window() -> HWND {
    HWND(WINDOW.load(Relaxed) as _)
}

fn progman() -> HWND {
    unsafe { FindWindowW(w!("Progman"), None) }.unwrap_or_default()
}

fn def_view() -> Option<HWND> {
    unsafe {
        if let Ok(v) = FindWindowExW(Some(progman()), None, w!("SHELLDLL_DefView"), None) {
            return Some(v);
        }
        let mut w = None;
        while let Ok(next) = FindWindowExW(None, w, w!("WorkerW"), None) {
            if let Ok(v) = FindWindowExW(Some(next), None, w!("SHELLDLL_DefView"), None) {
                return Some(v);
            }
            w = Some(next);
        }
        None
    }
}

/// False while Explorer is restarting.
pub fn ready() -> bool {
    def_view().is_some()
}

/// Same as desktop right-click > View > Show desktop icons.
pub fn show_icons(visible: bool) {
    unsafe {
        let Some(view) = def_view() else { return };
        let Ok(list) = FindWindowExW(Some(view), None, w!("SysListView32"), None) else { return };
        if IsWindowVisible(list).as_bool() != visible {
            SendMessageW(view, WM_COMMAND, Some(WPARAM(0x7402)), None);
        }
    }
}

/// Second process: when the first is gone, however it ended, Explorer's icons come back.
pub fn guard(pid: u32) {
    unsafe {
        if let Ok(p) = OpenProcess(PROCESS_SYNCHRONIZE, false, pid) {
            WaitForSingleObject(p, INFINITE);
        }
        for _ in 0..60 {
            if ready() {
                return show_icons(true);
            }
            Sleep(500); // Explorer is restarting
        }
    }
}

fn class_of(h: HWND) -> String {
    let mut b = [0u16; 128];
    let n = unsafe { GetClassNameW(h, &mut b) };
    String::from_utf16_lossy(&b[..n as usize])
}

/// The WPF version has its desktop window open (it closes it while paused).
pub fn wpf_version_active() -> bool {
    unsafe extern "system" fn each(h: HWND, found: LPARAM) -> BOOL {
        let mut r = RECT::default();
        let _ = GetWindowRect(h, &mut r);
        let a = work_area();
        let covers = r.right - r.left > (a.right - a.left) / 2 && r.bottom - r.top > (a.bottom - a.top) / 2; // not its badges
        if covers && IsWindowVisible(h).as_bool() && class_of(h).starts_with("HwndWrapper[DesktopStacks;") {
            *(found.0 as *mut bool) = true;
        }
        true.into()
    }
    let mut found = false;
    let _ = unsafe { EnumWindows(Some(each), LPARAM(&mut found as *mut _ as _)) };
    found
}

pub fn work_area() -> RECT {
    unsafe {
        let mut m = MONITORINFO { cbSize: size_of::<MONITORINFO>() as u32, ..Default::default() };
        let _ = GetMonitorInfoW(MonitorFromPoint(POINT::default(), MONITOR_DEFAULTTOPRIMARY), &mut m);
        m.rcWork
    }
}

// ---- window order ----

/// The window just above Explorer's desktop.
fn above_desktop() -> Option<HWND> {
    unsafe { GetWindow(GetParent(def_view()?).ok()?, GW_HWNDPREV).ok() }
}

/// WM_WINDOWPOSCHANGING: wherever the window is sent, it goes right above the desktop.
pub fn hold_place(hwnd: HWND, p: &mut WINDOWPOS) {
    let above = above_desktop();
    if above == Some(hwnd) {
        p.flags |= SWP_NOZORDER;
    } else {
        p.hwndInsertAfter = above.unwrap_or(if ready() { HWND_TOP } else { HWND_BOTTOM });
        p.flags &= !SWP_NOZORDER;
    }
}

pub fn keep_above_desktop(hwnd: HWND) {
    if above_desktop() != Some(hwnd) {
        let _ = unsafe { SetWindowPos(hwnd, Some(HWND_BOTTOM), 0, 0, 0, 0, SWP_NOACTIVATE | SWP_NOSIZE | SWP_NOMOVE) };
    }
}

/// A click activates Explorer's desktop, which jumps above us for a moment (the icons blinked). An owned window moves
/// with its owner, so the desktop owns us around a click only: all the time, it breaks the second Win+D.
pub fn unown(hwnd: HWND) {
    unsafe {
        if GetWindowLongPtrW(hwnd, GWLP_HWNDPARENT) != 0 {
            SetWindowLongPtrW(hwnd, GWLP_HWNDPARENT, 0);
            keep_above_desktop(hwnd);
        }
    }
}

/// Explorer has finished with the click: no button down, its Windows 11 menu closed.
pub fn click_over() -> bool {
    unsafe {
        !class_of(GetForegroundWindow()).starts_with("XamlExplorerHostIslandWindow")
            && GetAsyncKeyState(VK_LBUTTON.0 as i32) >= 0
            && GetAsyncKeyState(VK_RBUTTON.0 as i32) >= 0
    }
}

/// Windows may refuse a plain activation after a click that went to Explorer: share its input state for the call.
/// The owner goes first: activated while owned, Win+D would later activate us instead of the desktop.
pub fn take_focus(hwnd: HWND) {
    unown(hwnd);
    crate::ui::to_front(hwnd);
}

// ---- mouse on the empty desktop ----

fn is_taskbar(h: HWND) -> bool {
    matches!(class_of(h).as_str(), "Shell_TrayWnd" | "Shell_SecondaryTrayWnd")
}

/// A click on the taskbar is what took the focus.
pub fn taskbar_in_front() -> bool {
    unsafe { is_taskbar(GetForegroundWindow()) || is_taskbar(GetAncestor(WindowFromPoint(crate::ui::mouse()), GA_ROOT)) }
}

/// The drag that reached the taskbar is still going on.
pub fn dragging_over_bar() -> bool {
    OVER_BAR.load(Relaxed)
}

/// Watches for a drag that reaches the taskbar, for stacks that open under held files.
unsafe fn over_bar(msg: u32, p: POINT) {
    match msg {
        WM_LBUTTONDOWN => DOWN_AT.store((p.y as isize) << 32 | p.x as u32 as isize, Relaxed),
        WM_LBUTTONUP => {
            DOWN_AT.store(-1, Relaxed);
            if OVER_BAR.swap(false, Relaxed) {
                let _ = PostMessageW(Some(window()), WM_OVER_BAR, WPARAM(0), LPARAM(0));
            }
        }
        WM_MOUSEMOVE => {
            let at = DOWN_AT.load(Relaxed);
            if at == -1 || OVER_BAR.load(Relaxed) || (p.x - at as i32).abs() + (p.y - (at >> 32) as i32).abs() < 12 {
                return;
            }
            // Pressed on the taskbar itself: a button is being moved, not a file.
            let from = POINT { x: at as i32, y: (at >> 32) as i32 };
            if is_taskbar(GetAncestor(WindowFromPoint(p), GA_ROOT)) && !is_taskbar(GetAncestor(WindowFromPoint(from), GA_ROOT)) {
                OVER_BAR.store(true, Relaxed);
                let _ = PostMessageW(Some(window()), WM_OVER_BAR, WPARAM(1), LPARAM(0));
            }
        }
        _ => {}
    }
}

fn is_desktop(p: POINT) -> bool {
    !PAUSED.load(Relaxed) && matches!(class_of(unsafe { GetAncestor(WindowFromPoint(p), GA_ROOT) }).as_str(), "Progman" | "WorkerW")
}

/// The mouse is over the empty desktop.
pub fn under_mouse() -> bool {
    let mut p = POINT::default();
    unsafe { GetCursorPos(&mut p) }.is_ok() && is_desktop(p)
}

/// Undo and redo of file operations, as Explorer's desktop does it.
pub fn undo(redo: bool) {
    if let Some(v) = def_view() {
        let _ = unsafe { PostMessageW(Some(v), WM_COMMAND, WPARAM(if redo { 0x7020 } else { 0x701B }), LPARAM(0)) };
    }
}

/// Our window is in front and no menu of it waits for a click elsewhere.
fn focus_no_menu(hwnd: HWND) -> bool {
    unsafe {
        let mut g = GUITHREADINFO { cbSize: size_of::<GUITHREADINFO>() as u32, ..Default::default() };
        GetForegroundWindow() == hwnd
            && GetGUIThreadInfo(GetWindowThreadProcessId(hwnd, None), &mut g).is_ok()
            && g.hwndCapture.is_invalid()
            && g.hwndMenuOwner.is_invalid()
    }
}

fn post(msg: u32, ctrl: bool, mut p: POINT) {
    unsafe {
        let _ = ScreenToClient(window(), &mut p);
        let _ = PostMessageW(Some(window()), msg, WPARAM(ctrl as usize), LPARAM(((p.y as u16 as isize) << 16) | p.x as u16 as isize));
    }
}

fn own_by_desktop() {
    unsafe { SetWindowLongPtrW(window(), GWLP_HWNDPARENT, progman().0 as isize) };
    post(WM_OWNED, false, POINT::default());
}

pub fn move_taken() {
    MOVE_POSTED.store(false, Relaxed);
}

unsafe extern "system" fn mouse(code: i32, w: WPARAM, l: LPARAM) -> LRESULT {
    if code >= 0 {
        let p = (*(l.0 as *const MSLLHOOKSTRUCT)).pt;
        over_bar(w.0 as u32, p);
        match w.0 as u32 {
            WM_LBUTTONDOWN => {
                let pressed = is_desktop(p);
                PRESSED.store(pressed, Relaxed);
                if pressed {
                    post(WM_DOWN, GetAsyncKeyState(VK_CONTROL.0 as i32) < 0, p);
                }
                let a = work_area();
                let inside = p.x >= a.left && p.x < a.right && p.y >= a.top && p.y < a.bottom;
                let swallow = pressed && inside && focus_no_menu(window());
                SWALLOWED.store(swallow, Relaxed);
                if swallow {
                    return LRESULT(1);
                }
                if pressed {
                    own_by_desktop();
                }
            }
            WM_RBUTTONDOWN if is_desktop(p) => own_by_desktop(),
            WM_MOUSEWHEEL if SCROLLS.load(Relaxed) && is_desktop(p) => {
                let delta = ((*(l.0 as *const MSLLHOOKSTRUCT)).mouseData >> 16) as i16;
                post(WM_WHEEL, delta < 0, p);
            }
            WM_MOUSEMOVE if PRESSED.load(Relaxed) => {
                if !MOVE_POSTED.swap(true, Relaxed) {
                    post(WM_MOVE, false, p);
                }
            }
            WM_LBUTTONUP if PRESSED.swap(false, Relaxed) => {
                post(WM_UP, false, p);
                if SWALLOWED.swap(false, Relaxed) {
                    return LRESULT(1);
                }
            }
            _ => {}
        }
    }
    CallNextHookEx(None, code, w, l)
}

unsafe extern "system" fn front(_: HWINEVENTHOOK, _: u32, _: HWND, _: i32, _: i32, _: u32, _: u32) {
    let _ = PostMessageW(Some(window()), WM_FRONT, WPARAM(0), LPARAM(0));
}

/// Starts watching the mouse and the foreground window. The mouse hook has its own thread: a busy window never makes the mouse lag.
pub fn watch(hwnd: HWND) {
    WINDOW.store(hwnd.0 as isize, Relaxed);
    unsafe { SetWinEventHook(EVENT_SYSTEM_FOREGROUND, EVENT_SYSTEM_FOREGROUND, None, Some(front), 0, 0, WINEVENT_OUTOFCONTEXT) };
    std::thread::spawn(|| unsafe {
        let inst: HINSTANCE = GetModuleHandleW(None).unwrap_or_default().into();
        let Ok(_hook) = SetWindowsHookExW(WH_MOUSE_LL, Some(mouse), Some(inst), 0) else { return };
        let mut m = MSG::default();
        while GetMessageW(&mut m, None, 0, 0).as_bool() {}
    });
}
