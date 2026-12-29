//! The full name, time and size of the file under the mouse, once it rests there.
use crate::{shell::{self, Item}, ui::{self, r, At, Surface}};
use std::{cell::RefCell, path::PathBuf};
use windows::{
    core::*,
    Win32::{Foundation::*, UI::WindowsAndMessaging::*},
};

#[derive(Default)]
struct Tip {
    on: Option<PathBuf>,
    text: (String, String),
    timer: usize,
    window: Option<(isize, Surface)>,
}

thread_local!(static TIP: RefCell<Tip> = RefCell::default());

pub const CLASS: PCWSTR = w!("StacksRustTip");

/// The mouse is over this now. path: say where it is, too (in a bag).
pub fn over(item: Option<&Item>, path: bool) {
    if TIP.with(|t| t.borrow().on.as_ref() == item.map(|i| &i.path)) {
        return;
    }
    hide();
    let Some(i) = item else { return };
    let mut info = shell::facts(i);
    if path {
        info = [i.path.parent().map(|p| p.display().to_string()).unwrap_or_default(), info].join("\n").trim_end().into();
    }
    wait(i.path.clone(), i.name.clone(), info);
}

/// The mouse is over a button. id: another one for each button.
pub fn over_button(id: String, text: &str) {
    let id = PathBuf::from(id);
    if TIP.with(|t| t.borrow().on.as_ref() != Some(&id)) {
        hide();
        wait(id, text.into(), String::new());
    }
}

fn wait(on: PathBuf, name: String, info: String) {
    let timer = unsafe { SetTimer(None, 0, 600, Some(show)) };
    TIP.with(|t| *t.borrow_mut() = Tip { on: Some(on), text: (name, info), timer, window: None });
}

/// Until the mouse is over something else.
pub fn hide() {
    let old = TIP.with(|t| t.take());
    if old.timer != 0 {
        let _ = unsafe { KillTimer(None, old.timer) };
    }
    if let Some((h, surface)) = old.window {
        drop(surface);
        let _ = unsafe { DestroyWindow(HWND(h as _)) };
    }
}

unsafe extern "system" fn proc(hwnd: HWND, msg: u32, w: WPARAM, l: LPARAM) -> LRESULT {
    DefWindowProcW(hwnd, msg, w, l)
}

unsafe extern "system" fn show(_: HWND, _: u32, timer: usize, _: u32) {
    let _ = KillTimer(None, timer);
    let text = TIP.with(|t| {
        let mut t = t.borrow_mut();
        (t.timer == timer).then(|| { t.timer = 0; t.text.clone() })
    });
    let Some((name, info)) = text else { return };
    let made = || -> Result<(isize, Surface)> {
        let at = ui::mouse();
        let light = ui::apps_light();
        // Transparent to the mouse: it must not take the place of what it speaks of.
        let hwnd = ui::window(CLASS, "", WS_EX_TOPMOST | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE | WS_EX_TRANSPARENT, WS_POPUP, at, proc)?;
        let k = ui::scale(hwnd);
        let (a, b) = (ui::measure(&name, 12.0, false, 380.0), ui::measure(&info, 12.0, false, 380.0));
        let (w, h) = (a.0.max(b.0).min(380.0) + 20.0, a.1 + if info.is_empty() { 0.0 } else { b.1 + 2.0 } + 14.0);
        let mut s = Surface::new(hwnd)?;
        ui::acrylic(hwnd, light, if light { 0xD9F9F9F9 } else { 0xC02C2C2C });
        let (ink, dim) = if light { (0xFF1A1A1A, 0xFF5E5E5E) } else { (0xFFFFFFFF, 0xFFB4B4B4) };
        s.paint(w, h, |p| {
            p.block(&name, r(10.0, 7.0, w - 19.0, a.1), 12.0, At::Left, ink)?;
            p.block(&info, r(10.0, 9.0 + a.1, w - 19.0, b.1), 12.0, At::Left, dim)
        })?;
        let (pw, ph, m) = ((w * k).round() as i32, (h * k).round() as i32, ui::monitor(at));
        let x = at.x.min(m.right - pw).max(m.left);
        let y = if at.y + (24.0 * k) as i32 + ph > m.bottom { at.y - ph - (8.0 * k) as i32 } else { at.y + (24.0 * k) as i32 };
        SetWindowPos(hwnd, Some(HWND_TOPMOST), x, y, pw, ph, SWP_NOACTIVATE | SWP_SHOWWINDOW)?;
        Ok((hwnd.0 as isize, s))
    };
    match made() {
        Ok(w) => TIP.with(|t| t.borrow_mut().window = Some(w)),
        Err(e) => crate::report("tip", Err(e)),
    }
}
