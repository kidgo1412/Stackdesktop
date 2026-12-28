//! Menus that look like those of Windows 11 (the real ones are private to Explorer).
//! The menu never takes the keyboard from the window that opened it: its own message loop picks the keys and clicks out.
use crate::{
    desktop,
    shell::Pixels,
    ui::{self, r, At, Paint, Surface, R},
};
use std::{
    cell::RefCell,
    time::{Duration, Instant},
};
use windows::{
    core::*,
    Win32::{
        Foundation::*,
        Graphics::Gdi::ClientToScreen,
        UI::{Input::KeyboardAndMouse::*, WindowsAndMessaging::*},
    },
};

type Run = Box<dyn FnOnce()>;

pub enum Entry {
    Do(String, bool, Run), // text (with the keys after a tab), ticked, what it does
    Sub(String, Vec<Entry>),
    Later(String, Box<dyn FnOnce() -> Vec<Entry>>), // a submenu made when it is first opened
    Row(Vec<(&'static str, &'static str, Run)>),    // symbols with a name under them, side by side
    Line,
    Glyph(&'static str, Box<Entry>),
    Icon(Option<Pixels>, Box<Entry>),
}

pub fn entry(text: impl Into<String>, ticked: bool, f: impl FnOnce() + 'static) -> Entry {
    Entry::Do(text.into(), ticked, Box::new(f))
}

impl Entry {
    pub fn glyph(self, g: &'static str) -> Entry {
        Entry::Glyph(g, Box::new(self))
    }
}

// ---- lines ----

enum What {
    Do(Option<Run>),
    Sub(Vec<Line>), // empty while it is open
    Later(Option<Box<dyn FnOnce() -> Vec<Entry>>>),
    Row(Vec<(&'static str, &'static str, Option<Run>)>),
    Line,
}

struct Line {
    text: String,
    keys: String,
    glyph: &'static str,
    icon: Option<Pixels>,
    on: bool,
    what: What,
}

fn lines(v: Vec<Entry>) -> Vec<Line> {
    v.into_iter().map(line).collect()
}

fn line(e: Entry) -> Line {
    let (text, on, what) = match e {
        Entry::Glyph(g, e) => return Line { glyph: g, ..line(*e) },
        Entry::Icon(i, e) => return Line { icon: i, ..line(*e) },
        Entry::Do(t, on, f) => (t, on, What::Do(Some(f))),
        Entry::Sub(t, v) => (t, false, What::Sub(lines(v))),
        Entry::Later(t, f) => (t, false, What::Later(Some(f))),
        Entry::Row(v) => (String::new(), false, What::Row(v.into_iter().map(|(g, t, f)| (g, t, Some(f))).collect())),
        Entry::Line => (String::new(), false, What::Line),
    };
    let (text, keys) = text.split_once('\t').map_or((text.clone(), String::new()), |(a, b)| (a.into(), b.into()));
    Line { text, keys, glyph: "", icon: None, on, what }
}

impl Line {
    fn height(&self) -> f32 {
        match self.what {
            What::Row(_) => 56.0,
            What::Line => 9.0,
            _ => ROW,
        }
    }
    fn opens(&self) -> bool {
        matches!(self.what, What::Sub(_) | What::Later(_))
    }
    fn usable(&self) -> bool {
        !matches!(self.what, What::Line)
    }
}

const ROW: f32 = 32.0;
const PAD: f32 = 4.0;
const TALLEST: f32 = 700.0; // longer menus scroll

type Spot = (usize, usize); // line, button in a row of symbols

/// One window: the menu, or a submenu of the one before.
struct Level {
    hwnd: HWND,
    surface: Option<Surface>, // out while it is painted
    lines: Vec<Line>,
    from: usize, // the line of the menu before that opened it
    at: Option<Spot>,
    w: f32,
    h: f32,
    text_x: f32,
    scroll: f32,
}

impl Level {
    fn full(&self) -> f32 {
        self.lines.iter().map(Line::height).sum::<f32>() + 2.0 * PAD
    }
    fn place(&self, i: usize) -> R {
        let y = self.lines[..i].iter().map(Line::height).sum::<f32>() + PAD - self.scroll;
        r(PAD, y, self.w - 2.0 * PAD, self.lines[i].height())
    }
    fn button(&self, i: usize, n: usize, b: usize) -> R {
        let c = self.place(i);
        r(c.x + c.w / n as f32 * b as f32, c.y, c.w / n as f32, c.h)
    }
    fn hit(&self, p: (f32, f32)) -> Option<Spot> {
        let i = (0..self.lines.len()).find(|&i| self.place(i).has(p)).filter(|&i| self.lines[i].usable())?;
        match &self.lines[i].what {
            What::Row(v) => (0..v.len()).find(|&b| self.button(i, v.len(), b).has(p)).map(|b| (i, b)),
            _ => Some((i, 0)),
        }
    }
    fn scroll_to(&mut self, y: f32) {
        self.scroll = y.clamp(0.0, (self.full() - self.h).max(0.0));
    }
    fn into_view(&mut self, i: usize) {
        let c = self.place(i);
        if c.y < PAD {
            self.scroll_to(self.scroll + c.y - PAD);
        } else if c.y + c.h > self.h - PAD {
            self.scroll_to(self.scroll + c.y + c.h - self.h + PAD);
        }
    }

    fn paint(&mut self) -> Result<()> {
        let light = ui::apps_light();
        let (ink, dim, over, rule) = if light { (0xFF1A1A1A, 0xFF6E6E6E, 0x0F000000, 0x1A000000) } else { (0xFFFFFFFF, 0xFFA8A8A8, 0x18FFFFFF, 0x20FFFFFF) };
        let Some(mut s) = self.surface.take() else { return Ok(()) };
        let done = s.paint(self.w, self.h, |p: &Paint| {
            for (i, l) in self.lines.iter().enumerate() {
                let c = self.place(i);
                if c.y + c.h < 0.0 || c.y > self.h {
                    continue;
                }
                match &l.what {
                    What::Line => {
                        p.fill(r(0.0, c.y + 4.0, self.w, 1.0), 0.0, rule)?;
                        continue;
                    }
                    What::Row(v) => {
                        for (b, (g, t, _)) in v.iter().enumerate() {
                            let c = self.button(i, v.len(), b);
                            if self.at == Some((i, b)) {
                                p.fill(c, 4.0, over)?;
                            }
                            p.glyph(g, r(c.x, c.y + 8.0, c.w, 18.0), 16.0, ink)?;
                            p.line(t, r(c.x, c.y + 31.0, c.w, 18.0), 12.0, false, At::Middle, ink, &[])?;
                        }
                        continue;
                    }
                    _ => {}
                }
                if self.at == Some((i, 0)) {
                    p.fill(c, 4.0, over)?;
                }
                let box16 = r(c.x + 12.0, c.y + 8.0, 16.0, 16.0);
                if l.on {
                    p.glyph("\u{E73E}", box16, 14.0, ink)?;
                } else if let Some(icon) = &l.icon {
                    p.image(icon, box16, 1.0)?;
                } else if !l.glyph.is_empty() {
                    p.glyph(l.glyph, r(box16.x - 4.0, c.y, 24.0, c.h), 16.0, ink)?;
                }
                let mut right = c.x + c.w - 12.0;
                if l.opens() {
                    p.glyph("\u{E974}", r(right - 12.0, c.y, 12.0, c.h), 12.0, dim)?;
                    right -= 24.0;
                } else if !l.keys.is_empty() {
                    let w = ui::measure(&l.keys, 12.0, false, 400.0).0;
                    p.line(&l.keys, r(right - w, c.y, w + 1.0, c.h), 12.0, false, At::Left, dim, &[])?;
                    right -= w + 16.0;
                }
                p.line(&l.text, r(c.x + self.text_x, c.y, right - c.x - self.text_x + 1.0, c.h), 14.0, false, At::Left, ink, &[])?;
            }
            let full = self.full();
            if full > self.h + 1.0 {
                let (k, room) = (self.h / full, self.h - 2.0 * PAD);
                p.fill(r(self.w - 5.0, PAD + self.scroll / full * room, 3.0, room * k), 1.5, dim & 0x00FFFFFF | 0x90000000)?;
            }
            Ok(())
        });
        self.surface = Some(s);
        done
    }
}

pub const CLASS: PCWSTR = w!("StacksRustMenu");

unsafe extern "system" fn proc(hwnd: HWND, msg: u32, w: WPARAM, l: LPARAM) -> LRESULT {
    if msg == WM_MOUSEACTIVATE {
        return LRESULT(MA_NOACTIVATE as isize);
    }
    DefWindowProcW(hwnd, msg, w, l)
}

thread_local!(static WINDOWS: RefCell<Vec<isize>> = const { RefCell::new(vec![]) }); // of the menu that is open

fn remove(from: usize) {
    let old: Vec<isize> = WINDOWS.with(|w| { let mut w = w.borrow_mut(); let n = from.min(w.len()); w.split_off(n) });
    old.into_iter().rev().for_each(|h| _ = unsafe { DestroyWindow(HWND(h as _)) });
}

/// Opens at a point, or beside a line of the menu before (its place on the screen).
fn open(mut lines: Vec<Line>, p: POINT, beside: Option<RECT>, from: usize) -> Result<Level> {
    unsafe {
        let hwnd = ui::window(CLASS, "", WS_EX_TOPMOST | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE, WS_POPUP, p, proc)?;
        WINDOWS.with(|w| w.borrow_mut().push(hwnd.0 as isize));
        let k = ui::scale(hwnd);
        let area = ui::monitor(p);

        let faces = lines.iter().any(|l| l.on || !l.glyph.is_empty() || l.icon.is_some());
        let text_x = if faces { 44.0 } else { 12.0 };
        let wide = |s: &str, size: f32| ui::measure(s, size, false, 2000.0).0;
        let w = lines.iter().map(|l| match &l.what {
            What::Row(v) => v.iter().map(|b| wide(b.1, 12.0) + 16.0).fold(52.0, f32::max) * v.len() as f32,
            _ => text_x + wide(&l.text, 14.0) + 14.0 + if l.opens() { 36.0 } else if l.keys.is_empty() { 0.0 } else { wide(&l.keys, 12.0) + 24.0 },
        }).fold(if beside.is_some() { 140.0 } else { 190.0 }, f32::max).min(520.0) + 2.0 * PAD;
        let full = lines.iter().map(Line::height).sum::<f32>() + 2.0 * PAD;
        let h = full.min(TALLEST).min((area.bottom - area.top) as f32 / k - 8.0);
        let (pw, ph) = ((w * k).round() as i32, (h * k).round() as i32);

        let (mut x, mut y) = (p.x, p.y);
        if let Some(b) = beside {
            (x, y) = (b.right, b.top - (PAD * k) as i32);
            if x + pw > area.right {
                x = b.left - pw;
            }
        } else {
            if x + pw > area.right {
                x -= pw;
            }
            if y + ph > area.bottom && y - ph >= area.top {
                y -= ph;
                // Opened upwards: the row of symbols stays near the mouse, as in Windows.
                if lines.len() > 2 && matches!(lines[0].what, What::Row(_)) {
                    lines.rotate_left(1);
                    let rule = lines.remove(0);
                    lines.insert(lines.len() - 1, rule);
                }
            }
        }
        x = x.min(area.right - pw).max(area.left);
        y = y.min(area.bottom - ph).max(area.top);

        let mut l = Level { hwnd, surface: Some(Surface::new(hwnd)?), lines, from, at: None, w, h, text_x, scroll: 0.0 };
        if let Some(i) = l.lines.iter().position(|l| l.on) {
            let c = l.place(i);
            if c.y + c.h > h {
                l.scroll_to(c.y - h / 2.0); // a long list shows what is chosen
            }
        }
        SetWindowPos(hwnd, Some(HWND_TOPMOST), x, y, pw, ph, SWP_NOACTIVATE)?;
        let light = ui::apps_light();
        ui::acrylic(hwnd, light, if light { 0x99F3F3F3 } else { 0x88202020 });
        l.paint()?;
        let _ = ShowWindow(hwnd, SW_SHOWNOACTIVATE);
        Ok(l)
    }
}

struct Menu {
    levels: Vec<Level>,
    due: Option<(Instant, usize)>, // the mouse rests on a line of this level: open its submenu, or close another's
    chosen: Option<Run>,
    typed: (String, Instant),
}

impl Menu {
    fn close_after(&mut self, i: usize) {
        while self.levels.len() > i + 1 {
            let l = self.levels.pop().unwrap();
            let opener = &mut self.levels.last_mut().unwrap().lines[l.from];
            opener.what = What::Sub(l.lines);
        }
        remove(i + 1);
    }

    fn opened(&self, i: usize) -> Option<usize> {
        self.levels.get(i + 1).map(|l| l.from)
    }

    fn open_sub(&mut self, i: usize, keys: bool) -> Result<()> {
        let Some((n, _)) = self.levels[i].at else { return Ok(()) };
        if self.opened(i) != Some(n) {
            self.close_after(i);
            let l = &mut self.levels[i];
            let sub = match &mut l.lines[n].what {
                What::Sub(v) => std::mem::take(v),
                What::Later(f) => f.take().map_or(vec![], |f| lines(f())),
                _ => return Ok(()),
            };
            l.lines[n].what = What::Sub(vec![]);
            if sub.is_empty() {
                return Ok(());
            }
            let (c, k) = (l.place(n), ui::scale(l.hwnd));
            let mut b = RECT::default();
            unsafe { GetWindowRect(l.hwnd, &mut b)? };
            let top = b.top + (c.y * k) as i32;
            let beside = RECT { left: b.left + (PAD * k) as i32, top, right: b.right - (PAD * k) as i32, bottom: top + (c.h * k) as i32 };
            let sub = open(sub, POINT { x: b.left, y: top }, Some(beside), n)?;
            self.levels.push(sub);
        }
        if keys {
            self.step(i + 1, 1, true)?;
        }
        Ok(())
    }

    /// The next line that can be used; from the start: the first (or last).
    fn step(&mut self, i: usize, by: isize, fresh: bool) -> Result<()> {
        let l = &mut self.levels[i];
        let n = l.lines.len() as isize;
        let mut at = match l.at.filter(|_| !fresh) {
            Some(a) => a.0 as isize,
            None => if by > 0 { -1 } else { n },
        };
        for _ in 0..n {
            at = (at + by).rem_euclid(n);
            if l.lines[at as usize].usable() {
                l.at = Some((at as usize, 0));
                l.into_view(at as usize);
                break;
            }
        }
        l.paint()
    }

    /// Runs the line, or opens its submenu. True: the menu is done.
    fn choose(&mut self, i: usize, keys: bool) -> Result<bool> {
        let Some((n, b)) = self.levels[i].at else { return Ok(false) };
        self.chosen = match &mut self.levels[i].lines[n].what {
            What::Do(f) => f.take(),
            What::Row(v) => v[b].2.take(),
            _ => {
                self.open_sub(i, keys)?;
                return Ok(false);
            }
        };
        Ok(true)
    }

    fn level_at(&self, p: POINT) -> Option<(usize, (f32, f32))> {
        self.levels.iter().enumerate().rev().find_map(|(i, l)| {
            let mut b = RECT::default();
            unsafe { GetWindowRect(l.hwnd, &mut b) }.ok()?;
            let k = ui::scale(l.hwnd);
            (p.x >= b.left && p.x < b.right && p.y >= b.top && p.y < b.bottom).then(|| (i, ((p.x - b.left) as f32 / k, (p.y - b.top) as f32 / k)))
        })
    }

    fn mouse(&mut self, p: POINT) -> Result<()> {
        let on = self.level_at(p);
        for i in 0..self.levels.len() {
            let here = on.filter(|o| o.0 == i).and_then(|o| self.levels[i].hit(o.1));
            // The line of an open submenu stays marked while the mouse is not on another.
            let to = here.or(self.opened(i).map(|n| (n, 0)));
            if self.levels[i].at != to {
                self.levels[i].at = to;
                self.levels[i].paint()?;
                if let Some((n, _)) = here {
                    let change = self.opened(i).is_some_and(|o| o != n) || self.levels[i].lines[n].opens() && self.opened(i).is_none();
                    self.due = change.then(|| (Instant::now() + Duration::from_millis(200), i));
                }
            }
        }
        if on.is_some_and(|o| self.due.is_some_and(|d| d.1 < o.0)) {
            self.due = None; // it went into the submenu on its way over other lines
        }
        Ok(())
    }

    fn tick(&mut self) -> Result<()> {
        let Some((_, i)) = self.due.filter(|d| d.0 <= Instant::now() && d.1 < self.levels.len()) else { return Ok(()) };
        self.due = None;
        match self.levels[i].at {
            Some((n, _)) if self.levels[i].lines[n].opens() || self.opened(i) == Some(n) => self.open_sub(i, false),
            _ => Ok(self.close_after(i)),
        }
    }

    /// True: the menu is done.
    fn key(&mut self, k: VIRTUAL_KEY) -> Result<bool> {
        let i = self.levels.iter().rposition(|l| l.at.is_some()).unwrap_or(0);
        self.due = None;
        match k {
            VK_ESCAPE | VK_LEFT if i > 0 => self.close_after(i - 1),
            VK_ESCAPE | VK_MENU | VK_F10 | VK_LWIN | VK_RWIN | VK_TAB => return Ok(true),
            VK_DOWN | VK_UP => {
                self.close_after(i);
                self.step(i, if k == VK_DOWN { 1 } else { -1 }, false)?;
            }
            VK_HOME | VK_END => {
                self.close_after(i);
                self.step(i, if k == VK_HOME { 1 } else { -1 }, true)?;
            }
            VK_LEFT | VK_RIGHT => {
                let l = &mut self.levels[i];
                let Some((n, b)) = l.at else { return Ok(false) };
                match &l.lines[n].what {
                    What::Row(v) => {
                        let c = v.len();
                        l.at = Some((n, (b + if k == VK_RIGHT { 1 } else { c - 1 }) % c));
                        l.paint()?;
                    }
                    _ if k == VK_RIGHT => self.open_sub(i, true)?,
                    _ => {}
                }
            }
            VK_RETURN => return self.choose(i, true),
            _ => {}
        }
        Ok(false)
    }

    /// Typing goes to the next line that starts so.
    fn letter(&mut self, c: char) -> Result<()> {
        if c.is_control() {
            return Ok(());
        }
        let i = self.levels.iter().rposition(|l| l.at.is_some()).unwrap_or(0);
        if self.typed.1.elapsed() > Duration::from_millis(900) {
            self.typed.0.clear();
        }
        let more = !self.typed.0.is_empty();
        self.typed.0.extend(c.to_lowercase());
        self.typed.1 = Instant::now();
        self.close_after(i);
        let l = &mut self.levels[i];
        let n = l.lines.len();
        let start = l.at.map_or(0, |a| a.0 + !more as usize);
        if let Some(to) = (0..n).map(|d| (start + d) % n).find(|&x| l.lines[x].usable() && l.lines[x].text.to_lowercase().starts_with(&self.typed.0)) {
            l.at = Some((to, 0));
            l.into_view(to);
            l.paint()?;
        }
        Ok(())
    }

    fn run(&mut self) -> Result<()> {
        unsafe {
            let first = self.levels[0].hwnd;
            let front = GetForegroundWindow();
            SetTimer(Some(first), 1, 40, None);
            let mut last = ui::mouse();
            let mut m = MSG::default();
            loop {
                if !GetMessageW(&mut m, None, 0, 0).as_bool() {
                    PostQuitMessage(m.wParam.0 as i32);
                    return Ok(());
                }
                let level = self.levels.iter().position(|l| l.hwnd == m.hwnd);
                let mut at = POINT { x: (m.lParam.0 & 0xFFFF) as i16 as i32, y: ((m.lParam.0 >> 16) & 0xFFFF) as i16 as i32 };
                let _ = ClientToScreen(m.hwnd, &mut at);
                match m.message {
                    WM_KEYDOWN | WM_SYSKEYDOWN => {
                        if self.key(VIRTUAL_KEY(m.wParam.0 as u16))? {
                            return Ok(());
                        }
                        let _ = TranslateMessage(&m);
                    }
                    WM_CHAR => self.letter(char::from_u32(m.wParam.0 as u32).unwrap_or('\0'))?,
                    WM_KEYUP | WM_SYSKEYUP | WM_SYSCHAR | WM_DEADCHAR => {}
                    // Windows also sends this when a window appears under a mouse that rests.
                    WM_MOUSEMOVE if level.is_some() && at != last => {
                        last = at;
                        self.mouse(at)?;
                    }
                    WM_MOUSEMOVE => {} // our other windows stay as they are
                    WM_LBUTTONUP | WM_RBUTTONUP if level.is_some() => {
                        self.mouse(at)?;
                        let Some((i, p)) = self.level_at(at) else { continue };
                        if self.levels[i].hit(p).is_some() && self.choose(i, false)? {
                            return Ok(());
                        }
                    }
                    WM_LBUTTONDOWN | WM_RBUTTONDOWN | WM_MBUTTONDOWN | WM_LBUTTONDBLCLK | WM_RBUTTONDBLCLK => {
                        if level.is_none() {
                            return Ok(()); // a click beside it only closes it
                        }
                    }
                    WM_NCLBUTTONDOWN | WM_NCRBUTTONDOWN | desktop::WM_DOWN => {
                        DispatchMessageW(&m);
                        return Ok(());
                    }
                    WM_MOUSEWHEEL => {
                        // It arrives at the window with the keyboard; the place is the mouse's, on the screen.
                        let p = POINT { x: (m.lParam.0 & 0xFFFF) as i16 as i32, y: ((m.lParam.0 >> 16) & 0xFFFF) as i16 as i32 };
                        let i = self.level_at(p).map_or(self.levels.len() - 1, |x| x.0);
                        let up = (m.wParam.0 >> 16) as i16 as f32 / 120.0;
                        if self.levels[i].full() > self.levels[i].h + 1.0 {
                            self.close_after(i);
                            let l = &mut self.levels[i];
                            l.scroll_to(l.scroll - up * 3.0 * ROW);
                            l.at = None;
                            l.paint()?;
                        }
                    }
                    WM_TIMER if m.hwnd == first => {
                        if GetForegroundWindow() != front {
                            return Ok(()); // the user went elsewhere
                        }
                        let now = ui::mouse();
                        if now != last {
                            last = now;
                            self.mouse(now)?; // it may have left without a word
                        }
                        self.tick()?;
                    }
                    _ => {
                        DispatchMessageW(&m);
                        // Another menu was opened meanwhile, or the program ends: this one is gone.
                        if !IsWindow(Some(first)).as_bool() {
                            return Ok(());
                        }
                    }
                }
            }
        }
    }
}

/// Shows a menu and does what is chosen, after the menu is gone. hwnd must be in front.
pub fn menu(_hwnd: HWND, p: POINT, entries: Vec<Entry>) {
    remove(0);
    crate::tip::hide();
    crate::quick::close();
    let first = match open(lines(entries), p, None, 0) {
        Ok(l) => l,
        Err(e) => {
            remove(0);
            return crate::report("menu", Err(e));
        }
    };
    let mine = first.hwnd.0 as isize;
    let mut m = Menu { levels: vec![first], due: None, chosen: None, typed: (String::new(), Instant::now()) };
    crate::report("menu", m.run());
    if WINDOWS.with(|w| w.borrow().first() == Some(&mine)) {
        remove(0);
    }
    let chosen = m.chosen.take();
    drop(m);
    if let Some(run) = chosen {
        run();
    }
}
