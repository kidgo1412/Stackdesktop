//! The taskbar side of the stacks pinned there: clicks on their buttons (handed over by the launcher), the glow and count
//! badge for new files, and stacks that open while files are held over their button.
//! Windows lets no program change a pinned button, so all marks are small windows over it.
use crate::{bag, drag, links::{self, Link}, panel, settings, shell, ui, ui::{r, At, R}};
use std::{
    cell::RefCell,
    collections::{HashMap, HashSet},
    path::{Path, PathBuf},
    sync::{mpsc::{channel, Receiver, Sender}, Mutex, OnceLock},
    time::Instant,
};
use windows::{
    core::*,
    Win32::{
        Foundation::*,
        Graphics::Gdi::*,
        Storage::FileSystem::*,
        System::{Com::*, DataExchange::COPYDATASTRUCT, Ole::*, SystemServices::MODIFIERKEYS_FLAGS, Threading::*},
        UI::{Accessibility::*, Shell::*, WindowsAndMessaging::*},
    },
};

const WM_HANDED: u32 = WM_APP + 1; // the launcher gave a folder
const WM_NEW: u32 = WM_APP + 2;
const WM_CATCH: u32 = WM_APP + 3; // button places for held files

static IPC: Mutex<isize> = Mutex::new(0);
static LINKS: Mutex<Vec<Link>> = Mutex::new(vec![]);
static WATCHED: Mutex<Vec<PathBuf>> = Mutex::new(vec![]);
static NEW: Mutex<Vec<(PathBuf, PathBuf)>> = Mutex::new(vec![]); // folder, file
static HANDED: Mutex<Vec<(usize, String)>> = Mutex::new(vec![]);
static CATCH: Mutex<Vec<(PathBuf, RECT)>> = Mutex::new(vec![]);
static MARKS: OnceLock<(Sender<Cmd>, u32)> = OnceLock::new(); // and its thread
static FINDER: OnceLock<Sender<(String, For)>> = OnceLock::new();

thread_local! {
    static BADGES: RefCell<HashMap<String, HashSet<PathBuf>>> = RefCell::default(); // button, its new files
    static FLASHED: RefCell<HashMap<String, Instant>> = RefCell::default();
    static CATCHERS: RefCell<Vec<(HWND, PathBuf)>> = const { RefCell::new(vec![]) };
}

fn post(msg: u32) {
    let h = *IPC.lock().unwrap();
    if h != 0 {
        let _ = unsafe { PostMessageW(Some(HWND(h as _)), msg, WPARAM(0), LPARAM(0)) };
    }
}

pub fn stacks() -> Vec<Link> {
    LINKS.lock().unwrap().clone()
}

fn button_of(folder: &Path) -> Option<String> {
    LINKS.lock().unwrap().iter().find(|l| bag::same(&l.folder, folder)).map(|l| l.name.clone())
}

// ---- hand-over ----

const TITLE: PCWSTR = w!("DesktopStacks_Ipc");

/// Main thread, once. The launcher finds this window by its title.
pub fn start() -> Result<()> {
    let hwnd = ui::window(w!("StacksRustIpc"), "DesktopStacks_Ipc", WS_EX_TOOLWINDOW, WS_POPUP, POINT::default(), ipc)?;
    *IPC.lock().unwrap() = hwnd.0 as isize;
    let (ask, asked) = channel();
    let _ = FINDER.set(ask);
    std::thread::spawn(move || finder(asked));
    let (tx, rx) = channel();
    let (id, got) = channel();
    std::thread::spawn(move || marks(rx, id));
    let _ = MARKS.set((tx, got.recv().unwrap_or(0)));
    reload();
    Ok(())
}

/// Another program (the WPF version) has the taskbar stacks.
pub fn taken() -> bool {
    unsafe { FindWindowW(None, TITLE) }.is_ok()
}

/// Gives a folder to the running program. False: there is none.
pub fn hand_over(folder: &str) -> bool {
    unsafe {
        let Ok(w) = FindWindowW(None, TITLE) else { return false };
        let mut pid = 0;
        GetWindowThreadProcessId(w, Some(&mut pid));
        let _ = AllowSetForegroundWindow(pid);
        let text: Vec<u16> = folder.encode_utf16().collect();
        let c = COPYDATASTRUCT { dwData: 1, cbData: text.len() as u32 * 2, lpData: text.as_ptr() as _ };
        SendMessageW(w, WM_COPYDATA, None, Some(LPARAM(&c as *const _ as isize)));
        true
    }
}

unsafe extern "system" fn ipc(hwnd: HWND, msg: u32, w: WPARAM, l: LPARAM) -> LRESULT {
    match msg {
        WM_COPYDATA => {
            let c = &*(l.0 as *const COPYDATASTRUCT);
            if c.lpData.is_null() || c.cbData == 0 || c.cbData > 65536 {
                return LRESULT(0);
            }
            // Only copied here: the launcher waits for this answer.
            let text: Vec<u16> = std::slice::from_raw_parts(c.lpData as *const [u8; 2], c.cbData as usize / 2).iter().map(|b| u16::from_ne_bytes(*b)).collect();
            HANDED.lock().unwrap().push((c.dwData, String::from_utf16_lossy(&text)));
            post(WM_HANDED);
            return LRESULT(1);
        }
        WM_HANDED => {
            let list = std::mem::take(&mut *HANDED.lock().unwrap());
            for (kind, text) in list {
                if kind == 2 {
                    // "folder\nfile\nfile": files dropped on the shortcut or sent to a bag. Only our own stacks take them.
                    let mut parts = text.split('\n').filter(|p| !p.is_empty());
                    let Some(folder) = parts.next().map(links::whole) else { continue };
                    let files: Vec<PathBuf> = parts.map(PathBuf::from).collect();
                    if bag::is(&folder) {
                        bag::add(&folder, &files);
                    } else if button_of(&folder).is_some() && !files.is_empty() {
                        let other_drive = files[0].components().next() != folder.components().next();
                        shell::file_op(if other_drive { FO_COPY } else { FO_MOVE }, files, Some(folder), true);
                    }
                } else if text.len() < 1024 && !text.contains('\n') {
                    panel::toggle(&links::whole(&text));
                }
            }
        }
        WM_NEW => {
            let list = std::mem::take(&mut *NEW.lock().unwrap());
            list.into_iter().for_each(|(folder, file)| mark(&folder, file));
        }
        WM_CATCH => {
            let list = std::mem::take(&mut *CATCH.lock().unwrap());
            if crate::desktop::dragging_over_bar() {
                list.into_iter().for_each(|(folder, at)| _ = catcher(folder, at));
            }
        }
        _ => return DefWindowProcW(hwnd, msg, w, l),
    }
    LRESULT(0)
}

// ---- new files ----

/// Reads the shortcuts again and watches folders not watched yet.
pub fn reload() {
    if *IPC.lock().unwrap() == 0 {
        return; // a test without the taskbar
    }
    let all = links::all();
    let mut watched = WATCHED.lock().unwrap();
    for l in all.iter().filter(|l| !bag::is(&l.folder)) {
        if !watched.iter().any(|w| bag::same(w, &l.folder)) {
            watched.push(l.folder.clone());
            let folder = l.folder.clone();
            std::thread::spawn(move || {
                let _ = watch(&folder);
                WATCHED.lock().unwrap().retain(|w| *w != folder); // gone: watched again after the next reload
            });
        }
    }
    *LINKS.lock().unwrap() = all;
}

/// Any thread: a file is new in a stack or bag.
pub fn new_file(folder: &Path, file: PathBuf) {
    NEW.lock().unwrap().push((folder.to_path_buf(), file));
    post(WM_NEW);
}

/// Waits for new, renamed (browsers rename finished downloads) and written files in one folder.
fn watch(folder: &Path) -> Result<()> {
    unsafe {
        let h = CreateFileW(&HSTRING::from(folder), FILE_LIST_DIRECTORY.0, FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE, None, OPEN_EXISTING, FILE_FLAG_BACKUP_SEMANTICS, None)?;
        let mut buf = vec![0u32; 4096];
        loop {
            let mut n = 0;
            let what = FILE_NOTIFY_CHANGE_FILE_NAME | FILE_NOTIFY_CHANGE_DIR_NAME | FILE_NOTIFY_CHANGE_LAST_WRITE;
            if let Err(e) = ReadDirectoryChangesW(h, buf.as_mut_ptr() as _, buf.len() as u32 * 4, false, what, Some(&mut n), None, None) {
                let _ = CloseHandle(h);
                return Err(e);
            }
            if n == 0 {
                continue; // too many at once
            }
            let mut at = 0;
            loop {
                let i = (buf.as_ptr() as *const u8).add(at) as *const FILE_NOTIFY_INFORMATION;
                let name = std::slice::from_raw_parts((*i).FileName.as_ptr(), (*i).FileNameLength as usize / 2);
                let path = folder.join(String::from_utf16_lossy(name));
                let changed = (*i).Action == FILE_ACTION_MODIFIED;
                let new = changed && path.is_file() || (*i).Action == FILE_ACTION_ADDED || (*i).Action == FILE_ACTION_RENAMED_NEW_NAME;
                if new && worth_a_mark(&path) {
                    new_file(folder, path);
                }
                if (*i).NextEntryOffset == 0 {
                    break;
                }
                at += (*i).NextEntryOffset as usize;
            }
        }
    }
}

/// Not a half-finished download, a lock file of Office or something hidden.
fn worth_a_mark(p: &Path) -> bool {
    use std::os::windows::fs::MetadataExt;
    let ext = p.extension().unwrap_or_default().to_string_lossy().to_lowercase();
    !matches!(ext.as_str(), "tmp" | "crdownload" | "part" | "partial" | "download")
        && !p.file_name().unwrap_or_default().to_string_lossy().starts_with("~$")
        && std::fs::metadata(p).is_ok_and(|m| m.file_attributes() & 0x6 == 0)
}

fn mark(folder: &Path, file: PathBuf) {
    let Some(button) = button_of(folder) else { return };
    let s = settings::get();
    if s.stack_badge {
        let count = BADGES.with(|b| {
            let mut b = b.borrow_mut();
            let files = b.entry(button.clone()).or_default();
            files.insert(file);
            files.len()
        });
        send(Cmd::Badge(button.clone(), count, s.taskbar_color()));
    }
    // One flash for a burst of files.
    let recent = FLASHED.with(|f| f.borrow().get(&button).is_some_and(|t| t.elapsed().as_secs() < 3));
    if s.flash != 0 && !recent && !full_screen() {
        FLASHED.with(|f| f.borrow_mut().insert(button.clone(), Instant::now()));
        find(button, For::Flash(s.flash == 2, s.taskbar_color()));
    }
}

/// The badges already shown take the colour of now.
pub fn recolor() {
    let color = settings::get().taskbar_color();
    BADGES.with(|b| b.borrow().iter().for_each(|(button, files)| send(Cmd::Badge(button.clone(), files.len(), color))));
}

fn full_screen() -> bool {
    unsafe { SHQueryUserNotificationState() }.is_ok_and(|s| s == QUNS_BUSY || s == QUNS_RUNNING_D3D_FULL_SCREEN || s == QUNS_PRESENTATION_MODE)
}

/// The stack is opened: its new files are seen. Gives them back, so the popup can mark them once.
pub fn opened(folder: &Path) -> HashSet<PathBuf> {
    let Some(button) = button_of(folder) else { return HashSet::new() };
    send(Cmd::Clear(button.clone()));
    BADGES.with(|b| b.borrow_mut().remove(&button)).unwrap_or_default()
}

// ---- finding a button: asks Explorer, up to 100 ms, so on a thread of its own ----

enum For {
    Badge,
    Flash(bool, u32), // ripple, colour
    Catch(PathBuf),
    Place(Sender<Option<RECT>>),
}

fn find(button: String, what: For) {
    if let Some(f) = FINDER.get() {
        let _ = f.send((button, what));
    }
}

/// The place of a stack's button. Waits a moment at most.
pub fn button_place(folder: &Path) -> Option<RECT> {
    let (tx, rx) = channel();
    find(button_of(folder)?, For::Place(tx));
    rx.recv_timeout(std::time::Duration::from_millis(400)).ok()?
}

fn finder(asked: Receiver<(String, For)>) {
    unsafe {
        let _ = CoInitializeEx(None, COINIT_MULTITHREADED);
        let Ok(uia) = CoCreateInstance::<_, IUIAutomation>(&CUIAutomation, None, CLSCTX_INPROC_SERVER) else { return };
        for (button, what) in asked {
            let at = look_up(&uia, &button);
            match what {
                For::Badge => send(Cmd::Follow(button, at)),
                For::Flash(ripple, color) => {
                    if let Some((at, _)) = at {
                        send(Cmd::Flash(at, ripple, color));
                    }
                }
                For::Catch(folder) => {
                    if let Some((at, _)) = at {
                        CATCH.lock().unwrap().push((folder, at));
                        post(WM_CATCH);
                    }
                }
                For::Place(tx) => _ = tx.send(at.map(|a| a.0)),
            }
        }
    }
}

/// Its rectangle and the taskbar (one per monitor) that has it.
unsafe fn look_up(uia: &IUIAutomation, name: &str) -> Option<(RECT, isize)> {
    let buttons = uia.CreatePropertyCondition(UIA_ControlTypePropertyId, &UIA_ButtonControlTypeId.0.into()).ok()?;
    for class in [w!("Shell_TrayWnd"), w!("Shell_SecondaryTrayWnd")] {
        let mut tray = None;
        while let Ok(t) = FindWindowExW(None, tray, class, None) {
            tray = Some(t);
            let Ok(list) = uia.ElementFromHandle(t).and_then(|e| e.FindAll(TreeScope_Descendants, &buttons)) else { continue };
            for i in 0..list.Length().unwrap_or(0) {
                let Ok(b) = list.GetElement(i) else { continue };
                let n = b.CurrentName().map(|n| n.to_string()).unwrap_or_default();
                if n.strip_prefix(name).is_some_and(|rest| rest.is_empty() || rest.starts_with(" - ") || rest.starts_with(" pinned")) {
                    return b.CurrentBoundingRectangle().ok().map(|at| (at, t.0 as isize));
                }
            }
        }
    }
    None
}

// ---- badge and glow ----
// The badge is a child of the taskbar: only so it stays visible while Start is open. A child shares its input queue with
// Explorer, so these windows have a thread of their own that never waits for anything.

enum Cmd {
    Badge(String, usize, u32),
    Follow(String, Option<(RECT, isize)>),
    Clear(String),
    Flash(RECT, bool, u32),
}

fn send(c: Cmd) {
    if let Some((tx, thread)) = MARKS.get() {
        let _ = tx.send(c);
        let _ = unsafe { PostThreadMessageW(*thread, WM_APP, WPARAM(0), LPARAM(0)) };
    }
}

struct Badge {
    count: usize,
    color: u32,
    hwnd: HWND,
    tray: isize,
    drawn: Option<(usize, u32, i32)>, // count, colour, scale x 100
    asked: bool,
    missed: u32,
}

struct Flash {
    hwnd: HWND,
    at: RECT,
    ripple: bool,
    color: u32,
    k: f32,
    start: Instant,
}

const ROOM: f32 = 28.0; // around a button, for the glow

unsafe extern "system" fn plain(h: HWND, m: u32, w: WPARAM, l: LPARAM) -> LRESULT {
    DefWindowProcW(h, m, w, l)
}

fn marks(rx: Receiver<Cmd>, id: Sender<u32>) {
    unsafe {
        let _ = CoInitializeEx(None, COINIT_APARTMENTTHREADED);
        let mut m = MSG::default();
        let _ = PeekMessageW(&mut m, None, WM_USER, WM_USER, PM_NOREMOVE); // makes the message queue
        let _ = id.send(GetCurrentThreadId());
        let mut badges: HashMap<String, Badge> = HashMap::new();
        let mut flashes: Vec<Flash> = Vec::new();
        let (mut follow, mut frames) = (0usize, 0usize); // timers
        while GetMessageW(&mut m, None, 0, 0).as_bool() {
            if m.message == WM_TIMER && m.hwnd.is_invalid() {
                if m.wParam.0 == follow {
                    ask_places(&mut badges);
                } else if m.wParam.0 == frames {
                    flashes.retain(|f| {
                        let on = frame(f);
                        if !on {
                            let _ = DestroyWindow(f.hwnd);
                        }
                        on
                    });
                }
            }
            while let Ok(c) = rx.try_recv() {
                match c {
                    Cmd::Badge(button, count, color) => {
                        let b = badges.entry(button).or_insert(Badge { count, color, hwnd: HWND::default(), tray: 0, drawn: None, asked: false, missed: 0 });
                        (b.count, b.color) = (count, color);
                        ask_places(&mut badges);
                    }
                    Cmd::Follow(button, at) => {
                        if let Some(b) = badges.get_mut(&button) {
                            b.asked = false;
                            place(b, at);
                        }
                    }
                    Cmd::Clear(button) => {
                        if let Some(b) = badges.remove(&button) {
                            let _ = DestroyWindow(b.hwnd);
                        }
                    }
                    Cmd::Flash(at, ripple, color) => {
                        let ex = WS_EX_LAYERED | WS_EX_TRANSPARENT | WS_EX_TOPMOST | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE;
                        if let Ok(hwnd) = layered(ex, WS_POPUP, POINT { x: at.left, y: at.top }, None) {
                            flashes.push(Flash { hwnd, at, ripple, color, k: ui::scale(hwnd), start: Instant::now() });
                        }
                    }
                }
            }
            for (timer, wanted, ms) in [(&mut follow, !badges.is_empty(), 1000), (&mut frames, !flashes.is_empty(), 15)] {
                if wanted && *timer == 0 {
                    *timer = SetTimer(None, 0, ms, None);
                } else if !wanted && *timer != 0 {
                    let _ = KillTimer(None, *timer);
                    *timer = 0;
                }
            }
            DispatchMessageW(&m);
        }
    }
}

unsafe fn layered(ex: WINDOW_EX_STYLE, style: WINDOW_STYLE, at: POINT, parent: Option<HWND>) -> Result<HWND> {
    let inst: HINSTANCE = windows::Win32::System::LibraryLoader::GetModuleHandleW(None)?.into();
    RegisterClassW(&WNDCLASSW { lpfnWndProc: Some(plain), hInstance: inst, lpszClassName: w!("StacksRustMark"), ..Default::default() });
    CreateWindowExW(ex, w!("StacksRustMark"), w!("DesktopStacksBadge"), style, at.x, at.y, 1, 1, parent, None, Some(inst), None)
}

/// Gives a layered window its picture. at: screen place, for windows that are not a child.
unsafe fn show(hwnd: HWND, p: &shell::Pixels, at: Option<POINT>, alpha: u8) -> Result<()> {
    let mut bi = BITMAPINFO::default();
    bi.bmiHeader = BITMAPINFOHEADER { biSize: size_of::<BITMAPINFOHEADER>() as u32, biWidth: p.w as i32, biHeight: -(p.h as i32), biPlanes: 1, biBitCount: 32, ..Default::default() };
    let mut bits = std::ptr::null_mut();
    let dc = CreateCompatibleDC(None);
    let bmp = CreateDIBSection(Some(dc), &bi, DIB_RGB_COLORS, &mut bits, None, 0)?;
    std::ptr::copy_nonoverlapping(p.bits.as_ptr(), bits as *mut u8, p.bits.len());
    let old = SelectObject(dc, bmp.into());
    let blend = BLENDFUNCTION { BlendOp: AC_SRC_OVER as u8, SourceConstantAlpha: alpha, AlphaFormat: AC_SRC_ALPHA as u8, ..Default::default() };
    let done = UpdateLayeredWindow(hwnd, None, at.as_ref().map(|p| p as _), Some(&SIZE { cx: p.w as i32, cy: p.h as i32 }), Some(dc), Some(&POINT::default()), COLORREF(0), Some(&blend), ULW_ALPHA);
    SelectObject(dc, old);
    let _ = DeleteObject(bmp.into());
    let _ = DeleteDC(dc);
    done
}

fn ask_places(badges: &mut HashMap<String, Badge>) {
    for (button, b) in badges.iter_mut().filter(|b| !b.1.asked) {
        b.asked = true;
        find(button.clone(), For::Badge);
    }
}

pub fn badge_picture(count: usize, color: u32, k: f32) -> Result<shell::Pixels> {
    let text = if count > 99 { "99+".to_string() } else { count.to_string() };
    let w = (10.0 + 6.5 * text.len() as f32).max(18.0);
    ui::offscreen((32.0 * k) as i32, (18.0 * k) as i32, k, |p| {
        p.fill(r(0.0, 0.0, w, 18.0), 9.0, 0xFF000000 | color)?;
        p.line(&text, r(0.0, -1.0, w, 18.0), 11.0, true, At::Middle, 0xFFFFFFFF, &[])
    })
}

/// Top right on the button, a little inside.
unsafe fn place(b: &mut Badge, at: Option<(RECT, isize)>) {
    let Some((at, tray)) = at else {
        b.missed += 1; // one failed look is no reason to blink
        if b.missed >= 3 {
            let _ = ShowWindow(b.hwnd, SW_HIDE);
        }
        return;
    };
    b.missed = 0;
    // Gone after a restart of Explorer; another taskbar when the button moved to another monitor.
    if !IsWindow(Some(b.hwnd)).as_bool() || tray != b.tray {
        let _ = DestroyWindow(b.hwnd);
        let Ok(h) = layered(WS_EX_LAYERED | WS_EX_TRANSPARENT, WS_CHILD, POINT::default(), Some(HWND(tray as _))) else { return };
        (b.hwnd, b.tray, b.drawn) = (h, tray, None);
    }
    let k = ui::scale(HWND(tray as _));
    let look = Some((b.count, b.color, (k * 100.0) as i32));
    if b.drawn != look && badge_picture(b.count, b.color, k).is_ok_and(|p| show(b.hwnd, &p, None, 255).is_ok()) {
        b.drawn = look;
    }
    let mut p = POINT { x: at.right - (24.0 * k) as i32, y: at.top + (4.0 * k) as i32 };
    let _ = ScreenToClient(HWND(tray as _), &mut p);
    let _ = SetWindowPos(b.hwnd, Some(HWND_TOP), p.x, p.y, 0, 0, SWP_NOSIZE | SWP_NOACTIVATE | SWP_SHOWWINDOW);
}

/// One picture of the glow or ripple; false when it is over.
unsafe fn frame(f: &Flash) -> bool {
    let t = f.start.elapsed().as_secs_f32();
    if t > if f.ripple { 1.2 } else { 1.4 } {
        return false;
    }
    let (w, h) = ((f.at.right - f.at.left) as f32 / f.k, (f.at.bottom - f.at.top) as f32 / f.k);
    let tile = r(ROOM + 3.0, ROOM + 3.0, w - 6.0, h - 6.0); // the button's own rounded tile
    let alpha = |a: f32| ((a.clamp(0.0, 1.0) * 255.0) as u32) << 24 | f.color;
    let glow = || {
        // Fills with the colour and a soft halo, twice.
        const AT: [(f32, f32); 5] = [(0.0, 0.0), (0.25, 1.0), (0.6, 0.3), (0.85, 1.0), (1.4, 0.0)];
        let i = AT.iter().rposition(|a| a.0 <= t).unwrap_or(0).min(3);
        let u = (t - AT[i].0) / (AT[i + 1].0 - AT[i].0);
        AT[i].1 + (AT[i + 1].1 - AT[i].1) * (0.5 - 0.5 * (u * std::f32::consts::PI).cos())
    };
    let p = ui::offscreen(((w + 2.0 * ROOM) * f.k) as i32, ((h + 2.0 * ROOM) * f.k) as i32, f.k, |p| {
        if f.ripple {
            for begin in [0.0, 0.3] {
                let u = (t - begin) / 0.9;
                if (0.0..1.0).contains(&u) {
                    let grow = 0.9 + 0.7 * (1.0 - (1.0 - u).powi(3));
                    let (dw, dh) = (tile.w * (grow - 1.0) / 2.0, tile.h * (grow - 1.0) / 2.0);
                    p.border(R { x: tile.x - dw, y: tile.y - dh, w: tile.w + 2.0 * dw, h: tile.h + 2.0 * dh }, 6.0 * grow, alpha(1.0 - u), 2.5)?;
                }
            }
            return Ok(());
        }
        let a = glow();
        for i in 1..=11 {
            let d = i as f32 * 2.0;
            p.fill(tile.inset(-d, -d), 6.0 + d, alpha(a * 0.065))?;
        }
        p.fill(tile, 6.0, alpha(a * 0.55))
    });
    let room = (ROOM * f.k) as i32;
    if let Ok(p) = p {
        let _ = show(f.hwnd, &p, Some(POINT { x: f.at.left - room, y: f.at.top - room }), 255);
        let _ = ShowWindow(f.hwnd, SW_SHOWNOACTIVATE);
    }
    true
}

// ---- files held over a button ----
// Windows refuses drops on pinned buttons. While something is dragged over the taskbar, a nearly invisible window lies
// over each stack's button; files resting on it open the stack, and they are dropped in there.

pub fn drag_over_bar(on: bool) {
    if !on {
        return clear_catchers();
    }
    if settings::get().spring_open {
        for l in stacks() {
            find(l.name, For::Catch(l.folder));
        }
    }
}

fn clear_catchers() {
    let old = CATCHERS.with(|c| std::mem::take(&mut *c.borrow_mut()));
    for (h, _) in old {
        unsafe {
            let _ = RevokeDragDrop(h);
            let _ = DestroyWindow(h);
        }
    }
}

#[implement(IDropTarget)]
struct Catcher(HWND);

fn catcher(folder: PathBuf, at: RECT) -> Result<()> {
    unsafe {
        let inst: HINSTANCE = windows::Win32::System::LibraryLoader::GetModuleHandleW(None)?.into();
        RegisterClassW(&WNDCLASSW { lpfnWndProc: Some(catch), hInstance: inst, lpszClassName: w!("StacksRustCatcher"), ..Default::default() });
        let ex = WS_EX_LAYERED | WS_EX_TOPMOST | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE;
        let hwnd = CreateWindowExW(ex, w!("StacksRustCatcher"), None, WS_POPUP, at.left, at.top, at.right - at.left, at.bottom - at.top, None, None, Some(inst), None)?;
        SetLayeredWindowAttributes(hwnd, COLORREF(0), 1, LWA_ALPHA)?; // not 0: that would let the drag through
        RegisterDragDrop(hwnd, &IDropTarget::from(Catcher(hwnd)))?;
        let _ = ShowWindow(hwnd, SW_SHOWNOACTIVATE);
        CATCHERS.with(|c| c.borrow_mut().push((hwnd, folder)));
        Ok(())
    }
}

unsafe extern "system" fn catch(hwnd: HWND, msg: u32, w: WPARAM, l: LPARAM) -> LRESULT {
    match msg {
        WM_ERASEBKGND => {
            let c = settings::get().taskbar_color();
            let brush = CreateSolidBrush(COLORREF((c & 255) << 16 | c & 0xFF00 | c >> 16));
            let mut b = RECT::default();
            let _ = GetClientRect(hwnd, &mut b);
            FillRect(HDC(w.0 as _), &b, brush);
            let _ = DeleteObject(brush.into());
            LRESULT(1)
        }
        WM_TIMER => {
            let folder = CATCHERS.with(|c| c.borrow().iter().find(|c| c.0 == hwnd).map(|c| c.1.clone()));
            clear_catchers();
            if let Some(f) = folder {
                panel::open(&f);
            }
            LRESULT(0)
        }
        _ => DefWindowProcW(hwnd, msg, w, l),
    }
}

impl IDropTarget_Impl for Catcher_Impl {
    fn DragEnter(&self, data: Ref<'_, IDataObject>, _: MODIFIERKEYS_FLAGS, _: &POINTL, effect: *mut DROPEFFECT) -> Result<()> {
        unsafe {
            *effect = DROPEFFECT_NONE; // the drop itself goes into the popup
            if data.as_ref().is_some_and(|d| !drag::files_of(d).is_empty()) {
                SetLayeredWindowAttributes(self.0, COLORREF(0), 70, LWA_ALPHA)?;
                SetTimer(Some(self.0), 1, 550, None);
            }
        }
        Ok(())
    }
    fn DragOver(&self, _: MODIFIERKEYS_FLAGS, _: &POINTL, effect: *mut DROPEFFECT) -> Result<()> {
        unsafe { *effect = DROPEFFECT_NONE };
        Ok(())
    }
    fn DragLeave(&self) -> Result<()> {
        unsafe {
            let _ = KillTimer(Some(self.0), 1);
            SetLayeredWindowAttributes(self.0, COLORREF(0), 1, LWA_ALPHA)
        }
    }
    fn Drop(&self, _: Ref<'_, IDataObject>, _: MODIFIERKEYS_FLAGS, _: &POINTL, effect: *mut DROPEFFECT) -> Result<()> {
        unsafe { *effect = DROPEFFECT_NONE };
        Ok(())
    }
}
