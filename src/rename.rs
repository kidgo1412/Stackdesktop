//! The box for a new name: a small window of its own, because our window has no surface a text box could draw on.
use crate::{settings, shell};
use std::{cell::RefCell, path::PathBuf};
use windows::{
    core::*,
    Win32::{
        Foundation::*,
        Graphics::Gdi::*,
        UI::{Controls::*, Input::KeyboardAndMouse::*, Shell::*, WindowsAndMessaging::*},
    },
};

struct Editing {
    size: (i32, i32), // width, height of one line
    middle: i32,
    done: Option<Box<dyn FnOnce(Option<String>)>>,
    font: HFONT,
}

thread_local!(static NOW: RefCell<Option<Editing>> = const { RefCell::new(None) });

/// Shows the box centred on `middle` (screen pixels). `done` gets the text on Enter or a click elsewhere, None on Esc.
pub fn is_open() -> bool {
    NOW.with(|n| n.borrow().is_some())
}

pub fn start(x: i32, middle: i32, width: i32, scale: f32, name: &str, chosen: usize, done: impl FnOnce(Option<String>) + 'static) {
    unsafe {
        let font = CreateFontW(-(14.0 * scale).round() as i32, 0, 0, 0, 400, 0, 0, 0, DEFAULT_CHARSET, OUT_DEFAULT_PRECIS, CLIP_DEFAULT_PRECIS, CLEARTYPE_QUALITY, 0, w!("Segoe UI"));
        let style = WS_POPUP | WS_BORDER | WINDOW_STYLE((ES_MULTILINE | ES_AUTOVSCROLL) as u32);
        let Ok(edit) = CreateWindowExW(WS_EX_TOOLWINDOW | WS_EX_TOPMOST, w!("EDIT"), &HSTRING::from(name), style, x, middle, width, 40, None, None, None, None) else { return };
        SendMessageW(edit, WM_SETFONT, Some(WPARAM(font.0 as usize)), Some(LPARAM(1)));
        let dc = GetDC(Some(edit));
        let old = SelectObject(dc, font.into());
        let mut m = TEXTMETRICW::default();
        let _ = GetTextMetricsW(dc, &mut m);
        SelectObject(dc, old);
        ReleaseDC(Some(edit), dc);
        NOW.with(|n| *n.borrow_mut() = Some(Editing { size: (width, m.tmHeight), middle, done: Some(Box::new(done)), font }));
        let _ = SetWindowSubclass(edit, Some(keys), 1, 0);
        fit(edit);
        SendMessageW(edit, EM_SETSEL, Some(WPARAM(0)), Some(LPARAM(chosen as isize)));
        let _ = ShowWindow(edit, SW_SHOW);
        let _ = SetForegroundWindow(edit);
        let _ = SetFocus(Some(edit));
    }
}

/// As high as its text, up to four lines.
unsafe fn fit(edit: HWND) {
    let Some(((w, line), middle)) = NOW.with(|n| n.borrow().as_ref().map(|e| (e.size, e.middle))) else { return };
    let lines = SendMessageW(edit, EM_GETLINECOUNT, None, None).0.clamp(1, 4) as i32;
    let h = lines * line + 4;
    let mut r = RECT::default();
    let _ = GetWindowRect(edit, &mut r);
    if r.bottom - r.top != h {
        let _ = SetWindowPos(edit, None, r.left, middle - h / 2, w, h, SWP_NOZORDER | SWP_NOACTIVATE);
    }
}

unsafe fn finish(edit: HWND, keep: bool) {
    // Taken first: closing the box takes its focus away, which comes back here.
    let Some(e) = NOW.with(|n| n.borrow_mut().take()) else { return };
    let mut b = [0u16; 1024];
    let n = GetWindowTextW(edit, &mut b) as usize;
    let _ = DestroyWindow(edit);
    let _ = DeleteObject(e.font.into());
    if let Some(done) = e.done {
        done(keep.then(|| String::from_utf16_lossy(&b[..n]).replace(['\r', '\n'], "").trim().to_string()));
    }
}

unsafe extern "system" fn keys(h: HWND, msg: u32, w: WPARAM, l: LPARAM, _: usize, _: usize) -> LRESULT {
    match msg {
        WM_KEYDOWN if w.0 == VK_RETURN.0 as usize || w.0 == VK_ESCAPE.0 as usize => {
            finish(h, w.0 == VK_RETURN.0 as usize);
            return LRESULT(0);
        }
        WM_CHAR if w.0 == 13 || w.0 == 27 => return LRESULT(0),
        WM_KILLFOCUS => {
            finish(h, true);
            return LRESULT(0);
        }
        _ => {}
    }
    let r = DefSubclassProc(h, msg, w, l);
    if matches!(msg, WM_CHAR | WM_KEYDOWN | WM_PASTE | WM_IME_COMPOSITION) {
        fit(h);
    }
    r
}

/// Renames a file with the box over its shown name (`name`, without .lnk). `done`: the new path if one was asked for.
pub fn file(at: (POINT, i32, f32), path: PathBuf, name: String, done: impl FnOnce(Option<PathBuf>) + 'static) {
    let file_name = path.file_name().unwrap_or_default().to_string_lossy().into_owned();
    let hidden = file_name.strip_prefix(&name).unwrap_or("").to_string(); // .lnk, .url
    // The name without its extension is chosen, as in Explorer.
    let dot = if path.is_dir() || !hidden.is_empty() { None } else { name.rfind('.').filter(|&d| d > 0) };
    let chosen = name[..dot.unwrap_or(name.len())].encode_utf16().count();
    let (p, width, scale) = at;
    let old = name.clone();
    start(p.x, p.y, width, scale, &name, chosen, move |new| {
        let Some(new) = new.filter(|n| !n.is_empty() && *n != old) else { return done(None) };
        // With a backslash or ":" it would be a path, and the file would move there.
        if !shell::good_name(&new) {
            let text = settings::l("Tên file không hợp lệ. Không dùng các ký tự:\n\\ / : * ? \" < > |", "This name cannot be used. Leave out:\n\\ / : * ? \" < > |");
            unsafe { MessageBoxW(None, &HSTRING::from(text), w!("Desktop Stacks"), MB_ICONWARNING) };
            return done(None);
        }
        let to = path.with_file_name(new + &hidden);
        done(Some(to.clone()));
        crate::pins::renamed(&path, &to);
        shell::file_op(FO_RENAME, vec![path], Some(to), true);
    });
}
