//! Self-drawn windows other than the desktop: painting, theme colours, acrylic, menus and icons.
//! All measures are in units of 1/96 inch; the window's scale is applied when painting.
use crate::shell::{self, Pixels};
use std::{
    cell::RefCell,
    collections::{HashMap, HashSet},
    path::{Path, PathBuf},
    rc::Rc,
    sync::mpsc::{Receiver, Sender},
};
use windows::{
    core::*,
    Win32::{
        Foundation::*,
        Graphics::{
            Direct2D::{Common::*, *},
            DirectComposition::*,
            DirectWrite::*,
            Dwm::*,
            Dxgi::Common::*,
            Gdi::*,
        },
        System::{LibraryLoader::*, Registry::*, Threading::*},
        UI::{Controls::*, HiDpi::*, WindowsAndMessaging::*},
    },
};
use windows_numerics::{Matrix3x2, Vector2};

/// The colour of a popup's edge, kept with its window.
const EDGE: PCWSTR = w!("StacksRustEdge");

/// Icons for a popup are ready.
pub const WM_ICON: u32 = WM_APP + 1;

#[derive(Clone, Copy, Default, PartialEq, Debug)]
pub struct R {
    pub x: f32,
    pub y: f32,
    pub w: f32,
    pub h: f32,
}

pub fn r(x: f32, y: f32, w: f32, h: f32) -> R {
    R { x, y, w, h }
}

impl R {
    pub fn has(&self, p: (f32, f32)) -> bool {
        p.0 >= self.x && p.0 < self.x + self.w && p.1 >= self.y && p.1 < self.y + self.h
    }
    pub fn inset(&self, x: f32, y: f32) -> R {
        r(self.x + x, self.y + y, self.w - 2.0 * x, self.h - 2.0 * y)
    }
    fn d2d(&self) -> D2D_RECT_F {
        D2D_RECT_F { left: self.x, top: self.y, right: self.x + self.w, bottom: self.y + self.h }
    }
}

/// 0xAARRGGBB
pub fn color(c: u32) -> D2D1_COLOR_F {
    let f = |s: u32| (c >> s & 255) as f32 / 255.0;
    D2D1_COLOR_F { r: f(16), g: f(8), b: f(0), a: f(24) }
}

#[derive(Clone, Copy, PartialEq)]
pub enum At {
    Left,
    Middle,
}

const TEXT: PCWSTR = w!("Segoe UI Variable Text");
const GLYPHS: PCWSTR = w!("Segoe Fluent Icons");

struct Shared {
    main: HWND, // of the desktop
    dcomp: IDCompositionDesktopDevice,
    dwrite: IDWriteFactory,
    fonts: RefCell<HashMap<(bool, u32, bool, bool), IDWriteTextFormat>>, // glyphs, size x 10, bold, centred
}

thread_local!(static SHARED: RefCell<Option<Rc<Shared>>> = const { RefCell::new(None) });

pub fn init(main: HWND, dcomp: IDCompositionDesktopDevice, dwrite: IDWriteFactory) {
    SHARED.with(|s| *s.borrow_mut() = Some(Rc::new(Shared { main, dcomp, dwrite, fonts: Default::default() })));
}

pub fn done() {
    CACHE.with(|c| c.borrow_mut().clear());
    SHARED.with(|s| *s.borrow_mut() = None);
}

fn shared() -> Result<Rc<Shared>> {
    SHARED.with(|s| s.borrow().clone()).ok_or(E_FAIL.into())
}

impl Shared {
    fn font(&self, glyph: bool, size: f32, bold: bool, middle: bool) -> Result<IDWriteTextFormat> {
        let key = (glyph, (size * 10.0) as u32, bold, middle);
        if let Some(f) = self.fonts.borrow().get(&key) {
            return Ok(f.clone());
        }
        unsafe {
            let weight = if bold { DWRITE_FONT_WEIGHT_SEMI_BOLD } else { DWRITE_FONT_WEIGHT_NORMAL };
            let f = self.dwrite.CreateTextFormat(if glyph { GLYPHS } else { TEXT }, None, weight, DWRITE_FONT_STYLE_NORMAL, DWRITE_FONT_STRETCH_NORMAL, size, w!(""))?;
            if middle {
                f.SetTextAlignment(DWRITE_TEXT_ALIGNMENT_CENTER)?;
            }
            let dots = self.dwrite.CreateEllipsisTrimmingSign(&f)?;
            f.SetTrimming(&DWRITE_TRIMMING { granularity: DWRITE_TRIMMING_GRANULARITY_CHARACTER, ..Default::default() }, &dots)?;
            self.fonts.borrow_mut().insert(key, f.clone());
            Ok(f)
        }
    }
}

/// Width and height of a text that may take `width`.
pub fn measure(s: &str, size: f32, bold: bool, width: f32) -> (f32, f32) {
    let get = || -> Result<(f32, f32)> {
        let sh = shared()?;
        let wide: Vec<u16> = s.encode_utf16().collect();
        unsafe {
            let l = sh.dwrite.CreateTextLayout(&wide, &sh.font(false, size, bold, false)?, width, 10000.0)?;
            let mut m = DWRITE_TEXT_METRICS::default();
            l.GetMetrics(&mut m)?;
            Ok((m.widthIncludingTrailingWhitespace.ceil(), m.height.ceil()))
        }
    };
    get().unwrap_or_default()
}

/// Every font family of this computer, by name.
pub fn font_names() -> Vec<String> {
    let get = || -> Result<Vec<String>> {
        let sh = shared()?;
        unsafe {
            let mut c = None;
            sh.dwrite.GetSystemFontCollection(&mut c, false)?;
            let c = c.ok_or(Error::from(E_FAIL))?;
            let mut v = Vec::new();
            for i in 0..c.GetFontFamilyCount() {
                let names = c.GetFontFamily(i)?.GetFamilyNames()?;
                let (mut at, mut found) = (0, BOOL(0));
                names.FindLocaleName(w!("en-us"), &mut at, &mut found)?;
                let mut b = [0u16; 128];
                if names.GetString(if found.as_bool() { at } else { 0 }, &mut b).is_ok() {
                    v.push(String::from_utf16_lossy(&b[..b.iter().position(|c| *c == 0).unwrap_or(0)]));
                }
            }
            v.sort_by_key(|n| n.to_lowercase());
            Ok(v)
        }
    };
    get().unwrap_or_default()
}

pub struct Paint {
    pub dc: ID2D1RenderTarget,
    base: Matrix3x2,
    sh: Rc<Shared>,
}

impl Paint {
    fn brush(&self, c: u32) -> Result<ID2D1SolidColorBrush> {
        unsafe { self.dc.CreateSolidColorBrush(&color(c), None) }
    }
    pub fn fill(&self, b: R, round: f32, c: u32) -> Result<()> {
        unsafe { self.dc.FillRoundedRectangle(&D2D1_ROUNDED_RECT { rect: b.d2d(), radiusX: round, radiusY: round }, &self.brush(c)?) };
        Ok(())
    }
    pub fn border(&self, b: R, round: f32, c: u32, width: f32) -> Result<()> {
        unsafe { self.dc.DrawRoundedRectangle(&D2D1_ROUNDED_RECT { rect: b.inset(width / 2.0, width / 2.0).d2d(), radiusX: round, radiusY: round }, &self.brush(c)?, width, None) };
        Ok(())
    }
    /// One line in the middle of the height, cut with dots. bold: parts of it (UTF-16 places) in bold.
    pub fn line(&self, s: &str, b: R, size: f32, bold: bool, at: At, c: u32, parts: &[(u32, u32)]) -> Result<()> {
        self.lines(s, b, size, bold, at, c, parts, true)
    }
    /// Lines from the top.
    pub fn block(&self, s: &str, b: R, size: f32, at: At, c: u32) -> Result<()> {
        self.lines(s, b, size, false, at, c, &[], false)
    }
    #[allow(clippy::too_many_arguments)]
    fn lines(&self, s: &str, b: R, size: f32, bold: bool, at: At, c: u32, parts: &[(u32, u32)], one: bool) -> Result<()> {
        if b.w <= 0.0 {
            return Ok(());
        }
        let wide: Vec<u16> = s.encode_utf16().collect();
        unsafe {
            let l = self.sh.dwrite.CreateTextLayout(&wide, &self.sh.font(false, size, bold, at == At::Middle)?, b.w, b.h)?;
            if one {
                l.SetWordWrapping(DWRITE_WORD_WRAPPING_NO_WRAP)?;
                l.SetParagraphAlignment(DWRITE_PARAGRAPH_ALIGNMENT_CENTER)?;
            }
            for &(from, n) in parts {
                l.SetFontWeight(DWRITE_FONT_WEIGHT_BOLD, DWRITE_TEXT_RANGE { startPosition: from, length: n })?;
            }
            self.dc.DrawTextLayout(Vector2 { X: b.x, Y: b.y }, &l, &self.brush(c)?, D2D1_DRAW_TEXT_OPTIONS_CLIP);
        }
        Ok(())
    }
    pub fn glyph(&self, s: &str, b: R, size: f32, c: u32) -> Result<()> {
        let wide: Vec<u16> = s.encode_utf16().collect();
        unsafe {
            let l = self.sh.dwrite.CreateTextLayout(&wide, &self.sh.font(true, size, false, true)?, b.w, b.h)?;
            l.SetParagraphAlignment(DWRITE_PARAGRAPH_ALIGNMENT_CENTER)?;
            self.dc.DrawTextLayout(Vector2 { X: b.x, Y: b.y }, &l, &self.brush(c)?, D2D1_DRAW_TEXT_OPTIONS_NONE);
        }
        Ok(())
    }
    /// Fitted into the box, in its middle.
    pub fn image(&self, p: &Pixels, b: R, alpha: f32) -> Result<()> {
        unsafe {
            let format = D2D1_PIXEL_FORMAT { format: DXGI_FORMAT_B8G8R8A8_UNORM, alphaMode: D2D1_ALPHA_MODE_PREMULTIPLIED };
            let bmp = self.dc.CreateBitmap(D2D_SIZE_U { width: p.w, height: p.h }, Some(p.bits.as_ptr() as _), p.w * 4, &D2D1_BITMAP_PROPERTIES { pixelFormat: format, dpiX: 96.0, dpiY: 96.0 })?;
            let k = (b.w / p.w as f32).min(b.h / p.h as f32);
            let (w, h) = (p.w as f32 * k, p.h as f32 * k);
            let to = r(b.x + (b.w - w) / 2.0, b.y + (b.h - h) / 2.0, w, h).d2d();
            match self.dc.cast::<ID2D1DeviceContext>() {
                Ok(dc) => dc.DrawBitmap(&bmp, Some(&to), alpha, D2D1_INTERPOLATION_MODE_HIGH_QUALITY_CUBIC, None, None),
                Err(_) => self.dc.DrawBitmap(&bmp, Some(&to), alpha, D2D1_BITMAP_INTERPOLATION_MODE_LINEAR, None),
            }
        }
        Ok(())
    }
    pub fn clip(&self, b: R, f: impl FnOnce() -> Result<()>) -> Result<()> {
        unsafe {
            self.dc.PushAxisAlignedClip(&b.d2d(), D2D1_ANTIALIAS_MODE_PER_PRIMITIVE);
            let res = f();
            self.dc.PopAxisAlignedClip();
            res
        }
    }
    /// Draws turned by `angle` degrees around a point and moved down by `dy`, at this opacity.
    pub fn turned(&self, angle: f32, around: (f32, f32), dy: f32, alpha: f32, f: impl FnOnce() -> Result<()>) -> Result<()> {
        unsafe {
            let m = Matrix3x2::rotation_around(angle, Vector2 { X: around.0, Y: around.1 }) * Matrix3x2::translation(0.0, dy) * self.base;
            self.dc.SetTransform(&m);
            let all = D2D_RECT_F { left: -1e5, top: -1e5, right: 1e5, bottom: 1e5 };
            let faded = alpha < 1.0;
            if faded {
                let p = D2D1_LAYER_PARAMETERS { contentBounds: all, maskTransform: Matrix3x2::identity(), opacity: alpha, ..Default::default() };
                self.dc.PushLayer(&p, None);
            }
            let res = f();
            if faded {
                self.dc.PopLayer();
            }
            self.dc.SetTransform(&self.base);
            res
        }
    }
}

/// What a popup shows: one picture, painted again when something changes.
pub struct Surface {
    hwnd: HWND,
    _target: IDCompositionTarget,
    root: IDCompositionVisual2,
    effect: IDCompositionEffectGroup,
    surface: Option<IDCompositionSurface>,
    size: (u32, u32),
    sh: Rc<Shared>,
}

impl Surface {
    pub fn new(hwnd: HWND) -> Result<Surface> {
        unsafe {
            let sh = shared()?;
            let target = sh.dcomp.CreateTargetForHwnd(hwnd, true)?;
            let root = sh.dcomp.CreateVisual()?;
            let effect = sh.dcomp.CreateEffectGroup()?;
            root.SetEffect(&effect)?;
            target.SetRoot(&root)?;
            Ok(Surface { hwnd, _target: target, root, effect, surface: None, size: (0, 0), sh })
        }
    }

    pub fn paint(&mut self, w: f32, h: f32, f: impl FnOnce(&Paint) -> Result<()>) -> Result<()> {
        let k = scale(self.hwnd);
        let size = ((w * k).round().max(1.0) as u32, (h * k).round().max(1.0) as u32);
        unsafe {
            if self.surface.is_none() || self.size != size {
                self.surface = Some(self.sh.dcomp.CreateSurface(size.0, size.1, DXGI_FORMAT_B8G8R8A8_UNORM, DXGI_ALPHA_MODE_PREMULTIPLIED)?);
                self.size = size;
            }
            let s = self.surface.as_ref().unwrap();
            let mut at = POINT::default();
            let dc: ID2D1DeviceContext = s.BeginDraw(None, &mut at)?;
            let base = Matrix3x2::scale(k, k) * Matrix3x2::translation(at.x as f32, at.y as f32);
            dc.SetTransform(&base);
            dc.SetTextAntialiasMode(D2D1_TEXT_ANTIALIAS_MODE_GRAYSCALE);
            let p = Paint { dc: dc.cast()?, base, sh: self.sh.clone() };
            let res = p.clip(r(0.0, 0.0, w, h), || {
                p.dc.Clear(Some(&color(0)));
                f(&p)?;
                let edge = GetPropW(self.hwnd, EDGE).0 as usize as u32;
                if edge != 0 {
                    let thin = k.round().max(1.0) / k; // whole pixels
                    p.border(r(0.0, 0.0, w, h), 8.0 - thin / 2.0, edge, thin)?;
                }
                Ok(())
            });
            s.EndDraw()?;
            res?;
            self.root.SetContent(s)?;
            SetTimer(Some(self.sh.main), crate::T_TRIM, 2000, None); // starts again with every picture
            self.sh.dcomp.Commit()
        }
    }

    pub fn fade_in(&self, ms: i32) -> Result<()> {
        unsafe {
            let (a, s) = (self.sh.dcomp.CreateAnimation()?, ms as f32 / 1000.0);
            a.AddCubic(0.0, 0.0, 1.0 / s, 0.0, 0.0)?;
            a.End(s as f64, 1.0)?;
            self.effect.SetOpacity(&a)?;
            self.sh.dcomp.Commit()
        }
    }
}

/// Draws outside any window: for icons and the marks on the taskbar. Any thread.
pub fn offscreen(w: i32, h: i32, k: f32, f: impl FnOnce(&Paint) -> Result<()>) -> Result<Pixels> {
    unsafe {
        let d2d: ID2D1Factory = D2D1CreateFactory(D2D1_FACTORY_TYPE_SINGLE_THREADED, None)?;
        let sh = match shared() {
            Ok(s) => s,
            Err(_) => {
                // Another thread: it needs text drawing only.
                let dwrite: IDWriteFactory = DWriteCreateFactory(DWRITE_FACTORY_TYPE_SHARED)?;
                let dcomp = DCompositionCreateDevice2(None)?;
                let s = Rc::new(Shared { main: HWND::default(), dcomp, dwrite, fonts: Default::default() });
                SHARED.with(|x| *x.borrow_mut() = Some(s.clone()));
                s
            }
        };
        let props = D2D1_RENDER_TARGET_PROPERTIES {
            r#type: D2D1_RENDER_TARGET_TYPE_SOFTWARE,
            pixelFormat: D2D1_PIXEL_FORMAT { format: DXGI_FORMAT_B8G8R8A8_UNORM, alphaMode: D2D1_ALPHA_MODE_PREMULTIPLIED },
            ..Default::default()
        };
        let target = d2d.CreateDCRenderTarget(&props)?;
        let mut bi = BITMAPINFO::default();
        bi.bmiHeader = BITMAPINFOHEADER { biSize: size_of::<BITMAPINFOHEADER>() as u32, biWidth: w, biHeight: -h, biPlanes: 1, biBitCount: 32, ..Default::default() };
        let mut bits = std::ptr::null_mut();
        let dc = CreateCompatibleDC(None);
        let bmp = CreateDIBSection(Some(dc), &bi, DIB_RGB_COLORS, &mut bits, None, 0)?;
        let old = SelectObject(dc, bmp.into());
        let base = Matrix3x2::scale(k, k);
        let draw = || -> Result<()> {
            target.BindDC(dc, &RECT { left: 0, top: 0, right: w, bottom: h })?;
            target.BeginDraw();
            target.SetTransform(&base);
            target.Clear(Some(&color(0)));
            target.SetTextAntialiasMode(D2D1_TEXT_ANTIALIAS_MODE_GRAYSCALE);
            let res = f(&Paint { dc: target.cast()?, base, sh });
            target.EndDraw(None, None)?;
            res
        };
        let res = draw();
        let _ = GdiFlush();
        let out = std::slice::from_raw_parts(bits as *const u8, (w * h * 4) as usize).to_vec();
        SelectObject(dc, old);
        let _ = DeleteObject(bmp.into());
        let _ = DeleteDC(dc);
        res?;
        Ok(Pixels { w: w as u32, h: h as u32, bits: out })
    }
}

pub fn scale(hwnd: HWND) -> f32 {
    unsafe { GetDpiForWindow(hwnd) }.max(96) as f32 / 96.0
}

// ---- windows ----

/// Registers the class once and makes a hidden window with no picture of its own (it is painted by Surface).
pub fn window(class: PCWSTR, title: &str, ex: WINDOW_EX_STYLE, style: WINDOW_STYLE, at: POINT, proc: unsafe extern "system" fn(HWND, u32, WPARAM, LPARAM) -> LRESULT) -> Result<HWND> {
    unsafe {
        let inst: HINSTANCE = GetModuleHandleW(None)?.into();
        RegisterClassW(&WNDCLASSW { style: CS_DBLCLKS, lpfnWndProc: Some(proc), hInstance: inst, hCursor: LoadCursorW(None, IDC_ARROW)?, lpszClassName: class, ..Default::default() });
        // Made on the monitor it is for, so it has that monitor's scale from the start.
        CreateWindowExW(WS_EX_NOREDIRECTIONBITMAP | ex, class, &HSTRING::from(title), style, at.x, at.y, 10, 10, None, None, Some(inst), None)
    }
}

#[repr(C)]
struct Accent {
    state: u32,
    flags: u32,
    color: u32,
    animation: u32,
}
#[repr(C)]
struct Attribute {
    what: u32,
    data: *mut Accent,
    size: usize,
}

/// Blurs what is behind the window, with a tint (0xAABBGGRR), round corners and a shadow: as the Windows 11 menus.
pub fn acrylic(hwnd: HWND, light: bool, tint: u32) {
    unsafe {
        let _ = DwmExtendFrameIntoClientArea(hwnd, &MARGINS { cxLeftWidth: -1, cxRightWidth: -1, cyTopHeight: -1, cyBottomHeight: -1 });
        dark_frame(hwnd, light);
        let _ = DwmSetWindowAttribute(hwnd, DWMWA_WINDOW_CORNER_PREFERENCE, &DWMWCP_ROUND as *const _ as _, 4);
        // Windows' own edge is brighter than that of its menus: Surface::paint draws one like theirs.
        let _ = DwmSetWindowAttribute(hwnd, DWMWA_BORDER_COLOR, &DWMWA_COLOR_NONE as *const _ as _, 4);
        let _ = SetPropW(hwnd, EDGE, Some(HANDLE(if light { 0x14000000usize } else { 0x12FFFFFF } as _)));
        let Ok(user) = GetModuleHandleW(w!("user32.dll")) else { return };
        let Some(set) = GetProcAddress(user, s!("SetWindowCompositionAttribute")) else { return };
        let set: unsafe extern "system" fn(HWND, *mut Attribute) -> BOOL = std::mem::transmute(set);
        let mut a = Accent { state: 4, flags: 2, color: tint, animation: 0 };
        let _ = set(hwnd, &mut Attribute { what: 19, data: &mut a, size: size_of::<Accent>() });
    }
}

pub fn dark_frame(hwnd: HWND, light: bool) {
    let dark = BOOL::from(!light);
    let _ = unsafe { DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE, &dark as *const _ as _, 4) };
}

/// To the front with the keyboard, also when Windows would refuse a plain request.
pub fn to_front(hwnd: HWND) {
    unsafe {
        let front = GetForegroundWindow();
        if front == hwnd {
            return;
        }
        let (me, other) = (GetCurrentThreadId(), GetWindowThreadProcessId(front, None));
        let joined = other != 0 && other != me && AttachThreadInput(me, other, true).as_bool();
        let _ = SetForegroundWindow(hwnd);
        if joined {
            let _ = AttachThreadInput(me, other, false);
        }
    }
}

pub fn monitor(p: POINT) -> RECT {
    unsafe {
        let mut m = MONITORINFO { cbSize: size_of::<MONITORINFO>() as u32, ..Default::default() };
        let _ = GetMonitorInfoW(MonitorFromPoint(p, MONITOR_DEFAULTTONEAREST), &mut m);
        m.rcWork
    }
}

pub fn mouse() -> POINT {
    let mut p = POINT::default();
    let _ = unsafe { GetCursorPos(&mut p) };
    p
}

// ---- theme ----

fn registry(key: PCWSTR, name: PCWSTR) -> Option<u32> {
    let (mut v, mut n) = (0u32, 4u32);
    unsafe { RegGetValueW(HKEY_CURRENT_USER, key, name, RRF_RT_REG_DWORD, None, Some(&mut v as *mut _ as _), Some(&mut n)) }.is_ok().then_some(v)
}

const PERSONAL: PCWSTR = w!("Software\\Microsoft\\Windows\\CurrentVersion\\Themes\\Personalize");

pub fn apps_light() -> bool {
    registry(PERSONAL, w!("AppsUseLightTheme")) != Some(0)
}
pub fn taskbar_light() -> bool {
    registry(PERSONAL, w!("SystemUsesLightTheme")).unwrap_or(0) != 0
}
/// 0xRRGGBB
pub fn accent() -> u32 {
    registry(w!("Software\\Microsoft\\Windows\\DWM"), w!("AccentColor")).map_or(0x0078D4, |c| (c & 255) << 16 | c & 0xFF00 | c >> 16 & 255)
}
/// As see-through as the right-click menu of the Windows desktop (dark: measured, within 2 of 255), for all that opens over the desktop.
pub fn menu_tint(light: bool) -> u32 {
    if light { 0x33F9F9F9 } else { 0x332A2A2A }
}
/// The taskbar's colour for acrylic.
pub fn taskbar_tint(light: bool) -> u32 {
    if registry(PERSONAL, w!("ColorPrevalence")).unwrap_or(0) != 0 {
        let c = accent();
        return 0xCC000000 | (c & 255) << 16 | c & 0xFF00 | c >> 16;
    }
    menu_tint(light)
}

// ---- menus ----

pub use crate::menu::{entry, menu, Entry};

/// Classic menus follow the dark theme (undocumented, as Explorer does it).
pub fn dark_menus() {
    unsafe {
        let Ok(ux) = LoadLibraryW(w!("uxtheme.dll")) else { return };
        if let Some(f) = GetProcAddress(ux, PCSTR(135 as _)) {
            let set: unsafe extern "system" fn(i32) -> i32 = std::mem::transmute(f);
            set(1);
        }
        if let Some(f) = GetProcAddress(ux, PCSTR(136 as _)) {
            let flush: unsafe extern "system" fn() = std::mem::transmute(f);
            flush();
        }
    }
}

// ---- icons ----

type Key = (PathBuf, u64, i32); // file, last write, size

thread_local!(static CACHE: RefCell<HashMap<Key, Option<Rc<Pixels>>>> = RefCell::default());

/// Icons of one popup, made on its own thread so slow pictures do not hold up the desktop's.
pub struct Icons {
    ask: Sender<shell::IconAsk>,
    answers: Receiver<shell::Icon>,
    asked: HashMap<u64, Key>,
    waiting: HashSet<Key>,
    next: u64,
}

impl Icons {
    pub fn new(hwnd: HWND) -> Icons {
        let (ask, answers) = shell::icon_maker(hwnd, WM_ICON);
        Icons { ask, answers, asked: HashMap::new(), waiting: HashSet::new(), next: 0 }
    }
    /// None: not there yet (it is asked for), or the file has none.
    pub fn get(&mut self, path: &Path, stamp: u64, px: i32) -> Option<Rc<Pixels>> {
        let key = (path.to_path_buf(), stamp, px);
        if let Some(p) = CACHE.with(|c| c.borrow().get(&key).cloned()) {
            return p;
        }
        if self.waiting.insert(key.clone()) {
            self.next += 1;
            let _ = self.ask.send((self.next, key.0.clone(), px, 0));
            self.asked.insert(self.next, key);
        }
        None
    }
    /// On WM_ICON.
    pub fn take(&mut self) {
        while let Ok((id, p)) = self.answers.try_recv() {
            let Some(key) = self.asked.remove(&id) else { continue };
            self.waiting.remove(&key);
            CACHE.with(|c| {
                let mut c = c.borrow_mut();
                let size = |c: &HashMap<Key, Option<Rc<Pixels>>>| c.values().flatten().map(|p| p.bits.len()).sum::<usize>();
                if size(&c) > 6 << 20 {
                    c.clear(); // Windows' own thumbnail cache does the heavy keeping
                }
                c.insert(key, p.map(Rc::new));
            });
        }
    }
}
