//! The menus of files, stacks and the tray. They run their own message loop, so nothing here is called inside with().
use crate::{bag, desktop, drag, links, panel, prefs, report, settings, settings::Settings, shell, ui, ui::{entry, Entry}, with};
use std::{cell::{Cell, RefCell}, path::PathBuf, rc::Rc};
use windows::{
    core::*,
    Win32::{
        Foundation::*,
        Graphics::Gdi::*,
        UI::{Input::KeyboardAndMouse::*, Shell::*, WindowsAndMessaging::*},
    },
};

thread_local!(pub static OPEN: RefCell<Option<IContextMenu2>> = const { RefCell::new(None) }); // Explorer's menu while it is shown

/// An option in a menu.
fn option(text: &str, on: bool, change: impl FnOnce(&mut Settings) + 'static) -> Entry {
    entry(text, on, move || settings::update(change))
}

/// The menu of files on the desktop. True: they want to rename.
pub fn file(hwnd: HWND, paths: &[PathBuf], at: POINT) -> bool {
    file_with(hwnd, paths, at, true, vec![], None)
}

/// rename: can be renamed here. more: entries of this place. remove: takes them out of the bag; deleting is then a line
/// of its own, not a button that looks like it.
pub fn file_with(hwnd: HWND, paths: &[PathBuf], at: POINT, rename: bool, more: Vec<Entry>, remove: Option<Box<dyn FnOnce()>>) -> bool {
    let wanted = Rc::new(Cell::new(false));
    if unsafe { GetKeyState(VK_SHIFT.0 as i32) } < 0 {
        // Shift + right click: Explorer's full menu, as in Windows 11.
        return classic(hwnd, paths, at);
    }
    let l = settings::l;
    let h = hwnd.0 as isize;
    let all = paths.to_vec();
    let remove_none = remove.is_none(); // not in a bag: it has an order of its own
    let one = (paths.len() == 1).then(|| paths[0].clone());
    let dir = one.as_ref().is_some_and(|p| p.is_dir());
    let verb = |name: &'static str| { let p = all.clone(); move || report(name, shell::invoke(HWND(h as _), &p, name)) };
    let copy = |cut: bool| { let p = all.clone(); Box::new(move || report("copy", drag::copy(&p, cut))) };
    let delete = { let p = all.clone(); move || shell::file_op(FO_DELETE, p, None, true) };

    let mut row: Vec<(&'static str, &'static str, Box<dyn FnOnce()>)> = vec![("\u{E8C6}", l("Cắt", "Cut"), copy(true)), ("\u{E8C8}", l("Sao chép", "Copy"), copy(false))];
    if rename && one.is_some() {
        let w = wanted.clone();
        row.push(("\u{E8AC}", l("Đổi tên", "Rename"), Box::new(move || w.set(true))));
    }
    if !dir {
        row.push(("\u{E72D}", l("Chia sẻ", "Share"), Box::new(verb("Windows.ModernShare"))));
    }
    let mut last = None;
    match remove {
        Some(f) => {
            row.push(("\u{E711}", l("Bỏ khỏi bag", "Remove"), f));
            last = Some(entry(l("Xoá file gốc (vào Thùng rác)", "Delete the files (Recycle Bin)"), false, delete).glyph("\u{E74D}"));
        }
        None => row.push(("\u{E74D}", l("Xoá", "Delete"), Box::new(delete))),
    }

    let p = all.clone();
    let mut v = vec![Entry::Row(row), Entry::Line, entry(l("Mở\tEnter", "Open\tEnter"), false, move || shell::open(p)).glyph("\u{E8E5}")];
    if let Some(f) = one.clone().filter(|_| !dir) {
        let other = verb("openas");
        v.push(Entry::Later(l("Mở bằng", "Open with").into(), Box::new(move || {
            let mut v: Vec<Entry> = shell::open_with(&f).into_iter().map(|(name, icon, run)| Entry::Icon(icon, Box::new(Entry::Do(name, false, run)))).collect();
            if !v.is_empty() {
                v.push(Entry::Line);
            }
            v.push(entry(settings::l("Chọn ứng dụng khác", "Choose another app"), false, other));
            v
        })).glyph("\u{E7AC}"));
    }
    v.extend(more);
    v.push(entry(l("Tạo shortcut", "Create shortcut"), false, verb("link")).glyph("\u{E71B}"));
    if let Some(f) = one.clone().filter(|_| dir) {
        v.push(entry(l("Tạo stack cho taskbar", "Make taskbar stack"), false, move || make_link(&f)).glyph("\u{E75B}"));
    }
    v.extend(bag::entry(all.clone()).map(|e| e.glyph("\u{E7BF}")));
    v.push(entry(l("Sao chép đường dẫn\tCtrl+Shift+C", "Copy as path\tCtrl+Shift+C"), false, verb("copyaspath")).glyph("\u{E8C8}"));
    let p = all.clone();
    v.push(entry(l("Nén thành file ZIP", "Compress to ZIP file"), false, move || report("zip", shell::zip(&p))).glyph("\u{F012}"));
    if let Some(dir) = shell::extension_dir(&shell::SEVEN_ZIP) {
        let p = all.clone();
        let icon = unsafe { shell::small_icon(&dir.join("7zFM.exe").to_string_lossy(), 0) };
        v.push(Entry::Icon(icon, Box::new(Entry::Later("7-Zip".into(), Box::new(move || shell::extension(HWND(h as _), &shell::SEVEN_ZIP, &p, at))))));
    }
    if let Some(dir) = shell::extension_dir(&shell::POWER_RENAME) {
        let p = all.clone();
        let icon = unsafe { shell::small_icon(&dir.join("PowerRenameUI.ico").to_string_lossy(), 0) };
        v.push(Entry::Icon(icon, Box::new(entry(l("Đổi tên bằng PowerRename", "Rename with PowerRename"), false, move || {
            if let Some(Entry::Do(_, _, run)) = shell::extension(HWND(h as _), &shell::POWER_RENAME, &p, at).pop() {
                run();
            }
        }))));
    }
    if one.is_some() {
        v.push(entry(l("Thêm vào Yêu thích", "Add to Favorites"), false, verb(if dir { "pintohome" } else { "pintohomefile" })).glyph("\u{E734}"));
    }
    if remove_none {
        let (p, on) = (all.clone(), !all.iter().all(|p| crate::pins::has(p)));
        let text = if on { l("Ghim lên đầu stack", "Pin to start of stack") } else { l("Bỏ ghim khỏi đầu stack", "Unpin from start of stack") };
        v.push(entry(text, false, move || crate::pins::set(&p, on)).glyph(if on { "\u{E718}" } else { "\u{E77A}" }));
    }
    v.extend(last);
    v.push(Entry::Line);
    v.push(entry(l("Thuộc tính\tAlt+Enter", "Properties\tAlt+Enter"), false, verb("properties")).glyph("\u{E90F}"));
    v.push(Entry::Line);
    let (p, w) = (all.clone(), wanted.clone());
    v.push(entry(l("Thêm tuỳ chọn\tShift+F10", "Show more options\tShift+F10"), false, move || w.set(classic(HWND(h as _), &p, at))).glyph("\u{E712}"));
    desktop::take_focus(hwnd);
    ui::menu(hwnd, at, v);
    wanted.get()
}

pub fn bin(hwnd: HWND, at: POINT) {
    let l = settings::l;
    let h = hwnd.0 as isize;
    desktop::take_focus(hwnd);
    ui::menu(hwnd, at, vec![
        entry(l("Mở\tEnter", "Open\tEnter"), false, || shell::open(vec![shell::BIN.into()])).glyph("\u{E8E5}"),
        entry(l("Dọn sạch Thùng rác", "Empty Recycle Bin"), false, shell::empty_bin).glyph("\u{E74D}"),
        Entry::Line,
        entry(l("Thuộc tính", "Properties"), false, move || report("properties", shell::invoke(HWND(h as _), &[shell::BIN.into()], "properties"))).glyph("\u{E90F}"),
    ]);
}

/// Explorer's own menu, in the old look. True: they want to rename.
fn classic(hwnd: HWND, paths: &[PathBuf], at: POINT) -> bool {
    let mut rename = false;
    report("menu", show_classic(hwnd, paths, at, &mut rename));
    rename
}

fn show_classic(hwnd: HWND, paths: &[PathBuf], at: POINT, rename: &mut bool) -> Result<()> {
    unsafe {
        let menu = shell::file_menu(paths)?;
        let m = CreatePopupMenu()?;
        let flags = if GetKeyState(VK_SHIFT.0 as i32) < 0 { CMF_NORMAL | CMF_EXTENDEDVERBS } else { CMF_NORMAL };
        menu.QueryContextMenu(m, 0, 1, 0x7FFF, flags | CMF_CANRENAME).ok()?;
        OPEN.with(|x| *x.borrow_mut() = menu.cast().ok());
        desktop::take_focus(hwnd);
        let pick = TrackPopupMenu(m, TPM_RETURNCMD | TPM_RIGHTBUTTON, at.x, at.y, None, hwnd, None).0 as u32;
        OPEN.with(|x| *x.borrow_mut() = None);
        let done = match pick {
            0 => Ok(()),
            _ if shell::verb(&menu, pick - 1) == "rename" => Ok(*rename = true),
            _ => shell::run_menu(&menu, hwnd, pick - 1, at),
        };
        let _ = DestroyMenu(m);
        done
    }
}

/// A taskbar shortcut for a folder. Windows lets only the user pin it.
pub fn make_link(folder: &std::path::Path) {
    let name = folder.file_name().unwrap_or(folder.as_os_str()).to_string_lossy().replace([':', '\\'], "");
    match links::make(folder, &name, None) {
        Ok(_) => tell(settings::l("Đã tạo shortcut và mở thư mục chứa nó.\n\nKéo shortcut đó vào taskbar, hoặc bấm chuột phải vào nó và chọn Ghim vào taskbar.", "The shortcut is made and shown in Explorer.\n\nDrag it to the taskbar, or right-click it and choose Pin to taskbar.")),
        Err(e) => tell(&e.message()),
    }
}

pub fn tell(text: &str) {
    unsafe { MessageBoxW(None, &HSTRING::from(text), w!("Desktop Stacks"), MB_ICONINFORMATION | MB_SETFOREGROUND) };
}

pub fn ask(hwnd: HWND, text: &str) -> bool {
    unsafe { MessageBoxW(Some(hwnd), &HSTRING::from(text), w!("Desktop Stacks"), MB_OKCANCEL | MB_ICONQUESTION | MB_DEFBUTTON2 | MB_SETFOREGROUND) == IDOK }
}

/// To the Recycle Bin. Asks first: the files of a closed stack are not all visible.
pub fn delete_stack(hwnd: HWND, k: usize) {
    let paths = with(|a| Ok(a.paths_of(k)));
    let (n, name) = (paths.len(), shell::kind_name(k));
    let text = if settings::get().english { format!("Move {n} items in \"{name}\" to the Recycle Bin?") } else { format!("Chuyển {n} mục trong \"{name}\" vào Thùng rác?") };
    if ask(hwnd, &text) {
        shell::file_op(FO_DELETE, paths, None, true);
    }
}

pub const SORTS: [(&str, &str); 5] = [("Tên", "Name"), ("Ngày sửa", "Date modified"), ("Ngày tạo", "Date created"), ("Dung lượng", "Size"), ("Loại file", "Type")];

/// Sort choices; `set` stores what is chosen.
pub fn sort_menu(by: i32, down: bool, set: fn(&mut Settings, i32, bool)) -> Vec<Entry> {
    let l = settings::l;
    let mut v: Vec<Entry> = SORTS.iter().enumerate().map(|(i, (vi, en))| option(l(vi, en), by == i as i32, move |s| set(s, i as i32, down))).collect();
    v.push(Entry::Line);
    v.push(option(l("Tăng dần", "Ascending"), !down, move |s| set(s, by, false)));
    v.push(option(l("Giảm dần", "Descending"), down, move |s| set(s, by, true)));
    v
}

pub fn stack(hwnd: HWND, k: usize, at: POINT) {
    let s = settings::get();
    let l = |vi: &'static str, en: &'static str| if s.english { en } else { vi };
    let (paths, open) = with(|a| Ok((a.paths_of(k), a.stacks[k].open)));
    let (p1, p2) = (paths.clone(), paths.clone());
    let mut v = vec![
        Entry::Row(vec![
            ("\u{E8C6}", l("Cắt hết", "Cut all"), Box::new(move || report("cut", drag::copy(&p1, true)))),
            ("\u{E8C8}", l("Chép hết", "Copy all"), Box::new(move || report("copy", drag::copy(&p2, false)))),
            ("\u{E74D}", l("Xoá hết", "Delete all"), { let h = hwnd.0 as isize; Box::new(move || delete_stack(HWND(h as _), k)) }),
        ]),
        Entry::Line,
        entry(if open { l("Đóng stack này", "Close this stack") } else { l("Mở stack này", "Open this stack") }, false, move || _ = crate::open_stack(k, None, false)).glyph(if open { "\u{E70E}" } else { "\u{E70D}" }),
        entry(l("Đóng tất cả stack\tEsc", "Close all stacks\tEsc"), false, crate::close_stacks).glyph("\u{E711}"),
    ];
    v.extend(bag::entry(paths).map(|e| e.glyph("\u{E7BF}")));
    v.extend([
        Entry::Line,
        Entry::Sub(l("Sắp xếp theo", "Sort by").into(), sort_menu(s.sort_by, s.sort_desc, |s, by, down| (s.sort_by, s.sort_desc) = (by, down))).glyph("\u{E8CB}"),
        Entry::Sub(l("Nhóm stack theo", "Group stacks by").into(), vec![
            option(l("Loại file", "Kind"), !s.group_by_date, |s| s.group_by_date = false),
            option(l("Ngày sửa", "Date modified"), s.group_by_date, |s| s.group_by_date = true),
        ]).glyph("\u{F168}"),
    ]);
    if s.icon_frame == 0 {
        v.push(Entry::Sub(l("Icon của stack", "Stack icon").into(), vec![
            option(l("3 icon", "Three icons"), !s.one_icon, |s| s.one_icon = false),
            option(l("1 icon mới nhất", "Newest icon only"), s.one_icon, |s| s.one_icon = true),
        ]).glyph("\u{E8B9}"));
    }
    desktop::take_focus(hwnd);
    ui::menu(hwnd, at, v);
}

/// Quick options; the full set is in the settings window.
pub fn tray(hwnd: HWND) {
    let s = settings::get();
    let l = |vi: &'static str, en: &'static str| if s.english { en } else { vi };
    let quit = { let h = hwnd.0 as isize; move || _ = unsafe { DestroyWindow(HWND(h as _)) } };
    let sizes = [("Rất nhỏ", "Tiny", 24), ("Nhỏ", "Small", 32), ("Vừa", "Medium", 48), ("Lớn", "Large", 72)];
    let mut v = Vec::new();
    let paused = with(|a| Ok(a.paused));
    if paused {
        v.push(entry(l("Chạy lại Desktop Stacks", "Resume Desktop Stacks"), false, || crate::pause(false)).glyph("\u{E768}"));
    } else {
        if s.tray_groups & 1 != 0 {
            v.push(Entry::Sub(l("Vị trí icon", "Icon position").into(), vec![
                option(l("Bên phải", "Right"), !s.align_left, |s| s.align_left = false),
                option(l("Bên trái", "Left"), s.align_left, |s| s.align_left = true),
            ]).glyph("\u{E8A0}"));
            v.push(Entry::Sub(l("Cỡ icon", "Icon size").into(), sizes.iter().map(|&(vi, en, px)| option(l(vi, en), s.icon_size == px, move |s| s.icon_size = px)).collect()).glyph("\u{E91B}"));
            let sides = [("Bên trái icon", "Left of the icon", settings::LEFT), ("Bên phải icon", "Right of the icon", settings::RIGHT), ("Bên dưới icon", "Below the icon", settings::BELOW)];
            v.push(Entry::Sub(l("Vị trí chữ", "Text position").into(), sides.iter().map(|&(vi, en, at)| option(l(vi, en), s.text_side == at, move |s| s.text_side = at)).collect()).glyph("\u{E8D2}"));
            v.push(Entry::Line);
        }
        if s.tray_groups & 2 != 0 {
            v.push(Entry::Sub(l("Kiểu xem stack", "Stack view").into(), vec![
                option(l("Lưới", "Grid"), !s.stack_list, |s| s.stack_list = false),
                option(l("Danh sách", "List"), s.stack_list, |s| s.stack_list = true),
            ]).glyph("\u{E8FD}"));
            v.push(Entry::Sub(l("Cỡ icon trong stack", "Stack icon size").into(), sizes.iter().map(|&(vi, en, px)| option(l(vi, en), s.stack_icon == px, move |s| s.stack_icon = px)).collect()).glyph("\u{E91B}"));
            v.push(entry(l("Đóng tất cả stack", "Close all stacks"), false, crate::close_stacks).glyph("\u{E711}"));
            v.push(Entry::Line);
        }
        if s.tray_bags {
            for f in bag::all() {
                let n = bag::load(&f).0.len();
                v.push(entry(format!("{}\t{n}", bag::name_of(&f)), false, move || panel::toggle(&f)).glyph("\u{E7BF}"));
            }
            v.push(entry(l("Tạo bag mới…", "New bag…"), false, prefs::new_bag).glyph("\u{E710}"));
            v.push(Entry::Line);
        }
        if s.tray_groups & 4 != 0 {
            v.push(entry(l("Tạm dừng (hiện icon Windows)", "Pause (show Windows icons)"), false, || crate::pause(true)).glyph("\u{E769}"));
        }
    }
    v.push(entry(l("Cài đặt…", "Settings…"), false, || prefs::show(None)).glyph("\u{E713}"));
    v.push(Entry::Line);
    v.push(entry(l("Thoát (hiện lại icon desktop)", "Exit (show desktop icons again)"), false, quit).glyph("\u{E7E8}"));
    let _ = unsafe { SetForegroundWindow(hwnd) };
    ui::menu(hwnd, ui::mouse(), v);
}

/// Three stacked cards, white on a dark taskbar and black on a light one.
pub fn tray_icon() -> Result<HICON> {
    let light = ui::taskbar_light();
    let ink = if light { 0x1E1E1E } else { 0xFFFFFF };
    let size = unsafe { GetSystemMetrics(SM_CXSMICON) };
    let p = ui::offscreen(size, size, size as f32 / 32.0, |p| {
        p.fill(ui::r(9.0, 3.0, 14.0, 8.0), 3.0, if light { 170 } else { 130 } << 24 | ink)?;
        p.fill(ui::r(6.0, 7.0, 20.0, 9.0), 3.0, if light { 220 } else { 190 } << 24 | ink)?;
        p.border(ui::r(2.0, 11.0, 28.0, 19.0), 3.0, 0xFF000000 | ink, 2.2)
    })?;
    unsafe {
        let color = CreateBitmap(size, size, 1, 32, Some(p.bits.as_ptr() as _));
        let mask = CreateBitmap(size, size, 1, 1, None);
        let icon = CreateIconIndirect(&ICONINFO { fIcon: true.into(), hbmMask: mask, hbmColor: color, ..Default::default() });
        let _ = DeleteObject(color.into());
        let _ = DeleteObject(mask.into());
        icon
    }
}
