//! The popup of a taskbar stack, a bag, or a big desktop stack: grid, list or fan (FolderPopup.cs of the WPF version).
//! One is open at a time. Menus, drags and boxes run outside the borrow of OPEN, with `hold` set so they do not close it.
use crate::ghost::End;
use crate::{bag, desktop, drag, menus, prefs, quick, tip, rename, report, search, settings, shell::{self, Item}, taskbar, ui, ui::{entry, r, At, Icons, Paint, Surface, R}, with, Hit};
use std::{
    cell::RefCell,
    collections::HashSet,
    path::{Path, PathBuf},
    time::Instant,
};
use windows::{
    core::*,
    Win32::{
        Foundation::*,
        Graphics::{Dwm::DwmFlush, Gdi::*},
        System::Ole::RevokeDragDrop,
        UI::{Controls::WM_MOUSELEAVE, Input::KeyboardAndMouse::*, Shell::*, WindowsAndMessaging::*},
    },
};

const WM_SHUT: u32 = WM_APP + 2;
const WM_STEP: u32 = WM_APP + 3; // next picture of the opening
const WM_CHANGED: u32 = WM_APP + 4;
const T_TOP: usize = 1;
const T_CHANGED: usize = 2;
const T_BAR: usize = 3;
const T_RENAME: usize = 4;

const PAD: f32 = 10.0;
const HEAD: f32 = 42.0; // header with the gap under it
const LIST: (f32, f32, f32) = (340.0, 34.0, 24.0); // width, row, icon
const FAN: usize = 10; // items at most
const STEP: f32 = 58.0;
const FAN_ICON: f32 = 48.0;
const RADIUS: f32 = 1600.0;
const ROOM: f32 = 300.0; // for the names

#[derive(Clone, Copy, PartialEq)]
enum Kind {
    Folder,
    Bag,
    Group(usize), // a desktop stack
}

#[derive(Clone, Copy, PartialEq)]
enum Edge {
    Bottom,
    Top,
    Left,
    Right,
}

#[derive(Clone, Copy, PartialEq, Debug)]
enum Btn {
    Back,
    Title,
    Search,
    Settings,
    Sort,
    All,
    View,
    Explorer, // a bag: clear all
    Bar,      // undo, or OK
}

#[derive(Clone, Copy, PartialEq, Debug)]
enum Zone {
    Item(usize),
    Remove(usize), // the x of an item in a bag
    Button(Btn),
    Thumb,
}

struct Panel {
    hwnd: HWND,
    surface: Surface,
    icons: Icons,
    kind: Kind,
    home: PathBuf, // the stack's folder
    dir: PathBuf,  // the folder shown: that one or one inside it
    paths: Vec<PathBuf>, // Group
    items: Vec<Item>,    // shown
    count: usize,        // without the filter
    more: usize,         // left out of a fan
    fan: bool,
    mirror: bool, // names on the right of the fan
    filter: String,
    searching: bool,
    sel: HashSet<PathBuf>,
    anchor: Option<usize>,
    focus: Option<usize>,
    new: HashSet<PathBuf>, // get a dot
    scroll: f32,
    size: (f32, f32),
    light: bool,
    edge: Edge,
    at: POINT, // the taskbar button
    tile: RECT, // Group
    place: POINT,
    hover: Option<Zone>,
    pressed: Option<Zone>,
    down: (f32, f32, f32), // and the scroll then
    drop_on: Option<usize>,
    hold: bool,
    dragging: bool,
    dropped_inside: bool,
    closing: bool,
    was_front: bool,
    ticks: u32,
    undo: Option<(Vec<PathBuf>, usize)>, // the bag before items were taken out, how many
    gone: usize,
    started: Option<Instant>, // the opening is running
    rename: bool,             // the focused item, once it is open
    watched: Vec<u32>,
}

thread_local! {
    static OPEN: RefCell<Option<Panel>> = const { RefCell::new(None) };
    static CLOSED: RefCell<Option<(PathBuf, Instant)>> = const { RefCell::new(None) }; // by a click on the taskbar
}

/// Runs f on the open panel. An error is logged and closes it.
fn on<T: Default>(f: impl FnOnce(&mut Panel) -> Result<T>) -> T {
    let res = OPEN.with(|o| match o.try_borrow_mut() {
        Ok(mut o) => o.as_mut().map_or(Ok(T::default()), f),
        Err(_) => Ok(T::default()),
    });
    res.unwrap_or_else(|e| {
        report("panel", Err(e));
        close_all();
        T::default()
    })
}

fn key_down(k: VIRTUAL_KEY) -> bool {
    unsafe { GetKeyState(k.0 as i32) < 0 }
}

// ---- open and close ----

pub fn group_open() -> Option<usize> {
    OPEN.with(|o| match o.try_borrow().ok()?.as_ref()? {
        Panel { kind: Kind::Group(k), closing: false, .. } => Some(*k),
        _ => None,
    })
}

fn is_open(folder: &Path) -> bool {
    OPEN.with(|o| o.borrow().as_ref().is_some_and(|p| !p.closing && !matches!(p.kind, Kind::Group(_)) && bag::same(&p.home, folder)))
}

/// A click on a stack's taskbar button.
pub fn toggle(folder: &Path) {
    if is_open(folder) {
        return close_all();
    }
    // The click has closed it already, just before this message. Counts once: the next click opens again.
    let just = CLOSED.with(|c| c.borrow_mut().take()).is_some_and(|(f, t)| bag::same(&f, folder) && t.elapsed().as_millis() < 1000);
    if !just {
        show(folder);
    }
}

/// Never closes it: for files held over the button.
pub fn open(folder: &Path) {
    if !is_open(folder) {
        show(folder);
    }
}

fn show(folder: &Path) {
    if !folder.is_dir() {
        return menus::tell(&format!("{}\n{}", settings::l("Không tìm thấy thư mục:", "Folder not found:"), folder.display()));
    }
    let new = taskbar::opened(folder);
    let mut at = ui::mouse();
    let inside = |p: POINT| {
        let w = ui::monitor(p);
        p.x >= w.left && p.x < w.right && p.y >= w.top && p.y < w.bottom
    };
    if inside(at) {
        // Not a click on the taskbar (Win+number, the tray menu): next to the button itself.
        if let Some(b) = taskbar::button_place(folder) {
            at = POINT { x: (b.left + b.right) / 2, y: (b.top + b.bottom) / 2 };
        }
    }
    let w = ui::monitor(at);
    let edge = if at.y >= w.bottom { Edge::Bottom } else if at.y < w.top { Edge::Top } else if at.x < w.left { Edge::Left } else if at.x >= w.right { Edge::Right } else { Edge::Bottom };
    let kind = if bag::is(folder) { Kind::Bag } else { Kind::Folder };
    report("panel", start(kind, folder.into(), vec![], new, at, edge, RECT::default(), None, false));
}

/// A desktop stack as a panel beside its tile.
pub fn group(k: usize, paths: Vec<PathBuf>, tile: RECT, on_left: bool, select: Option<&Path>, rename: bool) {
    let at = POINT { x: (tile.left + tile.right) / 2, y: (tile.top + tile.bottom) / 2 };
    let home = with(|a| Ok(a.dirs.first().cloned())).unwrap_or_default();
    report("panel", start(Kind::Group(k), home, paths, HashSet::new(), at, if on_left { Edge::Left } else { Edge::Right }, tile, select, rename));
}

/// The desktop has other files now.
pub fn update_group(paths: Vec<PathBuf>) {
    let empty = paths.is_empty();
    on(|p| {
        if p.paths == paths {
            return Ok(());
        }
        p.paths = paths;
        p.refresh()
    });
    if empty {
        close_all();
    }
}

pub fn settings_changed() {
    on(|p| p.refresh());
}

pub fn close_all() {
    let Some(p) = OPEN.with(|o| o.try_borrow_mut().ok().and_then(|mut o| o.take())) else { return };
    tip::hide();
    quick::close();
    shell::unwatch(&p.watched);
    unsafe {
        let _ = RevokeDragDrop(p.hwnd);
        let _ = DestroyWindow(p.hwnd);
    }
    if let Kind::Group(k) = p.kind {
        with(|a| {
            if a.cursor == Some(Hit::Stack(k)) {
                a.cursor = None;
                a.paint()?;
            }
            Ok(())
        });
    }
}

#[allow(clippy::too_many_arguments)]
fn start(kind: Kind, home: PathBuf, paths: Vec<PathBuf>, new: HashSet<PathBuf>, at: POINT, edge: Edge, tile: RECT, select: Option<&Path>, rename: bool) -> Result<()> {
    close_all();
    let title = if kind == Kind::Bag { bag::name_of(&home) } else { home.file_name().unwrap_or_default().to_string_lossy().into_owned() };
    let work = ui::monitor(at);
    let inside = POINT { x: at.x.clamp(work.left, work.right - 1), y: at.y.clamp(work.top, work.bottom - 1) };
    let hwnd = ui::window(w!("StacksRustPanel"), &title, WS_EX_TOOLWINDOW | WS_EX_TOPMOST, WS_POPUP, inside, proc)?;
    let light = ui::taskbar_light();
    let made = (|| {
        let mut p = Panel {
            hwnd, surface: Surface::new(hwnd)?, icons: Icons::new(hwnd), kind, dir: home.clone(), home, paths,
            items: vec![], count: 0, more: 0, fan: false, mirror: false, filter: String::new(), searching: false,
            sel: HashSet::new(), anchor: None, focus: None, new, scroll: 0.0, size: (0.0, 0.0), light, edge, at, tile,
            place: POINT::default(), hover: None, pressed: None, down: (0.0, 0.0, 0.0), drop_on: None, hold: false, dragging: false, dropped_inside: false,
            closing: false, was_front: false, ticks: 0, undo: None, gone: 0, started: Some(Instant::now()), rename, watched: vec![],
        };
        p.read();
        p.choose_fan();
        if !p.fan {
            ui::acrylic(hwnd, light, if matches!(p.kind, Kind::Group(_)) { ui::menu_tint(light) } else { ui::taskbar_tint(light) });
        }
        if let Some(i) = select.and_then(|s| p.items.iter().position(|i| i.path == s)) {
            p.pick(i);
        }
        p.fit()?;
        if let Some(i) = p.focus {
            p.into_view(i);
        }
        p.paint()?;
        p.watch();
        Ok(p)
    })();
    let p: Panel = match made {
        Ok(p) => p,
        Err(e) => {
            let _ = unsafe { DestroyWindow(hwnd) };
            return Err(e);
        }
    };
    let (fan, place) = (p.fan, p.offset(0.0));
    p.surface.fade_in(if fan { 1 } else { settings::get().anim_ms * 140 / 250 })?;
    OPEN.with(|o| *o.borrow_mut() = Some(p));
    drag::accept_drops(hwnd, &DROPS)?;
    unsafe {
        let _ = SetWindowPos(hwnd, Some(HWND_TOPMOST), place.x, place.y, 0, 0, SWP_NOSIZE | SWP_NOACTIVATE | SWP_SHOWWINDOW);
        ui::to_front(hwnd);
        let _ = PostMessageW(Some(hwnd), WM_STEP, WPARAM(0), LPARAM(0));
        SetTimer(Some(hwnd), T_TOP, 250, None);
    }
    Ok(())
}

impl Panel {
    // ---- content ----

    fn watch(&mut self) {
        shell::unwatch(&std::mem::take(&mut self.watched));
        if self.kind == Kind::Folder {
            self.watched = shell::watch(self.hwnd, std::slice::from_ref(&self.dir), WM_CHANGED);
        }
    }

    fn read(&mut self) {
        let s = settings::get();
        let mut v = match self.kind {
            Kind::Group(_) => {
                let mut v: Vec<Item> = self.paths.iter().map(|p| Item::of(p.clone())).filter(|i| !i.gone).collect();
                crate::pins::first(&mut v);
                v
            }
            Kind::Bag => {
                let (live, gone) = bag::load(&self.home);
                if !gone.is_empty() {
                    bag::save(&self.home, &live);
                    self.gone += gone.len();
                    unsafe { SetTimer(Some(self.hwnd), T_BAR, 8000, None) };
                }
                let mut v: Vec<Item> = live.into_iter().map(Item::of).collect();
                if s.bag_sort_by >= 0 {
                    shell::sort(&mut v, s.bag_sort_by, s.bag_sort_desc);
                } else if s.bag_sort_desc {
                    v.reverse();
                }
                v
            }
            Kind::Folder => {
                let mut v = shell::items(std::slice::from_ref(&self.dir)).unwrap_or_default();
                shell::sort(&mut v, s.stack_sort_by, s.stack_sort_desc);
                crate::pins::first(&mut v);
                v
            }
        };
        self.count = v.len();
        if !self.filter.is_empty() {
            v.retain(|i| search::find(&i.name, &self.filter).is_some());
        }
        self.items = v;
    }

    /// Reads again and keeps what can be kept: selection, scrolling, place.
    fn refresh(&mut self) -> Result<()> {
        let focus = self.focus.and_then(|i| self.items.get(i)).map(|i| i.path.clone());
        self.read();
        if self.fan {
            self.items.truncate(self.fan_fit());
            self.more = self.count - self.items.len();
        }
        let find = |p: &PathBuf| self.items.iter().position(|i| i.path == *p);
        self.focus = focus.as_ref().and_then(find);
        self.anchor = self.focus;
        self.sel.retain(|p| self.items.iter().any(|i| i.path == *p));
        (self.hover, self.pressed) = (None, None);
        self.fit()?;
        if self.started.is_none() {
            unsafe { SetWindowPos(self.hwnd, None, self.place.x, self.place.y, 0, 0, SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE)? };
        }
        self.paint()
    }

    fn go(&mut self, dir: PathBuf) -> Result<()> {
        self.dir = dir;
        self.filter.clear();
        (self.searching, self.scroll, self.focus) = (false, 0.0, None);
        self.sel.clear();
        self.watch();
        self.refresh()
    }

    fn inside(&self) -> bool {
        !bag::same(&self.dir, &self.home)
    }

    /// Folders in a stack open in place; in a bag or desktop stack they open in Explorer.
    fn enters(&self, i: usize) -> bool {
        self.kind == Kind::Folder && !self.fan && self.items[i].dir()
    }

    // ---- sizes ----

    fn fan_fit(&self) -> usize {
        let w = ui::monitor(self.at);
        let fit = ((w.bottom - w.top) as f32 / (STEP * ui::scale(self.hwnd))) as i32 - 2;
        fit.clamp(1, FAN as i32) as usize
    }

    fn choose_fan(&mut self) {
        let layout = settings::get().stack_layout;
        self.fan = self.kind == Kind::Folder && self.edge == Edge::Bottom && !self.items.is_empty() && (layout == 0 && self.items.len() <= FAN || layout == 2);
        if self.fan {
            self.items.truncate(self.fan_fit());
            self.more = self.count - self.items.len();
            let w = ui::monitor(self.at);
            self.mirror = ((self.at.x - w.left) as f32) < (ROOM + FAN_ICON / 2.0) * ui::scale(self.hwnd);
        }
    }

    fn cols(&self) -> usize {
        let s = settings::get();
        if s.stack_list {
            1
        } else if s.stack_cols > 0 {
            (s.stack_cols as usize).min(self.count.max(3))
        } else {
            ((self.count as f32).sqrt().ceil() as usize).clamp(3, 6)
        }
    }

    /// Width and height of an item.
    fn cell(&self) -> (f32, f32) {
        let s = settings::get();
        if s.stack_list {
            return (LIST.0, LIST.1);
        }
        let w = (s.stack_icon as f32 + 36.0).max(76.0);
        (w.max((LIST.0 / self.cols() as f32).floor()), s.stack_icon as f32 + 44.0) // room for the header's buttons
    }

    fn rows(&self) -> usize {
        self.items.len().div_ceil(self.cols())
    }

    /// Where the items are shown.
    fn view(&self) -> R {
        let s = settings::get();
        let (w, h) = self.cell();
        let most = if s.stack_list { 12.5 } else if s.stack_rows > 0.0 { s.stack_rows } else { 4.5 }; // half a row: there is more
        let work = ui::monitor(self.at);
        let room = (work.bottom - work.top) as f32 / ui::scale(self.hwnd) - 2.0 * PAD - HEAD - 60.0;
        let high = if self.items.is_empty() { 60.0 } else { ((self.rows() as f32).min(most) * h).min(room) };
        r(PAD, PAD + HEAD, w * self.cols() as f32, high)
    }

    fn deepest(&self) -> f32 {
        (self.rows() as f32 * self.cell().1 - self.view().h).max(0.0)
    }

    fn has_bar(&self) -> bool {
        self.undo.is_some() || self.gone > 0
    }

    fn item_at(&self, i: usize) -> R {
        let (v, (w, h), cols) = (self.view(), self.cell(), self.cols());
        r(v.x + (i % cols) as f32 * w, v.y + (i / cols) as f32 * h - self.scroll, w, h)
    }

    fn thumb(&self) -> Option<R> {
        let (v, deep) = (self.view(), self.deepest());
        (deep > 0.0 && !self.items.is_empty()).then(|| {
            let all = v.h + deep;
            let h = (v.h * v.h / all).max(24.0);
            r(v.x + v.w + 1.0, v.y + (v.h - h) * self.scroll / deep, 6.0, h)
        })
    }

    /// Size of the window and where it goes.
    fn fit(&mut self) -> Result<()> {
        let k = ui::scale(self.hwnd);
        let work = ui::monitor(self.at);
        self.scroll = self.scroll.clamp(0.0, self.deepest());
        self.size = if self.fan {
            let n = self.items.len() + 1;
            (ROOM + FAN_ICON + lean(n - 1) + if self.mirror { 12.0 } else { 24.0 }, n as f32 * STEP + 40.0)
        } else {
            let v = self.view();
            (v.w + 2.0 * PAD, v.y + v.h + if self.has_bar() { 34.0 } else { 0.0 } + PAD)
        };
        let (w, h) = ((self.size.0 * k).round() as i32, (self.size.1 * k).round() as i32);
        let gap = if self.fan { 0 } else { (8.0 * k) as i32 };
        let (mut x, mut y) = (self.at.x - w / 2, self.at.y - h / 2);
        if self.fan {
            x = self.at.x - (self.fan_x() * k) as i32;
        }
        match self.kind {
            Kind::Group(_) => {
                // Beside the tile, level with its top; on the other side when there is no room.
                let (left, right) = (self.tile.left - w - gap, self.tile.right + gap);
                let fits = (left >= work.left, right + w <= work.right);
                let tiles_left = with(|a| Ok(a.set.align_left));
                self.edge = if tiles_left && fits.1 || !fits.0 { Edge::Left } else { Edge::Right };
                x = if self.edge == Edge::Left { right } else { left };
                y = self.tile.top;
            }
            _ => match self.edge {
                Edge::Bottom => y = work.bottom - h - gap,
                Edge::Top => y = work.top + gap,
                Edge::Left => x = work.left + gap,
                Edge::Right => x = work.right - w - gap,
            },
        }
        self.place = POINT { x: x.min(work.right - w).max(work.left), y: y.min(work.bottom - h).max(work.top) };
        unsafe { SetWindowPos(self.hwnd, None, 0, 0, w, h, SWP_NOMOVE | SWP_NOZORDER | SWP_NOACTIVATE) }
    }

    /// The window's place while it slides out of the taskbar; t from 0 to 1.
    fn offset(&self, t: f32) -> POINT {
        let d = if self.fan { 0 } else { (24.0 * ui::scale(self.hwnd) * (1.0 - t).powi(4)).round() as i32 };
        let (dx, dy) = match self.edge {
            Edge::Bottom => (0, d),
            Edge::Top => (0, -d),
            Edge::Left => (-d, 0),
            Edge::Right => (d, 0),
        };
        POINT { x: self.place.x + dx, y: self.place.y + dy }
    }

    // ---- fan ----

    /// Middle of the lowest icon.
    fn fan_x(&self) -> f32 {
        if self.mirror { 12.0 + FAN_ICON / 2.0 } else { ROOM + FAN_ICON / 2.0 }
    }

    /// Middle of row i's icon, and how far the row is turned (degrees).
    fn fan_row(&self, i: usize) -> ((f32, f32), f32) {
        let rise = (i + 1) as f32 * STEP;
        ((self.fan_x() + lean(i), self.size.1 - rise + FAN_ICON / 2.0), (rise / RADIUS).asin().to_degrees() * 0.6)
    }

    fn fan_name(&self, i: usize) -> String {
        match self.items.get(i) {
            Some(i) => i.name.clone(),
            None if self.more > 0 => format!("{} (+{})", settings::l("Mở trong Explorer", "Open in Explorer"), self.more),
            None => settings::l("Mở trong Explorer", "Open in Explorer").into(),
        }
    }

    /// The name's box, before the row is turned.
    fn fan_label(&self, i: usize) -> R {
        let ((x, y), _) = self.fan_row(i);
        let w = ui::measure(&self.fan_name(i), 13.0, false, 2000.0).0.min(ROOM - 80.0) + 19.0;
        r(if self.mirror { x + FAN_ICON / 2.0 + 10.0 } else { x - FAN_ICON / 2.0 - 10.0 - w }, y - 13.0, w, 26.0)
    }

    fn paint_fan(&mut self) -> Result<()> {
        let speed = settings::get().anim_ms as f32 / 250.0;
        let passed = self.started.map_or(f32::MAX, |s| s.elapsed().as_secs_f32() * 1000.0);
        let k = ui::scale(self.hwnd);
        let n = self.items.len();
        let icons: Vec<_> = self.items.iter().map(|i| self.icons.get(&i.path, i.stamp, (FAN_ICON * k).ceil() as i32)).collect();
        let rows: Vec<_> = (0..=n).map(|i| (self.fan_row(i), self.fan_label(i), self.fan_name(i))).collect();
        let mark = |i: usize| match self.items.get(i) {
            _ if self.drop_on == Some(i) => 0xF20A5FD6,
            Some(_) if self.hover == Some(Zone::Item(i)) => 0xF20A5FD6,
            None if self.hover == Some(Zone::Button(Btn::Explorer)) => 0xF20A5FD6,
            Some(x) if self.sel.contains(&x.path) => 0xF2004CA8,
            _ => 0xD9282828,
        };
        let badge = settings::get().badge();
        let new = &self.new;
        let items = &self.items;
        self.surface.paint(self.size.0, self.size.1, |p| {
            for (i, (((x, y), angle), label, name)) in rows.iter().enumerate() {
                let t = (passed / ((170.0 + i as f32 * 18.0) * speed)).min(1.0);
                let rise = (i + 1) as f32 * STEP - STEP / 2.0;
                p.turned(*angle, (*x, *y), rise * (1.0 - t).powi(4), t, || {
                    p.fill(*label, 6.0, mark(i))?;
                    p.line(name, label.inset(9.0, 0.0), 13.0, false, At::Left, 0xFFFFFFFF, &[])?;
                    let b = r(x - FAN_ICON / 2.0, y - FAN_ICON / 2.0, FAN_ICON, FAN_ICON);
                    if i == n {
                        p.fill(b, FAN_ICON / 2.0, 0xE63A3A3A)?;
                        return p.glyph("\u{E8A7}", b, 20.0, 0xFFFFFFFF);
                    }
                    if let Some(px) = &icons[i] {
                        p.image(px, b, 1.0)?;
                    }
                    if items[i].pinned {
                        pin(p, b)?;
                    }
                    if new.contains(&items[i].path) { dot(p, b, badge) } else { Ok(()) }
                })?;
            }
            Ok(())
        })
    }

    // ---- grid and list ----

    fn title(&self) -> String {
        let l = settings::l;
        let t = match self.kind {
            _ if !self.filter.is_empty() => return format!("🔍 {}", self.filter),
            _ if self.searching => return l("🔍 Gõ tên để tìm…", "🔍 Type a name to search…").into(),
            Kind::Group(k) => format!("{} · {}", shell::kind_name(k), self.count),
            Kind::Bag => bag::name_of(&self.home),
            Kind::Folder => self.dir.file_name().unwrap_or(self.dir.as_os_str()).to_string_lossy().into_owned(),
        };
        if self.sel.is_empty() { t } else { format!("{t} · {} {}", self.sel.len(), l("đã chọn", "selected")) }
    }

    fn explorer_text(&self) -> &'static str {
        match (self.kind == Kind::Bag, settings::get().english) {
            (true, true) => "Clear all",
            (true, false) => "Xoá hết",
            (false, true) => "Open in Explorer",
            (false, false) => "Mở trong Explorer",
        }
    }

    /// The header from right to left, then what is left of it for the title.
    fn buttons(&self) -> Vec<(Btn, R)> {
        let mut right = self.size.0 - PAD;
        let mut v = Vec::new();
        let mut add = |b: Btn, w: f32| {
            right -= w;
            v.push((b, r(right, PAD, w, 30.0)));
        };
        if !matches!(self.kind, Kind::Group(_)) {
            add(Btn::Explorer, ui::measure(self.explorer_text(), 12.0, false, 400.0).0 + 34.0);
        }
        for b in [Btn::Search, Btn::Settings, Btn::Sort] {
            add(b, 28.0);
        }
        if self.kind == Kind::Bag && !self.items.is_empty() {
            add(Btn::All, 28.0);
        }
        add(Btn::View, 28.0);
        let mut left = PAD;
        if self.inside() {
            v.push((Btn::Back, r(left, PAD, 28.0, 30.0)));
            left += 30.0;
        }
        v.push((Btn::Title, r(left, PAD, right - left - 4.0, 30.0)));
        if self.has_bar() {
            v.push((Btn::Bar, r(self.size.0 - PAD - 90.0, self.size.1 - PAD - 28.0, 90.0, 28.0)));
        }
        v
    }

    fn paint(&mut self) -> Result<()> {
        if self.fan {
            return self.paint_fan();
        }
        let s = settings::get();
        let k = ui::scale(self.hwnd);
        let (view, list, size) = (self.view(), s.stack_list, if s.stack_list { LIST.2 } else { s.stack_icon as f32 });
        let (ink, hover, chosen) = if self.light { (0xFF1A1A1A, 0x14000000, 0x400078D4) } else { (0xFFFFFFFFu32, 0x1CFFFFFF, 0x660078D4) };
        let faint = ink & 0xFFFFFF | 0xB3000000;
        let first = (self.scroll / self.cell().1) as usize * self.cols();
        let end = (((self.scroll + view.h) / self.cell().1).ceil() as usize * self.cols()).min(self.items.len());
        let cells: Vec<_> = (first..end).map(|i| (i, self.item_at(i), self.icons.get(&self.items[i].path, self.items[i].stamp, (size * k).ceil() as i32))).collect();
        let (title, buttons, thumb) = (self.title(), self.buttons(), self.thumb());
        let bar = match (&self.undo, self.gone) {
            (Some((_, n)), _) => Some((if s.english { format!("Took {n} item(s) out of the bag") } else { format!("Đã bỏ {n} mục khỏi bag") }, s.l("Hoàn tác", "Undo"))),
            (None, 1..) => Some((if s.english { format!("{} item(s) are gone (deleted or moved)", self.gone) } else { format!("{} mục không còn (đã bị xoá hoặc chuyển đi)", self.gone) }, "OK")),
            _ => None,
        };
        let text = self.explorer_text();
        let me = &*self as *const Panel;
        let me = unsafe { &*me }; // read only while the surface, a field of its own, is painted
        self.surface.paint(self.size.0, self.size.1, |p| {
            for (b, at) in &buttons {
                if me.hover == Some(Zone::Button(*b)) && *b != Btn::Title {
                    p.fill(*at, 4.0, hover)?;
                }
                match b {
                    Btn::Title => p.line(&title, r(at.x + 6.0, at.y, at.w - 6.0, at.h), 15.0, true, At::Left, ink, &[])?,
                    Btn::Explorer => {
                        p.line(text, r(at.x + 8.0, at.y, at.w - 30.0, at.h), 12.0, false, At::Left, ink, &[])?;
                        p.glyph(if me.kind == Kind::Bag { "\u{E74D}" } else { "\u{E8A7}" }, r(at.x + at.w - 24.0, at.y, 18.0, at.h), 12.0, ink)?;
                    }
                    Btn::Bar => p.line(bar.as_ref().map_or("", |b| b.1), *at, 12.0, true, At::Middle, 0xFF000000 | if me.light { 0x005FB8 } else { 0x60CDFF }, &[])?,
                    _ => p.glyph(match b {
                        Btn::Back => "\u{E72B}",
                        Btn::Search => "\u{E721}",
                        Btn::Settings => "\u{E713}",
                        Btn::Sort => "\u{E8CB}",
                        Btn::All => "\u{E8B3}",
                        _ if list => "\u{F0E2}",
                        _ => "\u{E8FD}",
                    }, *at, 13.0, ink)?,
                }
            }
            if let Some((t, _)) = &bar {
                p.line(t, r(PAD + 6.0, me.size.1 - PAD - 28.0, me.size.0 - 2.0 * PAD - 104.0, 28.0), 12.0, false, At::Left, faint, &[])?;
            }
            if me.items.is_empty() {
                let t = match me.kind {
                    _ if !me.filter.is_empty() => s.l("Không thấy", "No match"),
                    Kind::Bag => s.l("Bag trống: kéo file thả vào đây", "The bag is empty: drop files here"),
                    _ => s.l("Thư mục trống", "Empty folder"),
                };
                return p.line(t, r(view.x + 8.0, view.y, view.w - 16.0, view.h), 13.0, false, At::Left, faint, &[]);
            }
            if let Some(t) = thumb {
                p.fill(t, 3.0, if me.light { 0x55000000 } else { 0x66FFFFFF })?;
            }
            p.clip(view, || {
                for (i, at, icon) in &cells {
                    let item = &me.items[*i];
                    let on = matches!(me.hover, Some(Zone::Item(h) | Zone::Remove(h)) if h == *i) || me.drop_on == Some(*i);
                    if me.sel.contains(&item.path) {
                        p.fill(at.inset(1.0, 1.0), 5.0, chosen)?;
                    }
                    if on {
                        p.fill(at.inset(1.0, 1.0), 5.0, hover)?;
                    }
                    let alpha = if item.gone { 0.45 } else { 1.0 };
                    let color = if item.gone { ink & 0xFFFFFF | 0x73000000 } else { ink };
                    let b = if list { r(at.x + 6.0, at.y + (at.h - size) / 2.0, size, size) } else { r(at.x + (at.w - size) / 2.0, at.y + 6.0, size, size) };
                    if let Some(px) = icon {
                        p.image(px, b, alpha)?;
                    }
                    if me.new.contains(&item.path) {
                        dot(p, b, s.badge())?;
                    }
                    if item.pinned {
                        pin(p, b)?;
                    }
                    if list {
                        p.line(&item.name, r(b.x + size + 10.0, at.y, at.w - size - 24.0, at.h), 13.0, false, At::Left, color, &[])?;
                    } else {
                        // Two lines; one that is longer gets its dots on the second.
                        let place = r(at.x + 4.0, b.y + size + 4.0, at.w - 8.0, 32.5);
                        p.block(&item.name, place, 12.0, At::Middle, color)?;
                    }
                    if on && me.kind == Kind::Bag && me.drop_on.is_none() {
                        let x = remove_at(*at, list);
                        p.fill(x, 9.0, if me.light { 0xE6F2F2F2 } else { 0xE6454545 })?;
                        p.glyph("\u{E711}", x, 9.0, ink)?;
                    }
                }
                Ok(())
            })
        })
    }

    // ---- mouse and selection ----

    fn zone(&self, x: f32, y: f32) -> Option<Zone> {
        if self.fan {
            return (0..=self.items.len()).find(|&i| {
                // The point turned back, instead of the row.
                let ((cx, cy), angle) = self.fan_row(i);
                let (sin, cos) = (-angle).to_radians().sin_cos();
                let p = (cx + (x - cx) * cos - (y - cy) * sin, cy + (x - cx) * sin + (y - cy) * cos);
                let l = self.fan_label(i);
                r(cx - FAN_ICON / 2.0, cy - FAN_ICON / 2.0, FAN_ICON, FAN_ICON).has(p) || r(l.x - 10.0, l.y, l.w + 20.0, l.h).has(p)
            }).map(|i| if i == self.items.len() { Zone::Button(Btn::Explorer) } else { Zone::Item(i) });
        }
        if let Some((b, _)) = self.buttons().into_iter().find(|b| b.1.has((x, y))) {
            return Some(Zone::Button(b));
        }
        if self.thumb().is_some_and(|t| t.inset(-4.0, 0.0).has((x, y))) {
            return Some(Zone::Thumb);
        }
        if !self.view().has((x, y)) {
            return None;
        }
        let i = (0..self.items.len()).find(|&i| self.item_at(i).has((x, y)))?;
        let x_button = self.kind == Kind::Bag && remove_at(self.item_at(i), settings::get().stack_list).has((x, y));
        Some(if x_button { Zone::Remove(i) } else { Zone::Item(i) })
    }

    fn pick(&mut self, i: usize) {
        self.sel = [self.items[i].path.clone()].into();
        (self.focus, self.anchor) = (Some(i), Some(i));
    }

    fn range_to(&mut self, i: usize) {
        let a = self.anchor.unwrap_or(i);
        self.sel.extend(self.items[a.min(i)..=a.max(i)].iter().map(|x| x.path.clone()));
        self.focus = Some(i);
    }

    fn chosen(&self) -> Vec<PathBuf> {
        self.items.iter().filter(|i| self.sel.contains(&i.path)).map(|i| i.path.clone()).collect()
    }

    fn into_view(&mut self, i: usize) {
        if !self.fan {
            let (v, c) = (self.view(), self.item_at(i));
            let by = if c.y < v.y { c.y - v.y } else { (c.y + c.h - v.y - v.h).max(0.0) };
            self.scroll = (self.scroll + by).clamp(0.0, self.deepest());
        }
    }

    fn step(&mut self, by: isize, range: bool) -> Result<()> {
        if self.items.is_empty() || by == 0 {
            return Ok(());
        }
        let last = self.items.len() - 1;
        let i = match self.focus {
            None if by > 0 => 0,
            None => last,
            Some(i) => i.saturating_add_signed(by).min(last),
        };
        if range && self.anchor.is_some() {
            self.sel.clear();
            self.range_to(i);
        } else {
            self.pick(i);
        }
        self.into_view(i);
        self.paint()
    }

    /// On release: what is to be done outside the borrow.
    fn click(&mut self, x: f32, y: f32) -> Result<Act> {
        let zone = self.zone(x, y);
        if self.pressed.take() != zone {
            return Ok(Act::Nothing);
        }
        match zone {
            None if self.fan => return Ok(Act::Close),
            None => self.sel.clear(),
            Some(Zone::Thumb) => {}
            Some(Zone::Button(b)) => return Ok(Act::Button(b)),
            Some(Zone::Remove(i)) => return Ok(Act::TakeOut(vec![self.items[i].path.clone()])),
            Some(Zone::Item(i)) => {
                let (ctrl, shift) = (key_down(VK_CONTROL), key_down(VK_SHIFT));
                if shift && self.anchor.is_some() {
                    if !ctrl {
                        self.sel.clear();
                    }
                    self.range_to(i);
                } else if ctrl || shift {
                    let p = self.items[i].path.clone();
                    if !self.sel.remove(&p) {
                        self.sel.insert(p);
                    }
                    (self.focus, self.anchor) = (Some(i), Some(i));
                } else if self.enters(i) {
                    let dir = self.items[i].path.clone();
                    return self.go(dir).map(|_| Act::Nothing);
                } else {
                    return Ok(Act::Open(vec![self.items[i].path.clone()]));
                }
            }
        }
        self.paint()?;
        Ok(Act::Nothing)
    }

    fn take_out(&mut self, paths: &[PathBuf]) -> Result<()> {
        let (mut list, _) = bag::load(&self.home);
        let before = list.clone();
        list.retain(|p| !paths.contains(p));
        // Several in a row: one undo brings all of them back.
        let n = self.undo.as_ref().map_or(0, |u| u.1) + before.len() - list.len();
        self.undo = Some((self.undo.take().map_or(before, |u| u.0), n));
        bag::save(&self.home, &list);
        unsafe { SetTimer(Some(self.hwnd), T_BAR, 6000, None) };
        self.refresh()
    }
}

#[derive(Default)]
enum Act {
    #[default]
    Nothing,
    Close,
    Open(Vec<PathBuf>),
    Button(Btn),
    TakeOut(Vec<PathBuf>),
}

/// How far the arc has leaned to the right at row i.
fn lean(i: usize) -> f32 {
    let y = (i + 1) as f32 * STEP;
    RADIUS - (RADIUS * RADIUS - y * y).sqrt()
}

fn remove_at(cell: R, list: bool) -> R {
    r(cell.x + cell.w - 22.0, if list { cell.y + (cell.h - 18.0) / 2.0 } else { cell.y + 4.0 }, 18.0, 18.0)
}

/// On an icon whose file is new.
fn dot(p: &Paint, icon: R, color: u32) -> Result<()> {
    let b = r(icon.x + icon.w - 8.0, icon.y + icon.h - 8.0, 9.0, 9.0);
    p.fill(b, 4.5, 0xFFFFFFFF)?;
    p.fill(b.inset(1.0, 1.0), 3.5, 0xFF000000 | color)
}

fn pin(p: &Paint, icon: R) -> Result<()> {
    let b = r(icon.x - 4.0, icon.y - 4.0, 16.0, 16.0);
    p.fill(b, 8.0, 0xEB333333)?;
    p.glyph("\u{E840}", b, 8.5, 0xFFFFFFFF)
}

// ---- what runs outside the borrow ----

/// Runs a menu, a drag or a box without losing the panel, then closes it if something else has come to the front.
fn held(f: impl FnOnce(HWND)) {
    let hwnd = on(|p| {
        p.hold = true;
        Ok(p.hwnd.0 as isize)
    });
    if hwnd == 0 {
        return;
    }
    f(HWND(hwnd as _));
    let still = on(|p| {
        p.hold = false;
        Ok(p.hwnd.0 as isize == hwnd)
    });
    if still && unsafe { GetForegroundWindow() }.0 as isize != hwnd {
        close_all();
    }
}

fn act(a: Act) {
    match a {
        Act::Nothing => {}
        Act::Close => close_all(),
        Act::Open(paths) => {
            close_all();
            shell::open(paths);
        }
        Act::TakeOut(paths) => on(|p| p.take_out(&paths)),
        Act::Button(b) => press(b),
    }
}

fn press(b: Btn) {
    let kind = on(|p| Ok(Some(p.kind)));
    let Some(kind) = kind else { return };
    match b {
        Btn::Title => {}
        Btn::Back => on(|p| {
            let up = p.dir.parent().map_or(p.home.clone(), |d| d.into());
            p.go(up)
        }),
        Btn::Search => on(|p| {
            p.searching = true;
            p.paint()
        }),
        Btn::View => settings::update(|s| s.stack_list = !s.stack_list),
        Btn::All => {} // dragged, not clicked
        Btn::Settings => {
            close_all();
            prefs::show(Some(match kind {
                Kind::Group(_) => prefs::DESKTOP,
                Kind::Bag => prefs::BAG,
                Kind::Folder => prefs::TASKBAR,
            }));
        }
        Btn::Explorer if kind != Kind::Bag => {
            let dir = on(|p| Ok(p.dir.clone()));
            act(Act::Open(vec![dir]));
        }
        Btn::Explorer => {
            let all = on(|p| Ok(p.items.iter().map(|i| i.path.clone()).collect::<Vec<_>>()));
            if all.is_empty() {
                return;
            }
            let n = all.len();
            let text = if settings::get().english { format!("Take {n} items out of the bag?\nThe files stay where they are.") } else { format!("Bỏ {n} mục khỏi bag?\nFile gốc vẫn giữ nguyên.") };
            let mut yes = false;
            held(|h| {
                yes = menus::ask(h, &text);
                ui::to_front(h);
            });
            if yes {
                on(|p| p.take_out(&all));
            }
        }
        Btn::Bar => on(|p| {
            if let Some((before, _)) = p.undo.take() {
                bag::restore(&p.home, before);
            } else {
                p.gone = 0;
            }
            p.refresh()
        }),
        Btn::Sort => {
            let s = settings::get();
            let list = match kind {
                Kind::Group(_) => menus::sort_menu(s.sort_by, s.sort_desc, |s, by, down| (s.sort_by, s.sort_desc) = (by, down)),
                Kind::Folder => menus::sort_menu(s.stack_sort_by, s.stack_sort_desc, |s, by, down| (s.stack_sort_by, s.stack_sort_desc) = (by, down)),
                Kind::Bag => {
                    let mut v = menus::sort_menu(s.bag_sort_by, s.bag_sort_desc, |s, by, down| (s.bag_sort_by, s.bag_sort_desc) = (by, down));
                    v.insert(0, entry(s.l("Thứ tự thêm vào", "Order added"), s.bag_sort_by < 0, || settings::update(|s| s.bag_sort_by = -1)));
                    v
                }
            };
            let at = on(|p| Ok(p.buttons().into_iter().find(|x| x.0 == Btn::Sort).map(|b| p.screen(b.1.x, b.1.y + b.1.h)))).unwrap_or_default();
            held(|h| ui::menu(h, at, list));
        }
    }
}

impl Panel {
    fn screen(&self, x: f32, y: f32) -> POINT {
        let k = ui::scale(self.hwnd);
        let mut p = POINT { x: (x * k) as i32, y: (y * k) as i32 };
        let _ = unsafe { ClientToScreen(self.hwnd, &mut p) };
        p
    }
}

fn right_click(x: f32, y: f32) {
    let Some((paths, kind, can_name)) = on(|p| {
        let Some(Zone::Item(i) | Zone::Remove(i)) = p.zone(x, y) else { return Ok(None) };
        if !p.sel.contains(&p.items[i].path) {
            p.pick(i);
            p.paint()?;
        }
        Ok(Some((p.chosen(), p.kind, p.kind != Kind::Bag && !p.fan)))
    }) else { return };
    let l = settings::l;
    let (mut more, mut remove) = (Vec::new(), None::<Box<dyn FnOnce()>>);
    if kind == Kind::Bag {
        let (out, one) = (paths.clone(), paths[0].clone());
        remove = Some(Box::new(move || on(|p| p.take_out(&out))));
        more.push(entry(l("Mở vị trí file", "Open file location"), false, move || shell::show_in_folder(&one)).glyph("\u{E838}"));
    }
    let mut name = false;
    held(|h| name = menus::file_with(h, &paths, ui::mouse(), can_name, more, remove));
    if name {
        rename_focused();
    }
}

fn rename_focused() {
    let Some((at, path, name, hwnd)) = on(|p| {
        if p.fan || p.kind == Kind::Bag {
            return Ok(None); // a bag keeps paths: the file would be lost to it
        }
        let Some(i) = p.focus.filter(|&i| i < p.items.len()) else { return Ok(None) };
        p.into_view(i);
        p.paint()?;
        let (c, k) = (p.item_at(i), ui::scale(p.hwnd));
        let (x, y, w) = if settings::get().stack_list { (c.x + LIST.2 + 12.0, c.y + c.h / 2.0, c.w - LIST.2 - 20.0) } else { (c.x + 2.0, c.y + c.h - 20.0, c.w - 4.0) };
        p.hold = true;
        Ok(Some(((p.screen(x, y), (w * k) as i32, k), p.items[i].path.clone(), p.items[i].name.clone(), p.hwnd.0 as isize)))
    }) else { return };
    rename::file(at, path, name, move |_| box_done(hwnd));
}

/// The name box is gone: back to the panel, unless the user went elsewhere.
fn box_done(hwnd: isize) {
    if !on(|p| Ok(p.hwnd.0 as isize == hwnd && std::mem::replace(&mut p.hold, false))) {
        return;
    }
    let mut pid = 0;
    unsafe { GetWindowThreadProcessId(GetForegroundWindow(), Some(&mut pid)) };
    if pid == 0 || pid == std::process::id() { ui::to_front(HWND(hwnd as _)) } else { close_all() }
}

/// Double click on a bag's name.
fn rename_bag() {
    let Some((at, w, k, folder, hwnd)) = on(|p| {
        if p.kind != Kind::Bag {
            return Ok(None);
        }
        p.hold = true;
        let k = ui::scale(p.hwnd);
        Ok(p.buttons().into_iter().find(|b| b.0 == Btn::Title).map(|b| (p.screen(b.1.x, b.1.y + 15.0), (b.1.w.max(120.0) * k) as i32, k, p.home.clone(), p.hwnd.0 as isize)))
    }) else { return };
    let old = bag::name_of(&folder);
    rename::start(at.x, at.y, w, k, &old.clone(), old.encode_utf16().count(), move |new| {
        if let Some(new) = new.filter(|n| *n != old) {
            match bag::bad_name(&new, Some(&folder)) {
                Some(why) => menus::tell(why),
                None => bag::rename(&folder, &new),
            }
        }
        box_done(hwnd);
        on(|p| p.paint());
        prefs::refresh();
    });
}

/// The pressed item, or the whole bag, is pulled out.
fn drag_out(x: f32, y: f32) -> bool {
    let far = unsafe { GetSystemMetrics(SM_CXDRAG) } as f32;
    let Some((paths, copy)) = on(|p| {
        let k = ui::scale(p.hwnd);
        if (x - p.down.0).abs() * k < far && (y - p.down.1).abs() * k < far {
            return Ok(None);
        }
        let paths = match p.pressed {
            Some(Zone::Item(i)) if p.sel.contains(&p.items[i].path) => p.chosen(),
            Some(Zone::Item(i)) => vec![p.items[i].path.clone()],
            Some(Zone::Button(Btn::All)) => p.items.iter().map(|i| i.path.clone()).collect(),
            _ => return Ok(None),
        };
        p.pressed = None;
        (p.dragging, p.dropped_inside) = (true, false);
        Ok(Some((paths, p.kind == Kind::Bag)))
    }) else { return false };
    held(|h| {
        report("drag", drag::drag(h, &paths, false, copy, 48.0 * ui::scale(h), None).map(|d| d.1.end(End::Gone)));
        // Dropped inside: it stays open with the new content. Anywhere else: done with it.
        let stay = on(|p| {
            p.dragging = false;
            Ok(p.dropped_inside)
        });
        if stay {
            ui::to_front(h);
        }
    });
    if !on(|p| Ok(p.dropped_inside)) {
        close_all();
    }
    true
}

// ---- drops into it ----

static DROPS: drag::Hooks = drag::Hooks { spot, hover, done, keep: Some(keep) };

fn to_units(hwnd: HWND, mut p: POINT) -> (f32, f32) {
    let _ = unsafe { ScreenToClient(hwnd, &mut p) };
    let k = ui::scale(hwnd);
    (p.x as f32 / k, p.y as f32 / k)
}

/// A folder in it, else the folder it shows.
fn spot(hwnd: HWND, at: POINT) -> (Option<Hit>, Option<PathBuf>) {
    let (x, y) = to_units(hwnd, at);
    on(|p| {
        if let Some(Zone::Item(i) | Zone::Remove(i)) = p.zone(x, y) {
            if p.items[i].dir() && p.kind != Kind::Bag {
                return Ok((Some(Hit::File(i as u64)), Some(p.items[i].path.clone())));
            }
        }
        Ok((Some(Hit::Bin), (p.kind != Kind::Bag).then(|| p.dir.clone())))
    })
}

fn hover(_: HWND, hit: Option<Hit>, takes: bool) {
    let on_item = match hit {
        Some(Hit::File(i)) if takes => Some(i as usize),
        _ => None,
    };
    on(|p| if std::mem::replace(&mut p.drop_on, on_item) != on_item { p.paint() } else { Ok(()) });
}

fn done(hwnd: HWND) {
    unsafe { SetTimer(Some(hwnd), T_CHANGED, 500, None) };
    on(|p| Ok(p.dropped_inside = p.dragging));
}

fn keep(_: HWND, files: Vec<PathBuf>, dropped: bool) -> bool {
    let Some(folder) = on(|p| Ok((p.kind == Kind::Bag && files.iter().any(|f| !p.items.iter().any(|i| bag::same(&i.path, f)))).then(|| p.home.clone()))) else { return false };
    if dropped {
        bag::add(&folder, &files);
    }
    true
}

// ---- keys ----

fn typed(c: u16) {
    let Some(c) = char::from_u32(c as u32).filter(|c| !c.is_control()) else { return };
    if c != ' ' {
        quick::close(); // the space that opened it arrives here too
    }
    on(|p| {
        if p.fan || c == ' ' && (p.filter.is_empty() || !p.sel.is_empty()) {
            return Ok(());
        }
        p.filter.push(c);
        p.scroll = 0.0;
        p.sel.clear();
        p.refresh()
    });
}

fn key(k: VIRTUAL_KEY, alt: bool) {
    tip::hide();
    let (ctrl, shift) = (key_down(VK_CONTROL), key_down(VK_SHIFT));
    let Some((chosen, fan, kind)) = on(|p| Ok(Some((p.chosen(), p.fan, p.kind)))) else { return };
    match k {
        VK_ESCAPE | VK_SPACE if quick::is_open() => return quick::close(),
        VK_PRIOR | VK_NEXT if quick::is_open() => return quick::turn(if k == VK_NEXT { 1 } else { -1 }),
        VK_SPACE if !ctrl && !alt => {
            if let Some(f) = chosen.first() {
                quick::show(f);
            }
            return;
        }
        _ => {}
    }
    match k {
        VK_LEFT if alt => on(|p| if p.inside() { p.go(p.dir.parent().map_or(p.home.clone(), |d| d.into())) } else { Ok(()) }),
        VK_LEFT | VK_RIGHT | VK_UP | VK_DOWN => on(|p| {
            let cols = if fan { 0 } else { p.cols() as isize };
            let by = match k {
                VK_UP if fan => 1, // rows go up from the button
                VK_DOWN if fan => -1,
                VK_LEFT if !fan => -1,
                VK_RIGHT if !fan => 1,
                VK_UP => -cols,
                _ => cols,
            };
            p.step(by, shift)?;
            if quick::is_open() {
                p.chosen().first().into_iter().for_each(|f| quick::show(f));
            }
            Ok(())
        }),
        VK_RETURN if alt => {
            if !chosen.is_empty() {
                held(|h| report("properties", shell::invoke(h, &chosen, "properties")));
            }
        }
        VK_DELETE if !chosen.is_empty() && kind == Kind::Bag => act(Act::TakeOut(chosen)),
        VK_DELETE if !chosen.is_empty() => {
            shell::file_op(FO_DELETE, chosen, None, !shift);
            if fan {
                close_all();
            }
        }
        VK_F2 => rename_focused(),
        VK_RETURN => {
            let Some((paths, enter)) = on(|p| {
                let one = if chosen.is_empty() { p.items.first().map(|_| 0) } else { p.items.iter().position(|i| i.path == chosen[0]) };
                let enter = chosen.len() < 2 && one.is_some_and(|i| p.enters(i));
                Ok(one.map(|i| (if chosen.is_empty() { vec![p.items[i].path.clone()] } else { chosen }, enter)))
            }) else { return };
            if enter { on(|p| p.go(paths[0].clone())) } else { act(Act::Open(paths)) }
        }
        VK_A if ctrl => on(|p| {
            p.sel = p.items.iter().map(|i| i.path.clone()).collect();
            p.paint()
        }),
        VK_C | VK_X if ctrl && !chosen.is_empty() => {
            close_all();
            report("copy", drag::copy(&chosen, k == VK_X));
        }
        VK_ESCAPE => {
            let stay = on(|p| {
                if !p.sel.is_empty() {
                    p.sel.clear();
                } else if !p.filter.is_empty() || p.searching {
                    p.filter.clear();
                    p.searching = false;
                } else {
                    return Ok(false);
                }
                p.refresh()?;
                Ok(true)
            });
            if !stay {
                close_all();
            }
        }
        VK_BACK => on(|p| {
            // Vietnamese keyboards send Backspace and the accented letter: the filter must take single steps back.
            if p.filter.pop().is_some() {
                p.refresh()
            } else if p.inside() {
                p.go(p.dir.parent().map_or(p.home.clone(), |d| d.into()))
            } else {
                Ok(())
            }
        }),
        _ => {}
    }
}

// ---- window ----

unsafe extern "system" fn proc(hwnd: HWND, msg: u32, w: WPARAM, l: LPARAM) -> LRESULT {
    let k = ui::scale(hwnd);
    let (x, y) = ((l.0 & 0xFFFF) as i16 as f32 / k, ((l.0 >> 16) & 0xFFFF) as i16 as f32 / k);
    match msg {
        WM_STEP => {
            let on_going = on(|p| {
                let Some(s) = p.started else { return Ok(false) };
                let speed = settings::get().anim_ms as f32 / 250.0;
                let all = if p.fan { 170.0 + p.items.len() as f32 * 18.0 } else { 200.0 } * speed;
                let t = (s.elapsed().as_secs_f32() * 1000.0 / all).min(1.0);
                if t >= 1.0 {
                    p.started = None;
                }
                if p.fan {
                    p.paint()?;
                } else {
                    let at = p.offset(t);
                    SetWindowPos(hwnd, None, at.x, at.y, 0, 0, SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE)?;
                }
                Ok(t < 1.0)
            });
            if on_going {
                let _ = DwmFlush(); // the next picture on the screen
                let _ = PostMessageW(Some(hwnd), WM_STEP, WPARAM(0), LPARAM(0));
            } else if on(|p| Ok(std::mem::take(&mut p.rename))) {
                SetTimer(Some(hwnd), T_RENAME, 60, None);
            }
        }
        ui::WM_ICON => on(|p| {
            p.icons.take();
            p.paint()
        }),
        WM_CHANGED => _ = SetTimer(Some(hwnd), T_CHANGED, 300, None),
        WM_SHUT => {
            // Asked here, not in WM_ACTIVATE: only now it is settled which window is in front.
            if desktop::taskbar_in_front() {
                let home = on(|p| Ok((!matches!(p.kind, Kind::Group(_))).then(|| p.home.clone())));
                CLOSED.with(|c| *c.borrow_mut() = home.map(|h| (h, Instant::now())));
            }
            close_all()
        }
        WM_TIMER => {
            if w.0 != T_TOP {
                let _ = KillTimer(Some(hwnd), w.0);
            }
            match w.0 {
                T_CHANGED => { quick::check(); on(|p| if p.hold { Ok(_ = SetTimer(Some(hwnd), T_CHANGED, 500, None)) } else { p.refresh() }) }
                T_RENAME => rename_focused(),
                T_BAR => on(|p| {
                    (p.undo, p.gone) = (None, 0);
                    p.refresh()
                }),
                T_TOP => {
                    // Opened during a drag Windows may keep us from the front: stay on top, and go when the mouse is done elsewhere.
                    let leave = on(|p| {
                        p.ticks += 1;
                        if p.ticks <= 4 && !p.hold {
                            SetWindowPos(hwnd, Some(HWND_TOPMOST), 0, 0, 0, 0, SWP_NOSIZE | SWP_NOMOVE | SWP_NOACTIVATE)?;
                        }
                        let mut b = RECT::default();
                        GetWindowRect(hwnd, &mut b)?;
                        let (up, m) = (GetAsyncKeyState(VK_LBUTTON.0 as i32) >= 0, ui::mouse());
                        let outside = m.x < b.left || m.x >= b.right || m.y < b.top || m.y >= b.bottom;
                        Ok(!p.was_front && !p.hold && up && outside && p.ticks > 6)
                    });
                    if leave {
                        close_all();
                    } else if on(|p| Ok(p.was_front && p.ticks > 4)) {
                        let _ = KillTimer(Some(hwnd), T_TOP);
                    }
                }
                _ => {}
            }
        }
        WM_ACTIVATE => {
            let active = w.0 & 0xFFFF != 0;
            on(|p| {
                if active {
                    p.was_front = true;
                } else if !p.hold && !p.closing {
                    p.closing = true;
                    let _ = PostMessageW(Some(hwnd), WM_SHUT, WPARAM(0), LPARAM(0));
                }
                Ok(())
            });
        }
        WM_LBUTTONDOWN => {
            tip::hide();
            quick::close();
            on(|p| {
                p.pressed = p.zone(x, y);
                p.down = (x, y, p.scroll);
                Ok(())
            });
            SetCapture(hwnd);
        }
        WM_LBUTTONDBLCLK => {
            if on(|p| Ok(p.zone(x, y) == Some(Zone::Button(Btn::Title)))) {
                rename_bag();
            } else {
                on(|p| {
                    p.pressed = p.zone(x, y);
                    Ok(())
                });
            }
        }
        WM_LBUTTONUP => {
            let _ = ReleaseCapture();
            act(on(|p| p.click(x, y)));
        }
        WM_RBUTTONUP => right_click(x, y),
        WM_MOUSEMOVE => {
            if w.0 & 1 != 0 {
                let thumb = on(|p| {
                    if p.pressed != Some(Zone::Thumb) {
                        return Ok(false);
                    }
                    if let Some(t) = p.thumb() {
                        let (v, deep) = (p.view(), p.deepest());
                        p.scroll = (p.down.2 + (y - p.down.1) * deep / (v.h - t.h)).clamp(0.0, deep);
                    }
                    p.paint()?;
                    Ok(true)
                });
                if thumb || drag_out(x, y) {
                    return LRESULT(0);
                }
            }
            let mut t = TRACKMOUSEEVENT { cbSize: size_of::<TRACKMOUSEEVENT>() as u32, dwFlags: TME_LEAVE, hwndTrack: hwnd, dwHoverTime: 0 };
            let _ = TrackMouseEvent(&mut t);
            let now = on(|p| {
                let z = p.zone(x, y);
                if std::mem::replace(&mut p.hover, z) == z {
                    return Ok(None);
                }
                p.paint()?;
                let item = match z {
                    Some(Zone::Item(i) | Zone::Remove(i)) => p.items.get(i).cloned(),
                    _ => None,
                };
                Ok(Some((item, p.kind == Kind::Bag)))
            });
            if let Some((item, bag)) = now {
                tip::over(item.as_ref(), bag);
            }
        }
        WM_MOUSELEAVE => {
            tip::over(None, false);
            on(|p| if p.hover.take().is_some() { p.paint() } else { Ok(()) })
        }
        WM_MOUSEWHEEL => {
            tip::hide();
            let up = (w.0 >> 16) as i16 as f32 / 120.0;
            let s = settings::get();
            if key_down(VK_CONTROL) {
                let to = (s.stack_icon + if up > 0.0 { 8 } else { -8 }).clamp(24, 80);
                if !s.stack_list && !on(|p| Ok(p.fan)) && to != s.stack_icon {
                    settings::update(|s| s.stack_icon = to);
                }
                return LRESULT(0);
            }
            on(|p| {
                if p.fan {
                    return Ok(());
                }
                p.scroll = (p.scroll - up * p.cell().1.max(96.0)).clamp(0.0, p.deepest());
                p.hover = None;
                p.paint()
            });
        }
        WM_KEYDOWN if w.0 == VK_SPACE.0 as usize && l.0 >> 30 & 1 != 0 => {} // held down
        WM_KEYDOWN | WM_SYSKEYDOWN if !(msg == WM_SYSKEYDOWN && w.0 == VK_F4.0 as usize) => {
            key(VIRTUAL_KEY(w.0 as u16), msg == WM_SYSKEYDOWN);
        }
        WM_CHAR => typed(w.0 as u16),
        WM_CLOSE => close_all(),
        WM_INITMENUPOPUP | WM_DRAWITEM | WM_MEASUREITEM => {
            let menu = menus::OPEN.with(|m| m.borrow().clone());
            match menu {
                Some(m) => _ = m.HandleMenuMsg(msg, w, l),
                None => return DefWindowProcW(hwnd, msg, w, l),
            }
        }
        _ => return DefWindowProcW(hwnd, msg, w, l),
    }
    LRESULT(0)
}

/// For --check: what is open, drawn how.
pub fn state() -> Option<(HWND, bool, usize, usize)> {
    OPEN.with(|o| o.borrow().as_ref().map(|p| (p.hwnd, p.fan, p.items.len(), p.sel.len())))
}
