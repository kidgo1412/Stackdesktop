//! Desktop Stacks in Rust (Direct2D + DirectComposition), the desktop part.
//! Each tile is drawn once into its own surface; Windows (DWM) runs the animations, not this process.
//! Without arguments: on the real desktop, in place of Explorer's icons.
//! --try: a normal window on a dark background; Esc to leave. --bench: opens and closes every stack by itself, then exits.
//! --folder <folder>: open that taskbar stack (what a pinned button asks for), in the running copy if there is one.
//! --dir <folder>: show that folder instead of the desktop. --beside: leave Explorer's icons and the WPF version alone (for tests).
//! --data <folder>: settings, bags and shortcuts there instead of the user's own (for tests).
//! --gpu: draw the tiles with the graphics driver. Not faster, and it takes about 45 MB more.
//! --check, and --popups <folder for pictures>: see check.rs.
//! What happened goes to stacks-rust.log beside the program.
#![windows_subsystem = "windows"]

mod bag;
mod check;
mod desktop;
mod drag;
mod frame;
mod gfx;
mod links;
mod ghost;
mod menu;
mod menus;
mod panel;
mod pins;
mod prefs;
mod quick;
mod rename;
mod contents;
mod search;
mod settings;
mod shell;
mod taskbar;
mod tip;
mod ui;

use gfx::{Gfx, Look, Mark, Tile};
use settings::Settings;
use shell::{kind_name, Item, Pixels};
use ghost::End;
use std::{
    cell::RefCell,
    collections::{HashMap, HashSet},
    io::Write,
    path::{Path, PathBuf},
    rc::Rc,
    sync::{atomic::{AtomicBool, Ordering::Relaxed}, mpsc::{Receiver, Sender}},
    time::Instant,
};
use windows::{
    core::*,
    Win32::{
        Foundation::*,
        Graphics::{Dwm::{DwmSetWindowAttribute, DWMWA_EXCLUDED_FROM_PEEK}, Gdi::*},
        System::{DataExchange::AddClipboardFormatListener, LibraryLoader::GetModuleHandleW, Ole::{OleInitialize, RevokeDragDrop}},
        UI::{Controls::WM_MOUSELEAVE, HiDpi::*, Input::KeyboardAndMouse::*, Shell::*, WindowsAndMessaging::*},
    },
};

const WM_ICON: u32 = WM_APP + 1;
const WM_FILES: u32 = WM_APP + 2;
const WM_TRAY: u32 = WM_APP + 3;
const WM_BIN: u32 = WM_APP + 4;
const WM_LANDED: u32 = WM_APP + 5; // the dragged icons are back home

const T_BENCH: usize = 1;
const T_FILES: usize = 2; // files changed: look again once it is quiet
const T_REGION: usize = 3; // tiles have arrived
const T_FIT: usize = 4; // work area, display or Explorer changed
const T_OWNER: usize = 5;
const T_ABOVE: usize = 6; // and the two after it

const T_MEMORY: usize = 9; // memory use goes to the log

static ON_DESKTOP: AtomicBool = AtomicBool::new(false);
const T_BIN: usize = 10; // the Recycle Bin changed
const T_SPRING: usize = 11; // files held over the closed folders stack
const T_UNDIM: usize = 12;
const T_NAME: usize = 13; // a new folder has reached its place: name it
const T_ACCENT: usize = 15; // Windows' colours may have changed
const T_TRIM: usize = 14; // no popup was painted for a while: hand back what that took
const BIN_ID: u64 = 0; // of its icon; files start at 1
const BENCH_CYCLES: usize = 3;

#[derive(Clone, Copy, PartialEq)]
enum Mode {
    Desktop,
    Try,
    Bench,
}

#[derive(Clone, Copy, PartialEq)]
enum Hit {
    Stack(usize), // kind
    File(u64),
    Bin,
    Arrow(usize), // at the screen's edge: 0 more columns, 1 back
}

struct File {
    id: u64,
    item: Item,
    tile: Tile,
    stale: bool, // its face must be drawn (again)
    new: bool,   // has the dot
}

#[derive(Default)]
struct Stack {
    files: Vec<usize>,  // places in App::files
    tile: Option<Tile>, // None: fewer than two files
    open: bool,
    shows: Vec<(u64, u64)>, // id and time of the files on its icon, then the count
    drawn: Vec<(u64, u64)>,
}

struct App {
    hwnd: HWND,
    mode: Mode,
    beside: bool,
    gfx: Gfx,
    look: Look,
    set: Rc<Settings>, // what is shown follows these
    size: (f32, f32),
    scroll: usize, // columns gone past the edge
    max_scroll: usize,
    cols: usize, // that fit on the screen
    arrows: [Option<ui::R>; 2],
    full: Option<(u64, String, ui::R, ui::R)>, // the selected file shows its whole name: at, with its highlight
    known: Option<HashSet<PathBuf>>, // files at the last look
    paused: bool,
    dirs: Vec<PathBuf>,
    files: Vec<File>, // by name
    stacks: Vec<Stack>, // one per kind
    next_id: u64,
    ask: Sender<shell::IconAsk>,
    icons: Receiver<shell::Icon>,
    asked: HashSet<u64>,
    pixels: HashMap<u64, Option<Pixels>>, // only while tiles are being drawn
    bin: Tile,
    selected: HashSet<u64>,
    anchor: Option<u64>, // where a Shift range starts
    cursor: Option<Hit>, // last clicked or reached with the arrow keys
    start: (f32, f32),   // of the press that may become a drag
    dragged: HashSet<u64>,
    from: Option<Hit>,      // the tile the drag began on
    over: Option<POINT>,    // icon of the tile the last drag left or dropped on
    landed: Option<POINT>,  // the same, once the files were dropped there
    cut: HashSet<PathBuf>,
    drop_on: Option<Hit>,
    sprung: bool, // the folders stack was opened by holding files over it
    renamed: Option<(PathBuf, PathBuf)>,
    hover: Option<Hit>,
    pressed: Option<Hit>,
    clicked: Option<Hit>, // the last press, for the second one of a double click
    narrow: bool, // pressed on one of several selected files: only that one stays selected on release
    band: Option<(f32, f32, HashSet<u64>)>, // where it started, what was selected before
    band_shown: bool,
    started: Instant,
    bench: usize,
    log: std::fs::File,
}

thread_local! {
    static APP: RefCell<Option<App>> = const { RefCell::new(None) };
    static PANEL_WAS: std::cell::Cell<Option<usize>> = const { std::cell::Cell::new(None) }; // open when the button went down
}

impl App {
    fn note(&mut self, s: &str) {
        let (private, ws) = shell::memory_mb();
        let _ = writeln!(self.log, "{:8.2}s  private {private:6.1} MB  ws {ws:6.1} MB  {s}", self.started.elapsed().as_secs_f32());
    }

    // ---- files ----

    fn want_icon(&mut self, id: u64, path: PathBuf) {
        if !self.pixels.contains_key(&id) && self.asked.insert(id) {
            let _ = self.ask.send((id, path, (self.look.icon * 2.0) as i32, self.set.icon_frame));
        }
    }

    /// Reads the folders and changes only the tiles of what is different.
    fn rescan(&mut self, animate: bool) -> Result<()> {
        let Some(items) = shell::desktop_items(&self.dirs) else { return Ok(()) };
        let mut old: HashMap<PathBuf, File> = std::mem::take(&mut self.files).into_iter().map(|f| (f.item.path.clone(), f)).collect();
        if let Some((from, to)) = self.renamed.take() {
            if !old.contains_key(&to) && items.iter().any(|i| i.path == to) {
                if let Some(mut f) = old.remove(&from) {
                    f.stale = true; // its name is part of its face
                    self.pixels.remove(&f.id);
                    old.insert(to, f);
                }
            } else {
                self.renamed = Some((from, to)); // not done yet
            }
        }
        let known = self.known.replace(items.iter().map(|i| i.path.clone()).collect());
        for item in items {
            let new = known.as_ref().is_some_and(|k| !k.contains(&item.path) && self.renamed.is_none());
            let file = match old.remove(&item.path) {
                Some(mut f) => {
                    if f.item.stamp != item.stamp || f.item.pinned != item.pinned {
                        f.stale = true;
                        self.pixels.remove(&f.id);
                    }
                    f.item = item;
                    f
                }
                None => {
                    self.next_id += 1;
                    File { id: self.next_id, item, tile: self.gfx.tile(&self.look, false)?, stale: true, new }
                }
            };
            if file.stale {
                self.want_icon(file.id, file.item.path.clone());
            }
            self.files.push(file);
        }
        for f in old.values() {
            self.gfx.remove(&f.tile, false)?;
            self.selected.remove(&f.id);
        }
        for kind in 0..self.stacks.len() {
            let files: Vec<usize> = (0..self.files.len()).filter(|&i| self.files[i].item.group == kind).collect();
            let s = &mut self.stacks[kind];
            s.files = files;
            if s.files.len() < 2 {
                if let Some(t) = s.tile.take() {
                    self.gfx.remove(&t, true)?;
                }
                (s.open, s.shows, s.drawn) = (false, vec![], vec![]);
                continue;
            }
            if s.tile.is_none() {
                s.tile = Some(self.gfx.tile(&self.look, true)?);
            }
            let when = |i: usize| self.files[i].item.stamp.max(self.files[i].item.created);
            let top: Vec<usize> = if self.set.newest_only() { s.files.iter().copied().max_by_key(|&i| when(i)).into_iter().collect() } else { s.files.iter().take(3).copied().collect() };
            s.shows = top.iter().map(|&i| (self.files[i].id, self.files[i].item.stamp)).collect();
            s.shows.push((0, s.files.len() as u64));
            if s.shows != s.drawn {
                for i in top {
                    self.want_icon(self.files[i].id, self.files[i].item.path.clone());
                }
            }
        }
        self.layout(animate)
    }

    fn icons_ready(&mut self) -> Result<()> {
        while let Ok((id, px)) = self.icons.try_recv() {
            self.asked.remove(&id);
            if id == BIN_ID {
                self.gfx.draw_file(&self.look, &mut self.bin, settings::l("Thùng rác", "Recycle Bin"), px.as_ref(), false, false)?;
                self.pixels.insert(id, px);
                continue;
            }
            if let Some(f) = self.files.iter_mut().find(|f| f.id == id) {
                if f.stale {
                    self.gfx.draw_file(&self.look, &mut f.tile, &f.item.name, px.as_ref(), f.new, f.item.pinned)?;
                    f.stale = false;
                }
                self.pixels.insert(id, px);
            }
        }
        for (kind, s) in self.stacks.iter_mut().enumerate() {
            let Some(tile) = &mut s.tile else { continue };
            let top = &s.shows[..s.shows.len() - 1];
            if s.shows == s.drawn || !top.iter().all(|(id, _)| self.pixels.contains_key(id)) {
                continue;
            }
            let icons: Vec<_> = top.iter().rev().filter_map(|(id, _)| self.pixels[id].as_ref()).collect();
            self.gfx.draw_stack(&self.look, tile, &kind_name(kind), shell::kind_glyph(kind), s.files.len(), &icons)?;
            self.gfx.show_open(tile, s.open)?;
            s.drawn = s.shows.clone();
        }
        self.gfx.commit()?;
        if self.asked.is_empty() && !self.pixels.is_empty() {
            self.pixels.clear();
            self.gfx.trim();
            let n = self.files.len();
            self.note(&format!("drawn, {n} files"));
        }
        Ok(())
    }

    // ---- places ----

    /// Columns as wide as the widest name shown, when the names are towards the edge.
    fn narrow(&mut self) -> Result<()> {
        if !self.look.snug {
            return Ok(());
        }
        let mut widest = if self.set.show_bin { self.gfx.name_width(&self.look, settings::l("Thùng rác", "Recycle Bin"))? } else { 0.0 };
        for (kind, s) in self.stacks.iter().enumerate() {
            if s.tile.is_some() {
                widest = self.gfx.name_width(&self.look, &kind_name(kind))?.max(widest);
            }
            if s.tile.is_none() || s.open {
                for &f in &s.files {
                    widest = self.gfx.name_width(&self.look, &self.files[f].item.name)?.max(widest);
                }
            }
        }
        if self.look.narrow(widest) {
            self.gfx.remark(&self.look)?;
            for t in self.files.iter_mut().map(|f| &mut f.tile).chain(self.stacks.iter_mut().filter_map(|s| s.tile.as_mut())).chain([&mut self.bin]) {
                self.gfx.refit(&self.look, t)?;
            }
        }
        Ok(())
    }

    /// Columns from the top left (Windows) or top right (macOS), same sizes as the WPF version.
    fn layout(&mut self, animate: bool) -> Result<()> {
        self.narrow()?;
        let l = &self.look;
        // First which names have one line: that makes the columns.
        let mut short = Vec::new();
        for k in shell::order() {
            let s = &mut self.stacks[k];
            if let Some(t) = &mut s.tile {
                self.gfx.fit_name(l, t, &kind_name(k))?;
                short.push(t.short);
            }
            if s.tile.is_none() || s.open {
                for &f in &s.files {
                    let f = &mut self.files[f];
                    self.gfx.fit_name(l, &mut f.tile, &f.item.name)?;
                    short.push(f.tile.short);
                }
            }
        }
        self.gfx.fit_name(l, &mut self.bin, settings::l("Thùng rác", "Recycle Bin"))?;
        short.push(self.bin.short);
        let spots = l.flow(self.size.1, &short);
        self.cols = l.cols(self.size.0);
        let last = spots.iter().rev().nth(!self.set.show_bin as usize).map_or(0, |s| s.0 + 1);
        self.max_scroll = last.saturating_sub(self.cols);
        self.scroll = self.scroll.min(self.max_scroll);
        desktop::SCROLLS.store(self.max_scroll > 0, Relaxed);
        let (scroll, width) = (self.scroll as f32, self.size.0);
        let mut spots = spots.into_iter().map(|(col, y)| (l.left_of(col as f32 - scroll, width), y));
        let mut next = || spots.next().unwrap_or_default();
        for k in shell::order() {
            let s = &mut self.stacks[k];
            let Some(tile) = &mut s.tile else {
                for &f in &s.files {
                    self.gfx.place(&mut self.files[f].tile, next(), true, animate, None)?;
                }
                continue;
            };
            let from = if tile.shown { Some(tile.pos()) } else { None };
            let home = next();
            self.gfx.place(tile, home, true, animate, None)?;
            for &f in &s.files {
                let t = &mut self.files[f].tile;
                if s.open {
                    let start = if t.shown { None } else { from };
                    self.gfx.place(t, next(), true, animate, start)?;
                } else {
                    self.gfx.place(t, home, false, animate && t.shown, None)?;
                }
            }
        }
        self.gfx.place(&mut self.bin, next(), self.set.show_bin, animate, None)?;
        for i in 0..2 {
            let on = if i == 0 { self.scroll < self.max_scroll } else { self.scroll > 0 };
            let on_right = self.set.align_left == (i == 0);
            let k = l.scale;
            let x = if on_right { width - (gfx::ARROW.0 + 4.0) * k } else { 4.0 * k };
            let y = (self.size.1 - gfx::ARROW.1 * k) / 2.0;
            self.arrows[i] = on.then(|| ui::r(x, y, gfx::ARROW.0 * k, gfx::ARROW.1 * k));
            self.gfx.arrow(l, i, on.then_some((x, y, if on_right { "\u{E76C}" } else { "\u{E76B}" })))?;
        }
        let gone: Vec<u64> = self.files.iter().filter(|f| !f.tile.shown).map(|f| f.id).collect();
        gone.iter().for_each(|id| _ = self.selected.remove(id));
        self.paint()?;
        self.whole_window(true);
        Ok(())
    }

    /// The window takes the mouse only where its tiles are, so the empty desktop stays Explorer's (its menu, its drops).
    /// While tiles fly or a selection rectangle is drawn it is whole: a window shows nothing outside its region.
    fn whole_window(&self, for_now: bool) {
        if self.mode != Mode::Desktop {
            return;
        }
        unsafe {
            if for_now {
                SetWindowRgn(self.hwnd, None, false);
                SetTimer(Some(self.hwnd), T_REGION, self.set.anim_ms as u32 + 50, None);
                return;
            }
            let all = CreateRectRgn(0, 0, 0, 0);
            for t in self.files.iter().map(|f| &f.tile).chain(self.stacks.iter().filter_map(|s| s.tile.as_ref())).chain([&self.bin]).filter(|t| t.shown) {
                let (x, y) = (t.x.to as i32, t.y.to as i32);
                let more = if t.swollen() { (14.0 * self.look.scale) as i32 } else { 0 };
                let one = CreateRectRgn(x - more, y - more, x + self.look.tile_w as i32 + more, y + self.look.tall(t.short) as i32 + more);
                CombineRgn(Some(all), Some(all), Some(one), RGN_OR);
                let _ = DeleteObject(one.into());
            }
            for a in self.arrows.iter().flatten().chain(self.full.as_ref().map(|f| &f.3)) {
                let one = CreateRectRgn(a.x as i32, a.y as i32, (a.x + a.w).ceil() as i32, (a.y + a.h).ceil() as i32);
                CombineRgn(Some(all), Some(all), Some(one), RGN_OR);
                let _ = DeleteObject(one.into());
            }
            SetWindowRgn(self.hwnd, Some(all), false); // Windows owns the region now
        }
    }

    /// Covers the work area of the main monitor; another display scale makes every tile again.
    fn fit(&mut self) -> Result<()> {
        let r = desktop::work_area();
        let (w, h) = (r.right - r.left, r.bottom - r.top);
        let scale = unsafe {
            let _ = SetWindowPos(self.hwnd, Some(HWND_BOTTOM), r.left, r.top, w, h, SWP_NOACTIVATE);
            GetDpiForWindow(self.hwnd) as f32 / 96.0
        };
        self.size = (w as f32, h as f32);
        if scale != self.look.scale {
            return self.rebuild(scale);
        }
        self.layout(false)
    }

    /// Makes every tile again: another display scale or look.
    fn rebuild(&mut self, scale: f32) -> Result<()> {
        self.look = Look::new(scale, &self.set);
        self.gfx.rescale(&self.look)?;
        for f in std::mem::take(&mut self.files) {
            self.gfx.remove(&f.tile, false)?;
        }
        for s in &mut self.stacks {
            if let Some(t) = s.tile.take() {
                self.gfx.remove(&t, true)?;
            }
            s.drawn.clear();
        }
        self.pixels.clear();
        self.selected.clear();
        (self.cursor, self.anchor) = (None, None);
        self.gfx.remove(&self.bin, false)?;
        self.bin = self.gfx.tile(&self.look, false)?;
        let open: Vec<bool> = self.stacks.iter().map(|s| s.open).collect();
        self.look_at_bin();
        self.rescan(false)?;
        // rescan() starts with new tiles; the stacks that were open stay so.
        for (s, open) in self.stacks.iter_mut().zip(open) {
            s.open = open && s.tile.is_some();
        }
        self.layout(false)
    }

    /// The options changed.
    fn apply(&mut self) -> Result<()> {
        let old = std::mem::replace(&mut self.set, settings::get());
        let look = |s: &Settings| (s.icon_size, s.spacing, s.font_size, s.text_font.clone(), s.shadow_level, s.shadow_blur, (s.text_side, s.edge_gap, s.align_left, s.text_gap, s.text_gap_below, s.stack_rules.clone()), s.one_icon, s.icon_frame, s.english, s.anim_ms);
        if old.stack_rules != self.set.stack_rules {
            self.stacks[shell::RECENT + 1..].iter_mut().for_each(|s| s.open = false); // the numbers may mean others now
        }
        // The badge against what is drawn: Windows' accent colour changes without the options.
        if look(&old) != look(&self.set) || self.look.badge != self.set.badge() {
            return self.rebuild(self.look.scale);
        }
        self.rescan(true)
    }

    fn scroll_by(&mut self, cols: isize) -> Result<()> {
        let to = self.scroll.saturating_add_signed(cols).min(self.max_scroll);
        if to == self.scroll {
            return Ok(());
        }
        self.scroll = to;
        self.layout(true)
    }

    fn tile_of(&self, h: Hit) -> Option<&Tile> {
        match h {
            Hit::Stack(k) => self.stacks[k].tile.as_ref(),
            Hit::File(id) => self.files.iter().find(|f| f.id == id).map(|f| &f.tile),
            Hit::Bin => Some(&self.bin),
            Hit::Arrow(_) => None,
        }
    }

    /// Scrolls until this tile is on the screen.
    fn ensure_visible(&mut self, h: Hit) -> Result<()> {
        let Some(x) = self.tile_of(h).map(|t| t.x.to) else { return Ok(()) };
        let col = self.look.col(x, self.size.0); // 0 is the first one shown
        self.scroll_by(if col < 0 { col } else { (col - self.cols as isize + 1).max(0) })
    }

    // ---- mouse and selection ----

    fn hit(&self, x: f32, y: f32) -> Option<Hit> {
        if let Some(i) = self.arrows.iter().position(|a| a.is_some_and(|a| a.has((x, y)))) {
            return Some(Hit::Arrow(i));
        }
        if let Some((id, ..)) = self.full.as_ref().filter(|f| f.3.has((x, y))) {
            return Some(Hit::File(*id));
        }
        let at = |t: &Tile| t.shown && x >= t.x.to && x < t.x.to + self.look.tile_w && y >= t.y.to && y < t.y.to + self.look.tall(t.short);
        if let Some(k) = self.stacks.iter().position(|s| s.tile.as_ref().is_some_and(at)) {
            return Some(Hit::Stack(k));
        }
        if at(&self.bin) {
            return Some(Hit::Bin);
        }
        self.files.iter().find(|f| at(&f.tile)).map(|f| Hit::File(f.id))
    }

    /// Highlights what is selected, under the mouse or about to take a drop; fades what is cut or being dragged.
    fn paint(&mut self) -> Result<()> {
        self.show_full()?;
        self.make_room()?;
        let full = self.full.as_ref().map(|f| (f.0, f.3));
        // What still lies under a long name is faint meanwhile, so the name can be read.
        let under = |t: &Tile| full.is_some_and(|(_, a)| t.x.to < a.x + a.w && t.x.to + self.look.tile_w > a.x && t.y.to < a.y + a.h && t.y.to + self.look.tall(t.short) > a.y);
        let dim = |t: &Tile, faded: bool| if under(t) { 0.25 } else if faded { 0.45 } else { 1.0 };
        let look = |h: Hit, selected: bool| {
            if selected || self.drop_on == Some(h) { Mark::Selected } else if self.hover == Some(h) { Mark::Hover } else { Mark::None }
        };
        let cursor = |h: Hit| self.selected.is_empty() && self.cursor == Some(h);
        for f in &mut self.files {
            let grown = full.is_some_and(|n| n.0 == f.id); // has its own highlight
            self.gfx.mark(&mut f.tile, if grown { Mark::None } else { look(Hit::File(f.id), self.selected.contains(&f.id)) })?;
            let faded = self.dragged.contains(&f.id) || self.cut.contains(&f.item.path);
            let to = if grown { if faded { 0.45 } else { 1.0 } } else { dim(&f.tile, faded) };
            self.gfx.dim(&mut f.tile, to)?;
        }
        for (k, s) in self.stacks.iter_mut().enumerate() {
            if let Some(t) = &mut s.tile {
                self.gfx.mark(t, look(Hit::Stack(k), cursor(Hit::Stack(k))))?;
                let to = dim(t, false);
                self.gfx.dim(t, to)?;
            }
        }
        self.gfx.mark(&mut self.bin, look(Hit::Bin, cursor(Hit::Bin)))?;
        let to = dim(&self.bin, false);
        self.gfx.dim(&mut self.bin, to)?;
        self.gfx.commit()
    }

    /// One file is selected and its name was cut: its highlight grows to hold all of it.
    fn show_full(&mut self) -> Result<()> {
        let one = self.files.iter().find(|f| self.selected.len() == 1 && self.selected.contains(&f.id) && f.tile.shown && self.dragged.is_empty() && !rename::is_open());
        let l = &self.look;
        let full = match one {
            Some(f) => {
                let (x, y) = (f.tile.x.to, f.tile.home);
                self.gfx.full_name(l, &f.item.name, (x, y), self.size)?.map(|r| {
                    let (left, pad) = (x.min(r.x - 4.0 * l.scale), 8.0 * l.scale);
                    let all = ui::r(left, y, (r.x + r.w + pad).max(x + l.tile_w) - left, (r.y + r.h + pad).max(y + l.tile_h) - y);
                    (f.id, f.item.name.clone(), r, all)
                })
            }
            None => None,
        };
        if full != self.full {
            let old = self.full.as_ref().map(|f| f.0);
            for f in self.files.iter_mut().filter(|f| Some(f.id) == old && full.as_ref().map(|n| n.0) != old) {
                self.gfx.show_full(&self.look, &mut f.tile, None)?;
            }
            if let Some((id, name, text, all)) = &full {
                if let Some(f) = self.files.iter_mut().find(|f| f.id == *id) {
                    self.gfx.show_full(&self.look, &mut f.tile, Some((name, *text, *all)))?;
                }
            }
            self.full = full;
            self.whole_window(true);
        }
        Ok(())
    }

    /// The tiles below a long name slide down, as far as the screen has room.
    fn make_room(&mut self) -> Result<()> {
        let at = self.full.as_ref().and_then(|(id, .., all)| self.files.iter().find(|f| f.id == *id).map(|f| (f.tile.x.to, f.tile.home, all.h - self.look.cell_h)));
        let below = |t: &Tile| at.is_some_and(|(x, y, _)| t.shown && (t.x.to - x).abs() < 1.0 && t.home > y + 1.0);
        let tiles = || self.files.iter().map(|f| &f.tile).chain(self.stacks.iter().filter_map(|s| s.tile.as_ref())).chain([&self.bin]);
        let last = tiles().filter(|t| below(t)).map(|t| t.home).fold(0.0, f32::max);
        let by = at.map_or(0.0, |a| a.2.min(self.size.1 - last - self.look.tile_h).max(0.0));
        for t in self.files.iter_mut().map(|f| &mut f.tile).chain(self.stacks.iter_mut().filter_map(|s| s.tile.as_mut())).chain([&mut self.bin]) {
            let by = if below(t) { by } else { 0.0 };
            self.gfx.push(t, by)?;
        }
        Ok(())
    }

    /// Shown files in the order they stand on the screen.
    fn in_order(&self) -> Vec<u64> {
        shell::order().flat_map(|k| &self.stacks[k].files).map(|&i| &self.files[i]).filter(|f| f.tile.shown).map(|f| f.id).collect()
    }

    fn select_only(&mut self, id: Option<u64>) {
        self.selected = id.into_iter().collect();
        self.anchor = id;
        self.cursor = id.map(Hit::File);
    }

    fn press(&mut self, x: f32, y: f32) -> Result<()> {
        self.press_on(self.hit(x, y), x, y)
    }

    fn press_on(&mut self, on: Option<Hit>, x: f32, y: f32) -> Result<()> {
        let key = |k: VIRTUAL_KEY| unsafe { GetKeyState(k.0 as i32) } < 0;
        (self.pressed, self.clicked) = (on, on);
        self.start = (x, y);
        self.narrow = false;
        match self.pressed {
            Some(Hit::File(id)) if key(VK_SHIFT) && self.anchor.is_some() => {
                let order = self.in_order();
                let at = |id| order.iter().position(|&o| Some(o) == id);
                if let (Some(a), Some(b)) = (at(self.anchor), at(Some(id))) {
                    if !key(VK_CONTROL) {
                        self.selected.clear();
                    }
                    self.selected.extend(&order[a.min(b)..=a.max(b)]);
                }
                self.cursor = self.pressed;
            }
            Some(Hit::File(id)) if key(VK_CONTROL) => {
                if !self.selected.remove(&id) {
                    self.selected.insert(id);
                }
                self.anchor = Some(id);
                self.cursor = self.pressed;
            }
            Some(Hit::File(id)) if self.selected.contains(&id) => self.narrow = true,
            Some(Hit::File(id)) => self.select_only(Some(id)),
            on => {
                self.select_only(None);
                self.cursor = on;
            }
        }
        self.paint()
    }

    /// Gives the stack that was clicked.
    fn release(&mut self, x: f32, y: f32) -> Result<Option<usize>> {
        // The press may have moved the tile away from under the mouse.
        let same = self.hit(x, y) == self.pressed || ((x - self.start.0).abs() < 4.0 && (y - self.start.1).abs() < 4.0);
        match self.pressed.take() {
            Some(Hit::Stack(k)) if same => return Ok(Some(k)),
            Some(Hit::Arrow(i)) if same => self.scroll_by((self.cols as isize - 1).max(1) * if i == 0 { 1 } else { -1 })?,
            Some(Hit::File(id)) if same && self.narrow => self.select_only(Some(id)),
            _ => return Ok(None),
        }
        self.paint()?;
        Ok(None)
    }

    fn band_to(&mut self, x: f32, y: f32) -> Result<()> {
        let Some((sx, sy, before)) = &self.band else { return Ok(()) };
        if !self.band_shown && (x - sx).abs() < 4.0 && (y - sy).abs() < 4.0 {
            return Ok(());
        }
        let (l, t, r, b) = (sx.min(x), sy.min(y), sx.max(x), sy.max(y));
        let touched = self.files.iter().filter(|f| {
            let t0 = &f.tile;
            t0.shown && t0.x.to < r && t0.x.to + self.look.tile_w > l && t0.y.to < b && t0.y.to + self.look.tall(t0.short) > t
        });
        self.selected = before.iter().copied().chain(touched.map(|f| f.id)).collect();
        if !self.band_shown {
            self.band_shown = true;
            unsafe { SetWindowRgn(self.hwnd, None, false) };
        }
        self.gfx.show_band(Some((l, t, r, b)))?;
        self.paint()
    }

    fn band_end(&mut self) -> Result<()> {
        self.band = None;
        if std::mem::take(&mut self.band_shown) {
            self.gfx.show_band(None)?;
            self.whole_window(false);
        }
        Ok(())
    }

    fn toggle(&mut self, k: usize) -> Result<()> {
        let t0 = Instant::now();
        let s = &mut self.stacks[k];
        s.open = !s.open;
        let (open, n) = (s.open, s.files.len());
        if let Some(t) = &s.tile {
            self.gfx.show_open(t, open)?;
        }
        if !open {
            // The dots of new files have been seen.
            for i in self.stacks[k].files.clone() {
                if std::mem::take(&mut self.files[i].new) {
                    self.files[i].stale = true;
                    self.want_icon(self.files[i].id, self.files[i].item.path.clone());
                }
            }
        }
        self.layout(true)?;
        if self.mode == Mode::Bench {
            self.note(&format!("{} {} ({n}): {:.2} ms", if open { "open " } else { "close" }, kind_name(k), t0.elapsed().as_secs_f64() * 1000.0));
        }
        Ok(())
    }

    /// Opens as a panel of its own, not spread over the desktop.
    fn use_panel(&self, k: usize) -> bool {
        let n = self.stacks[k].files.len();
        self.stacks[k].tile.is_some() && !self.stacks[k].open && (self.set.stack_open == 1 || self.set.stack_open == 2 && n > self.set.panel_over as usize)
    }

    fn paths_of(&self, k: usize) -> Vec<PathBuf> {
        self.stacks[k].files.iter().map(|&i| self.files[i].item.path.clone()).collect()
    }

    /// A tile's place on the screen.
    fn on_screen(&self, h: Hit) -> Option<RECT> {
        let t = self.tile_of(h)?;
        let mut p = POINT { x: t.x.to as i32, y: t.y.to as i32 };
        let _ = unsafe { ClientToScreen(self.hwnd, &mut p) };
        Some(RECT { left: p.x, top: p.y, right: p.x + self.look.tile_w as i32, bottom: p.y + self.look.tall(t.short) as i32 })
    }

    /// Size of the icons a tile shows, and their middle on the screen.
    fn icon_spot(&self, h: Hit) -> Option<(f32, POINT)> {
        let t = self.tile_of(h).filter(|t| t.shown)?;
        let fan = matches!(h, Hit::Stack(k) if self.stacks[k].files.len() > 1 && !self.set.newest_only());
        let size = if fan { (self.look.icon * 0.86).round() } else { self.look.icon };
        let mut p = POINT { x: (t.x.to - self.look.trim() + self.look.icon_at.0 + self.look.icon / 2.0) as i32, y: (t.y.to + self.look.icon_at.1 + self.look.icon - size / 2.0) as i32 };
        let _ = unsafe { ClientToScreen(self.hwnd, &mut p) };
        Some((size, p))
    }

    fn cursor_file(&self) -> Option<PathBuf> {
        let Some(Hit::File(id)) = self.cursor else { return None };
        self.files.iter().find(|f| f.id == id).map(|f| f.item.path.clone())
    }

    /// Selected files, in screen order.
    fn chosen(&self) -> Vec<PathBuf> {
        self.in_order().iter().filter(|id| self.selected.contains(id)).filter_map(|id| self.files.iter().find(|f| f.id == *id)).map(|f| f.item.path.clone()).collect()
    }

    /// What a drag that starts on the pressed tile takes along.
    fn drag_from(&mut self, x: f32, y: f32) -> Result<Vec<PathBuf>> {
        let far = unsafe { GetSystemMetrics(SM_CXDRAG) } as f32;
        if (x - self.start.0).abs() < far && (y - self.start.1).abs() < far {
            return Ok(vec![]);
        }
        self.from = self.pressed;
        self.dragged = match self.pressed.take() {
            Some(Hit::File(id)) if !self.selected.contains(&id) => [id].into(), // Ctrl+click took it out
            Some(Hit::File(_)) => self.selected.clone(),
            Some(Hit::Stack(k)) => self.stacks[k].files.iter().map(|&i| self.files[i].id).collect(),
            _ => return Ok(vec![]),
        };
        self.paint()?;
        Ok(self.files.iter().filter(|f| self.dragged.contains(&f.id)).map(|f| f.item.path.clone()).collect())
    }

    /// Arrow keys: the next tile in that direction. Shift extends the selection over files.
    fn step(&mut self, k: VIRTUAL_KEY, shift: bool) -> Result<()> {
        let all: Vec<(Hit, f32, f32)> = (self.stacks.iter().enumerate().filter_map(|(k, s)| s.tile.as_ref().map(|t| (Hit::Stack(k), t))))
            .chain(self.files.iter().map(|f| (Hit::File(f.id), &f.tile)))
            .chain([(Hit::Bin, &self.bin)])
            .filter(|(_, t)| t.shown)
            .map(|(h, t)| (h, t.x.to, t.home))
            .collect();
        let range = shift && self.anchor.is_some();
        let upright = k == VK_UP || k == VK_DOWN;
        let dir = if k == VK_DOWN || k == VK_RIGHT { 1.0 } else { -1.0 };
        let nearest = |score: &dyn Fn(f32, f32) -> Option<f32>| {
            all.iter()
                .filter(|(h, ..)| !range || matches!(h, Hit::File(_)))
                .filter_map(|&(h, x, y)| score(x, y).map(|s| (h, s)))
                .min_by(|a, b| a.1.total_cmp(&b.1))
                .map(|(h, _)| h)
        };
        let next = match all.iter().find(|(h, ..)| Some(*h) == self.cursor) {
            None => nearest(&|x, y| (x >= 0.0 && x < self.size.0).then_some(if self.set.align_left { x } else { -x } * 100.0 + y)),
            Some(&(_, fx, fy)) => nearest(&|x, y| {
                let ahead = if upright { (x - fx).abs() < 1.0 && (y - fy) * dir > 1.0 } else { (x - fx) * dir > 1.0 };
                ahead.then(|| (x - fx).abs() * 100.0 + (y - fy).abs())
            }),
        };
        match next {
            None => return Ok(()),
            Some(Hit::File(id)) if range => {
                let order = self.in_order();
                let at = |id| order.iter().position(|&o| Some(o) == id);
                if let (Some(a), Some(b)) = (at(self.anchor), at(Some(id))) {
                    self.selected = order[a.min(b)..=a.max(b)].iter().copied().collect();
                }
            }
            Some(Hit::File(id)) => self.select_only(Some(id)),
            Some(_) => self.select_only(None),
        }
        self.cursor = next;
        next.map_or(Ok(()), |h| self.ensure_visible(h))?;
        self.paint()
    }

    /// The bin shows whether it is empty.
    fn look_at_bin(&mut self) {
        self.pixels.remove(&BIN_ID);
        self.want_icon(BIN_ID, shell::BIN.into());
    }

    fn bench_step(&mut self) -> Result<bool> {
        if !self.asked.is_empty() {
            return Ok(true);
        }
        let real: Vec<usize> = (0..self.stacks.len()).filter(|&k| self.stacks[k].tile.is_some()).collect();
        if real.is_empty() || self.bench >= real.len() * 2 * BENCH_CYCLES {
            // Explorer's menu loads the menu programs of other makers into this process: see what that costs.
            let one: Vec<PathBuf> = self.files.iter().find(|f| f.item.kind > 1).map(|f| f.item.path.clone()).into_iter().collect();
            for _ in 0..2 {
                let t0 = Instant::now();
                let made = shell::count_menu(&one);
                self.note(&format!("file menu: {made:?} items, {:.0} ms", t0.elapsed().as_secs_f64() * 1000.0));
            }
            self.note("bench done");
            return Ok(false);
        }
        self.toggle(real[self.bench / 2 % real.len()])?;
        self.bench += 1;
        Ok(true)
    }
}

/// Runs f on the app; an error ends the program with its text in the log (the guard brings Explorer's icons back).
fn with<T: Default>(f: impl FnOnce(&mut App) -> Result<T>) -> T {
    APP.with(|a| {
        let Ok(mut a) = a.try_borrow_mut() else { return T::default() };
        let Some(app) = a.as_mut() else { return T::default() };
        f(app).unwrap_or_else(|e| {
            app.note(&format!("ERROR {e:?}"));
            std::process::exit(1)
        })
    })
}

fn report(what: &str, done: Result<()>) {
    if let Err(e) = done {
        with(|a| Ok(a.note(&format!("{what}: {e:?}"))));
    }
}

/// Windows' accent colour may be another one: badges that follow it are drawn again.
fn accent_changed() {
    if with(|a| Ok(a.look.badge != a.set.badge())) {
        settings_changed();
        taskbar::recolor();
    }
}

/// From settings::update.
pub fn settings_changed() {
    with(|a| a.apply());
    update_panel();
    panel::settings_changed();
    prefs::refresh();
}

// ---- stacks (a panel is a window of its own: made outside with()) ----

/// Opens or closes a stack, as a panel or spread. select: a file in it. False: it is not spread over the desktop.
fn open_stack(k: usize, select: Option<&Path>, rename: bool) -> bool {
    if panel::group_open() == Some(k) {
        return false;
    }
    if !with(|a| Ok(a.use_panel(k))) {
        with(|a| a.toggle(k));
        return true;
    }
    let Some((at, paths, left)) = with(|a| {
        a.cursor = Some(Hit::Stack(k));
        a.selected.clear();
        a.paint()?;
        Ok(a.on_screen(Hit::Stack(k)).map(|r| (r, a.paths_of(k), a.set.align_left)))
    }) else { return false };
    panel::group(k, paths, at, left, select, rename);
    false
}

/// The desktop changed: the open panel follows.
fn update_panel() {
    if let Some(k) = panel::group_open() {
        panel::update_group(with(|a| Ok(a.paths_of(k))));
    }
}

fn rescan(animate: bool) {
    with(|a| a.rescan(animate));
    update_panel();
}

fn close_stacks() {
    panel::close_all();
    with(|a| {
        for k in 0..a.stacks.len() {
            if a.stacks[k].open {
                a.toggle(k)?;
            }
        }
        a.select_only(None);
        a.paint()
    });
}

/// Every file on the desktop, in the order of the stacks.
fn desktop_files() -> Vec<Item> {
    with(|a| Ok(shell::order().flat_map(|k| &a.stacks[k].files).map(|&i| a.files[i].item.clone()).collect()))
}

/// Selects these files, opening the stacks they are in.
fn reveal(paths: &[PathBuf]) {
    let mut kinds: Vec<usize> = with(|a| Ok(a.files.iter().filter(|f| !f.tile.shown && paths.contains(&f.item.path)).map(|f| f.item.group).collect()));
    kinds.sort();
    kinds.dedup();
    for k in kinds {
        if !open_stack(k, paths.first().map(|p| p.as_path()), false) {
            return;
        }
    }
    with(|a| {
        let ids: Vec<u64> = paths.iter().filter_map(|p| a.files.iter().find(|f| f.tile.shown && f.item.path == *p)).map(|f| f.id).collect();
        a.select_only(ids.first().copied());
        a.selected.extend(&ids);
        if let Some(&id) = ids.first() {
            a.ensure_visible(Hit::File(id))?;
        }
        a.paint()
    });
}

/// Ctrl+Shift+N: a folder ready to be named.
fn new_folder(hwnd: HWND) {
    let Some(dir) = with(|a| Ok(a.dirs.first().cloned())) else { return };
    let name = settings::l("Thư mục mới", "New folder");
    let path = (1..).map(|n| dir.join(if n == 1 { name.to_string() } else { format!("{name} ({n})") })).find(|p| !p.exists()).unwrap();
    if std::fs::create_dir(&path).is_err() {
        return;
    }
    rescan(true);
    let hidden = with(|a| Ok(a.files.iter().any(|f| f.item.path == path && !f.tile.shown)));
    if hidden && !open_stack(0, Some(&path), true) {
        return; // named in the panel
    }
    reveal(&[path]);
    unsafe { SetTimer(Some(hwnd), T_NAME, settings::get().anim_ms as u32 + 60, None) };
}

/// Hands the desktop back to Explorer for a while, or takes it again.
fn pause(on: bool) {
    close_stacks();
    let (hwnd, beside) = with(|a| {
        a.paused = on;
        Ok((a.hwnd.0 as isize, a.beside))
    });
    desktop::PAUSED.store(on, Relaxed);
    let _ = unsafe { ShowWindow(HWND(hwnd as _), if on { SW_HIDE } else { SW_SHOWNOACTIVATE }) };
    if !beside {
        desktop::show_icons(on);
    }
    if !on {
        desktop::keep_above_desktop(HWND(hwnd as _));
    }
}

// ---- rename ----

/// Puts the name box over the file the cursor is on.
fn rename_file(hwnd: HWND) {
    let Some((path, name, x, middle, width, scale)) = with(|a| {
        let Some(Hit::File(id)) = a.cursor else { return Ok(None) };
        let l = &a.look;
        Ok(a.files.iter().find(|f| f.id == id && f.tile.shown).map(|f| {
            let (x, y, _, h) = l.label;
            let w = l.name_w();
            (f.item.path.clone(), f.item.name.clone(), f.tile.x.to + x - 4.0 * l.scale, f.tile.y.to + y + h / 2.0, w + 4.0 * l.scale, l.scale)
        }))
    }) else { return };
    let mut p = POINT { x: x as i32, y: middle as i32 };
    let _ = unsafe { ClientToScreen(hwnd, &mut p) };
    let from = path.clone();
    rename::file((p, width as i32, scale), path, name, move |to| {
        if let Some(to) = to {
            with(|a| Ok(a.renamed = Some((from, to))));
        }
        with(|a| a.paint());
    });
    with(|a| a.paint());
}

// ---- drops on our tiles (see drag.rs) ----

static DROPS: drag::Hooks = drag::Hooks { spot: drop_spot, hover: drop_hover, done: drop_done, keep: None };

/// The tile at a screen point, and the file whose drop target is to be asked.
fn drop_spot(hwnd: HWND, mut p: POINT) -> (Option<Hit>, Option<PathBuf>) {
    let _ = unsafe { ScreenToClient(hwnd, &mut p) };
    with(|a| {
        let hit = a.hit(p.x as f32, p.y as f32);
        let path = match hit {
            Some(Hit::Bin) => Some(shell::BIN.into()),
            Some(Hit::File(id)) if !a.dragged.contains(&id) => a.files.iter().find(|f| f.id == id).map(|f| f.item.path.clone()),
            _ => None,
        };
        Ok((hit, path))
    })
}

/// Files hang over a tile: it swells if it takes them; the closed folders stack opens after a moment.
fn drop_hover(hwnd: HWND, hit: Option<Hit>, takes: bool) {
    const FOLDERS: Option<Hit> = Some(Hit::Stack(0));
    unsafe {
        if hit != FOLDERS {
            let _ = KillTimer(Some(hwnd), T_SPRING);
        } else if with(|a| Ok(a.hover != FOLDERS && !a.stacks[0].open)) {
            SetTimer(Some(hwnd), T_SPRING, 600, None);
        }
    }
    with(|a| {
        a.hover = hit;
        a.over = a.drop_on.and_then(|h| a.icon_spot(h)).map(|s| s.1);
        let on = hit.filter(|_| takes);
        if on == a.drop_on {
            return Ok(());
        }
        for (h, size) in [(a.drop_on, 1.0), (on, 1.12)] {
            let tile = match h {
                Some(Hit::File(id)) => a.files.iter_mut().find(|f| f.id == id).map(|f| &mut f.tile),
                Some(Hit::Bin) => Some(&mut a.bin),
                _ => None,
            };
            if let Some(t) = tile.filter(|t| t.shown) {
                a.gfx.zoom(t, size, true)?;
            }
        }
        a.drop_on = on;
        a.whole_window(on.is_none()); // room for the swollen tile
        a.paint()
    });
}

fn drop_done(hwnd: HWND) {
    unsafe { SetTimer(Some(hwnd), T_FILES, 400, None) };
    with(|a| {
        a.landed = a.over.take();
        Ok(())
    });
    with(|a| if std::mem::take(&mut a.sprung) && a.stacks[0].open { a.toggle(0) } else { Ok(()) });
}

// ---- keys ----

fn key(hwnd: HWND, k: VIRTUAL_KEY, alt: bool) {
    let down = |k: VIRTUAL_KEY| unsafe { GetKeyState(k.0 as i32) } < 0;
    let (ctrl, shift) = (down(VK_CONTROL), down(VK_SHIFT));
    tip::hide();
    if quick::is_open() {
        match k {
            VK_ESCAPE | VK_SPACE => return quick::close(),
            VK_PRIOR | VK_NEXT => return quick::turn(if k == VK_NEXT { 1 } else { -1 }),
            _ => {}
        }
    }
    if if alt { k == VK_RETURN && search::properties() } else { search::key(k, ctrl, shift) } {
        return;
    }
    let (files, cursor) = with(|a| Ok((a.chosen(), a.cursor)));
    // Copy, cut and delete also work on a whole stack.
    let stack = match cursor {
        Some(Hit::Stack(k)) if files.is_empty() => Some(k),
        _ => None,
    };
    let taken = stack.map_or_else(|| files.clone(), |k| with(|a| Ok(a.paths_of(k))));
    match k {
        VK_RETURN if alt => {
            if !files.is_empty() {
                report("properties", shell::invoke(hwnd, &files, "properties"));
            }
        }
        VK_ESCAPE => {
            if with(|a| Ok(!a.cut.is_empty())) {
                drag::clear_clipboard(); // gives up a cut first, like Explorer
            } else {
                close_stacks();
            }
        }
        VK_LEFT | VK_RIGHT | VK_UP | VK_DOWN if !ctrl => {
            with(|a| a.step(k, shift));
            if quick::is_open() {
                match with(|a| Ok(a.cursor_file())) {
                    Some(f) => quick::show(&f),
                    None => quick::close(),
                }
            }
        }
        VK_SPACE if !ctrl && !files.is_empty() && search::state().is_none() => {
            // Of several files the one the keys stand on.
            quick::show(&with(|a| Ok(a.cursor_file())).filter(|f| files.contains(f)).unwrap_or_else(|| files[0].clone()));
        }
        VK_A if ctrl => with(|a| {
            a.selected = a.in_order().into_iter().collect();
            a.paint()
        }),
        VK_C if ctrl && shift && !files.is_empty() => report("copy path", shell::invoke(hwnd, &files, "copyaspath")),
        VK_C | VK_X if ctrl && !shift && !taken.is_empty() => report("copy", drag::copy(&taken, k == VK_X)),
        VK_V if ctrl => {
            if let Some(dir) = with(|a| Ok(a.dirs.first().cloned())) {
                report("paste", shell::paste(hwnd, &dir));
            }
        }
        VK_N if ctrl && shift => new_folder(hwnd),
        VK_Z | VK_Y if ctrl => desktop::undo(k == VK_Y),
        VK_DELETE if stack.is_some() => menus::delete_stack(hwnd, stack.unwrap()),
        VK_DELETE if !taken.is_empty() => shell::file_op(FO_DELETE, taken, None, !shift), // Shift: for good, Windows asks
        VK_F2 => rename_file(hwnd),
        VK_F5 => rescan(true),
        VK_RETURN if !files.is_empty() => shell::open(files),
        VK_RETURN => match cursor {
            Some(Hit::Stack(k)) => _ = open_stack(k, None, false),
            Some(Hit::Bin) => shell::open(vec![shell::BIN.into()]),
            _ => {}
        },
        VK_APPS | VK_F10 if (k == VK_APPS || shift) && cursor.is_some() => {
            let Some(r) = with(|a| Ok(a.on_screen(a.cursor.unwrap()))) else { return };
            tile_menu(hwnd, cursor, POINT { x: r.left + 40, y: r.top + 40 });
        }
        _ => {}
    }
}

/// The right-click menu of a tile.
fn tile_menu(hwnd: HWND, on: Option<Hit>, at: POINT) {
    match on {
        Some(Hit::File(_)) => {
            if menus::file(hwnd, &with(|a| Ok(a.chosen())), at) {
                rename_file(hwnd);
            }
        }
        Some(Hit::Bin) => menus::bin(hwnd, at),
        Some(Hit::Stack(k)) => menus::stack(hwnd, k, at),
        _ => {}
    }
}

fn tray(hwnd: HWND, add: bool) {
    unsafe {
        let mut d = NOTIFYICONDATAW { cbSize: size_of::<NOTIFYICONDATAW>() as u32, hWnd: hwnd, uID: 1, ..Default::default() };
        if !add {
            let _ = Shell_NotifyIconW(NIM_DELETE, &d);
            return;
        }
        d.uFlags = NIF_ICON | NIF_MESSAGE | NIF_TIP;
        d.uCallbackMessage = WM_TRAY;
        d.hIcon = menus::tray_icon().unwrap_or_default();
        for (to, c) in d.szTip.iter_mut().zip("Desktop Stacks Rust".encode_utf16()) {
            *to = c;
        }
        if !Shell_NotifyIconW(NIM_MODIFY, &d).as_bool() {
            let _ = Shell_NotifyIconW(NIM_ADD, &d);
        }
        let _ = DestroyIcon(d.hIcon);
    }
}

// ---- window ----

thread_local!(static EXPLORER_BACK: u32 = unsafe { RegisterWindowMessageW(w!("TaskbarCreated")) });

/// Up is positive. With Ctrl it resizes the icons, like the Windows desktop.
fn wheel(delta: i32) {
    if unsafe { GetKeyState(VK_CONTROL.0 as i32) } >= 0 {
        return with(|a| a.scroll_by(if delta > 0 { -1 } else { 1 }));
    }
    let now = settings::get().icon_size;
    let i = settings::SIZES.iter().position(|&s| s >= now).unwrap_or(3);
    let to = settings::SIZES[if delta > 0 { (i + 1).min(settings::SIZES.len() - 1) } else { i.saturating_sub(1) }];
    if to != now {
        settings::update(|s| s.icon_size = to);
    }
}

extern "system" fn wndproc(hwnd: HWND, msg: u32, w: WPARAM, l: LPARAM) -> LRESULT {
    let (x, y) = ((l.0 & 0xFFFF) as i16 as f32, ((l.0 >> 16) & 0xFFFF) as i16 as f32);
    let timer = |id: usize, ms: u32| _ = unsafe { SetTimer(Some(hwnd), id, ms, None) };
    let on_desktop = || ON_DESKTOP.load(Relaxed);
    unsafe {
        match msg {
            WM_ICON => with(|a| a.icons_ready()),
            WM_FILES => timer(T_FILES, 400),
            WM_LANDED => with(|a| {
                a.dragged.clear();
                a.paint()
            }),
            WM_BIN => timer(T_BIN, 500),
            WM_CLIPBOARDUPDATE => {
                let cut = drag::cut_files();
                with(|a| {
                    a.cut = cut.into_iter().collect();
                    a.paint()
                })
            }
            WM_TIMER => match w.0 {
                T_BENCH => {
                    if !with(|a| a.bench_step()) {
                        let _ = DestroyWindow(hwnd);
                    }
                }
                T_OWNER => {
                    if desktop::click_over() {
                        let _ = KillTimer(Some(hwnd), T_OWNER);
                        desktop::unown(hwnd);
                    }
                }
                T_MEMORY => {
                    with(|a| Ok(a.note("running")));
                    if shell::new_day() {
                        rescan(true); // what was today's is not any more
                    }
                }
                T_FIT if !desktop::ready() => {} // Explorer is still starting: next tick
                id => {
                    let _ = KillTimer(Some(hwnd), id);
                    match id {
                        T_FILES => {
                            rescan(true);
                            quick::check();
                        }
                        T_ACCENT => accent_changed(),
                        T_BIN => with(|a| Ok(a.look_at_bin())),
                        T_TRIM => with(|a| Ok(a.gfx.trim())),
                        T_SPRING => {
                            if !with(|a| Ok(a.stacks[0].open)) {
                                let spread = open_stack(0, None, false);
                                with(|a| Ok(a.sprung = spread));
                            }
                        }
                        T_NAME => rename_file(hwnd),
                        T_UNDIM => with(|a| {
                            a.dragged.clear();
                            a.paint()
                        }),
                        T_REGION => with(|a| {
                            if !a.band_shown {
                                a.whole_window(false);
                            }
                            Ok(())
                        }),
                        T_FIT => {
                            if !with(|a| Ok(a.beside || a.paused)) {
                                desktop::show_icons(false);
                            }
                            with(|a| a.fit())
                        }
                        _ => desktop::keep_above_desktop(hwnd),
                    }
                }
            },

            WM_LBUTTONDOWN => {
                search::close();
                tip::hide();
                quick::close();
                PANEL_WAS.set(panel::group_open());
                if on_desktop() {
                    desktop::take_focus(hwnd);
                }
                with(|a| a.press(x, y));
                SetCapture(hwnd); // a quick drag leaves the tile, and so our window, at once
            }
            WM_LBUTTONUP => {
                let _ = ReleaseCapture();
                if let Some(k) = with(|a| a.release(x, y)) {
                    if PANEL_WAS.take() == Some(k) {
                        panel::close_all(); // the press has closed it already, most of the time
                    } else {
                        open_stack(k, None, false);
                    }
                }
            }
            WM_LBUTTONDBLCLK => with(|a| {
                // The first click may have moved the tile away from under the mouse.
                let on = a.clicked.filter(|h| !matches!(h, Hit::Arrow(_)) && a.tile_of(*h).is_some_and(|t| t.shown)).or(a.hit(x, y));
                a.press_on(on, x, y)?;
                match a.pressed.take() {
                    Some(Hit::File(_)) => shell::open(a.chosen()),
                    Some(Hit::Bin) => shell::open(vec![shell::BIN.into()]),
                    _ => {}
                }
                Ok(())
            }),
            WM_RBUTTONUP => {
                let on = with(|a| {
                    let on = a.hit(x, y);
                    match on {
                        Some(Hit::File(id)) if a.selected.contains(&id) => {}
                        Some(Hit::File(id)) => a.select_only(Some(id)),
                        _ => a.select_only(None),
                    }
                    a.cursor = on;
                    a.paint()?;
                    Ok(on)
                });
                tile_menu(hwnd, on, ui::mouse());
            }
            WM_MOUSEMOVE => {
                if w.0 & 1 != 0 && with(|a| Ok(a.pressed.is_some())) {
                    let files = with(|a| a.drag_from(x, y));
                    if !files.is_empty() {
                        let _ = ReleaseCapture();
                        let (size, newest) = with(|a| {
                            (a.over, a.landed) = (None, None);
                            let newest = match a.from {
                                Some(Hit::Stack(k)) if a.set.newest_only() => a.stacks[k].files.iter().map(|&i| &a.files[i].item).max_by_key(|i| i.stamp).map(|i| i.path.clone()),
                                _ => None,
                            };
                            Ok((a.from.and_then(|h| a.icon_spot(h)).map_or(a.look.icon, |s| s.0), newest))
                        });
                        report("drag", drag::drag(hwnd, &files, true, false, size, newest).map(|(dropped, ghost)| {
                            let (landed, home) = with(|a| Ok((a.landed, a.from.and_then(|h| a.icon_spot(h)))));
                            ghost.end(match (landed, home) {
                                _ if !dropped => home.map_or(End::Gone, |h| End::Home(h.1, hwnd.0 as isize, WM_LANDED)),
                                (Some(p), _) => End::Into(p),
                                _ => End::Gone,
                            });
                        }));
                        // Moved files go with the next look at the folder: faded until then, not a flash.
                        timer(T_UNDIM, 1200);
                        drop_done(hwnd);
                    }
                    return LRESULT(0);
                }
                let mut t = TRACKMOUSEEVENT { cbSize: size_of::<TRACKMOUSEEVENT>() as u32, dwFlags: TME_LEAVE, hwndTrack: hwnd, dwHoverTime: 0 };
                let _ = TrackMouseEvent(&mut t);
                let now = with(|a| {
                    let h = a.hit(x, y);
                    if h == a.hover {
                        return Ok(None);
                    }
                    a.hover = h;
                    a.paint()?;
                    Ok(Some(a.files.iter().find(|f| h == Some(Hit::File(f.id))).map(|f| f.item.clone())))
                });
                if let Some(item) = now {
                    tip::over(item.as_ref(), false);
                }
            }
            WM_MOUSELEAVE => {
                tip::over(None, false);
                with(|a| {
                    a.hover = None;
                    a.paint()
                })
            }
            WM_KEYDOWN if w.0 == VK_ESCAPE.0 as usize && !on_desktop() => _ = DestroyWindow(hwnd),
            WM_KEYDOWN if w.0 == VK_SPACE.0 as usize && l.0 >> 30 & 1 != 0 => {} // held down
            WM_KEYDOWN => key(hwnd, VIRTUAL_KEY(w.0 as u16), false),
            WM_CHAR => search::typed(w.0 as u16),
            WM_SYSKEYDOWN if w.0 == VK_RETURN.0 as usize || w.0 == VK_F10.0 as usize => key(hwnd, VIRTUAL_KEY(w.0 as u16), w.0 == VK_RETURN.0 as usize),
            WM_MOUSEWHEEL => {
                tip::hide();
                wheel((w.0 >> 16) as i16 as i32)
            }
            WM_SYSKEYDOWN if w.0 == VK_F4.0 as usize && on_desktop() => report("shutdown", shell::shutdown_dialog()),

            // The empty desktop, from the mouse hook.
            desktop::WM_WHEEL => wheel(if w.0 == 1 { -1 } else { 1 }),
            desktop::WM_OVER_BAR => taskbar::drag_over_bar(w.0 == 1),
            desktop::WM_DOWN => {
                search::close();
                quick::close();
                with(|a| {
                if x < 0.0 || y < 0.0 || x > a.size.0 || y > a.size.1 {
                    return Ok(()); // another monitor
                }
                if w.0 == 0 {
                    a.select_only(None);
                }
                a.cursor = None;
                a.band = Some((x, y, a.selected.clone()));
                a.paint()
                })
            }
            desktop::WM_MOVE => {
                desktop::move_taken();
                with(|a| a.band_to(x, y))
            }
            desktop::WM_UP => {
                if with(|a| Ok(a.band.is_some())) {
                    with(|a| a.band_end());
                    desktop::take_focus(hwnd); // keys go to us now
                }
            }
            desktop::WM_OWNED => timer(T_OWNER, 400),
            desktop::WM_FRONT => {
                let mut pid = 0;
                GetWindowThreadProcessId(GetForegroundWindow(), Some(&mut pid));
                if pid != std::process::id() {
                    tip::hide();
                    quick::close();
                }
                desktop::keep_above_desktop(hwnd);
                // The desktop may move after the focus did: on the second Win+D it drops back late.
                for (i, ms) in [150, 500, 1000].into_iter().enumerate() {
                    timer(T_ABOVE + i, ms);
                }
            }

            WM_TRAY => match l.0 as u32 {
                WM_RBUTTONUP => menus::tray(hwnd),
                WM_LBUTTONDBLCLK => prefs::show(None),
                _ => {}
            },
            WM_WINDOWPOSCHANGING if on_desktop() => desktop::hold_place(hwnd, &mut *(l.0 as *mut WINDOWPOS)),
            WM_DISPLAYCHANGE | WM_DPICHANGED if on_desktop() => timer(T_FIT, 300),
            WM_SETTINGCHANGE if on_desktop() && w.0 as u32 == SPI_SETWORKAREA.0 => timer(T_FIT, 300),
            WM_SETTINGCHANGE | WM_DWMCOLORIZATIONCOLORCHANGED => {
                timer(T_ACCENT, 300); // Windows sends several in a row
                if msg == WM_SETTINGCHANGE && on_desktop() {
                    tray(hwnd, true); // light or dark taskbar
                }
                return DefWindowProcW(hwnd, msg, w, l);
            }
            WM_ENDSESSION if w.0 != 0 && on_desktop() => desktop::show_icons(true),
            WM_INITMENUPOPUP | WM_DRAWITEM | WM_MEASUREITEM => {
                // Explorer's menu draws and fills parts of itself (Open with, Send to).
                let menu = menus::OPEN.with(|m| m.borrow().clone());
                match menu {
                    Some(m) => _ = m.HandleMenuMsg(msg, w, l),
                    None => return DefWindowProcW(hwnd, msg, w, l),
                }
            }
            WM_DESTROY => {
                if on_desktop() {
                    tray(hwnd, false);
                    if !with(|a| Ok(a.beside)) {
                        desktop::show_icons(true);
                    }
                }
                let _ = RevokeDragDrop(hwnd);
                PostQuitMessage(0)
            }
            _ if msg == EXPLORER_BACK.with(|m| *m) && on_desktop() => {
                tray(hwnd, true);
                timer(T_FIT, 500);
            }
            _ => return DefWindowProcW(hwnd, msg, w, l),
        }
    }
    LRESULT(0)
}

fn main() -> Result<()> {
    let args: Vec<String> = std::env::args().collect();
    let has = |a: &str| args.iter().any(|x| x == a);
    let after = |a: &str| args.iter().position(|x| x == a).and_then(|i| args.get(i + 1));
    if let Some(pid) = after("--guard").and_then(|p| p.parse().ok()) {
        desktop::guard(pid);
        return Ok(());
    }
    if has("--read") {
        quick::reader();
        return Ok(());
    }
    let mode = if has("--bench") { Mode::Bench } else if has("--try") { Mode::Try } else { Mode::Desktop };
    let beside = has("--beside");
    let folder = after("--folder");
    settings::set_dir(after("--data").map(PathBuf::from));
    settings::load();
    unsafe {
        SetProcessDpiAwarenessContext(DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2)?;
        if mode == Mode::Desktop {
            if !beside && FindWindowW(w!("StacksRust"), None).is_ok() {
                if let Some(f) = folder {
                    taskbar::hand_over(f);
                }
                return Ok(()); // already running
            }
            if !beside && desktop::wpf_version_active() {
                let text = w!("Desktop Stacks (bản đang dùng) còn hiện trên desktop.\n\nBấm chuột phải vào icon của nó ở khay hệ thống, chọn Tạm dừng / Pause, rồi mở lại bản Rust.");
                MessageBoxW(None, text, w!("Desktop Stacks Rust"), MB_ICONINFORMATION);
                return Ok(());
            }
        }
        OleInitialize(None)?; // the file menu copies and cuts through OLE
        let exe = std::env::current_exe().expect("own path");
        let log = std::fs::File::create(exe.with_extension("log")).expect("log file");
        if let Ok(l) = log.try_clone() {
            std::panic::set_hook(Box::new(move |p| _ = writeln!(&mut &l, "PANIC {p}")));
        }
        let inst: HINSTANCE = GetModuleHandleW(None)?.into();
        RegisterClassW(&WNDCLASSW {
            style: CS_DBLCLKS,
            lpfnWndProc: Some(wndproc),
            hInstance: inst,
            hCursor: LoadCursorW(None, IDC_ARROW)?,
            lpszClassName: w!("StacksRust"),
            ..Default::default()
        });
        let r = desktop::work_area();
        let (w, h) = (r.right - r.left, r.bottom - r.top);
        let layer = if mode == Mode::Try { Default::default() } else { WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE };
        let hwnd = CreateWindowExW(WS_EX_NOREDIRECTIONBITMAP | layer, w!("StacksRust"), w!("Desktop Stacks Rust"), WS_POPUP, r.left, r.top, w, h, None, None, Some(inst), None)?;
        if mode == Mode::Desktop {
            // Aero Peek (mouse on a taskbar thumbnail) hides all other windows: the icons belong to the desktop and stay.
            if let Err(e) = DwmSetWindowAttribute(hwnd, DWMWA_EXCLUDED_FROM_PEEK, &BOOL::from(true) as *const _ as _, 4) {
                _ = writeln!(&mut &log, "excluded from peek: {e}");
            }
        }

        let look = Look::new(GetDpiForWindow(hwnd) as f32 / 96.0, &settings::get());
        let size = (w as f32, h as f32);
        let (ask, icons) = shell::icon_maker(hwnd, WM_ICON);
        let dirs = after("--dir").map_or_else(shell::desktop_dirs, |d| vec![PathBuf::from(d)]);
        shell::watch(hwnd, &dirs, WM_FILES);
        shell::watch(hwnd, &[shell::BIN.into()], WM_BIN);
        let gfx = Gfx::new(hwnd, &look, has("--gpu"), if has("--groups") { Some((size, 0.75)) } else { (mode == Mode::Try).then_some((size, 0.15)) })?;
        ui::init(hwnd, gfx.dcomp.clone(), gfx.dwrite.clone());
        ui::dark_menus();
        let mut app = App {
            hwnd, mode, beside,
            bin: gfx.tile(&look, false)?,
            gfx,
            look, size, dirs,
            set: settings::get(),
            scroll: 0, max_scroll: 0, cols: 1, arrows: [None; 2], full: None, known: None, paused: false,
            files: vec![],
            stacks: (0..shell::STACKS).map(|_| Stack::default()).collect(),
            next_id: 0,
            ask, icons,
            asked: HashSet::new(),
            pixels: HashMap::new(),
            selected: HashSet::new(),
            anchor: None, cursor: None, start: (0.0, 0.0), dragged: HashSet::new(), from: None, over: None, landed: None, cut: HashSet::new(), drop_on: None, sprung: false, renamed: None,
            hover: None, pressed: None, clicked: None, narrow: false, band: None, band_shown: false,
            started: Instant::now(),
            bench: 0,
            log,
        };
        app.note(&format!("window {w}x{h}, scale {}", app.look.scale));
        app.look_at_bin();
        app.rescan(false)?;
        APP.with(|a| *a.borrow_mut() = Some(app));

        let mut check_with = None;
        if mode != Mode::Bench {
            let target = drag::accept_drops(hwnd, &DROPS)?;
            if has("--check") {
                check_with = Some(target);
            }
            AddClipboardFormatListener(hwnd)?;
        }
        if mode == Mode::Desktop {
            if !beside {
                // First the way back, then hide Explorer's icons.
                std::process::Command::new(&exe).args(["--guard", &std::process::id().to_string()]).spawn().expect("guard");
                desktop::show_icons(false);
                if taskbar::taken() {
                    with(|a| Ok(a.note("the WPF version is running: it keeps the taskbar stacks")));
                } else {
                    report("taskbar", taskbar::start());
                }
            }
            ON_DESKTOP.store(true, Relaxed);
            desktop::watch(hwnd);
            tray(hwnd, true);
            shell::new_day();
            SetTimer(Some(hwnd), T_MEMORY, 600_000, None);
            shell::warm_menu(with(|a| Ok(a.files.iter().find(|f| f.item.kind > 1).map(|f| f.item.path.clone()))));
        }
        let _ = ShowWindow(hwnd, if mode == Mode::Try { SW_SHOW } else { SW_SHOWNOACTIVATE });
        match mode {
            Mode::Desktop => desktop::keep_above_desktop(hwnd),
            Mode::Bench => {
                let _ = SetWindowPos(hwnd, Some(HWND_BOTTOM), 0, 0, 0, 0, SWP_NOACTIVATE | SWP_NOSIZE | SWP_NOMOVE);
                SetTimer(Some(hwnd), T_BENCH, 350, None);
            }
            Mode::Try => {}
        }
        if let Some(f) = folder {
            panel::toggle(&links::whole(f));
        }
        if let Some(target) = check_with {
            let dir = PathBuf::from(after("--dir").expect("--check needs --dir"));
            report("check", match after("--popups") {
                _ if has("--frames") => check::frames(after("--frames").map(PathBuf::from).unwrap_or_default()),
                _ if has("--bars") => check::bars(hwnd, dir, after("--bars").map(PathBuf::from).unwrap_or_default()),
                _ if has("--groups") => check::groups(hwnd, after("--groups").map(PathBuf::from).unwrap_or_default()),
                _ if has("--contents") => check::contents(hwnd, after("--contents").map(PathBuf::from).unwrap_or_default()),
                _ if has("--looks") => check::looks(hwnd, after("--looks").map(PathBuf::from).unwrap_or_default()),
                _ if has("--accent") => check::accent(hwnd),
                _ if has("--ram") => check::ram(),
                _ if has("--names") => check::names(hwnd, after("--names").map(PathBuf::from).unwrap_or_default()),
                _ if has("--pins") => check::pins(hwnd, dir, after("--pins").map(PathBuf::from).unwrap_or_default()),
                _ if has("--quick") => check::quick(hwnd, dir, after("--quick").map(PathBuf::from).unwrap_or_default()),
                _ if has("--menus") => check::menus(hwnd, dir, after("--menus").map(PathBuf::from).unwrap_or_default()),
                Some(shots) => check::popups(hwnd, dir, shots.into()),
                None => check::run(hwnd, dir, target, !has("--no-clipboard")),
            });
            with(|a| Ok(a.note("check done")));
            let _ = DestroyWindow(hwnd);
        }
        let mut m = MSG::default();
        while GetMessageW(&mut m, None, 0, 0).as_bool() {
            let _ = TranslateMessage(&m); // makes the letters for the name box and the search
            DispatchMessageW(&m);
        }
        ui::done();
        APP.with(|a| *a.borrow_mut() = None);
    }
    Ok(())
}
