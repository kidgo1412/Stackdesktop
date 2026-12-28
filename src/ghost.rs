//! The icons that follow the mouse during a drag: a small click-through window on its own thread, so it moves with every
//! picture of the screen whatever the rest does.
use crate::{settings, shell::{self, Pixels}, ui::{self, r, At}};
use std::{
    path::PathBuf,
    sync::{atomic::{AtomicBool, Ordering::Relaxed}, mpsc::{channel, Receiver, Sender, TryRecvError}, Arc},
    time::Instant,
};
use windows::{
    core::*,
    Win32::{
        Foundation::*,
        Graphics::{Dwm::DwmFlush, Gdi::*},
        System::{Com::*, LibraryLoader::GetModuleHandleW},
        UI::WindowsAndMessaging::*,
    },
};

pub enum End {
    Gone,
    Home(POINT, isize, u32), // flies back there, then tells this window with this message
    Into(POINT),             // shrinks into it
}

pub struct Ghost(Sender<End>, pub Arc<AtomicBool>); // true: the button is up, it stays where it is

impl Ghost {
    /// top: whose icons it shows (3 at most), of count files. size: of an icon, in pixels.
    pub fn new(top: &[PathBuf], count: usize, size: f32, k: f32, frame: i32) -> Ghost {
        let (tx, rx) = channel();
        let up = Arc::new(AtomicBool::new(false));
        let let_go = up.clone();
        let (top, count, badge) = (top.iter().take(if frame == 0 { 3 } else { 1 }).cloned().collect::<Vec<_>>(), count, settings::get().badge());
        std::thread::spawn(move || unsafe {
            let _ = CoInitializeEx(None, COINIT_APARTMENTTHREADED);
            let icons: Vec<Pixels> = top.iter().filter_map(|p| shell::framed_icon(p, size as i32, frame)).collect();
            let _ = follow(Picture { icons, count, badge, size, k }, rx, &let_go);
            ui::done();
            CoUninitialize();
        });
        Ghost(tx, up)
    }
    pub fn end(self, how: End) {
        let _ = self.0.send(how);
    }
}

struct Picture {
    icons: Vec<Pixels>,
    count: usize,
    badge: u32,
    size: f32,
    k: f32,
}

impl Picture {
    fn side(&self) -> i32 {
        (self.size + 32.0 * self.k) as i32
    }
    fn draw(&self, zoom: f32) -> Result<Pixels> {
        let (w, s, k) = (self.side() as f32, self.size, self.k);
        ui::offscreen(self.side(), self.side(), 1.0, |p| {
            let (s, side) = (s * zoom, w);
            let (x, y) = ((side - s) / 2.0, (side - s) / 2.0);
            // Same fan as a closed stack, so landing on it shows no jump.
            for (i, icon) in self.icons.iter().enumerate().rev() {
                let (angle, dx) = [(0.0, 0.0), (3.0, 4.0), (-4.0, -4.0)][i];
                p.turned(angle, (side / 2.0, y + s), 0.0, 1.0, || p.image(icon, r(x + dx * k * zoom, y, s, s), 1.0))?;
            }
            if self.count > 1 && zoom == 1.0 {
                let n = self.count.to_string();
                let bw = (10.0 + 6.5 * n.len() as f32).max(18.0) * k;
                let b = r((x + s + 6.0 * k - bw).min(side - bw), y - 6.0 * k, bw, 18.0 * k);
                p.fill(b, 9.0 * k, 0xFF000000 | self.badge)?;
                p.line(&n, b, 10.0 * k, true, At::Middle, 0xFFFFFFFF, &[])?;
            }
            Ok(())
        })
    }
}

/// Puts the picture into the layered window with its middle at `at`.
unsafe fn show(hwnd: HWND, px: &Pixels, at: (f32, f32), alpha: f32) -> Result<()> {
    let (w, h) = (px.w as i32, px.h as i32);
    let mut bi = BITMAPINFO::default();
    bi.bmiHeader = BITMAPINFOHEADER { biSize: size_of::<BITMAPINFOHEADER>() as u32, biWidth: w, biHeight: -h, biPlanes: 1, biBitCount: 32, ..Default::default() };
    let dc = CreateCompatibleDC(None);
    let mut bits = std::ptr::null_mut();
    let bmp = CreateDIBSection(Some(dc), &bi, DIB_RGB_COLORS, &mut bits, None, 0)?;
    std::ptr::copy_nonoverlapping(px.bits.as_ptr(), bits as *mut u8, px.bits.len());
    let old = SelectObject(dc, bmp.into());
    let blend = BLENDFUNCTION { BlendOp: AC_SRC_OVER as u8, SourceConstantAlpha: (alpha * 255.0) as u8, AlphaFormat: AC_SRC_ALPHA as u8, ..Default::default() };
    let to = POINT { x: at.0 as i32 - w / 2, y: at.1 as i32 - h / 2 };
    let done = UpdateLayeredWindow(hwnd, None, Some(&to), Some(&SIZE { cx: w, cy: h }), Some(dc), Some(&POINT::default()), COLORREF(0), Some(&blend), ULW_ALPHA);
    SelectObject(dc, old);
    let _ = DeleteObject(bmp.into());
    let _ = DeleteDC(dc);
    done
}

pub const CLASS: PCWSTR = w!("StacksRustGhost");

unsafe extern "system" fn proc(hwnd: HWND, msg: u32, w: WPARAM, l: LPARAM) -> LRESULT {
    DefWindowProcW(hwnd, msg, w, l)
}

unsafe fn follow(pic: Picture, rx: Receiver<End>, up: &AtomicBool) -> Result<()> {
    let inst: HINSTANCE = GetModuleHandleW(None)?.into();
    RegisterClassW(&WNDCLASSW { lpfnWndProc: Some(proc), hInstance: inst, lpszClassName: CLASS, ..Default::default() });
    // Transparent to the mouse: the drop target is the window under it.
    let ex = WS_EX_LAYERED | WS_EX_TRANSPARENT | WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW | WS_EX_TOPMOST;
    let hwnd = CreateWindowExW(ex, CLASS, w!(""), WS_POPUP, 0, 0, 1, 1, None, None, Some(inst), None)?;
    let done = live(hwnd, &pic, rx, up);
    let _ = DestroyWindow(hwnd);
    done
}

unsafe fn live(hwnd: HWND, pic: &Picture, rx: Receiver<End>, up: &AtomicBool) -> Result<()> {
    let whole = pic.draw(1.0)?;
    let half = pic.side() / 2;
    let mut at = ui::mouse();
    show(hwnd, &whole, (at.x as f32, at.y as f32), 0.85)?;
    let _ = ShowWindow(hwnd, SW_SHOWNOACTIVATE);
    let frame = || {
        let mut m = MSG::default();
        while PeekMessageW(&mut m, None, 0, 0, PM_REMOVE).as_bool() {
            DispatchMessageW(&m);
        }
        let t = Instant::now();
        let _ = DwmFlush();
        if t.elapsed().as_millis() < 2 {
            std::thread::sleep(std::time::Duration::from_millis(5)); // no screen to wait for
        }
    };
    let mut since: Option<Instant> = None; // the button went up
    let end = loop {
        match rx.try_recv() {
            Ok(end) => break end,
            Err(TryRecvError::Disconnected) => break End::Gone,
            Err(TryRecvError::Empty) => {}
        }
        if up.load(Relaxed) {
            // Whoever takes the files may be long about it, or ask something: out of the way.
            if since.get_or_insert_with(Instant::now).elapsed().as_millis() > 300 {
                return Ok(());
            }
            frame();
            continue;
        }
        let p = ui::mouse();
        if p != at {
            at = p;
            SetWindowPos(hwnd, Some(HWND_TOPMOST), at.x - half, at.y - half, 0, 0, SWP_NOSIZE | SWP_NOACTIVATE)?;
        }
        frame();
    };
    let (to, ms, into) = match end {
        End::Gone => return Ok(()),
        End::Home(p, ..) => (p, 280.0, false),
        End::Into(p) => (p, 220.0, true),
    };
    let start = Instant::now();
    loop {
        let t = (start.elapsed().as_secs_f32() * 1000.0 / ms).min(1.0);
        let k = if into { t * t } else { 1.0 - (1.0 - t).powi(3) };
        let p = (at.x as f32 + (to.x - at.x) as f32 * k, at.y as f32 + (to.y - at.y) as f32 * k);
        if into {
            show(hwnd, &pic.draw(1.0 - 0.8 * k)?, p, 0.85 * (1.0 - 0.7 * k))?;
        } else {
            show(hwnd, &whole, p, 0.85 + 0.15 * k)?;
        }
        if t >= 1.0 {
            break;
        }
        frame();
    }
    if let End::Home(_, window, msg) = end {
        // The real icon shows under the ghost first, and the ghost then fades: no flicker.
        let _ = PostMessageW(Some(HWND(window as _)), msg, WPARAM(0), LPARAM(0));
        let start = Instant::now();
        loop {
            let t = start.elapsed().as_secs_f32() / 0.12;
            if t >= 1.0 {
                break;
            }
            show(hwnd, &whole, (to.x as f32, to.y as f32), 1.0 - t)?;
            frame();
        }
    }
    Ok(())
}
