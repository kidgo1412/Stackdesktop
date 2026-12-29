//! Desktop files, their icons (made on a background thread) and this process's memory use.
use crate::menu::Entry;
use std::{path::{Path, PathBuf}, sync::mpsc::{channel, Receiver, Sender}};
use windows::{
    core::*,
    Win32::{
        Foundation::*,
        System::{SystemInformation::GetSystemTimeAsFileTime, Time::*},
        Graphics::Gdi::*,
        System::{Com::*, Ole::*, Registry::*, SystemServices::MK_LBUTTON, ProcessStatus::*, Threading::GetCurrentProcess},
        UI::{Shell::*, WindowsAndMessaging::{CreatePopupMenu, DestroyIcon, DestroyMenu, GetIconInfo, GetMenuItemCount, GetMenuItemInfoW, HMENU, MENUITEMINFOW, MFT_SEPARATOR, MIIM_FTYPE, MIIM_ID, MIIM_STRING, MIIM_SUBMENU, PostMessageW, HICON, ICONINFO, SW_SHOWNORMAL}},
    },
};

/// Vietnamese and English label and Segoe Fluent Icons symbol, in screen order (as Kinds.cs). The last five are used
/// instead of the kinds after Shortcuts when files are grouped by date.
pub const KINDS: [(&str, &str, &str); 17] = [
    ("Thư mục", "Folders", "\u{E8B7}"), ("Lối tắt", "Shortcuts", "\u{E71B}"), ("Hình ảnh", "Images", "\u{E8B9}"), ("Tài liệu", "Documents", "\u{E8A5}"), ("PDF", "PDF", "\u{E8A5}"),
    ("Bảng tính", "Spreadsheets", "\u{E80A}"), ("Trình chiếu", "Presentations", "\u{E786}"), ("Video", "Videos", "\u{E714}"), ("Âm nhạc", "Music", "\u{E8D6}"),
    ("File nén", "Archives", "\u{E7B8}"), ("Mã nguồn", "Source code", "\u{E943}"), ("Khác", "Other", "\u{E8A5}"),
    ("Hôm nay", "Today", "\u{E787}"), ("Hôm qua", "Yesterday", "\u{E787}"), ("7 ngày qua", "Previous 7 days", "\u{E787}"), ("30 ngày qua", "Previous 30 days", "\u{E787}"), ("Cũ hơn", "Earlier", "\u{E787}"),
];

/// Stacks: one per kind, the one of today's files, then the user's own rules.
pub const RECENT: usize = KINDS.len();
const RULES: usize = RECENT + 1;
pub const STACKS: usize = RULES + crate::settings::MAX_RULES;

/// The stacks in screen order.
pub fn order() -> impl Iterator<Item = usize> {
    (RECENT..STACKS).chain(0..RECENT)
}

/// Name of a stack.
pub fn kind_name(k: usize) -> String {
    let s = crate::settings::get();
    match k {
        RECENT => s.l("Mới gần đây", "Recent").into(),
        RULES.. => s.rules().get(k - RULES).map(|r| r.0.clone()).unwrap_or_default(),
        _ => s.l(KINDS[k].0, KINDS[k].1).into(),
    }
}

pub fn kind_glyph(k: usize) -> &'static str {
    match k {
        RECENT => "\u{E823}",
        RULES.. => "\u{E8EC}",
        _ => KINDS[k].2,
    }
}

/// A new day has begun since the last call.
pub fn new_day() -> bool {
    thread_local!(static LAST: std::cell::Cell<i64> = const { std::cell::Cell::new(0) });
    let today = day(now());
    ![0, today].contains(&LAST.replace(today))
}

/// The first rule that takes this file: a word is in its name, or it has this ending.
fn by_rule(i: &Item, rules: &[(String, Vec<String>)]) -> Option<usize> {
    let end = if i.dir() { String::new() } else { i.path.extension().unwrap_or_default().to_string_lossy().to_lowercase() };
    rules.iter().position(|r| r.1.iter().any(|w| match w.strip_prefix('.') {
        Some(e) => end == e.to_lowercase(),
        None => crate::search::find(&i.name, w).is_some(),
    }))
}

/// A file time (100 ns, UTC) as local days.
fn day(stamp: u64) -> i64 {
    let (ft, mut st) = (FILETIME { dwLowDateTime: stamp as u32, dwHighDateTime: (stamp >> 32) as u32 }, SYSTEMTIME::default());
    let (mut local, mut back) = (SYSTEMTIME::default(), FILETIME::default());
    unsafe {
        let _ = FileTimeToSystemTime(&ft, &mut st);
        let _ = SystemTimeToTzSpecificLocalTime(None, &st, &mut local);
        let _ = SystemTimeToFileTime(&local, &mut back);
    }
    ((back.dwHighDateTime as i64) << 32 | back.dwLowDateTime as i64) / 864_000_000_000
}

/// A file time in the user's own short form.
pub fn when(stamp: u64) -> String {
    let ft = FILETIME { dwLowDateTime: stamp as u32, dwHighDateTime: (stamp >> 32) as u32 };
    let mut b = [0u16; 64];
    unsafe { SHFormatDateTimeW(&ft, None, &mut b) };
    String::from_utf16_lossy(&b[..b.iter().position(|c| *c == 0).unwrap_or(0)]).replace(['\u{200e}', '\u{200f}'], "")
}

pub fn now() -> u64 {
    let f = unsafe { GetSystemTimeAsFileTime() };
    (f.dwHighDateTime as u64) << 32 | f.dwLowDateTime as u64
}

/// The stack by date a file belongs to.
fn by_date(kind: usize, stamp: u64, today: i64) -> usize {
    match today - day(stamp) {
        _ if kind < 2 => kind,
        ..=0 => 12,
        1 => 13,
        2..=7 => 14,
        8..=30 => 15,
        _ => 16,
    }
}

fn kind_of(p: &Path) -> usize {
    if p.is_dir() {
        return 0;
    }
    match p.extension().and_then(|e| e.to_str()).unwrap_or("").to_lowercase().as_str() {
        "lnk" | "url" => 1,
        "jpg" | "jpeg" | "png" | "gif" | "bmp" | "webp" | "heic" | "tif" | "tiff" | "svg" | "ico" | "raw" => 2,
        "doc" | "docx" | "txt" | "rtf" | "odt" | "md" => 3,
        "pdf" => 4,
        "xls" | "xlsx" | "xlsm" | "xlsb" | "csv" | "ods" => 5,
        "ppt" | "pptx" | "odp" => 6,
        "mp4" | "mkv" | "avi" | "mov" | "wmv" | "webm" | "flv" => 7,
        "mp3" | "wav" | "flac" | "aac" | "m4a" | "ogg" | "wma" => 8,
        "zip" | "rar" | "7z" | "tar" | "gz" | "iso" => 9,
        "cs" | "cpp" | "c" | "h" | "py" | "js" | "ts" | "json" | "xml" | "html" | "css" | "abap" | "sql" | "ps1" | "bat" | "vbs" => 10,
        _ => 11,
    }
}

#[derive(Clone, PartialEq)]
pub struct Item {
    pub path: PathBuf,
    pub name: String,
    pub kind: usize,
    pub group: usize, // its stack on the desktop
    pub stamp: u64, // last write
    pub created: u64,
    pub size: u64,
    pub gone: bool, // in a bag, on a drive that is not there now
    pub pinned: bool,
}

impl Item {
    fn new(path: PathBuf, m: &std::fs::Metadata) -> Item {
        use std::os::windows::fs::MetadataExt;
        let kind = kind_of(&path);
        let name = if kind == 1 { path.file_stem() } else { path.file_name() };
        Item { name: name.unwrap_or(path.as_os_str()).to_string_lossy().into_owned(), kind, group: kind, stamp: m.last_write_time(), created: m.creation_time(), size: m.file_size(), gone: false, pinned: false, path }
    }
    pub fn of(path: PathBuf) -> Item {
        match std::fs::metadata(&path) {
            Ok(m) => Item::new(path, &m),
            Err(_) => Item { name: path.file_name().unwrap_or(path.as_os_str()).to_string_lossy().into_owned(), kind: 11, group: 11, stamp: 0, created: 0, size: 0, gone: true, pinned: false, path },
        }
    }
    pub fn dir(&self) -> bool {
        self.kind == 0
    }
}

/// 0 name, 1 date modified, 2 date created, 3 size, 4 type; same values: by name.
pub fn sort(v: &mut Vec<Item>, by: i32, down: bool) {
    let wide: Vec<(HSTRING, HSTRING)> = v.iter().map(|i| (HSTRING::from(&i.name), HSTRING::from(i.path.extension().unwrap_or_default()))).collect();
    let text = |a: &HSTRING, b: &HSTRING| unsafe { StrCmpLogicalW(a, b) }.cmp(&0); // 2 before 10, as Explorer
    let mut order: Vec<usize> = (0..v.len()).collect();
    order.sort_by(|&a, &b| {
        let first = match by {
            1 => v[a].stamp.cmp(&v[b].stamp),
            2 => v[a].created.cmp(&v[b].created),
            3 => v[a].size.cmp(&v[b].size),
            4 => text(&wide[a].1, &wide[b].1),
            _ => std::cmp::Ordering::Equal,
        };
        first.then_with(|| text(&wide[a].0, &wide[b].0))
    });
    if down {
        order.reverse();
    }
    *v = order.into_iter().map(|i| v[i].clone()).collect();
}

/// The user's desktop and the one shared by all users.
pub fn desktop_dirs() -> Vec<PathBuf> {
    [&FOLDERID_Desktop, &FOLDERID_PublicDesktop].iter().filter_map(|id| unsafe {
        let p = SHGetKnownFolderPath(*id, KF_FLAG_DEFAULT, None).ok()?;
        let dir = p.to_string().ok();
        CoTaskMemFree(Some(p.0 as _));
        dir.map(PathBuf::from)
    }).collect()
}

/// None: a folder could not be read just now.
pub fn items(dirs: &[PathBuf]) -> Option<Vec<Item>> {
    use std::os::windows::fs::MetadataExt;
    let mut v = Vec::new();
    for dir in dirs {
        for e in std::fs::read_dir(dir).ok()?.flatten() {
            let Ok(m) = e.metadata() else { continue };
            if m.file_attributes() & 0x6 == 0 {
                v.push(Item::new(e.path(), &m)); // not hidden or system
            }
        }
    }
    Some(v)
}

/// The desktop's files as the settings want them: grouped and sorted.
pub fn desktop_items(dirs: &[PathBuf]) -> Option<Vec<Item>> {
    let s = crate::settings::get();
    let mut v = items(dirs)?;
    let (today, rules) = (day(now()), s.rules());
    for i in &mut v {
        i.group = if s.recent && i.kind > 1 && day(i.stamp.max(i.created)) >= today {
            RECENT
        } else if let Some(r) = by_rule(i, &rules) {
            RULES + r
        } else if s.group_by_date {
            by_date(i.kind, i.stamp, today)
        } else {
            i.kind
        };
    }
    sort(&mut v, s.sort_by, s.sort_desc);
    crate::pins::first(&mut v);
    Some(v)
}

/// Posts msg to the window whenever something in these folders changes.
pub fn watch(hwnd: HWND, dirs: &[PathBuf], msg: u32) -> Vec<u32> {
    let mut ids = Vec::new();
    for d in dirs {
        unsafe {
            let mut id = std::ptr::null_mut();
            if SHParseDisplayName(&HSTRING::from(d.as_path()), None, &mut id, 0, None).is_ok() {
                let e = SHChangeNotifyEntry { pidl: id, fRecursive: false.into() };
                ids.push(SHChangeNotifyRegister(hwnd, SHCNRF_InterruptLevel | SHCNRF_ShellLevel, SHCNE_DISKEVENTS.0 as i32, msg, 1, &e));
                CoTaskMemFree(Some(id as _));
            }
        }
    }
    ids
}

pub fn unwatch(ids: &[u32]) {
    ids.iter().for_each(|&i| _ = unsafe { SHChangeNotifyDeregister(i) });
}

pub fn open(paths: Vec<PathBuf>) {
    // On its own thread: a slow program or network drive must not hold up the desktop.
    std::thread::spawn(move || unsafe {
        let _ = CoInitializeEx(None, COINIT_APARTMENTTHREADED);
        for p in paths {
            let p = if p == Path::new(BIN) { PathBuf::from("shell:RecycleBinFolder") } else { p };
            let dir = p.parent().map(HSTRING::from).unwrap_or_default();
            ShellExecuteW(None, None, &HSTRING::from(p.as_path()), None, &dir, SW_SHOWNORMAL);
        }
        CoUninitialize();
    });
}

/// Something Explorer has for these files: their menu, their data for a drag, their drop target.
pub fn for_files<T: Interface>(paths: &[PathBuf], what: &GUID) -> Result<T> {
    unsafe {
        let mut ids: Vec<*const Common::ITEMIDLIST> = Vec::new();
        for p in paths {
            let mut id = std::ptr::null_mut();
            if SHParseDisplayName(&HSTRING::from(p.as_path()), None, &mut id, 0, None).is_ok() {
                ids.push(id);
            }
        }
        let made = if let [one] = ids[..] {
            SHCreateItemFromIDList::<IShellItem>(one).and_then(|i| i.BindToHandler(None, what))
        } else {
            SHCreateShellItemArrayFromIDLists(&ids).and_then(|a| a.BindToHandler(None, what))
        };
        ids.iter().for_each(|&i| CoTaskMemFree(Some(i as _)));
        made
    }
}

/// Explorer's right-click menu for these files.
pub fn file_menu(paths: &[PathBuf]) -> Result<IContextMenu> {
    for_files(paths, &BHID_SFUIObject)
}

/// Pastes the clipboard into a folder, as the menu of an open folder does.
pub fn paste(hwnd: HWND, dir: &Path) -> Result<()> {
    unsafe {
        let folder: IShellFolder = for_files(&[dir.to_path_buf()], &BHID_SFObject)?;
        let menu: IContextMenu = folder.CreateViewObject(hwnd)?;
        let h = CreatePopupMenu()?;
        menu.QueryContextMenu(h, 0, 1, 0x7FFF, CMF_NORMAL).ok()?;
        let ci = CMINVOKECOMMANDINFO { cbSize: size_of::<CMINVOKECOMMANDINFO>() as u32, hwnd, lpVerb: s!("paste"), nShow: SW_SHOWNORMAL.0, ..Default::default() };
        let done = menu.InvokeCommand(&ci);
        DestroyMenu(h)?;
        done
    }
}

/// The language-independent name of a menu command, such as "rename".
pub fn verb(menu: &IContextMenu, cmd: u32) -> String {
    let mut b = [0u16; 128];
    let _ = unsafe { menu.GetCommandString(cmd as usize, GCS_VERBW, None, PSTR(b.as_mut_ptr() as _), b.len() as u32) };
    String::from_utf16_lossy(&b).trim_end_matches('\0').to_string()
}

/// Runs a command of Explorer's menu by its name, such as "properties".
pub fn invoke(hwnd: HWND, paths: &[PathBuf], verb: &str) -> Result<()> {
    unsafe {
        let menu = file_menu(paths)?;
        let h = CreatePopupMenu()?;
        menu.QueryContextMenu(h, 0, 1, 0x7FFF, CMF_NORMAL).ok()?;
        let name = std::ffi::CString::new(verb).unwrap_or_default();
        let ci = CMINVOKECOMMANDINFO { cbSize: size_of::<CMINVOKECOMMANDINFO>() as u32, hwnd, lpVerb: PCSTR(name.as_ptr() as _), nShow: SW_SHOWNORMAL.0, ..Default::default() };
        let done = menu.InvokeCommand(&ci);
        DestroyMenu(h)?;
        done
    }
}

/// Starts a program or a file with a verb, off the main thread.
fn start(verb: &'static str, file: PathBuf, args: String) {
    std::thread::spawn(move || unsafe {
        let _ = CoInitializeEx(None, COINIT_APARTMENTTHREADED);
        ShellExecuteW(None, &HSTRING::from(verb), &HSTRING::from(file.as_path()), &HSTRING::from(args), None, SW_SHOWNORMAL);
        CoUninitialize();
    });
}

pub fn run_as_admin(p: &Path) {
    start("runas", p.into(), String::new());
}

/// Opens the folder a file is in, with the file selected.
pub fn show_in_folder(p: &Path) {
    start("open", "explorer.exe".into(), format!("/select,\"{}\"", p.display()));
}

pub fn terminal(p: &Path) {
    let dir = if p.is_dir() { p } else { p.parent().unwrap_or(p) };
    // A backslash before the closing quote would hide the quote (C:\).
    start("open", "wt.exe".into(), format!("-d \"{}\"", dir.display().to_string().trim_end_matches('\\')));
}

/// Copies, deletes or renames with Explorer's dialogs and undo, on its own thread: a long one does not hold up the desktop.
pub fn file_op(what: u32, from: Vec<PathBuf>, to: Option<PathBuf>, undo: bool) {
    std::thread::spawn(move || file_op_now(what, from, to, undo));
}

/// The same, back when it is done: not for the window's thread.
pub fn file_op_now(what: u32, from: Vec<PathBuf>, to: Option<PathBuf>, undo: bool) {
    use std::os::windows::ffi::OsStrExt;
    unsafe {
        let _ = CoInitializeEx(None, COINIT_APARTMENTTHREADED);
        let list = |p: &[PathBuf]| -> Vec<u16> { p.iter().flat_map(|p| p.as_os_str().encode_wide().chain([0])).chain([0]).collect() };
        let (from, to) = (list(&from), to.map(|t| list(&[t])));
        let mut op = SHFILEOPSTRUCTW {
            wFunc: what,
            pFrom: PCWSTR(from.as_ptr()),
            pTo: PCWSTR(to.as_ref().map_or(std::ptr::null(), |t| t.as_ptr())),
            fFlags: if undo { FOF_ALLOWUNDO.0 as u16 } else { 0 },
            ..Default::default()
        };
        SHFileOperationW(&mut op);
        CoUninitialize();
    }
}

/// The Recycle Bin, as a path Explorer understands.
pub const BIN: &str = "::{645FF040-5081-101B-9F08-00AA002F954E}";

/// Alt+F4 on the desktop.
pub fn shutdown_dialog() -> Result<()> {
    unsafe { CoCreateInstance::<_, IShellDispatch>(&Shell, None, CLSCTX_INPROC_SERVER)?.ShutdownWindows() }
}

/// Builds the menu without showing it.
pub fn count_menu(paths: &[PathBuf]) -> Result<i32> {
    unsafe {
        let menu = file_menu(paths)?;
        let h = CreatePopupMenu()?;
        menu.QueryContextMenu(h, 0, 1, 0x7FFF, CMF_NORMAL).ok()?;
        let n = GetMenuItemCount(Some(h));
        DestroyMenu(h)?;
        Ok(n)
    }
}

/// The first file menu loads other makers' menu programs, about a second: do that early, out of the way.
pub fn warm_menu(file: Option<PathBuf>) {
    std::thread::spawn(move || unsafe {
        std::thread::sleep(std::time::Duration::from_secs(3));
        let _ = CoInitializeEx(None, COINIT_APARTMENTTHREADED);
        let _ = count_menu(file.as_slice());
        CoUninitialize();
    });
}

pub fn run_menu(menu: &IContextMenu, hwnd: HWND, cmd: u32, at: POINT) -> Result<()> {
    let ci = CMINVOKECOMMANDINFOEX {
        cbSize: size_of::<CMINVOKECOMMANDINFOEX>() as u32,
        fMask: 0x4000 | 0x2000_0000, // unicode, place of the click
        hwnd,
        lpVerb: PCSTR(cmd as usize as _),
        lpVerbW: PCWSTR(cmd as usize as _),
        nShow: SW_SHOWNORMAL.0,
        ptInvoke: at,
        ..Default::default()
    };
    unsafe { menu.InvokeCommand(&ci as *const _ as _) }
}

/// Premultiplied BGRA, top row first.
pub struct Pixels {
    pub w: u32,
    pub h: u32,
    pub bits: Vec<u8>,
}

pub type Icon = (u64, Option<Pixels>);

/// What to make: id, file, size, frame.
pub type IconAsk = (u64, PathBuf, i32, i32);

/// Makes icons on its own thread: send it an IconAsk, it answers on the channel and posts msg.
pub fn icon_maker(hwnd: HWND, msg: u32) -> (Sender<IconAsk>, Receiver<Icon>) {
    let (ask, asked) = channel::<IconAsk>();
    let (tx, rx) = channel();
    let hwnd = hwnd.0 as isize;
    std::thread::spawn(move || unsafe {
        let _ = CoInitializeEx(None, COINIT_APARTMENTTHREADED);
        for (id, path, px, frame) in asked {
            let _ = tx.send((id, framed_icon(&path, px, frame)));
            let _ = PostMessageW(Some(HWND(hwnd as _)), msg, WPARAM(0), LPARAM(0));
        }
    });
    (ask, rx)
}

pub unsafe fn framed_icon(path: &Path, px: i32, frame: i32) -> Option<Pixels> {
    icon(path, px).map(|p| crate::frame::framed(p, frame, matches!(kind_of(path), 2 | 7)))
}

pub unsafe fn icon(path: &Path, px: i32) -> Option<Pixels> {
    let f: IShellItemImageFactory = SHCreateItemFromParsingName(&HSTRING::from(path), None).ok()?;
    let flags = if kind_of(path) <= 1 || path == Path::new(BIN) { SIIGBF_ICONONLY } else { SIIGBF_RESIZETOFIT };
    Some(pixels(f.GetImage(SIZE { cx: px, cy: px }, flags).ok()?))
}

/// Reads a bitmap and deletes it.
unsafe fn pixels(bmp: HBITMAP) -> Pixels {
    let mut b = BITMAP::default();
    GetObjectW(bmp.into(), size_of::<BITMAP>() as i32, Some(&mut b as *mut _ as _));
    let (w, h) = (b.bmWidth, b.bmHeight);
    let mut bits = vec![0u8; (w * h * 4) as usize];
    let mut bi = BITMAPINFO::default();
    bi.bmiHeader = BITMAPINFOHEADER { biSize: size_of::<BITMAPINFOHEADER>() as u32, biWidth: w, biHeight: -h, biPlanes: 1, biBitCount: 32, ..Default::default() };
    let dc = CreateCompatibleDC(None);
    GetDIBits(dc, bmp, 0, h as u32, Some(bits.as_mut_ptr() as _), &mut bi, DIB_RGB_COLORS);
    let _ = DeleteDC(dc);
    let _ = DeleteObject(bmp.into());
    if bits.chunks_exact(4).all(|p| p[3] == 0) {
        bits.chunks_exact_mut(4).for_each(|p| p[3] = 255); // no alpha at all: an opaque picture
    } else if bits.chunks_exact(4).any(|p| p[..3].iter().any(|&c| c > p[3])) {
        bits.chunks_exact_mut(4).for_each(|p| (0..3).for_each(|i| p[i] = (p[i] as u32 * p[3] as u32 / 255) as u8)); // straight alpha
    }
    Pixels { w: w as u32, h: h as u32, bits }
}

/// The programs Windows recommends for this file: name, icon, start.
pub fn open_with(file: &Path) -> Vec<(String, Option<Pixels>, Box<dyn FnOnce()>)> {
    let mut v: Vec<(String, Option<Pixels>, Box<dyn FnOnce()>)> = Vec::new();
    let Some(ext) = file.extension() else { return v };
    unsafe {
        let text = |p: PWSTR| {
            let s = p.to_string().unwrap_or_default();
            CoTaskMemFree(Some(p.0 as _));
            s
        };
        let Ok(all) = SHAssocEnumHandlers(&HSTRING::from(format!(".{}", ext.to_string_lossy())), ASSOC_FILTER_RECOMMENDED) else { return v };
        loop {
            let (mut one, mut n) = ([None], 0);
            if all.Next(&mut one, Some(&mut n)).is_err() || n == 0 {
                return v;
            }
            let Some(h) = one[0].take() else { continue };
            let Ok(name) = h.GetUIName().map(text) else { continue };
            let (mut at, mut index) = (PWSTR::null(), 0);
            let icon = if h.GetIconLocation(&mut at, &mut index).is_ok() { small_icon(&text(at), index) } else { None };
            let file = file.to_path_buf();
            v.push((name, icon, Box::new(move || {
                crate::report("open with", for_files::<IDataObject>(&[file], &BHID_DataObject).and_then(|d| h.Invoke(&d)));
            })));
        }
    }
}

pub unsafe fn small_icon(from: &str, index: i32) -> Option<Pixels> {
    if from.starts_with('@') {
        // A Store app names a picture in its package.
        let mut b = [0u16; 1024];
        SHLoadIndirectString(&HSTRING::from(from), &mut b, None).ok()?;
        return icon(Path::new(&String::from_utf16_lossy(&b[..b.iter().position(|c| *c == 0)?])), 32);
    }
    let mut h = HICON::default();
    SHDefExtractIconW(&HSTRING::from(from), index, 0, Some(&mut h), None, 32).ok().ok()?;
    let mut i = ICONINFO::default();
    let got = GetIconInfo(h, &mut i);
    let _ = DestroyIcon(h);
    got.ok()?;
    let _ = DeleteObject(i.hbmMask.into());
    (!i.hbmColor.is_invalid()).then(|| pixels(i.hbmColor))
}

/// Explorer's own "Send to compressed folder": a ZIP beside the first file, named after it.
pub fn zip(paths: &[PathBuf]) -> Result<()> {
    const SEND_TO_ZIP: GUID = GUID::from_u128(0x888DCA60_FC0A_11CF_8F0F_00C04FD7D062);
    unsafe {
        let target: IDropTarget = CoCreateInstance(&SEND_TO_ZIP, None, CLSCTX_INPROC_SERVER)?;
        let data: IDataObject = for_files(paths, &BHID_DataObject)?;
        let mut effect = DROPEFFECT_COPY;
        target.DragEnter(&data, MK_LBUTTON, POINTL::default(), &mut effect)?;
        effect = DROPEFFECT_COPY;
        target.Drop(&data, MK_LBUTTON, POINTL::default(), &mut effect)
    }
}

/// The menu lines another program's menu extension has for these files, without loading Explorer's whole menu.
/// With one submenu around everything, its lines.
pub fn extension(hwnd: HWND, class: &GUID, paths: &[PathBuf], at: POINT) -> Vec<Entry> {
    let get = || -> Result<Vec<Entry>> {
        unsafe {
            let e: IShellExtInit = CoCreateInstance(class, None, CLSCTX_INPROC_SERVER)?;
            e.Initialize(None, &for_files::<IDataObject>(paths, &BHID_DataObject)?, None)?;
            let menu: IContextMenu = e.cast()?;
            let h = CreatePopupMenu()?;
            let ok = menu.QueryContextMenu(h, 0, 1, 0x7FFF, CMF_NORMAL).ok();
            let mut v = walk(h, &menu, hwnd.0 as isize, at);
            DestroyMenu(h)?;
            ok?;
            if let [Entry::Sub(..)] = v[..] {
                if let Some(Entry::Sub(_, inner)) = v.pop() {
                    v = inner;
                }
            }
            Ok(v)
        }
    };
    get().unwrap_or_else(|e| { crate::report("menu extension", Err(e)); vec![] })
}

unsafe fn walk(h: HMENU, menu: &IContextMenu, hwnd: isize, at: POINT) -> Vec<Entry> {
    let mut v = Vec::new();
    for i in 0..GetMenuItemCount(Some(h)) as u32 {
        let mut b = [0u16; 512];
        let mut m = MENUITEMINFOW { cbSize: size_of::<MENUITEMINFOW>() as u32, fMask: MIIM_STRING | MIIM_SUBMENU | MIIM_ID | MIIM_FTYPE, dwTypeData: PWSTR(b.as_mut_ptr()), cch: 512, ..Default::default() };
        if GetMenuItemInfoW(h, i, true, &mut m).is_err() {
            continue;
        }
        let text = String::from_utf16_lossy(&b[..m.cch as usize]).replace("&&", "\0").replace('&', "").replace('\0', "&");
        if m.fType.contains(MFT_SEPARATOR) || text.is_empty() {
            if !v.is_empty() && !matches!(v.last(), Some(Entry::Line)) {
                v.push(Entry::Line);
            }
        } else if !m.hSubMenu.is_invalid() {
            v.push(Entry::Sub(text, walk(m.hSubMenu, menu, hwnd, at)));
        } else {
            let (menu, id) = (menu.clone(), m.wID);
            v.push(crate::ui::entry(text, false, move || crate::report("menu extension", run_menu(&menu, HWND(hwnd as _), id - 1, at))));
        }
    }
    if matches!(v.last(), Some(Entry::Line)) {
        v.pop();
    }
    v
}

pub const SEVEN_ZIP: GUID = GUID::from_u128(0x23170F69_40C1_278A_1000_000100020000);
pub const POWER_RENAME: GUID = GUID::from_u128(0x0440049F_D1DC_4E46_B27B_98393D79486B);

/// Where the program behind a menu extension is; None: not installed.
pub fn extension_dir(class: &GUID) -> Option<PathBuf> {
    let (mut b, mut n) = ([0u16; 512], 1024u32);
    let key = HSTRING::from(format!("CLSID\\{{{class:?}}}\\InprocServer32"));
    unsafe { RegGetValueW(HKEY_CLASSES_ROOT, &key, None, RRF_RT_REG_SZ, None, Some(b.as_mut_ptr() as _), Some(&mut n)) }.ok().ok()?;
    let file = PathBuf::from(String::from_utf16_lossy(&b[..b.iter().position(|c| *c == 0)?]));
    file.exists().then(|| file.parent().map(PathBuf::from))?
}

/// Time and size, in the user's own form.
pub fn facts(i: &Item) -> String {
    if i.gone {
        return crate::settings::l("Ổ đĩa đang không truy cập được", "The drive is not available now").into();
    }
    if i.dir() {
        return when(i.stamp);
    }
    let mut b = [0u16; 32];
    unsafe { StrFormatByteSizeW(i.size as i64, &mut b) };
    format!("{}  ·  {}", when(i.stamp), String::from_utf16_lossy(&b[..b.iter().position(|c| *c == 0).unwrap_or(0)]))
}

pub fn is_picture(p: &Path) -> bool {
    kind_of(p) == 2
}

/// Windows asks first.
pub fn empty_bin() {
    std::thread::spawn(|| unsafe {
        let _ = CoInitializeEx(None, COINIT_APARTMENTTHREADED);
        let _ = SHEmptyRecycleBinW(None, None, 0);
        CoUninitialize();
    });
}

/// Private bytes and working set.
pub fn memory_mb() -> (f64, f64) {
    let mut m = PROCESS_MEMORY_COUNTERS_EX::default();
    let _ = unsafe { GetProcessMemoryInfo(GetCurrentProcess(), &mut m as *mut _ as _, size_of_val(&m) as u32) };
    (m.PrivateUsage as f64 / 1048576.0, m.WorkingSetSize as f64 / 1048576.0)
}

/// Can be a file's name.
pub fn good_name(n: &str) -> bool {
    !n.trim_matches(['.', ' ']).is_empty() && !n.contains(['\\', '/', ':', '*', '?', '"', '<', '>', '|'])
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn rules_pick_the_first_that_fits() {
        let mut s = (*crate::settings::get()).clone();
        s.stack_rules = "Báo cáo: BCTC, bao cao\nno condition:\nCode: .abap, .SQL".into();
        let rules = s.rules();
        assert_eq!(rules.len(), 2);
        let of = |name: &str, kind| by_rule(&Item { kind, name: name.into(), ..Item::of(name.into()) }, &rules);
        assert_eq!(of("bctc Q4.xlsx", 5), Some(0));
        assert_eq!(of("Báo cáo tháng.docx", 3), Some(0));
        assert_eq!(of("BCTC.abap", 10), Some(0));
        assert_eq!(of("zfi.sql", 10), Some(1));
        assert_eq!(of("old.abap", 0), None); // a folder has no ending
        assert_eq!(of("abap.txt", 3), None);
    }
}
