//! Type on the desktop to find a file: a box with the text and a list of matches (MainWindow.Search.cs and .Typing.cs).
//! The window never takes the focus: the desktop window keeps the keyboard and hands the keys on.
use crate::ghost::End;
use crate::{contents, drag, menus, report, settings, shell::{self, Item}, tip, ui, ui::{entry, r, At, Icons, Surface, R}, with};
use std::{
    cell::RefCell,
    collections::BTreeSet,
    path::{Path, PathBuf},
    sync::{atomic::{AtomicBool, Ordering::Relaxed}, Mutex},
    time::Instant,
};
use windows::{
    core::*,
    Win32::{
        Foundation::*,
        Globalization::*,
        UI::{Controls::WM_MOUSELEAVE, Input::KeyboardAndMouse::*, Shell::FO_DELETE, WindowsAndMessaging::*},
    },
};

const WM_DEEP: u32 = WM_APP + 2; // the folders have been read
const WM_CONTENTS: u32 = WM_APP + 3; // the files with the words inside are known
const WM_GONE: u32 = WM_APP + 4; // files were deleted
const T_END: usize = 1;
const T_LOOK: usize = 2;
const T_CONTENTS: usize = 3; // no key for a moment: look inside the files

const BOX: f32 = 44.0;
const ROW: f32 = 52.0;
const GAP: f32 = 12.0;
const BUTTON: f32 = 34.0;
const DEEP_MAX: usize = 5000;
const DEEP_SHOW: usize = 100;
const CONTENTS_SHOW: usize = 100;

#[derive(Clone, Copy, PartialEq)]
enum By {
    Name,
    Deep, // by name, inside a folder of the desktop
    Contents,
}

/// Where a text is in another, ignoring case and accents: place and length in UTF-16.
pub fn find(text: &str, part: &str) -> Option<(u32, u32)> {
    let (t, p): (Vec<u16>, Vec<u16>) = (text.encode_utf16().collect(), part.encode_utf16().collect());
    if t.is_empty() || p.is_empty() {
        return None;
    }
    let mut n = 0;
    let at = unsafe { FindNLSStringEx(PCWSTR::null(), FIND_FROMSTART | LINGUISTIC_IGNORECASE.0 | LINGUISTIC_IGNOREDIACRITIC.0, &t, &p, Some(&mut n), None, None, LPARAM(0)) };
    (at >= 0).then_some((at as u32, n as u32))
}

struct Act {
    bit: i32,
    glyph: &'static str,
}
const ACTS: [Act; 6] = [
    Act { bit: 1, glyph: "\u{E7EF}" }, Act { bit: 2, glyph: "\u{E838}" }, Act { bit: 4, glyph: "\u{E756}" },
    Act { bit: 8, glyph: "\u{E8C8}" }, Act { bit: 16, glyph: "\u{E74D}" }, Act { bit: 32, glyph: "\u{E946}" },
];

fn act_name(bit: i32) -> &'static str {
    let l = settings::l;
    match bit {
        1 => l("Chạy với quyền quản trị", "Run as administrator"),
        2 => l("Mở vị trí file", "Open file location"),
        4 => l("Mở trong Terminal", "Open in Terminal"),
        8 => l("Sao chép đường dẫn", "Copy as path"),
        16 => l("Xoá (Thùng rác)", "Delete (Recycle Bin)"),
        _ => l("Thuộc tính", "Properties"),
    }
}

fn runs_as_admin(p: &Path) -> bool {
    matches!(p.extension().unwrap_or_default().to_string_lossy().to_lowercase().as_str(), "exe" | "lnk" | "bat" | "cmd" | "msi")
}

#[derive(Clone, Copy, PartialEq)]
enum Zone {
    Row(usize),
    Act(usize, i32), // row, bit
    Contents,        // the button in the box
}

struct Search {
    hwnd: HWND,
    surface: Surface,
    icons: Icons,
    list: bool, // false: the matches are selected on the desktop, only the box is shown
    text: String,
    info: String,
    terms: Vec<String>,
    kinds: Vec<String>, // with their colon
    recent: bool,
    items: Vec<(Item, By)>,
    contents: bool, // look inside the files, too
    asked: usize,   // number of the last question about contents
    busy: bool,     // its answer is not here yet
    sel: BTreeSet<usize>,
    at: usize,
    anchor: usize,
    tab: Option<usize>, // the match Tab has reached
    scroll: f32,
    hover: Option<Zone>,
    pressed: Option<(usize, f32, f32)>,
    hold: bool,
    grab: Option<(f32, f32)>, // the scrollbar is held: mouse and scroll at the start // a menu or drag is running
}

thread_local!(static OPEN: RefCell<Option<Search>> = const { RefCell::new(None) });
static DEEP: Mutex<(Vec<Item>, Option<Instant>)> = Mutex::new((vec![], None));
static FOUND: Mutex<Option<(usize, Result<Vec<PathBuf>>)>> = Mutex::new(None);
static READING: AtomicBool = AtomicBool::new(false);

fn on<T: Default>(f: impl FnOnce(&mut Search) -> Result<T>) -> T {
    let res = OPEN.with(|o| match o.try_borrow_mut() {
        Ok(mut o) => o.as_mut().map_or(Ok(T::default()), f),
        Err(_) => Ok(T::default()),
    });
    res.unwrap_or_else(|e| {
        report("search", Err(e));
        close();
        T::default()
    })
}

pub fn close() {
    if let Some(s) = OPEN.with(|o| o.try_borrow_mut().ok().and_then(|mut o| o.take())) {
        tip::hide();
        let _ = unsafe { DestroyWindow(s.hwnd) };
    }
}

/// A letter typed on the desktop.
pub fn typed(c: u16) {
    let Some(c) = char::from_u32(c as u32).filter(|c| !c.is_control()) else { return };
    if c != ' ' {
        crate::quick::close(); // the space that opened it arrives here too
    }
    let none = OPEN.with(|o| o.borrow().is_none());
    if none {
        if c == ' ' {
            return;
        }
        report("search", start());
    }
    on(|s| Ok(s.text.push(c)));
    look();
}

fn start() -> Result<()> {
    let s = settings::get();
    let light = ui::apps_light();
    let w = with(|a| Ok(Some(a.hwnd.0 as isize))).unwrap_or_default();
    let mut b = RECT::default();
    unsafe { GetWindowRect(HWND(w as _), &mut b)? };
    let hwnd = ui::window(w!("StacksRustSearch"), "Search", WS_EX_TOOLWINDOW | WS_EX_TOPMOST | WS_EX_NOACTIVATE, WS_POPUP, POINT { x: b.left, y: b.top }, proc)?;
    ui::acrylic(hwnd, light, if light { 0xD9F3F3F3 } else { 0xD92C2C2C });
    let search = Search {
        hwnd, surface: Surface::new(hwnd)?, icons: Icons::new(hwnd), list: s.stack_open != 0 || s.search_style == 1,
        text: String::new(), info: String::new(), terms: vec![], kinds: vec![], recent: false, items: vec![], contents: s.search_contents, asked: 0, busy: false, sel: BTreeSet::new(), at: 0, anchor: 0, tab: None,
        scroll: 0.0, hover: None, pressed: None, hold: false, grab: None,
    };
    OPEN.with(|o| *o.borrow_mut() = Some(search));
    if s.search_in_folders {
        read_folders(hwnd);
    }
    Ok(())
}

/// Lists what is inside the desktop's folders, in the background and at most every 30 seconds.
fn read_folders(hwnd: HWND) {
    if DEEP.lock().unwrap().1.is_some_and(|t| t.elapsed().as_secs() < 30) || READING.swap(true, Relaxed) {
        return;
    }
    let mut left: Vec<PathBuf> = crate::desktop_files().into_iter().filter(|i| i.dir()).map(|i| i.path).collect();
    let hwnd = hwnd.0 as isize;
    std::thread::spawn(move || {
        let mut all = Vec::new();
        left.reverse();
        while let Some(d) = left.pop() {
            for i in shell::items(&[d]).unwrap_or_default() {
                // A link to a folder may lead round in a circle.
                if i.dir() && !std::fs::symlink_metadata(&i.path).is_ok_and(|m| m.file_type().is_symlink()) {
                    left.push(i.path.clone());
                }
                all.push(i);
            }
            if all.len() >= DEEP_MAX {
                break;
            }
        }
        *DEEP.lock().unwrap() = (all, Some(Instant::now()));
        READING.store(false, Relaxed);
        let _ = unsafe { PostMessageW(Some(HWND(hwnd as _)), WM_DEEP, WPARAM(0), LPARAM(0)) };
    });
}

/// Finds the files for the text and shows them.
fn look() {
    let files = crate::desktop_files();
    let reveal = on(|s| {
        s.find(files);
        s.fit()?;
        s.paint()?;
        s.keep_open();
        Ok((!s.list && !s.items.is_empty()).then(|| s.items.iter().map(|i| i.0.path.clone()).collect::<Vec<_>>()))
    });
    if let Some(all) = reveal {
        crate::reveal(&all);
    }
}

/// Keys while a search is open; true: taken.
pub fn key(k: VIRTUAL_KEY, ctrl: bool, shift: bool) -> bool {
    let Some((list, any)) = OPEN.with(|o| o.borrow().as_ref().map(|s| (s.list, !s.items.is_empty()))) else { return false };
    let step = |by: isize| {
        on(|s| {
            let n = s.items.len();
            let to = (s.at as isize + by).rem_euclid(n as isize) as usize;
            if shift {
                s.sel = (s.anchor.min(to)..=s.anchor.max(to)).collect();
            } else {
                s.sel = [to].into();
                s.anchor = to;
            }
            s.at = to;
            let (v, y) = (s.view(), to as f32 * ROW);
            s.scroll = s.scroll.clamp((y + ROW - v.h).max(0.0), y);
            s.hover = None;
            s.keep_open();
            s.paint()
        })
    };
    match k {
        VK_ESCAPE => close(),
        VK_BACK => {
            // Vietnamese keyboards send Backspace and the accented letter.
            on(|s| Ok(_ = s.text.pop()));
            look();
        }
        VK_TAB if !list && any => {
            let one = on(|s| {
                let n = s.items.len() as isize;
                let to = s.tab.map_or(if shift { n - 1 } else { 0 }, |t| (t as isize + if shift { -1 } else { 1 }).rem_euclid(n)) as usize;
                s.tab = Some(to);
                s.info = format!("{}/{n}", to + 1);
                s.keep_open();
                s.paint()?;
                Ok(s.items[to].0.path.clone())
            });
            crate::reveal(&[one]);
        }
        _ if !list || !any => return false,
        VK_UP if !ctrl => step(-1),
        VK_DOWN if !ctrl => step(1),
        VK_RETURN if ctrl && shift => run(4, None),
        VK_RETURN if ctrl => run(2, None),
        VK_RETURN => {
            let paths = targets(None);
            close();
            shell::open(paths);
        }
        VK_DELETE if !ctrl => run(16, None),
        VK_C if ctrl && shift => run(8, None),
        VK_A if ctrl => on(|s| {
            s.sel = (0..s.items.len()).collect();
            s.paint()
        }),
        _ => return false,
    }
    true
}

/// Alt+Enter; true: taken.
pub fn properties() -> bool {
    let any = on(|s| Ok(s.shows_list()));
    if any {
        run(32, None);
    }
    any
}

/// The selected files, or the one in this row when it is not selected.
fn targets(row: Option<usize>) -> Vec<PathBuf> {
    on(|s| {
        let row = row.unwrap_or(s.at);
        let one = [row].into();
        let rows = if s.sel.contains(&row) { &s.sel } else { &one };
        Ok(rows.iter().filter_map(|&i| s.items.get(i)).map(|i| i.0.path.clone()).collect())
    })
}

/// One of the actions at the end of a row.
fn run(bit: i32, row: Option<usize>) {
    let paths = targets(row);
    let Some(first) = paths.first().cloned() else { return };
    if bit == 1 && !paths.iter().all(|p| runs_as_admin(p)) {
        return;
    }
    if bit == 16 {
        // The list stays, without them.
        let search = on(|s| Ok(s.hwnd.0 as isize));
        std::thread::spawn(move || {
            shell::file_op_now(FO_DELETE, paths, None, true);
            let _ = unsafe { PostMessageW(Some(HWND(search as _)), WM_GONE, WPARAM(0), LPARAM(0)) };
        });
        return;
    }
    close();
    let hwnd = HWND(with(|a| Ok(a.hwnd.0 as isize)) as _);
    match bit {
        1 => paths.iter().for_each(|p| shell::run_as_admin(p)),
        2 => paths.iter().take(6).for_each(|p| shell::show_in_folder(p)),
        4 => shell::terminal(&first),
        8 => report("copy path", shell::invoke(hwnd, &paths, "copyaspath")),
        _ => report("properties", shell::invoke(hwnd, &paths, "properties")),
    }
}

/// Asks Windows for the files with the words inside.
fn ask_contents() {
    let dirs = with(|a| Ok(a.dirs.clone()));
    on(|s| {
        let (hwnd, asked, words, deep) = (s.hwnd.0 as isize, s.asked, s.terms.clone(), settings::get().search_in_folders);
        std::thread::spawn(move || {
            let found = contents::find(&dirs, &words, deep, CONTENTS_SHOW);
            *FOUND.lock().unwrap() = Some((asked, found));
            let _ = unsafe { PostMessageW(Some(HWND(hwnd as _)), WM_CONTENTS, WPARAM(0), LPARAM(0)) };
        });
        Ok(())
    });
}

impl Search {
    /// Closes by itself after a while without use.
    fn keep_open(&self) {
        unsafe { SetTimer(Some(self.hwnd), T_END, if self.list { 8000 } else { 1500 }, None) };
    }

    fn find(&mut self, files: Vec<Item>) {
        let set = settings::get();
        (self.sel, self.at, self.anchor, self.tab, self.scroll, self.hover) = ([0].into(), 0, 0, None, 0.0, None);
        let text = self.text.trim();
        self.recent = text == ":"; // the files changed last
        let (kinds, terms): (Vec<String>, Vec<String>) = text.split(' ').filter(|t| !t.is_empty()).map(String::from).partition(|t| t.len() > 1 && t.starts_with(':'));
        self.terms = if self.recent { vec![] } else { terms };
        self.asked += 1; // answers to earlier questions are of no use now
        self.busy = self.list && self.contents && self.terms.iter().any(|t| t.chars().count() > 1);
        unsafe {
            let _ = KillTimer(Some(self.hwnd), T_CONTENTS);
            if self.busy {
                SetTimer(Some(self.hwnd), T_CONTENTS, 300, None);
            }
        }
        if text.is_empty() {
            (self.items, self.info) = (vec![], String::new());
            return;
        }
        self.kinds = kinds;
        let fits = |i: &Item| {
            self.kind_fits(i) && self.terms.iter().all(|t| find(&i.name, t).is_some())
        };
        let mut found: Vec<(Item, By)> = if self.recent {
            let mut v = files;
            v.sort_by_key(|i| std::cmp::Reverse(i.stamp));
            v.truncate(20);
            v.into_iter().map(|i| (i, By::Name)).collect()
        } else {
            files.into_iter().filter(|i| fits(i)).map(|i| (i, By::Name)).collect()
        };
        if self.list && set.search_in_folders && !self.recent {
            found.extend(DEEP.lock().unwrap().0.iter().filter(|i| fits(i)).take(DEEP_SHOW).map(|i| (i.clone(), By::Deep)));
        }
        if let Some(t) = self.terms.first() {
            // Names that start with the text come first, the desktop's own files before those inside folders.
            found.sort_by_key(|(i, by)| (*by != By::Name, find(&i.name, t).is_none_or(|f| f.0 > 0)));
        }
        self.items = found;
        self.count();
    }

    /// ":xlsx" is an ending, ":folder" a kind, in either language.
    fn kind_fits(&self, i: &Item) -> bool {
        self.kinds.iter().all(|k| {
            let (k, (vi, en, _)) = (&k[1..], shell::KINDS[i.kind]);
            let stack = shell::kind_name(i.group);
            i.path.extension().is_some_and(|e| e.to_string_lossy().to_lowercase().starts_with(&k.to_lowercase())) || find(&stack, k).is_some() || find(vi, k).is_some() || find(en, k).is_some()
        })
    }

    /// The files with the words inside go below those with the words in their name.
    fn add_contents(&mut self, found: Result<Vec<PathBuf>>, desktop: Vec<Item>) {
        self.busy = false;
        match found {
            Ok(all) => {
                for p in all {
                    let same = |i: &Item| i.path.as_os_str().eq_ignore_ascii_case(&p);
                    if self.items.iter().any(|i| same(&i.0)) {
                        continue;
                    }
                    let item = desktop.iter().find(|i| same(i)).cloned().unwrap_or_else(|| Item::of(p.clone()));
                    if !item.gone && self.kind_fits(&item) {
                        self.items.push((item, By::Contents));
                    }
                }
                self.count();
            }
            Err(e) => {
                report("search inside files", Err(e));
                self.info = settings::l("không đọc được chỉ mục Windows", "no answer from Windows' index").into();
            }
        }
    }

    /// The words at the end of the box.
    fn count(&mut self) {
        let l = settings::l;
        self.info = match self.items.len() {
            _ if self.busy => l("đang tìm trong file…", "looking inside files…").into(),
            0 => l("không thấy", "no match").into(),
            n if self.list => format!("{n} {}", l("tệp", "files")),
            1 => "1/1".into(),
            n => format!("{n} {}", l("tệp · Tab", "files · Tab")),
        };
    }

    fn width(&self) -> f32 {
        if self.list { settings::get().search_width as f32 } else { 320.0 }
    }

    /// The box with the text; the list is on its other side from the screen's edge.
    fn head(&self) -> R {
        let below = if settings::get().search_top { 0.0 } else { self.view().h + if self.shows_list() { 12.0 } else { 0.0 } };
        r(0.0, below, self.width(), BOX)
    }

    /// The button that looks inside the files.
    fn button(&self) -> R {
        let (h, w) = (self.head(), ui::measure(settings::l("Nội dung", "Contents"), 12.0, false, 200.0).0 + 24.0);
        if self.list { r(h.x + h.w - w - 9.0, h.y + 9.0, w, h.h - 18.0) } else { R::default() }
    }

    fn shows_list(&self) -> bool {
        self.list && !self.items.is_empty()
    }

    fn view(&self) -> R {
        if !self.shows_list() {
            return R::default();
        }
        let mut b = RECT::default();
        let _ = unsafe { GetWindowRect(HWND(with(|a| Ok(a.hwnd.0 as isize)) as _), &mut b) };
        let fits = (((b.bottom - b.top) as f32 / ui::scale(self.hwnd) - BOX - 44.0) / ROW).floor();
        let rows = (settings::get().search_rows as f32).min(fits).max(3.0).min(self.items.len() as f32);
        r(6.0, if settings::get().search_top { BOX + 6.0 } else { 6.0 }, self.width() - if rows < self.items.len() as f32 { 20.0 } else { 12.0 }, rows * ROW)
    }

    fn deepest(&self) -> f32 {
        (self.items.len() as f32 * ROW - self.view().h).max(0.0)
    }

    fn fit(&mut self) -> Result<()> {
        let k = ui::scale(self.hwnd);
        let mut b = RECT::default();
        let desk = with(|a| Ok(a.hwnd.0 as isize));
        unsafe { GetWindowRect(HWND(desk as _), &mut b)? };
        let (w, h) = ((self.width() * k) as i32, ((BOX + self.view().h + if self.shows_list() { 12.0 } else { 0.0 }) * k) as i32);
        let y = if settings::get().search_top { b.top + (GAP * k) as i32 } else { b.bottom - h - (GAP * k) as i32 };
        unsafe { SetWindowPos(self.hwnd, Some(HWND_TOPMOST), (b.left + b.right - w) / 2, y, w, h, SWP_NOACTIVATE | SWP_SHOWWINDOW) }
    }

    fn row_at(&self, i: usize) -> R {
        let v = self.view();
        r(v.x, v.y + i as f32 * ROW - self.scroll, v.w, ROW)
    }

    /// The actions a row offers, from left to right.
    fn acts(&self, i: usize) -> Vec<(i32, &'static str, R)> {
        let bits = settings::get().search_actions;
        let one = [i].into();
        let rows = if self.sel.contains(&i) { &self.sel } else { &one };
        let v: Vec<&Act> = ACTS.iter().filter(|a| bits & a.bit != 0 && (a.bit != 1 || rows.iter().all(|&r| runs_as_admin(&self.items[r].0.path)))).collect();
        let b = self.row_at(i);
        let left = b.x + b.w - 8.0 - v.len() as f32 * BUTTON;
        v.iter().enumerate().map(|(n, a)| (a.bit, a.glyph, r(left + n as f32 * BUTTON, b.y + (ROW - BUTTON) / 2.0, BUTTON, BUTTON))).collect()
    }

    /// The row whose actions are shown.
    fn lit(&self) -> usize {
        match self.hover {
            Some(Zone::Row(i) | Zone::Act(i, _)) => i,
            _ => self.at,
        }
    }

    fn paint(&mut self) -> Result<()> {
        let light = ui::apps_light();
        let (ink, hover) = if light { (0xFF000000u32, 0x0F000000) } else { (0xFFFFFFFF, 0x16FFFFFF) };
        let soft = ink & 0xFFFFFF | 0x8C000000;
        let accent = ui::accent();
        let bright = (accent >> 16 & 255) * 3 + (accent >> 8 & 255) * 6 + (accent & 255); // of 2550
        let on_accent = if bright > 1500 { 0xFF000000 } else { 0xFFFFFFFF };
        let (view, head, k) = (self.view(), self.head(), ui::scale(self.hwnd));
        let first = (self.scroll / ROW) as usize;
        let end = (((self.scroll + view.h) / ROW).ceil() as usize).min(self.items.len());
        let lit = self.lit();
        let desks = with(|a| Ok(a.dirs.clone()));
        let rows: Vec<_> = if self.shows_list() { first..end } else { 0..0 }
            .map(|i| {
                let (item, by) = &self.items[i];
                let mut note = shell::kind_name(item.group);
                if self.recent {
                    note += &format!("  ·  {}", shell::when(item.stamp));
                } else if *by != By::Name && !desks.iter().any(|d| item.path.parent() == Some(d)) {
                    let dir = item.path.parent().unwrap_or(&item.path);
                    let short = desks.iter().find_map(|d| dir.strip_prefix(d).ok()).unwrap_or(dir);
                    note += &format!("  ·  {}", short.display());
                }
                if *by == By::Contents {
                    note = format!("{}  ·  {note}", settings::l("Có trong nội dung", "In the contents"));
                }
                let mut bold: Vec<(u32, u32)> = self.terms.iter().filter_map(|t| find(&item.name, t)).collect();
                bold.sort();
                (i, self.row_at(i), self.icons.get(&item.path, item.stamp, (28.0 * k).ceil() as i32), item.name.clone(), note, bold, if i == lit { self.acts(i) } else { vec![] })
            })
            .collect();
        let (thumb, button, inside, listed) = (self.thumb(), self.button(), self.contents, self.list);
        let (text, info, sel, over) = (self.text.clone(), self.info.clone(), self.sel.clone(), self.hover);
        let (w, h) = (self.width(), BOX + view.h + if self.shows_list() { 12.0 } else { 0.0 });
        self.surface.paint(w, h, |p| {
            p.glyph("\u{E721}", r(head.x + 14.0, head.y, 18.0, head.h), 15.0, 0xFF000000 | accent)?;
            let side = ui::measure(&info, 12.0, false, 300.0).0;
            p.line(&text, r(head.x + 44.0, head.y, head.w - 74.0 - side - button.w, head.h), 16.0, false, At::Left, ink, &[])?;
            if listed {
                let face = if inside { 0xFF000000 | accent } else if over == Some(Zone::Contents) { 0x30808080 } else { 0x18808080 };
                p.fill(button, button.h / 2.0, face)?;
                p.line(settings::l("Nội dung", "Contents"), button, 12.0, false, At::Middle, if inside { on_accent } else { ink }, &[])?;
            }
            p.line(&info, r(head.x + head.w - 16.0 - side - if listed { button.w + 4.0 } else { 0.0 }, head.y, side + 2.0, head.h), 12.0, false, At::Left, soft, &[])?;
            if rows.is_empty() {
                return Ok(());
            }
            p.clip(view, || {
                for (i, at, icon, name, note, bold, acts) in &rows {
                    let on = matches!(over, Some(Zone::Row(o) | Zone::Act(o, _)) if o == *i);
                    if sel.contains(i) {
                        p.fill(*at, 6.0, 0x46000000 | accent)?;
                    } else if on {
                        p.fill(*at, 6.0, hover)?;
                    }
                    if let Some(px) = icon {
                        p.image(px, r(at.x + 8.0, at.y + 12.0, 28.0, 28.0), 1.0)?;
                    }
                    let wide = at.w - 60.0 - acts.len() as f32 * BUTTON;
                    p.line(name, r(at.x + 48.0, at.y + 5.0, wide, 23.0), 15.0, false, At::Left, ink, bold)?;
                    p.line(note, r(at.x + 48.0, at.y + 27.0, wide, 18.0), 12.0, false, At::Left, soft, &[])?;
                    for (bit, glyph, b) in acts {
                        if over == Some(Zone::Act(*i, *bit)) {
                            p.fill(*b, 6.0, 0x28808080)?;
                        }
                        p.glyph(glyph, *b, 15.0, ink)?;
                    }
                }
                Ok(())
            })?;
            if let Some(t) = thumb {
                p.fill(t, 3.0, if light { 0x55000000 } else { 0x66FFFFFF })?;
            }
            Ok(())
        })
    }

    /// The scrollbar, as in the panels.
    fn thumb(&self) -> Option<R> {
        let (v, deep) = (self.view(), self.deepest());
        (deep > 0.0).then(|| {
            let h = (v.h * v.h / (v.h + deep)).max(24.0);
            r(v.x + v.w + 3.0, v.y + (v.h - h) * self.scroll / deep, 6.0, h)
        })
    }

    fn zone(&self, x: f32, y: f32) -> Option<Zone> {
        if self.button().has((x, y)) {
            return Some(Zone::Contents);
        }
        if !self.shows_list() || !self.view().has((x, y)) {
            return None;
        }
        let i = ((y - self.view().y + self.scroll) / ROW) as usize;
        if i >= self.items.len() {
            return None;
        }
        Some(self.acts(i).iter().find(|a| a.2.has((x, y))).map_or(Zone::Row(i), |a| Zone::Act(i, a.0)))
    }
}

/// Runs a menu or a drag without the search closing under it.
fn held(f: impl FnOnce(HWND)) {
    on(|s| Ok(s.hold = true));
    f(HWND(with(|a| Ok(a.hwnd.0 as isize)) as _));
    on(|s| {
        s.hold = false;
        s.keep_open();
        Ok(())
    });
}

fn click(x: f32, y: f32) {
    let zone = on(|s| {
        let z = s.zone(x, y);
        let same = matches!(z, Some(Zone::Row(i) | Zone::Act(i, _)) if s.pressed.is_some_and(|p| p.0 == i));
        s.pressed = None;
        Ok(z.filter(|z| same || *z == Zone::Contents))
    });
    let down = |k: VIRTUAL_KEY| unsafe { GetKeyState(k.0 as i32) } < 0;
    match zone {
        Some(Zone::Contents) => {
            on(|s| Ok(s.contents = !s.contents));
            look();
        }
        Some(Zone::Act(i, bit)) => run(bit, Some(i)),
        Some(Zone::Row(i)) if down(VK_CONTROL) => on(|s| {
            if !s.sel.remove(&i) || s.sel.is_empty() {
                s.sel.insert(i);
            }
            (s.at, s.anchor) = (i, i);
            s.paint()
        }),
        Some(Zone::Row(i)) if down(VK_SHIFT) => on(|s| {
            s.sel = (s.anchor.min(i)..=s.anchor.max(i)).collect();
            s.at = i;
            s.paint()
        }),
        Some(Zone::Row(i)) => {
            let p = on(|s| Ok(s.items[i].0.path.clone()));
            close();
            shell::open(vec![p]);
        }
        None => {}
    }
}

/// Selects a row unless it is one of several selected.
fn take(i: usize) {
    on(|s| {
        if !s.sel.contains(&i) {
            s.sel = [i].into();
        }
        (s.at, s.anchor) = (i, i);
        s.paint()
    });
}

fn right_click(x: f32, y: f32) {
    let Some(Zone::Row(i) | Zone::Act(i, _)) = on(|s| Ok(s.zone(x, y))) else { return };
    take(i);
    let paths = targets(None);
    let (one, two) = (paths[0].clone(), paths[0].clone());
    let more = vec![
        entry(settings::l("Mở vị trí file\tCtrl+Enter", "Open file location\tCtrl+Enter"), false, move || shell::show_in_folder(&one)).glyph("\u{E838}"),
        entry(settings::l("Mở trong Terminal\tCtrl+Shift+Enter", "Open in Terminal\tCtrl+Shift+Enter"), false, move || shell::terminal(&two)).glyph("\u{E756}"),
    ];
    held(|h| _ = menus::file_with(h, &paths, ui::mouse(), false, more, None));
    close();
}

unsafe extern "system" fn proc(hwnd: HWND, msg: u32, w: WPARAM, l: LPARAM) -> LRESULT {
    let k = ui::scale(hwnd);
    let (x, y) = ((l.0 & 0xFFFF) as i16 as f32 / k, ((l.0 >> 16) & 0xFFFF) as i16 as f32 / k);
    match msg {
        WM_MOUSEACTIVATE => return LRESULT(MA_NOACTIVATE as isize),
        ui::WM_ICON => on(|s| {
            s.icons.take();
            s.paint()
        }),
        WM_DEEP => _ = SetTimer(Some(hwnd), T_LOOK, 10, None),
        WM_CONTENTS => {
            let files = crate::desktop_files();
            on(|s| {
                let Some((asked, found)) = FOUND.lock().unwrap().take() else { return Ok(()) };
                if asked != s.asked {
                    return Ok(());
                }
                s.add_contents(found, files);
                s.fit()?;
                s.keep_open();
                s.paint()
            });
        }
        WM_GONE => {
            let left = on(|s| {
                s.items.retain(|i| i.0.path.symlink_metadata().is_ok());
                if s.items.is_empty() {
                    return Ok(false);
                }
                let at = s.at.min(s.items.len() - 1);
                (s.sel, s.at, s.anchor, s.hover) = ([at].into(), at, at, None);
                s.scroll = s.scroll.min(s.deepest());
                s.count();
                s.fit()?;
                s.keep_open();
                s.paint()?;
                Ok(true)
            });
            DEEP.lock().unwrap().0.retain(|i| i.path.symlink_metadata().is_ok());
            if !left {
                close();
            }
        }
        WM_TIMER if w.0 == T_CONTENTS => {
            let _ = KillTimer(Some(hwnd), w.0);
            ask_contents();
        }
        WM_TIMER => {
            let _ = KillTimer(Some(hwnd), w.0);
            if w.0 == T_LOOK {
                look();
            } else if on(|s| Ok(!s.hold)) {
                close();
            }
        }
        WM_LBUTTONDOWN => {
            tip::hide();
            on(|s| {
                s.grab = s.thumb().filter(|t| t.inset(-4.0, 0.0).has((x, y))).map(|_| (y, s.scroll));
                if let Some(Zone::Row(i) | Zone::Act(i, _)) = s.zone(x, y) {
                    s.pressed = Some((i, x, y));
                }
                Ok(())
            });
            SetCapture(hwnd);
        }
        WM_LBUTTONUP => {
            let _ = ReleaseCapture();
            if !on(|s| Ok(s.grab.take().is_some())) {
                click(x, y);
            }
        }
        WM_RBUTTONUP => right_click(x, y),
        WM_MOUSEMOVE => {
            let scrolled = on(|s| {
                let (Some((from, scroll)), Some(t)) = (s.grab.filter(|_| w.0 & 1 != 0), s.thumb()) else { return Ok(false) };
                let (v, deep) = (s.view(), s.deepest());
                s.scroll = (scroll + (y - from) * deep / (v.h - t.h)).clamp(0.0, deep);
                s.keep_open();
                s.paint()?;
                Ok(true)
            });
            if scrolled {
                return LRESULT(0);
            }
            let far = GetSystemMetrics(SM_CXDRAG) as f32;
            let pulled = on(|s| Ok(s.pressed.filter(|p| w.0 & 1 != 0 && ((x - p.1).abs() * k >= far || (y - p.2).abs() * k >= far))));
            if let Some((i, ..)) = pulled {
                on(|s| Ok(s.pressed = None));
                take(i);
                let paths = targets(None);
                held(|_| report("drag", drag::drag(hwnd, &paths, false, false, 48.0 * k, None).map(|d| d.1.end(End::Gone))));
                return LRESULT(0);
            }
            let mut t = TRACKMOUSEEVENT { cbSize: size_of::<TRACKMOUSEEVENT>() as u32, dwFlags: TME_LEAVE, hwndTrack: hwnd, dwHoverTime: 0 };
            let _ = TrackMouseEvent(&mut t);
            on(|s| {
                s.keep_open();
                let z = s.zone(x, y);
                match z {
                    Some(Zone::Row(i)) => tip::over(Some(&s.items[i].0), true),
                    Some(Zone::Act(i, bit)) => tip::over_button(format!("{i} {bit}"), act_name(bit)),
                    Some(Zone::Contents) => tip::over_button("contents".into(), settings::l("Tìm cả trong nội dung file (Word, Excel, PDF…)", "Search inside files, too (Word, Excel, PDF…)")),
                    None => tip::over(None, false),
                }
                if std::mem::replace(&mut s.hover, z) != z { s.paint() } else { Ok(()) }
            });
        }
        WM_MOUSELEAVE => on(|s| {
            tip::over(None, false);
            if s.hover.take().is_some() { s.paint() } else { Ok(()) }
        }),
        WM_MOUSEWHEEL => on(|s| {
            tip::hide();
            let up = (w.0 >> 16) as i16 as f32 / 120.0;
            s.scroll = (s.scroll - up * ROW * 2.0).clamp(0.0, s.deepest());
            s.hover = None;
            s.keep_open();
            s.paint()
        }),
        _ => return DefWindowProcW(hwnd, msg, w, l),
    }
    LRESULT(0)
}

/// For --check: window, matches.
pub fn text() -> String {
    on(|s| Ok(s.text.clone()))
}

pub fn state() -> Option<(HWND, usize)> {
    OPEN.with(|o| o.borrow().as_ref().map(|s| (s.hwnd, s.items.len())))
}

#[cfg(test)]
mod tests {
    #[test]
    fn finds_without_accents_and_case() {
        assert_eq!(super::find("Báo cáo TÀI chính.xlsx", "tai"), Some((8, 3)));
        assert_eq!(super::find("Đơn vị", "vi"), Some((4, 2)));
        assert_eq!(super::find("abc", "x"), None);
    }
}
