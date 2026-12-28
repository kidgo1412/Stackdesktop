//! Space: a quick look at a file. Pictures and PDF pages are shown, anything else as its icon.
//! The window never takes the keyboard: the desktop or the popup keeps it and passes the keys on.
use crate::{shell::{self, Item, Pixels}, ui::{self, r, At, Surface, R}};
use std::{
    cell::RefCell,
    io::{Read, Write},
    os::windows::ffi::{OsStrExt, OsStringExt},
    path::{Path, PathBuf},
    process::{Child, Command, Stdio},
    sync::mpsc::{channel, Receiver, Sender},
};
use windows::{
    core::*,
    Data::Pdf::{PdfDocument, PdfPageRenderOptions},
    Graphics::Imaging::*,
    Storage::Streams::{DataWriter, InMemoryRandomAccessStream},
    Win32::{Foundation::*, System::{Com::*, Threading::{GetCurrentProcess, TerminateProcess}}, UI::{Controls::WM_MOUSELEAVE, Input::KeyboardAndMouse::*, WindowsAndMessaging::*}},
};

const HEAD: f32 = 48.0;
const PAD: f32 = 12.0;

struct Ask {
    id: u64,
    path: PathBuf,
    page: u32,
    room: (f32, f32), // pixels
}

struct Answer {
    id: u64,
    pic: Option<Pixels>,
    size: (u32, u32), // of the picture itself; 0: not a picture
    pages: u32,
}

#[derive(Clone, Copy, PartialEq, Debug)]
pub enum Btn {
    Open,
    Copy,
    Rotate,
    Close,
}

struct Quick {
    hwnd: HWND,
    surface: Surface,
    item: Item,
    ask: Sender<Ask>,
    answers: Receiver<Answer>,
    id: u64,
    now: Option<Answer>,
    page: u32,
    scroll: f32, // units
    size: (f32, f32),
    wheel: i32,
    hover: Option<Btn>,
    down: Option<(f32, f32)>, // pressed here, not on a button
    grab: Option<(f32, f32)>, // the scrollbar is held: mouse and scroll at the start
}

thread_local!(static OPEN: RefCell<Option<Quick>> = const { RefCell::new(None) });

pub const CLASS: PCWSTR = w!("StacksRustQuick");

fn on<T: Default>(f: impl FnOnce(&mut Quick) -> Result<T>) -> T {
    let done = OPEN.with(|o| o.try_borrow_mut().ok().and_then(|mut o| o.as_mut().map(f)));
    done.map_or(T::default(), |d| d.unwrap_or_else(|e| { crate::report("quick look", Err(e)); T::default() }))
}

pub fn is_open() -> bool {
    OPEN.with(|o| o.borrow().is_some())
}

/// Gives the window, pages and page once something is shown.
pub fn state() -> Option<(HWND, u32, u32, (u32, u32))> {
    on(|q| Ok(q.now.as_ref().map(|n| (q.hwnd, n.pages, q.page, n.size))))
}

pub fn close() {
    if let Some(q) = OPEN.with(|o| o.try_borrow_mut().ok().and_then(|mut o| o.take())) {
        let hwnd = q.hwnd;
        drop(q);
        let _ = unsafe { DestroyWindow(hwnd) };
        // Hands back what the pictures took.
        crate::with(|a| {
            a.gfx.commit()?;
            Ok(a.gfx.trim())
        });
    }
}

pub fn show(path: &Path) {
    crate::tip::hide();
    let done = || -> Result<()> {
        if !is_open() {
            let hwnd = ui::window(CLASS, "Quick look", WS_EX_TOPMOST | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE, WS_POPUP, ui::mouse(), proc)?;
            let light = ui::apps_light();
            ui::acrylic(hwnd, light, if light { 0xD9F3F3F3 } else { 0xD9202020 });
            let (ask, asked) = channel();
            let (tx, answers) = channel();
            let h = hwnd.0 as isize;
            std::thread::spawn(move || work(h, asked, tx));
            let q = Quick { hwnd, surface: Surface::new(hwnd)?, item: Item::of(path.into()), ask, answers, id: 0, now: None, page: 0, scroll: 0.0, size: (0.0, 0.0), wheel: 0, hover: None, down: None, grab: None };
            OPEN.with(|o| *o.borrow_mut() = Some(q));
        }
        Ok(())
    };
    crate::report("quick look", done());
    on(|q| {
        q.item = Item::of(path.into());
        q.page = 0;
        Ok(q.want())
    });
}

/// The file is gone or was renamed.
pub fn check() {
    let gone = on(|q| {
        let now = Item::of(q.item.path.clone());
        if !now.gone && now.stamp != q.item.stamp {
            q.item = now;
            q.want(); // turned, or saved by another program
            return Ok(false);
        }
        Ok(now.gone)
    });
    if gone {
        close();
    }
}

/// Turns pages, or scrolls a long picture.
pub fn turn(by: i32) {
    on(|q| {
        let Some(n) = &q.now else { return Ok(()) };
        if n.pages > 1 {
            let to = (q.page as i32 + by).clamp(0, n.pages as i32 - 1) as u32;
            if to != q.page {
                q.page = to;
                q.want();
            }
            return Ok(());
        }
        q.scroll = (q.scroll + by as f32 * 160.0).clamp(0.0, q.deepest());
        q.paint()
    })
}

impl Quick {
    fn want(&mut self) {
        let (m, k) = (ui::monitor(ui::mouse()), ui::scale(self.hwnd));
        let room = ((m.right - m.left) as f32 * 0.8, (m.bottom - m.top) as f32 * 0.9 - (HEAD + PAD) * k);
        self.id += 1;
        let _ = self.ask.send(Ask { id: self.id, path: self.item.path.clone(), page: self.page, room });
    }
    /// The picture's size in units.
    fn pic(&self) -> (f32, f32) {
        let k = ui::scale(self.hwnd);
        self.now.as_ref().and_then(|n| n.pic.as_ref()).map_or((128.0, 128.0), |p| (p.w as f32 / k, p.h as f32 / k))
    }
    fn view(&self) -> f32 {
        self.size.1 - HEAD - PAD
    }
    fn deepest(&self) -> f32 {
        Some(self.pic().1 - self.view()).filter(|d| *d > 2.0).unwrap_or(0.0)
    }

    fn thumb(&self) -> Option<R> {
        let (v, deep) = (self.view(), self.deepest());
        (deep > 0.0).then(|| {
            let h = (v * v / self.pic().1).max(24.0);
            r(self.size.0 - 9.0, HEAD + (v - h) * self.scroll / deep, 6.0, h)
        })
    }

    fn take(&mut self) -> Result<()> {
        let mut new = None;
        while let Ok(a) = self.answers.try_recv() {
            if a.id == self.id {
                new = Some(a);
            }
        }
        if new.is_none() {
            return Ok(());
        }
        (self.now, self.scroll) = (new, 0.0);
        let (m, k) = (ui::monitor(ui::mouse()), ui::scale(self.hwnd));
        let (w, h) = self.pic();
        let high = (m.bottom - m.top) as f32 / k * 0.9;
        self.size = ((w + 2.0 * PAD).max(420.0), (h + HEAD + PAD).max(200.0).min(high));
        let (pw, ph) = ((self.size.0 * k).round() as i32, (self.size.1 * k).round() as i32);
        self.paint()?;
        unsafe { SetWindowPos(self.hwnd, Some(HWND_TOPMOST), (m.left + m.right - pw) / 2, (m.top + m.bottom - ph) / 2, pw, ph, SWP_NOACTIVATE | SWP_SHOWWINDOW) }
    }

    /// The buttons, from the right.
    fn buttons(&self) -> Vec<(Btn, &'static str, &'static str, R)> {
        let l = crate::settings::l;
        let mut v = vec![(Btn::Close, "\u{E711}", l("Đóng (Esc)", "Close (Esc)")), (Btn::Open, "\u{E8A7}", l("Mở (Enter)", "Open (Enter)")), (Btn::Copy, "\u{E8C8}", l("Sao chép file (Ctrl+C)", "Copy the file (Ctrl+C)"))];
        if self.now.as_ref().is_some_and(|n| n.size.0 > 0) {
            v.push((Btn::Rotate, "\u{E7AD}", l("Xoay phải và lưu vào file", "Rotate right and save the file")));
        }
        v.into_iter().enumerate().map(|(i, (b, g, t))| (b, g, t, r(self.size.0 - 42.0 - 36.0 * i as f32, 8.0, 32.0, 32.0))).collect()
    }
    fn at(&self, p: (f32, f32)) -> Option<Btn> {
        self.buttons().into_iter().find(|b| b.3.has(p)).map(|b| b.0)
    }

    fn paint(&mut self) -> Result<()> {
        let Some(n) = &self.now else { return Ok(()) };
        let (ink, dim) = if ui::apps_light() { (0xFF1A1A1A, 0xFF5E5E5E) } else { (0xFFFFFFFF, 0xFFB4B4B4) };
        let mut info = shell::facts(&self.item);
        if n.size.0 > 0 {
            info = format!("{} × {}  ·  {info}", n.size.0, n.size.1);
        }
        if n.pages > 0 {
            info = format!("{} {} / {}  ·  {info}", crate::settings::l("Trang", "Page"), self.page + 1, n.pages);
        }
        let ((w, h), (pw, ph), view) = (self.size, self.pic(), self.view());
        let (buttons, hover) = (self.buttons(), self.hover);
        if let Some(b) = buttons.iter().find(|b| Some(b.0) == hover) {
            info = b.2.into();
        }
        let text = w - 34.0 - 36.0 * buttons.len() as f32;
        let (deep, scroll, thumb) = (self.deepest(), self.scroll, self.thumb());
        self.surface.paint(w, h, |p| {
            p.line(&self.item.name, r(16.0, 7.0, text, 18.0), 13.0, true, At::Left, ink, &[])?;
            p.line(&info, r(16.0, 25.0, text, 16.0), 11.5, false, At::Left, dim, &[])?;
            for (b, glyph, _, at) in &buttons {
                if Some(*b) == hover {
                    p.fill(*at, 5.0, ink & 0x00FFFFFF | 0x24000000)?;
                }
                p.glyph(glyph, *at, if *b == Btn::Close { 12.0 } else { 15.0 }, ink)?;
            }
            p.clip(r(0.0, HEAD, w, view), || {
                let y = HEAD + if deep > 0.0 { -scroll } else { (view - ph) / 2.0 };
                n.pic.as_ref().map_or(Ok(()), |x| p.image(x, r((w - pw) / 2.0, y, pw, ph), 1.0))
            })?;
            if let Some(t) = thumb {
                p.fill(t, 3.0, if ui::apps_light() { 0x55000000 } else { 0x66FFFFFF })?;
            }
            Ok(())
        })
    }
}

/// What a button does.
pub fn press(b: Btn) {
    let Some((path, hwnd)) = on(|q| Ok(Some((q.item.path.clone(), q.hwnd.0 as isize)))) else { return };
    match b {
        Btn::Close => close(),
        Btn::Open => {
            close();
            shell::open(vec![path]);
        }
        Btn::Copy => crate::report("copy", crate::drag::copy(&[path], false)),
        // Windows' own, as in Explorer's menu; check() then sees the changed file.
        Btn::Rotate => {
            crate::report("rotate", shell::invoke(HWND(hwnd as _), &[path], "rotate90"));
            check();
        }
    }
}

unsafe extern "system" fn proc(hwnd: HWND, msg: u32, w: WPARAM, l: LPARAM) -> LRESULT {
    match msg {
        WM_MOUSEACTIVATE => return LRESULT(MA_NOACTIVATE as isize),
        ui::WM_ICON => on(|q| q.take()),
        WM_MOUSEWHEEL => {
            let steps = on(|q| {
                q.wheel += (w.0 >> 16) as i16 as i32; // touchpads send small parts
                let s = q.wheel / 120;
                q.wheel -= s * 120;
                Ok(s)
            });
            if steps != 0 {
                turn(-steps);
            }
        }
        WM_LBUTTONDOWN => {
            SetCapture(hwnd);
            let p = spot(hwnd, l);
            on(|q| {
                q.grab = q.thumb().filter(|t| t.inset(-4.0, 0.0).has(p)).map(|_| (p.1, q.scroll));
                q.down = (q.grab.is_none() && q.at(p).is_none()).then_some(p);
                Ok(())
            });
        }
        WM_LBUTTONUP => {
            let _ = ReleaseCapture();
            let b = on(|q| {
                q.down = None;
                if q.grab.take().is_some() {
                    return Ok(None);
                }
                Ok(q.at(spot(hwnd, l)))
            });
            if let Some(b) = b {
                press(b);
            }
        }
        WM_MOUSEMOVE => {
            let (p, k) = (spot(hwnd, l), ui::scale(hwnd));
            let scrolled = on(|q| {
                let (Some((from, scroll)), Some(t)) = (q.grab.filter(|_| w.0 & 1 != 0), q.thumb()) else { return Ok(false) };
                let deep = q.deepest();
                q.scroll = (scroll + (p.1 - from) * deep / (q.view() - t.h)).clamp(0.0, deep);
                q.paint()?;
                Ok(true)
            });
            if scrolled {
                return LRESULT(0);
            }
            let far = GetSystemMetrics(SM_CXDRAG) as f32;
            let out = on(|q| {
                let out = q.down.is_some_and(|d| (p.0 - d.0).abs() * k >= far || (p.1 - d.1).abs() * k >= far);
                if out {
                    q.down = None;
                }
                let h = q.at(p);
                if std::mem::replace(&mut q.hover, h) != h {
                    q.paint()?;
                }
                Ok(out.then(|| q.item.path.clone()))
            });
            if let Some(path) = out {
                let _ = ReleaseCapture();
                let mut dropped = false;
                crate::report("drag", crate::drag::drag(hwnd, &[path], false, true, 64.0 * k, None).map(|d| {
                    dropped = d.0;
                    d.1.end(crate::ghost::End::Gone)
                }));
                if dropped {
                    close();
                }
                return LRESULT(0);
            }
            let mut t = TRACKMOUSEEVENT { cbSize: size_of::<TRACKMOUSEEVENT>() as u32, dwFlags: TME_LEAVE, hwndTrack: hwnd, dwHoverTime: 0 };
            let _ = TrackMouseEvent(&mut t);
        }
        WM_MOUSELEAVE => on(|q| if q.hover.take().is_some() { q.paint() } else { Ok(()) }),
        _ => return DefWindowProcW(hwnd, msg, w, l),
    }
    LRESULT(0)
}

fn spot(hwnd: HWND, l: LPARAM) -> (f32, f32) {
    let k = ui::scale(hwnd);
    ((l.0 & 0xFFFF) as i16 as f32 / k, ((l.0 >> 16) & 0xFFFF) as i16 as f32 / k)
}

// ---- reading the files ----
// In a second process that lives as long as the window: Windows' PDF reader keeps over 100 MB once used, and a broken
// file cannot take the desktop with it.

fn work(hwnd: isize, asked: Receiver<Ask>, tx: Sender<Answer>) {
    let mut child: Option<Child> = None;
    while let Ok(mut a) = asked.recv() {
        while let Ok(newer) = asked.try_recv() {
            a = newer; // only the last one counts
        }
        let answer = ask(&mut child, &a).unwrap_or_else(|_| {
            // It fell over: a new one for the next file.
            if let Some(mut c) = child.take() {
                let _ = c.kill();
                let _ = c.wait();
            }
            unsafe {
                let _ = CoInitializeEx(None, COINIT_APARTMENTTHREADED);
                Answer { id: a.id, pic: shell::icon(&a.path, 256), size: (0, 0), pages: 0 }
            }
        });
        if tx.send(answer).is_err() {
            break;
        }
        let _ = unsafe { PostMessageW(Some(HWND(hwnd as _)), ui::WM_ICON, WPARAM(0), LPARAM(0)) };
    }
    if let Some(mut c) = child {
        let _ = c.kill();
        let _ = c.wait();
    }
}

fn ask(child: &mut Option<Child>, a: &Ask) -> std::io::Result<Answer> {
    if child.is_none() {
        *child = Some(Command::new(std::env::current_exe()?).arg("--read").stdin(Stdio::piped()).stdout(Stdio::piped()).stderr(Stdio::null()).spawn()?);
    }
    let c = child.as_mut().unwrap();
    let (to, from) = (c.stdin.as_mut().unwrap(), c.stdout.as_mut().unwrap());
    let path: Vec<u8> = a.path.as_os_str().encode_wide().flat_map(u16::to_le_bytes).collect();
    let head = [a.page, a.room.0 as u32, a.room.1 as u32, path.len() as u32];
    to.write_all(&head.iter().flat_map(|n| n.to_le_bytes()).chain(path).collect::<Vec<u8>>())?;
    to.flush()?;
    let [w, h, sw, sh, pages] = numbers(from)?;
    let mut bits = vec![0; (w * h * 4) as usize];
    from.read_exact(&mut bits)?;
    Ok(Answer { id: a.id, pic: (w > 0).then_some(Pixels { w, h, bits }), size: (sw, sh), pages })
}

fn numbers<const N: usize>(from: &mut impl Read) -> std::io::Result<[u32; N]> {
    let mut v = [0; N];
    for n in &mut v {
        let mut b = [0; 4];
        from.read_exact(&mut b)?;
        *n = u32::from_le_bytes(b);
    }
    Ok(v)
}

/// The second process (--read): answers until nobody asks any more.
pub fn reader() {
    let (mut from, mut to) = (std::io::stdin().lock(), std::io::stdout().lock());
    let _ = unsafe { CoInitializeEx(None, COINIT_MULTITHREADED) };
    let mut pdf: Option<(PathBuf, PdfDocument)> = None;
    while let Ok([page_no, w, h, n]) = numbers(&mut from) {
        let mut path = vec![0; n as usize];
        if from.read_exact(&mut path).is_err() {
            break;
        }
        let wide: Vec<u16> = path.chunks_exact(2).map(|c| u16::from_le_bytes([c[0], c[1]])).collect();
        let a = Ask { id: 0, path: std::ffi::OsString::from_wide(&wide).into(), page: page_no, room: (w as f32, h as f32) };
        if pdf.as_ref().is_some_and(|p| p.0 != a.path) {
            pdf = None;
        }
        let is_pdf = a.path.extension().is_some_and(|e| e.eq_ignore_ascii_case("pdf"));
        let read = if is_pdf { page(&a, &mut pdf) } else { picture(&a) };
        let r = read.unwrap_or_else(|_| Answer { id: 0, pic: unsafe { shell::icon(&a.path, 256) }, size: (0, 0), pages: 0 });
        let p = r.pic.unwrap_or(Pixels { w: 0, h: 0, bits: vec![] });
        let head: Vec<u8> = [p.w, p.h, r.size.0, r.size.1, r.pages].iter().flat_map(|n| n.to_le_bytes()).collect();
        if to.write_all(&head).and_then(|_| to.write_all(&p.bits)).and_then(|_| to.flush()).is_err() {
            break;
        }
    }
    // Straight out: the PDF reader's own cleaning up at the end may crash.
    let _ = unsafe { TerminateProcess(GetCurrentProcess(), 0) };
}

/// The whole file in memory, so it is never locked: it can be renamed or deleted while it is shown.
fn load(path: &Path) -> Result<InMemoryRandomAccessStream> {
    if std::fs::metadata(path)?.len() > 300 << 20 {
        return Err(E_OUTOFMEMORY.into());
    }
    let s = InMemoryRandomAccessStream::new()?;
    let w = DataWriter::CreateDataWriter(&s)?;
    w.WriteBytes(&std::fs::read(path)?)?;
    w.StoreAsync()?.get()?;
    w.DetachStream()?;
    s.Seek(0)?;
    Ok(s)
}

/// Decodes at the size `fit` gives for the upright picture.
fn decode(s: &InMemoryRandomAccessStream, fit: impl Fn(f32, f32) -> f32) -> Result<(Pixels, (u32, u32))> {
    let d = BitmapDecoder::CreateAsync(s)?.get()?;
    let (w, h) = (d.PixelWidth()?, d.PixelHeight()?);
    let up = (d.OrientedPixelWidth()?, d.OrientedPixelHeight()?);
    let k = fit(up.0 as f32, up.1 as f32).min(1.0);
    let to = |v: u32| ((v as f32 * k).round() as u32).max(1);
    let t = BitmapTransform::new()?;
    // Sizes here are those before a photo is turned upright.
    t.SetScaledWidth(to(w))?;
    t.SetScaledHeight(to(h))?;
    t.SetInterpolationMode(BitmapInterpolationMode::Fant)?;
    let bits = d.GetPixelDataTransformedAsync(BitmapPixelFormat::Bgra8, BitmapAlphaMode::Premultiplied, &t, ExifOrientationMode::RespectExifOrientation, ColorManagementMode::ColorManageToSRgb)?.get()?.DetachPixelData()?;
    let (pw, ph) = if up == (w, h) { (to(w), to(h)) } else { (to(h), to(w)) };
    if bits.len() != (pw * ph * 4) as usize {
        return Err(E_UNEXPECTED.into());
    }
    Ok((Pixels { w: pw, h: ph, bits: bits.to_vec() }, up))
}

fn picture(a: &Ask) -> Result<Answer> {
    if !shell::is_picture(&a.path) {
        return Err(E_NOTIMPL.into());
    }
    let (pic, size) = decode(&load(&a.path)?, |w, h| {
        if h > w * 2.5 && h > a.room.1 {
            // A long screenshot: wide enough to read, and it scrolls.
            (a.room.0 * 0.5 / w).min(12000.0 / h)
        } else {
            (a.room.0 / w).min(a.room.1 / h)
        }
    })?;
    Ok(Answer { id: a.id, pic: Some(pic), size, pages: 0 })
}

fn page(a: &Ask, open: &mut Option<(PathBuf, PdfDocument)>) -> Result<Answer> {
    if open.is_none() {
        *open = Some((a.path.clone(), PdfDocument::LoadFromStreamAsync(&load(&a.path)?)?.get()?));
    }
    let doc = &open.as_ref().unwrap().1;
    let page = doc.GetPage(a.page)?;
    let size = page.Size()?;
    let k = (a.room.0 / size.Width).min(a.room.1 / size.Height);
    let o = PdfPageRenderOptions::new()?;
    o.SetDestinationWidth((size.Width * k) as u32)?;
    o.SetDestinationHeight((size.Height * k) as u32)?;
    let s = InMemoryRandomAccessStream::new()?;
    page.RenderWithOptionsToStreamAsync(&s, &o)?.get()?;
    s.Seek(0)?;
    // Windows may draw it larger than asked, by the scale of the screen.
    let (pic, _) = decode(&s, |w, h| (a.room.0 / w).min(a.room.1 / h))?;
    Ok(Answer { id: a.id, pic: Some(pic), size: (0, 0), pages: doc.PageCount()? })
}
