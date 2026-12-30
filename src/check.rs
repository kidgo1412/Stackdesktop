//! --check: tries drops, clipboard, rename and arrow keys on the folder given with --dir, writes the results to the log and exits.
//! Expects a.txt, b.txt, c.txt and the folders box and box2. --no-clipboard leaves the clipboard alone.
use crate::{drag, shell, with, Hit};
use std::{path::PathBuf, time::{Duration, Instant}};
use windows::{
    core::*,
    Win32::{
        Foundation::*,
        Graphics::Gdi::*,
        Storage::Xps::*,
        System::{Com::IDataObject, Ole::*, SystemServices::MK_LBUTTON, Threading::GetCurrentThreadId},
        UI::{Input::KeyboardAndMouse::*, Shell::*, WindowsAndMessaging::*},
    },
};

fn pump(ms: u64) {
    let end = Instant::now() + Duration::from_millis(ms);
    let mut m = MSG::default();
    while Instant::now() < end {
        while unsafe { PeekMessageW(&mut m, None, 0, 0, PM_REMOVE) }.as_bool() {
            unsafe {
                let _ = TranslateMessage(&m);
                DispatchMessageW(&m)
            };
        }
        std::thread::sleep(Duration::from_millis(5));
    }
}

fn say(what: &str, ok: bool) {
    with(|a| Ok(a.note(&format!("{} {what}", if ok { "ok  " } else { "FAIL" }))));
}

/// Middle of a tile on the screen.
fn place(hwnd: HWND, h: Hit) -> POINTL {
    let mut p = with(|a| {
        let t = match h {
            Hit::Stack(k) => a.stacks[k].tile.as_ref().map(|t| (t.x.to, t.y.to)),
            Hit::File(id) => a.files.iter().find(|f| f.id == id).map(|f| (f.tile.x.to, f.tile.y.to)),
            _ => Some((a.bin.x.to, a.bin.y.to)),
        };
        Ok(t.map(|(x, y)| POINT { x: x as i32 + 30, y: y as i32 + 30 }).unwrap_or_default())
    });
    let _ = unsafe { ClientToScreen(hwnd, &mut p) };
    POINTL { x: p.x, y: p.y }
}

pub fn run(hwnd: HWND, dir: PathBuf, target: IDropTarget, clipboard: bool) -> Result<()> {
    let id = |name: &str| with(|a| Ok(a.files.iter().find(|f| f.item.name == name).map(|f| f.id)));
    let all = DROPEFFECT_COPY | DROPEFFECT_MOVE | DROPEFFECT_LINK;
    pump(1500);

    // Hold a.txt over the closed folders stack, then drop it on the folder inside.
    let data: IDataObject = shell::for_files(&[dir.join("a.txt")], &BHID_DataObject)?;
    let mut e = all;
    unsafe { target.DragEnter(&data, MK_LBUTTON, place(hwnd, Hit::Stack(0)), &mut e)? };
    say("a stack takes no drop", e == DROPEFFECT_NONE);
    pump(1100);
    say("folders stack opens while files hang over it", with(|a| Ok(a.stacks[0].open)));
    let at = place(hwnd, Hit::File(id("box").unwrap_or(u64::MAX)));
    e = all;
    unsafe { target.DragOver(MK_LBUTTON, at, &mut e)? };
    say(&format!("folder takes the file ({e:?})"), e != DROPEFFECT_NONE);
    let over_file = place(hwnd, Hit::File(id("b.txt").unwrap_or(u64::MAX)));
    e = all;
    unsafe { target.DragOver(MK_LBUTTON, over_file, &mut e)? };
    say("a text file takes no drop", e == DROPEFFECT_NONE);
    e = all;
    unsafe { target.DragOver(MK_LBUTTON, place(hwnd, Hit::Bin), &mut e)? };
    say(&format!("Recycle Bin takes the file ({e:?})"), e != DROPEFFECT_NONE);
    e = all;
    unsafe { target.DragOver(MK_LBUTTON, at, &mut e)? };
    e = all;
    unsafe { target.Drop(&data, Default::default(), at, &mut e)? };
    pump(1500);
    say("dropped file moved into the folder", dir.join("box/a.txt").exists() && !dir.join("a.txt").exists());
    say("folders stack closed again", with(|a| Ok(!a.stacks[0].open)));

    if clipboard {
        drag::copy(&[dir.join("b.txt")], false)?;
        pump(200);
        say("copy is not a cut", drag::cut_files().is_empty());
        shell::paste(hwnd, &dir)?;
        pump(2000);
        let n = std::fs::read_dir(&dir).map_or(0, |d| d.flatten().filter(|f| f.file_name().to_string_lossy().starts_with("b")).count());
        say("pasted a copy beside the original", n == 4); // b.txt, its copy, box, box2
        drag::copy(&[dir.join("b.txt")], true)?;
        pump(300);
        say("cut file is faded", with(|a| Ok(a.cut.contains(&dir.join("b.txt")))));
        shell::paste(hwnd, &dir.join("box2"))?;
        pump(2000);
        say("cut and paste moves", dir.join("box2/b.txt").exists() && !dir.join("b.txt").exists());
        drag::clear_clipboard();
    }

    let c = id("c.txt");
    with(|a| {
        let kind = a.files.iter().find(|f| Some(f.id) == c).map_or(0, |f| f.item.group);
        if a.stacks[kind].tile.is_some() { a.toggle(kind) } else { Ok(()) } // inside a closed stack it cannot be renamed
    });
    with(|a| Ok(a.select_only(c)));
    crate::desktop::take_focus(hwnd); // as after a click
    pump(200);
    crate::rename_file(hwnd);
    pump(200);
    unsafe {
        let edit = GetFocus();
        say("name box has the keyboard", edit != hwnd && !edit.is_invalid());
        // Real key presses: the message loop must turn them into letters.
        PostMessageW(Some(edit), WM_KEYDOWN, WPARAM(VK_X.0 as usize), LPARAM(1))?;
        pump(200);
        let mut b = [0u16; 64];
        let n = GetWindowTextW(edit, &mut b) as usize;
        let text = String::from_utf16_lossy(&b[..n]);
        say(&format!("typing in the name box ({text})"), text.to_lowercase().starts_with('x'));
        SetWindowTextW(edit, w!("đổi tên.txt"))?;
        SendMessageW(edit, WM_KEYDOWN, Some(WPARAM(VK_RETURN.0 as usize)), None);
    }
    pump(1500);
    say("renamed", dir.join("đổi tên.txt").exists());
    say("renamed file keeps its tile and selection", c.is_some() && id("đổi tên.txt") == c && with(|a| Ok(a.selected.contains(&c.unwrap()))));

    with(|a| Ok(a.cursor = None));
    with(|a| a.step(VK_DOWN, false));
    let first = with(|a| Ok(a.cursor));
    with(|a| a.step(VK_DOWN, false));
    say("arrow keys", first == Some(Hit::Stack(0)) && with(|a| Ok(a.cursor)) != first);
    say("bin icon drawn", with(|a| Ok(!a.asked.contains(&crate::BIN_ID))));
    Ok(())
}

// ---- --menus ----

/// Opens a menu on this thread while another one presses keys in it and saves pictures: one before, one after each key.
/// Gives how many menu windows the last picture had.
fn drive(shots: &std::path::Path, name: &str, keys: &[VIRTUAL_KEY], open: impl FnOnce()) -> usize {
    let (shots, name, keys) = (shots.to_path_buf(), name.to_string(), keys.iter().map(|k| k.0).collect::<Vec<_>>());
    let hand = std::thread::spawn(move || {
        let all = || {
            let mut v = Vec::new();
            let mut h = HWND::default();
            while let Ok(x) = unsafe { FindWindowExW(None, Some(h), crate::menu::CLASS, None) } {
                v.push(x);
                h = x;
            }
            v
        };
        let start = Instant::now();
        while all().is_empty() && start.elapsed().as_secs() < 5 {
            std::thread::sleep(Duration::from_millis(20));
        }
        let wait = || std::thread::sleep(Duration::from_millis(250));
        wait();
        for k in keys {
            if let Some(h) = all().first() {
                let _ = unsafe { PostMessageW(Some(*h), WM_KEYDOWN, WPARAM(k as usize), LPARAM(1)) };
                std::thread::sleep(Duration::from_millis(60));
            }
        }
        wait();
        let (v, mut b) = (all(), RECT { left: i32::MAX, top: i32::MAX, right: 0, bottom: 0 });
        for &h in &v {
            let mut r = RECT::default();
            let _ = unsafe { GetWindowRect(h, &mut r) };
            b = RECT { left: b.left.min(r.left), top: b.top.min(r.top), right: b.right.max(r.right), bottom: b.bottom.max(r.bottom) };
        }
        if !v.is_empty() {
            let _ = picture(b, None, shots.join(format!("{name}.bmp")));
            for (i, &h) in v.iter().enumerate() {
                // Also without the screen, which may be locked.
                let mut r = RECT::default();
                let _ = unsafe { GetWindowRect(h, &mut r) };
                let _ = picture(r, Some(h), shots.join(format!("{name}_w{i}.bmp")));
            }
        }
        for _ in 0..5 {
            if let Some(h) = all().first() {
                let _ = unsafe { PostMessageW(Some(*h), WM_KEYDOWN, WPARAM(VK_ESCAPE.0 as usize), LPARAM(1)) };
                std::thread::sleep(Duration::from_millis(60));
            }
        }
        v.len()
    });
    open();
    hand.join().unwrap_or(0)
}

/// Every menu, the drag picture and the ZIP. --dir as for run().
pub fn menus(hwnd: HWND, dir: PathBuf, shots: PathBuf) -> Result<()> {
    use crate::{ghost, menus, panel, settings, ui, ui::entry};
    use std::{cell::Cell, rc::Rc};
    pump(1500);
    settings::update(|s| (s.english, s.stack_layout, s.stack_list) = (true, 1, false));
    pump(300);
    crate::desktop::take_focus(hwnd);
    let at = POINT { x: 500, y: 200 };
    let file = dir.join("c.txt");
    let (down, right) = (VK_DOWN, VK_RIGHT);
    let n = drive(&shots, "m_file", &[down, down, down, right], || _ = menus::file(hwnd, &[file.clone()], at));
    say(&format!("file menu with Open with ({n})"), n == 2);
    let t = Instant::now();
    let seven = shell::extension(hwnd, &shell::SEVEN_ZIP, &[file.clone()], at);
    let first = t.elapsed().as_millis();
    let t = Instant::now();
    let n = shell::extension(hwnd, &shell::SEVEN_ZIP, &[file.clone()], at).len();
    let names: Vec<String> = seven.iter().filter_map(|e| if let ui::Entry::Do(s, ..) | ui::Entry::Sub(s, _) = e { Some(s.clone()) } else { None }).collect();
    say(&format!("7-Zip: {n} lines, first {first} ms, then {} ms: {names:?}", t.elapsed().as_millis()), n > 4);
    // The icon in the row above says it is there; its window is not opened here.
    say("PowerRename", matches!(shell::extension(hwnd, &shell::POWER_RENAME, &[file.clone()], at)[..], [ui::Entry::Do(..)]));
    if let Some(ui::Entry::Do(_, _, run)) = seven.into_iter().find(|e| matches!(e, ui::Entry::Do(s, ..) if s.ends_with(".zip\""))) {
        run();
        pump(1500);
        say("7-Zip makes c.zip", dir.join("c.zip").exists());
    } else {
        say("7-Zip has a line for a .zip", false);
    }
    let n = drive(&shots, "m_7zip", &[VK_7, right], || _ = menus::file(hwnd, &[file.clone()], at));
    say(&format!("7-Zip submenu ({n})"), n == 2);
    let n = drive(&shots, "m_folder", &[], || _ = menus::file(hwnd, &[dir.join("box")], POINT { x: 500, y: 1700 }));
    say("folder menu, opened upwards", n == 1);
    let n = drive(&shots, "m_stack", &[], || menus::stack(hwnd, 3, at));
    say("stack menu", n == 1);
    let n = drive(&shots, "m_bin", &[], || menus::bin(hwnd, at));
    say("bin menu", n == 1);
    let n = drive(&shots, "m_tray", &[down, right], || menus::tray(hwnd));
    say(&format!("tray menu with a submenu ({n})"), n == 2);
    let renamed = Rc::new(Cell::new(false));
    drive(&shots, "m_none", &[down, right, right, VK_RETURN], { let r = renamed.clone(); let f = file.clone(); move || r.set(menus::file(hwnd, &[f], at)) });
    say("Rename in the row of symbols", renamed.get());

    let hit = Rc::new(Cell::new(0));
    let list = |hit: &Rc<Cell<usize>>| ui::font_names().into_iter().enumerate().map(|(i, n)| { let h = hit.clone(); entry(n.clone(), n == "Segoe UI", move || h.set(i)) }).collect::<Vec<_>>();
    let n = drive(&shots, "m_fonts", &[], { let l = list(&hit); move || ui::menu(hwnd, at, l) });
    say("a long list", n == 1 && hit.get() == 0);
    drive(&shots, "m_none", &[VK_END, VK_RETURN], { let l = list(&hit); move || ui::menu(hwnd, at, l) });
    say(&format!("End and Enter choose the last ({})", hit.get()), hit.get() + 1 == ui::font_names().len());

    // Mouse: a click on the second line, then one beside a menu.
    let mouse = |to_menu: bool| {
        let me = hwnd.0 as isize;
        std::thread::spawn(move || unsafe {
            std::thread::sleep(Duration::from_millis(400));
            let Ok(h) = FindWindowW(crate::menu::CLASS, None) else { return };
            let k = ui::scale(h);
            let _ = if to_menu {
                PostMessageW(Some(h), WM_LBUTTONUP, WPARAM(0), LPARAM(((50.0 * k) as isize) << 16 | 60))
            } else {
                PostMessageW(Some(HWND(me as _)), WM_LBUTTONDOWN, WPARAM(1), LPARAM(0))
            };
        })
    };
    let two = |hit: &Rc<Cell<usize>>| [100, 200].map(|n| { let h = hit.clone(); entry(format!("Line {n}"), false, move || h.set(n)) }).into_iter().collect::<Vec<_>>();
    mouse(true);
    ui::menu(hwnd, at, two(&hit));
    say("a click chooses", hit.get() == 200);
    hit.set(0);
    mouse(false);
    ui::menu(hwnd, at, two(&hit));
    say("a click beside it closes it", hit.get() == 0);

    panel::open(&dir);
    pump(900);
    if let Some(s) = panel::state() {
        let k = ui::scale(s.0);
        let n = drive(&shots, "m_panel", &[], || send(s.0, WM_RBUTTONUP, 0, (60.0 * k) as i32, (90.0 * k) as i32));
        say(&format!("menu in a popup, which stays open ({n})"), n == 1 && panel::state().is_some());
    }
    panel::close_all();

    // Names Windows' tar cannot do.
    let odd = dir.join("Báo cáo Đức 日本.txt");
    std::fs::write(&odd, "x")?;
    crate::report("zip", shell::zip(&[odd.clone(), dir.join("box")]));
    pump(3000);
    say("ZIP with Vietnamese names", odd.with_extension("zip").exists());

    let big = dir.join("box").join("big");
    std::fs::create_dir_all(&big)?;
    let mut x = 1u32;
    let noise: Vec<u8> = (0..20 << 20).map(|_| { x ^= x << 13; x ^= x >> 17; x ^= x << 5; x as u8 }).collect();
    for n in 0..10 {
        std::fs::write(big.join(format!("{n}.bin")), &noise)?;
    }
    let t = Instant::now();
    crate::report("zip", shell::zip(&[big.clone()]));
    let ms = t.elapsed().as_millis();
    let zip = dir.join("box/big.zip");
    let mut size = 0;
    for _ in 0..30 {
        pump(500);
        let now = std::fs::metadata(&zip).map_or(0, |m| m.len());
        if now > 0 && now == size { break }
        size = now;
    }
    say(&format!("200 MB to ZIP holds nothing up ({ms} ms; done after {} ms, {size} bytes)", t.elapsed().as_millis()), ms < 300 && size > 190 << 20);

    // The drag picture. Nobody holds the mouse, so the drag ends at once, over a window that takes nothing.
    let find = || unsafe { FindWindowW(ghost::CLASS, None) }.ok();
    let some: Vec<PathBuf> = ["c.txt", "box", "box2", "Báo cáo Đức 日本.txt"].iter().map(|n| dir.join(n)).collect();
    for n in [1, 4] {
        let g = ghost::Ghost::new(&some[..n], n, 72.0, 1.5, 0);
        pump(500);
        if let Some(h) = find() {
            shot(h, shots.join(format!("ghost{n}.bmp")))?;
            let mut r = RECT::default();
            unsafe { GetWindowRect(h, &mut r)? };
            picture(r, Some(h), shots.join(format!("ghost{n}_w.bmp")))?;
        }
        say(&format!("drag picture of {n}"), find().is_some());
        g.end(ghost::End::Into(at));
        pump(500);
        say("it is gone after the drop", find().is_none());
    }
    let g = ghost::Ghost::new(&some, 4, 72.0, 1.5, 0);
    pump(300);
    g.1.store(true, std::sync::atomic::Ordering::Relaxed);
    pump(150);
    let waits = find().is_some();
    pump(400);
    say("a slow drop: the picture stops, then goes", waits && find().is_none());
    drop(g);
    let id = with(|a| {
        let i = a.files.iter().position(|f| f.item.name == "c.txt").unwrap_or(0);
        let k = a.files[i].item.group;
        if a.stacks[k].tile.is_some() && !a.stacks[k].open { a.toggle(k)? }
        Ok(a.files[i].id)
    });
    pump(600);
    let mut p = place(hwnd, Hit::File(id));
    let m = ui::mouse();
    unsafe {
        let shield = ui::window(ghost::CLASS, "", WS_EX_TOPMOST | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE, WS_POPUP, m, shield)?;
        SetWindowPos(shield, Some(HWND_TOPMOST), m.x - 40, m.y - 40, 80, 80, SWP_NOACTIVATE | SWP_SHOWWINDOW)?;
        let mut c = POINT { x: p.x, y: p.y };
        let _ = ScreenToClient(hwnd, &mut c);
        (p.x, p.y) = (c.x, c.y);
        send(hwnd, WM_LBUTTONDOWN, 1, p.x, p.y);
        // The drag waits for the mouse: tell it that the button is up.
        let thread = GetCurrentThreadId();
        std::thread::spawn(move || for _ in 0..10 {
            std::thread::sleep(Duration::from_millis(200));
            let mut g = GUITHREADINFO { cbSize: size_of::<GUITHREADINFO>() as u32, ..Default::default() };
            if GetGUIThreadInfo(thread, &mut g).is_ok() && !g.hwndCapture.is_invalid() {
                let _ = PostMessageW(Some(g.hwndCapture), WM_LBUTTONUP, WPARAM(0), LPARAM(0));
            }
        });
        send(hwnd, WM_MOUSEMOVE, 1, p.x + 30, p.y + 30);
        let faded = with(|a| Ok(a.dragged.len()));
        pump(150);
        let flying = find().is_some_and(|h| h != shield) || FindWindowExW(None, Some(shield), ghost::CLASS, None).is_ok();
        DestroyWindow(shield)?;
        pump(600);
        let left = with(|a| Ok(a.dragged.len()));
        say(&format!("dropped nowhere: flies home ({faded} {flying} {left})"), faded == 1 && flying && left == 0 && find().is_none());
    }
    say("the file is still there", file.exists());

    with(|a| Ok(a.note("before 120 menus")));
    for n in 0..120 {
        if n % 40 == 39 {
            with(|a| Ok(a.note(&format!("{} menus", n + 1))));
        }
        std::thread::spawn(|| unsafe {
            std::thread::sleep(Duration::from_millis(60));
            if let Ok(h) = FindWindowW(crate::menu::CLASS, None) {
                let _ = PostMessageW(Some(h), WM_KEYDOWN, WPARAM(VK_ESCAPE.0 as usize), LPARAM(1));
            }
        });
        menus::tray(hwnd);
    }
    Ok(())
}

unsafe extern "system" fn shield(hwnd: HWND, msg: u32, w: WPARAM, l: LPARAM) -> LRESULT {
    DefWindowProcW(hwnd, msg, w, l)
}

// ---- --frames ----

/// The icons with each frame, and what stacks show.
pub fn frames(shots: PathBuf) -> Result<()> {
    use crate::settings;
    pump(1000);
    for f in [0, 1, 2, 3] {
        settings::update(|s| (s.icon_frame, s.one_icon, s.align_left) = (f, false, false));
        pump(1500);
        let n: Vec<usize> = with(|a| Ok(a.stacks.iter().filter(|s| s.files.len() > 2).map(|s| s.shows.len() - 1).collect()));
        say(&format!("frame {f}: icons on the stacks {n:?}"), !n.is_empty() && n.iter().all(|&n| n == if f == 0 { 3 } else { 1 }));
        // The icons themselves (width, height, pixels): the desktop may be covered.
        for (i, path) in with(|a| Ok(a.files.iter().map(|f| f.item.path.clone()).collect::<Vec<_>>())).iter().enumerate() {
            if let Some(p) = unsafe { shell::framed_icon(path, 144, f) } {
                let _ = std::fs::write(shots.join(format!("{f}_{i:02}.raw")), [&p.w.to_le_bytes()[..], &p.h.to_le_bytes(), &p.bits].concat());
            }
        }
    }
    Ok(())
}

// ---- --bars ----

/// The scrollbars of the search and of a panel; "note" matches many files.
pub fn bars(hwnd: HWND, dir: PathBuf, shots: PathBuf) -> Result<()> {
    use crate::{panel, search, settings};
    pump(1000);
    settings::update(|s| (s.search_style, s.stack_open, s.search_top, s.stack_layout, s.stack_list) = (1, 2, true, 1, true));
    let own = |h: HWND, name: &str| {
        let mut r = RECT::default();
        let _ = unsafe { GetWindowRect(h, &mut r) };
        let _ = picture(r, Some(h), shots.join(format!("{name}.bmp")));
        r
    };
    // Pulls the bar at y (units) down by 100.
    let pull = |h: HWND, name: &str, y: f32| {
        own(h, name);
        let mut r = RECT::default();
        let _ = unsafe { GetClientRect(h, &mut r) };
        let k = crate::ui::scale(h);
        let (x, y, by) = (r.right - (6.0 * k) as i32, (y * k) as i32, (100.0 * k) as i32);
        send(h, WM_LBUTTONDOWN, 1, x, y);
        send(h, WM_MOUSEMOVE, 1, x, y + by);
        send(h, WM_LBUTTONUP, 0, x, y + by);
        pump(300);
        own(h, &format!("{name}_dragged"));
        let read = |n: String| std::fs::read(shots.join(n)).ok();
        read(format!("{name}.bmp")) != read(format!("{name}_dragged.bmp"))
    };
    "note".encode_utf16().for_each(|c| send(hwnd, WM_CHAR, c as usize, 0, 0));
    pump(700);
    if let Some((h, n)) = search::state() {
        let r = own(h, "bar_search");
        let k = crate::ui::scale(h);
        let (x, y) = (r.right - r.left - (8.0 * k) as i32, (80.0 * k) as i32);
        send(h, WM_LBUTTONDOWN, 1, x, y);
        send(h, WM_MOUSEMOVE, 1, x, y + (100.0 * k) as i32);
        send(h, WM_LBUTTONUP, 0, x, y + (100.0 * k) as i32);
        pump(300);
        own(h, "bar_dragged");
        let same = std::fs::read(shots.join("bar_search.bmp")).ok() == std::fs::read(shots.join("bar_dragged.bmp")).ok();
        say(&format!("dragging the bar scrolls {n} matches and keeps the search open"), !same && search::state().is_some());
    } else {
        say("search opens", false);
    }
    search::close();
    panel::open(&dir);
    pump(900);
    if let Some(s) = panel::state() {
        own(s.0, "bar_panel");
    }
    panel::close_all();
    crate::prefs::show(Some(5));
    pump(600);
    if let Some(h) = crate::prefs::window() {
        say("the bar of Settings can be dragged", pull(h, "bar_settings", 110.0));
        let _ = unsafe { PostMessageW(Some(h), WM_CLOSE, WPARAM(0), LPARAM(0)) };
    }
    pump(500); // the focus goes to another program, which closes a quick look
    crate::quick::show(&dir.join("long.png"));
    for _ in 0..20 {
        pump(200);
        if crate::quick::state().is_some() {
            break;
        }
    }
    say("the quick look opens", crate::quick::state().is_some());
    if let Some(s) = crate::quick::state() {
        say("the bar of the quick look can be dragged", pull(s.0, "bar_quick", 70.0) && crate::quick::is_open());
    }
    crate::quick::close();
    Ok(())
}

// ---- --names ----

/// The whole name of a selected file, beside and below its icon.
pub fn names(hwnd: HWND, shots: PathBuf) -> Result<()> {
    use crate::settings;
    pump(1000);
    for right in [true, false] {
        settings::update(|s| (s.text_side, s.align_left, s.stack_open, s.icon_frame) = (if right { settings::RIGHT } else { settings::BELOW }, true, 0, 0));
        pump(500);
        let long = |a: &mut crate::App| a.files.iter().max_by_key(|f| f.item.name.len()).map(|f| (f.id, f.item.group));
        let (id, k) = with(|a| Ok(long(a))).unwrap_or_default();
        with(|a| if a.stacks[k].open || a.stacks[k].tile.is_none() { Ok(()) } else { a.toggle(k) });
        pump(700);
        with(|a| { a.select_only(Some(id)); a.paint() });
        pump(700);
        let (r, tile) = with(|a| Ok((a.full.as_ref().map(|f| f.2), a.look.label))) ;
        say(&format!("right {right}: {r:?}, label {tile:?}"), r.is_some_and(|r| if right { r.w > tile.2 } else { r.h > tile.3 }));
        let hit = with(|a| Ok(r.and_then(|r| a.hit(r.x + r.w - 2.0, r.y + r.h - 2.0))));
        say("a click on its end is a click on the file", hit == Some(Hit::File(id)));
        let mut w = RECT::default();
        let _ = unsafe { GetWindowRect(hwnd, &mut w) };
        let _ = picture(w, Some(hwnd), shots.join(format!("right_{right}.bmp")));
        with(|a| { a.select_only(None); a.paint() });
        say("gone with the selection", with(|a| Ok(a.full.is_none())));
        let short = with(|a| Ok(a.files.iter().filter(|f| f.tile.shown).min_by_key(|f| f.item.name.len()).map(|f| f.id)));
        with(|a| { a.select_only(short); a.paint() });
        say("none for a short name", with(|a| Ok(a.full.is_none())));
    }

    // Every side of the screen with every place of the name: the edge distance is what was asked for.
    for (left, side) in [(true, 0), (true, 1), (true, 2), (false, 0), (false, 1), (false, 2)] {
        for (edge, gap) in [(0, 48), (200, 0), (16, 16)] {
            settings::update(|s| (s.text_side, s.align_left, s.edge_gap, s.spacing) = (side, left, edge, gap));
            pump(600);
            let got = with(|a| {
                let xs = || a.files.iter().map(|f| &f.tile).chain(a.stacks.iter().filter_map(|s| s.tile.as_ref())).filter(|t| t.shown);
                let x = if left { xs().map(|t| t.x.to).fold(f32::MAX, f32::min) } else { a.size.0 - a.look.tile_w - xs().map(|t| t.x.to).fold(0.0, f32::max) };
                Ok((x / a.look.scale, xs().map(|t| t.home).fold(f32::MAX, f32::min) / a.look.scale))
            });
            say(&format!("left {left}, name {side}, edge {edge}, gap {gap}: {got:?}"), (got.0 - edge as f32).abs() < 1.0 && (got.1 - edge as f32).abs() < 1.0);
        }
        let long = with(|a| Ok(a.files.iter().filter(|f| f.tile.shown).max_by_key(|f| f.item.name.len()).map(|f| f.id)));
        let mut w = RECT::default();
        let _ = unsafe { GetWindowRect(hwnd, &mut w) };
        for (name, on) in [("plain", None), ("long", long)] {
            with(|a| { a.select_only(on); a.paint() });
            pump(500);
            let _ = picture(w, Some(hwnd), shots.join(format!("left_{left}_{side}_{name}.bmp")));
        }
        let full = with(|a| Ok(a.full.as_ref().map(|f| f.3))).unwrap_or_default();
        say("the long name stays on the screen", full.x >= 0.0 && full.x + full.w <= (w.right - w.left) as f32);
        with(|a| { a.select_only(None); a.paint() });
    }
    // Narrow columns follow the names when a stack opens or closes.
    let k = with(|a| Ok(a.files.iter().max_by_key(|f| f.item.name.len()).map(|f| f.item.group))).unwrap_or_default();
    for left in [true, false] {
        settings::update(|s| (s.text_side, s.align_left) = (if left { settings::LEFT } else { settings::RIGHT }, left));
        pump(700);
        let mut wide = [0.0; 2];
        for w in &mut wide {
            with(|a| a.toggle(k));
            pump(700);
            let edge;
            (*w, edge) = with(|a| {
                let x = a.stacks[k].tile.as_ref().map_or(0.0, |t| t.x.to);
                Ok((a.look.tile_w, if left { x } else { a.size.0 - x - a.look.tile_w } / a.look.scale))
            });
            say(&format!("narrow columns, left {left}: {w} wide, {edge} from the edge"), (edge - 16.0).abs() < 1.0);
        }
        say("another width with the stack closed", wide[0] != wide[1]);
        let mut w = RECT::default();
        let _ = unsafe { GetWindowRect(hwnd, &mut w) };
        let _ = picture(w, Some(hwnd), shots.join(format!("narrow_{left}.bmp")));
    }
    // Settings, as it opens and maximised.
    crate::prefs::show(Some(crate::prefs::DESKTOP));
    if let Some(h) = crate::prefs::window() {
        for (name, page, big) in [("small", crate::prefs::DESKTOP, false), ("big", crate::prefs::DESKTOP, true), ("other", crate::prefs::TASKBAR, true)] {
            if big { let _ = unsafe { ShowWindow(h, SW_MAXIMIZE) }; }
            crate::prefs::show(Some(page));
            pump(600);
            let mut w = RECT::default();
            let _ = unsafe { GetWindowRect(h, &mut w) };
            let _ = picture(w, Some(h), shots.join(format!("settings_{name}.bmp")));
        }
        crate::prefs::show(Some(crate::prefs::DESKTOP));
        for (n, (left, side, edge, gap, icon)) in [(true, 0, 16, 16, 48), (false, 2, 200, 48, 48), (false, 2, 16, 0, 24), (false, 0, 0, 0, 72)].into_iter().enumerate() {
            let old = settings::get();
            settings::update(|s| (s.align_left, s.text_side, s.edge_gap, s.spacing, s.icon_size) = (left, side, edge, gap, icon));
            pump(500);
            let mut w = RECT::default();
            let _ = unsafe { GetWindowRect(h, &mut w) };
            let _ = picture(w, Some(h), shots.join(format!("preview_{n}.bmp")));
            settings::update(|s| *s = (*old).clone());
        }
        send(h, WM_CLOSE, 0, 0, 0);
    }

    // At the right edge a long name wraps, and what is below makes room.
    settings::update(|s| (s.text_side, s.align_left) = (settings::RIGHT, false));
    pump(700);
    let long = with(|a| Ok(a.files.iter().filter(|f| f.tile.shown).max_by_key(|f| f.item.name.len()).map(|f| f.id)));
    let next = with(|a| {
        let Some(t) = a.files.iter().find(|f| Some(f.id) == long).map(|f| (f.tile.x.to, f.tile.home)) else { return Ok(None) };
        Ok(a.files.iter().filter(|f| f.tile.shown && f.tile.x.to == t.0 && f.tile.home > t.1).min_by(|a, b| a.tile.home.total_cmp(&b.tile.home)).map(|f| f.id))
    });
    let y = |id: Option<u64>| with(|a| Ok(a.files.iter().find(|f| Some(f.id) == id).map(|f| (f.tile.x.to, f.tile.y.to, f.tile.home)))).unwrap_or_default();
    with(|a| { a.select_only(long); a.paint()?; a.paint() });
    pump(700);
    let end = with(|a| Ok(a.full.as_ref().map(|f| f.3.y + f.3.h))).unwrap_or_default();
    let (x, now, home) = y(next);
    say(&format!("the next file makes room: {home} -> {now}, name ends at {end}"), next.is_some() && now > home && now >= end - 0.5);
    let mut w = RECT::default();
    let _ = unsafe { GetWindowRect(hwnd, &mut w) };
    let _ = picture(w, Some(hwnd), shots.join("room.bmp"));
    let low = now + with(|a| Ok(a.look.tile_h)) - 2.0;
    with(|a| a.press(x + 20.0, low));
    say("pressing it brings it back", y(next).1 == home);
    with(|a| { a.release(x + 20.0, low)?; Ok(()) });
    say("a second click there still means it", with(|a| Ok(a.clicked)) == next.map(Hit::File) && with(|a| Ok(a.selected.iter().copied().next())) == next);
    Ok(())
}

// ---- --groups ----

/// Rules and today's stack, on a.txt (new) and old files: BCTC 1.xlsx, bctc 2.docx, x.abap, y.abap, z1.pdf, z2.pdf, new.txt (new).
pub fn groups(hwnd: HWND, shots: PathBuf) -> Result<()> {
    use crate::{prefs, settings};
    pump(1000);
    let picture_to = |h: HWND, name: &str| {
        let mut w = RECT::default();
        let _ = unsafe { GetWindowRect(h, &mut w) };
        let _ = picture(w, Some(h), shots.join(name));
    };
    let names = || with(|a| {
        let mut v: Vec<(f32, String)> = a.stacks.iter().enumerate().filter_map(|(k, s)| s.tile.as_ref().map(|t| (t.y.to, format!("{} {}", crate::shell::kind_name(k), s.files.len())))).collect();
        v.sort_by(|a, b| a.0.total_cmp(&b.0));
        Ok(v.into_iter().map(|x| x.1).collect::<Vec<_>>())
    });
    settings::update(|s| (s.recent, s.stack_open, s.text_side, s.shadow_level, s.stack_rules) = (true, 0, settings::RIGHT, 100, "Báo cáo: BCTC\nCode: .abap".into()));
    pump(900);
    let got = names();
    say(&format!("{got:?}"), got == ["Mới gần đây 2", "Báo cáo 2", "Code 2", "PDF 2"]);
    picture_to(hwnd, "groups.bmp");
    settings::update(|s| (s.stack_rules, s.shadow_level, s.text_gap) = ("Code: .abap\nBáo cáo: BCTC".into(), 300, 40));
    pump(900);
    let got = names();
    say(&format!("moved: {got:?}"), got == ["Mới gần đây 2", "Code 2", "Báo cáo 2", "PDF 2"]);
    picture_to(hwnd, "groups_shadow.bmp");
    settings::update(|s| (s.stack_rules, s.recent) = (String::new(), false));
    pump(900);
    let got = names();
    say(&format!("off: {got:?}"), got.len() == 3);
    for (name, side, level, blur) in [("s50", 1, 50, 3), ("s100", 1, 100, 3), ("s300", 1, 300, 3), ("s300_soft", 2, 300, 8)] {
        settings::update(|s| (s.text_side, s.shadow_level, s.shadow_blur, s.text_gap) = (side, level, blur, 16));
        pump(700);
        picture_to(hwnd, &format!("{name}.bmp"));
    }
    // Names below: nothing overlaps, in any size.
    let (rules, english) = (settings::get().stack_rules.clone(), settings::get().english);
    for (name, icon, font) in [("below", 48, 14), ("below_tiny", 24, 12), ("below_big", 72, 16)] {
        settings::update(|s| (s.english, s.stack_rules, s.text_side, s.icon_size, s.font_size, s.spacing) = (true, "Spreadsheets: BCTC\nPresentations: .abap".into(), settings::BELOW, icon, font, 0));
        pump(700);
        for k in 0..crate::shell::STACKS { with(|a| if a.stacks[k].tile.is_some() && !a.stacks[k].open { a.toggle(k) } else { Ok(()) }); }
        pump(700);
        let over = with(|a| {
            let v: Vec<_> = a.files.iter().map(|f| &f.tile).chain(a.stacks.iter().filter_map(|s| s.tile.as_ref())).chain([&a.bin]).filter(|t| t.shown).map(|t| (t.x.to, t.y.to, a.look.tall(t.short))).collect();
            Ok(v.iter().enumerate().any(|(i, p)| v[i + 1..].iter().any(|q| p.0 == q.0 && p.1 < q.1 + q.2 && q.1 < p.1 + p.2)) || v.iter().any(|p| p.1 + p.2 > a.size.1))
        });
        say(&format!("{name}: no tile over another"), !over);
        let one = with(|a| Ok(a.files.iter().find(|f| f.tile.shown && f.tile.short).map(|f| f.id)));
        with(|a| { a.select_only(one); a.paint() });
        pump(300);
        picture_to(hwnd, &format!("{name}.bmp"));
        crate::close_stacks();
        pump(500);
        picture_to(hwnd, &format!("{name}_closed.bmp"));
    }
    settings::update(|s| (s.english, s.stack_rules, s.icon_size, s.font_size) = (english, rules, 48, 12));
    settings::update(|s| (s.stack_rules, s.stack_open) = ("Code: .abap".into(), 1));
    pump(700);
    let k = crate::shell::RECENT + 1;
    crate::open_stack(k, None, false);
    pump(700);
    say("a rule's stack opens as a panel", crate::panel::group_open() == Some(k));
    crate::close_stacks();
    settings::update(|s| s.stack_open = 0);

    // Typing a number.
    prefs::show(Some(prefs::DESKTOP));
    let Some(h) = prefs::window() else { return Ok(()) };
    pump(300);
    if let Some(b) = prefs::find("number") {
        send(h, WM_LBUTTONDOWN, 1, b.0, b.1);
        send(h, WM_LBUTTONUP, 0, b.0, b.1);
        pump(300);
        say("a click on the number opens a box", crate::rename::is_open());
        for (text, want) in [("13", 13), ("999", 48)] {
            if !crate::rename::is_open() {
                send(h, WM_LBUTTONDOWN, 1, b.0, b.1);
                send(h, WM_LBUTTONUP, 0, b.0, b.1);
                pump(300);
            }
            if let Ok(edit) = unsafe { FindWindowW(w!("EDIT"), None) } {
                let _ = unsafe { SetWindowTextW(edit, &HSTRING::from(text)) };
                if want == 13 { picture_to(h, "typing.bmp"); }
                send(edit, WM_KEYDOWN, 13, 0, 0);
            }
            pump(300);
            say(&format!("typed {text}: {}", settings::get().spacing), settings::get().spacing == want);
        }
    }
    for _ in 0..9 {
        send(h, WM_MOUSEWHEEL, (-120i32 as usize & 0xFFFF) << 16, 0, 0);
    }
    pump(300);
    picture_to(h, "rules.bmp");
    for _ in 0..30 {
        send(h, WM_MOUSEWHEEL, (-120i32 as usize & 0xFFFF) << 16, 0, 0);
    }
    if let Some(b) = prefs::find("button") {
        send(h, WM_LBUTTONDOWN, 1, b.0, b.1);
        send(h, WM_LBUTTONUP, 0, b.0, b.1);
        pump(300);
        if let Ok(edit) = unsafe { FindWindowW(w!("EDIT"), None) } {
            let _ = unsafe { SetWindowTextW(edit, w!("Báo cáo: BCTC, .pptx")) };
            pump(100);
            picture_to(edit, "edit.bmp");
            picture_to(h, "add.bmp");
            send(edit, WM_KEYDOWN, 13, 0, 0);
        }
        pump(900);
        say(&format!("a rule typed in Settings: {:?}", names()), settings::get().stack_rules == "Code: .abap\nBáo cáo: BCTC, .pptx" && names().contains(&"Báo cáo 2".into()));
    }
    send(h, WM_CLOSE, 0, 0, 0);
    Ok(())
}

// ---- --pins ----

/// Pinning, and the buttons of the quick look, on p1.png and turned.jpg in --dir.
pub fn pins(hwnd: HWND, dir: PathBuf, shots: PathBuf) -> Result<()> {
    use crate::{panel, pins, quick, settings};
    pump(1200);
    settings::update(|s| (s.english, s.stack_layout, s.stack_list, s.stack_open, s.group_by_date) = (true, 1, false, 0, false));
    let own = |h: HWND, name: &str| {
        let mut r = RECT::default();
        let _ = unsafe { GetWindowRect(h, &mut r) };
        let _ = picture(r, Some(h), shots.join(format!("{name}.bmp")));
    };
    let last = dir.join("turned.jpg");
    let head = || with(|a| Ok(a.files.iter().find(|f| f.item.kind == 2).map(|f| f.item.name.clone()))).unwrap_or_default();
    let before = head();
    pins::set(&[last.clone()], true);
    pump(400);
    say(&format!("pinned goes first ({before} -> {})", head()), before != "turned.jpg" && head() == "turned.jpg");
    with(|a| if a.stacks[2].open { Ok(()) } else { a.toggle(2) });
    pump(900);
    let _ = shot(hwnd, shots.join("desk.bmp"));
    panel::open(&dir);
    pump(900);
    if let Some(s) = panel::state() {
        own(s.0, "panel");
    }
    panel::close_all();

    quick::show(&last);
    pump(900);
    let size = || quick::state().map(|s| s.3);
    let (h, one) = (quick::state().map(|s| s.0).unwrap_or_default(), size());
    let k = crate::ui::scale(h);
    let mut r = RECT::default();
    let _ = unsafe { GetClientRect(h, &mut r) };
    let y = (24.0 * k) as i32;
    let x = |n: f32| r.right - ((26.0 + 36.0 * n) * k) as i32;
    send(h, WM_MOUSEMOVE, 0, x(3.0), y);
    pump(50);
    own(h, "buttons");
    send(h, WM_LBUTTONDOWN, 1, x(3.0), y);
    send(h, WM_LBUTTONUP, 0, x(3.0), y);
    pump(1500);
    own(h, "rotated");
    say(&format!("Rotate turns the file ({one:?} -> {:?})", size()), one == Some((600, 1200)) && size() == Some((1200, 600)));
    let _ = unsafe { GetClientRect(h, &mut r) };
    let x = r.right - (26.0 * k) as i32;
    send(h, WM_LBUTTONDOWN, 1, x, y);
    send(h, WM_LBUTTONUP, 0, x, y);
    say("the cross closes it", !quick::is_open());
    pins::set(&[last], false);
    pump(400);
    say("unpinned goes back", head() == before);
    Ok(())
}

// ---- --quick ----

/// Quick look and the tip, on the pictures and PDF files in --dir.
pub fn quick(hwnd: HWND, dir: PathBuf, shots: PathBuf) -> Result<()> {
    use crate::{panel, quick, settings, tip};
    pump(1500);
    settings::update(|s| (s.english, s.stack_layout, s.stack_list, s.stack_open) = (true, 1, false, 0));
    pump(500);
    let own = |h: HWND, name: &str| {
        let mut r = RECT::default();
        let _ = unsafe { GetWindowRect(h, &mut r) };
        let _ = picture(r, Some(h), shots.join(format!("{name}.bmp")));
        r
    };
    let shown = |n: &str| {
        let t = Instant::now();
        quick::close();
        quick::show(&dir.join(n));
        while quick::state().is_none() && t.elapsed().as_secs() < 8 {
            pump(10);
        }
        (quick::state(), t.elapsed().as_millis())
    };
    for (name, size, pages) in [("turned.jpg", (600, 1200), 0), ("clear.png", (400, 300), 0), ("long.png", (1000, 9000), 0), ("two.pdf", (0, 0), 2), ("broken.jpg", (0, 0), 0), ("note.txt", (0, 0), 0)] {
        let (s, ms) = shown(name);
        say(&format!("{name}: {ms} ms, {s:?}"), s.is_some_and(|s| s.3 == size && s.1 == pages));
        if let Some(s) = s {
            pump(100);
            own(s.0, &format!("q_{}", &name[..name.len() - 4]));
        }
        if name == "long.png" || name == "two.pdf" {
            let h = s.map(|s| s.0).unwrap_or_default();
            send(h, WM_MOUSEWHEEL, (-120i32 as usize & 0xFFFF) << 16, 0, 0);
            pump(600);
            own(h, &format!("q_{}_down", &name[..name.len() - 4]));
        }
        if name == "two.pdf" {
            let r = own(quick::state().map(|s| s.0).unwrap_or_default(), "q_two_down");
            say("a whole page fits", r.bottom - r.top > (r.right - r.left) * 13 / 10);
            say("the wheel turns the page", quick::state().is_some_and(|s| s.2 == 1));
        }
        // Still shown: nothing holds the file.
        say("can be deleted meanwhile", std::fs::remove_file(dir.join(name)).is_ok());
        pump(50);
    }
    pump(1200);
    say("goes with its file", !quick::is_open());

    // By key, on the desktop.
    let k = with(|a| Ok(a.files.iter().find(|f| f.item.name == "p1.png").map_or(0, |f| f.item.group)));
    with(|a| if a.stacks[k].open { Ok(()) } else { a.toggle(k) });
    pump(400);
    let id = with(|a| Ok(a.files.iter().find(|f| f.item.name == "p1.png").map(|f| f.id)));
    with(|a| Ok(a.select_only(id)));
    let key = |h: HWND, k: VIRTUAL_KEY| { send(h, WM_KEYDOWN, k.0 as usize, 1, 0); pump(500) };
    key(hwnd, VK_SPACE);
    let one = quick::state().map(|s| s.3);
    key(hwnd, VK_DOWN);
    let two = quick::state().map(|s| s.3);
    say(&format!("Space, then the arrows go to the next file ({one:?} {two:?})"), one == Some((301, 200)) && two == Some((302, 200)));
    unsafe { SendMessageW(hwnd, WM_KEYDOWN, Some(WPARAM(VK_SPACE.0 as usize)), Some(LPARAM(1 << 30))) };
    say("a held Space does not blink", quick::is_open());
    key(hwnd, VK_ESCAPE);
    say("Esc closes it and leaves the stack open", !quick::is_open() && with(|a| Ok(a.stacks[k].open)));

    // Letters end it and start a search; a space there is only a space, in both kinds of search.
    for style in [0, 1] {
        settings::update(|s| s.search_style = style);
        with(|a| Ok(a.select_only(id)));
        key(hwnd, VK_SPACE);
        let shown = quick::is_open();
        send(hwnd, WM_CHAR, 'p' as usize, 0, 0);
        let gone = !quick::is_open();
        with(|a| Ok(a.select_only(id)));
        key(hwnd, VK_SPACE);
        send(hwnd, WM_CHAR, ' ' as usize, 0, 0);
        send(hwnd, WM_CHAR, '1' as usize, 0, 0);
        let text = crate::search::text();
        say(&format!("search style {style}: {shown} {gone} {text:?}"), shown && gone && !quick::is_open() && text == "p 1");
        crate::search::close();
        pump(200);
    }

    // In a popup.
    panel::open(&dir);
    pump(900);
    if let Some(s) = panel::state() {
        key(s.0, VK_END);
        key(s.0, VK_RIGHT);
        key(s.0, VK_SPACE);
        send(s.0, WM_CHAR, ' ' as usize, 0, 0);
        say("Space in a popup, which stays open", quick::is_open() && panel::state().is_some());
        key(s.0, VK_ESCAPE);
        say("Esc closes only the quick look", !quick::is_open() && panel::state().is_some());
        let k = crate::ui::scale(s.0);
        send(s.0, WM_MOUSEMOVE, 0, (60.0 * k) as i32, (90.0 * k) as i32);
    }
    panel::close_all();

    pump(500); // the mouse is elsewhere: that is told late
    let item = shell::Item::of(dir.join("Quy định tài khoản 128 nắm giữ đến ngày đáo hạn theo thông tư 99 bản cuối cùng.txt"));
    for (name, bag) in [("tip", false), ("tip_bag", true)] {
        tip::over(Some(&item), bag);
        pump(200);
        let early = unsafe { FindWindowW(tip::CLASS, None) }.is_ok();
        pump(700);
        let h = unsafe { FindWindowW(tip::CLASS, None) };
        say("tip after a moment", !early && h.is_ok());
        own(h.unwrap_or_default(), name);
        tip::over(None, false);
        say("tip goes", unsafe { FindWindowW(tip::CLASS, None) }.is_err());
    }

    with(|a| Ok(a.note("before 20 quick looks")));
    for n in 0..20 {
        shown(if n % 2 == 0 { "big.jpg" } else { "keep.pdf" });
    }
    let (s, ms) = shown("big.jpg");
    say(&format!("24 megapixels in {ms} ms"), s.is_some_and(|s| s.3 == (6000, 4000)));
    with(|a| Ok(a.note("one is open")));
    quick::close();
    pump(2500);
    with(|a| Ok(a.note("after 20 quick looks")));
    Ok(())
}

// ---- --popups ----

/// Saves what the screen shows where a window is.
fn shot(hwnd: HWND, to: PathBuf) -> Result<()> {
    let mut r = RECT::default();
    unsafe { GetWindowRect(hwnd, &mut r)? };
    picture(r, None, to)
}

/// Saves a part of the screen, or a window that may be behind others.
fn picture(r: RECT, window: Option<HWND>, to: PathBuf) -> Result<()> {
    unsafe {
        let (w, h) = (r.right - r.left, r.bottom - r.top);
        let screen = GetDC(None);
        let dc = CreateCompatibleDC(Some(screen));
        let bmp = CreateCompatibleBitmap(screen, w, h);
        let old = SelectObject(dc, bmp.into());
        match window {
            Some(x) => _ = PrintWindow(x, dc, PRINT_WINDOW_FLAGS(2)),
            None => BitBlt(dc, 0, 0, w, h, Some(screen), r.left, r.top, SRCCOPY)?,
        }
        SelectObject(dc, old);
        let mut bi = BITMAPINFO::default();
        bi.bmiHeader = BITMAPINFOHEADER { biSize: size_of::<BITMAPINFOHEADER>() as u32, biWidth: w, biHeight: -h, biPlanes: 1, biBitCount: 32, ..Default::default() };
        let mut bits = vec![0u8; (w * h * 4) as usize];
        GetDIBits(dc, bmp, 0, h as u32, Some(bits.as_mut_ptr() as _), &mut bi, DIB_RGB_COLORS);
        let _ = DeleteObject(bmp.into());
        let _ = DeleteDC(dc);
        ReleaseDC(None, screen);
        let mut out = b"BM".to_vec();
        out.extend((54 + bits.len() as u32).to_le_bytes());
        out.extend([0; 4]);
        out.extend(54u32.to_le_bytes());
        out.extend(std::slice::from_raw_parts(&bi.bmiHeader as *const _ as *const u8, 40));
        out.extend(bits);
        Ok(std::fs::write(to, out)?)
    }
}

fn send(hwnd: HWND, msg: u32, w: usize, x: i32, y: i32) {
    unsafe { SendMessageW(hwnd, msg, Some(WPARAM(w)), Some(LPARAM((y as isize) << 16 | x as isize & 0xFFFF))) };
}

/// Opens every kind of popup on the --dir folder, uses it and saves pictures of it in `shots`. Expects 6 files or folders in
/// "few", 1000 in "many", and --data, so the user's own settings and bags are left alone.
pub fn popups(hwnd: HWND, dir: PathBuf, shots: PathBuf) -> Result<()> {
    use crate::{bag, panel, prefs, search, settings};
    let open = |p: &std::path::Path| {
        panel::open(p);
        pump(900);
        panel::state()
    };
    if std::env::args().any(|a| a == "--folder") {
        pump(1200);
        let s = panel::state();
        say(&format!("started with --folder {s:?}"), s.is_some_and(|s| s.2 == 6));
        panel::close_all();
    }
    let save = |name: &str, h: HWND| _ = shot(h, shots.join(format!("{name}.bmp")));
    pump(800);
    settings::update(|s| s.english = true);

    settings::update(|s| s.stack_layout = 2);
    let s = open(&dir.join("few"));
    say(&format!("fan {s:?}"), s.is_some_and(|s| s.1 && s.2 == 6));
    if let Some(s) = s {
        send(s.0, WM_KEYDOWN, VK_UP.0 as usize, 0, 0);
        pump(200);
        save("fan", s.0);
    }
    panel::close_all();

    settings::update(|s| (s.stack_layout, s.stack_list) = (1, false));
    let s = open(&dir.join("many"));
    say(&format!("grid {s:?}"), s.is_some_and(|s| !s.1 && s.2 == 1000));
    if let Some(s) = s {
        send(s.0, WM_KEYDOWN, VK_DOWN.0 as usize, 0, 0);
        send(s.0, WM_MOUSEWHEEL, (-120i32 as usize & 0xFFFF) << 16, 0, 0);
        pump(700);
        save("grid", s.0);
        "file 99".encode_utf16().for_each(|c| send(s.0, WM_CHAR, c as usize, 0, 0));
        pump(300);
        let n = panel::state().map_or(0, |s| s.2);
        say(&format!("typing filters ({n})"), n == 11); // 99, 990 to 999
        save("filter", s.0);
    }
    panel::close_all();
    settings::update(|s| (s.stack_list, s.stack_sort_by, s.stack_sort_desc) = (true, 0, false)); // the folder first
    if let Some(s) = open(&dir.join("many")) {
        save("list", s.0);
        // The first folder row: a click goes in, Backspace comes back.
        send(s.0, WM_KEYDOWN, VK_RETURN.0 as usize, 0, 0);
        pump(300);
        let inside = panel::state().map_or(9999, |s| s.2);
        send(s.0, WM_KEYDOWN, VK_BACK.0 as usize, 0, 0);
        pump(300);
        say(&format!("into a folder and back ({inside})"), inside < 5 && panel::state().is_some_and(|s| s.2 == 1000));
    }
    panel::close_all();

    let b = settings::dir().join("The Bag");
    std::fs::create_dir_all(&b)?;
    let had = bag::load(&b).0.len();
    bag::add(&b, &[dir.join("few/one.txt"), dir.join("few/two.txt"), dir.join("few")]);
    let s = open(&b);
    say(&format!("bag {s:?}"), s.is_some_and(|s| s.2 == had + 3));
    if let Some(s) = s {
        send(s.0, WM_KEYDOWN, VK_DOWN.0 as usize, 0, 0);
        send(s.0, WM_KEYDOWN, VK_DELETE.0 as usize, 0, 0);
        pump(300);
        say("taken out of the bag", bag::load(&b).0.len() == had + 2 && dir.join("few").exists());
        save("bag", s.0);
    }
    panel::close_all();

    // A file of the bag is deleted: only the open bag drops it, says so once, and the note goes away.
    let lost = dir.join("few/lost.txt");
    std::fs::write(&lost, "x")?;
    bag::add(&b, std::slice::from_ref(&lost));
    std::fs::remove_file(&lost)?;
    say("looking into a bag drops nothing", bag::load(&b).1.len() == 1 && bag::load(&b).1.len() == 1);
    if let Some(s) = open(&b) {
        let height = || {
            let mut r = RECT::default();
            let _ = unsafe { GetWindowRect(s.0, &mut r) };
            r.bottom - r.top
        };
        let with_note = height();
        save("gone", s.0);
        pump(8300);
        say(&format!("missing file is told, then the note goes ({with_note} > {})", height()), with_note > height() && bag::load(&b).1.is_empty());
    }
    panel::close_all();

    // A big desktop stack: the 30 text files on the desktop folder.
    let k = 3;
    say("a big stack opens as a panel", !crate::open_stack(k, None, false) && panel::group_open() == Some(k));
    pump(900);
    if let Some(s) = panel::state() {
        save("group", s.0);
    }
    panel::close_all();

    for (name, style) in [("search", 1), ("select", 0)] {
        settings::update(|s| (s.search_style, s.stack_open, s.search_top) = (style, style * 2, style == 1));
        crate::desktop::take_focus(hwnd);
        "note 1".encode_utf16().for_each(|c| send(hwnd, WM_CHAR, c as usize, 0, 0));
        pump(500);
        let s = search::state();
        say(&format!("{name} {s:?}"), s.is_some_and(|s| s.1 == 12)); // 1, 10 to 19, 21
        send(hwnd, WM_KEYDOWN, VK_DOWN.0 as usize, 0, 0);
        pump(200);
        if let Some(s) = s {
            save(name, s.0);
        }
        if style == 0 {
            say("matches are selected on the desktop", with(|a| Ok(a.selected.len())) >= 1);
        }
        search::close();
    }
    settings::update(|s| (s.search_style, s.stack_open, s.text_side, s.icon_size) = (1, 2, settings::RIGHT, 40));

    // Settings: every page, a switch and a slider (never the first page's: that is the real "start with Windows").
    for page in 0..6 {
        prefs::show(Some(page));
        pump(400);
        if let Some(h) = prefs::window() {
            save(&format!("settings{page}"), h);
            if page == 5 {
                for _ in 0..30 {
                    send(h, WM_MOUSEWHEEL, (-120i32 as usize & 0xFFFF) << 16, 0, 0);
                }
                pump(300);
                save("settings6", h);
            }
        }
    }
    if let Some(h) = prefs::window() {
        let press = |at: (i32, i32)| {
            send(h, WM_LBUTTONDOWN, 1, at.0, at.1);
            send(h, WM_LBUTTONUP, 0, at.0, at.1);
            pump(200);
        };
        prefs::show(Some(prefs::DESKTOP));
        if let Some(b) = prefs::find("slide") {
            press(b);
            say(&format!("slider: spacing {}", settings::get().spacing), settings::get().spacing == 24);
            let was = (settings::get().recent, settings::get().show_bin);
            for _ in 0..30 {
                send(h, WM_MOUSEWHEEL, (-120i32 as usize & 0xFFFF) << 16, 0, 0);
            }
            press(prefs::find("toggle").unwrap_or_default());
            say("switch", (settings::get().recent, settings::get().show_bin) != was);
            settings::update(|s| s.recent = false);
        }
        say(&format!("{} fonts", crate::ui::font_names().len()), crate::ui::font_names().len() > 20);
        send(h, WM_CLOSE, 0, 0, 0);
        say("settings closed", prefs::window().is_none());
    }

    // The desktop itself: names beside the icons, then so big that it has to scroll.
    let desk = |name: &str| {
        let mut r = RECT::default();
        let _ = unsafe { GetWindowRect(hwnd, &mut r) };
        _ = picture(r, Some(hwnd), shots.join(format!("{name}.bmp")));
    };
    settings::update(|s| (s.stack_open, s.align_left, s.text_side, s.icon_size, s.spacing, s.show_bin) = (0, true, settings::RIGHT, 40, 16, true));
    if !with(|a| Ok(a.stacks[k].open)) {
        crate::open_stack(k, None, false);
    }
    pump(800);
    desk("desk");
    settings::update(|s| (s.text_side, s.icon_size, s.spacing) = (settings::BELOW, 96, 48));
    pump(800);
    let most = with(|a| Ok(a.max_scroll));
    send(hwnd, WM_MOUSEWHEEL, (-120i32 as usize & 0xFFFF) << 16, 500, 500);
    pump(500);
    let to = with(|a| Ok(a.scroll));
    say(&format!("too many icons scroll ({to} of {most})"), most > 0 && to > 0);
    desk("desk_scrolled");

    // The real taskbar, when --data has shortcuts whose buttons are pinned.
    if !crate::taskbar::taken() {
        use crate::taskbar;
        taskbar::start()?;
        pump(300);
        let stacks = taskbar::stacks();
        for l in &stacks {
            let at = taskbar::button_place(&l.folder);
            say(&format!("button of {} {at:?}", l.name), at.is_some());
        }
        if let Some((l, b)) = stacks.iter().find_map(|l| Some((l, taskbar::button_place(&l.folder)?))) {
            let around = RECT { left: b.left - 120, top: b.top - 40, right: b.right + 120, bottom: b.bottom };
            for n in 0..3 {
                taskbar::new_file(&l.folder, l.folder.join(format!("not there {n}.txt")));
            }
            pump(700);
            let _ = picture(around, None, shots.join("glow.bmp"));
            pump(2500);
            let _ = picture(around, None, shots.join("badge.bmp"));
            say("new files are counted once", taskbar::opened(&l.folder).len() == 3 && taskbar::opened(&l.folder).is_empty());
            pump(500);
        }
        // The launcher, as a pinned button starts it: opens, then closes.
        let launch = || {
            let _ = std::process::Command::new(std::env::current_exe().unwrap().with_file_name("DesktopStacksOpen.exe")).arg("--folder").arg(dir.join("few")).spawn();
            pump(1500);
            panel::state().map(|s| s.2)
        };
        let (a, b) = (launch(), launch());
        say(&format!("launcher opens and closes {a:?} {b:?}"), a == Some(6) && b.is_none());
        // As with the mouse: the click takes the focus first, which closes the popup, and then the launcher asks for it again.
        let a = launch();
        if let Ok(bar) = unsafe { FindWindowW(w!("Shell_TrayWnd"), None) } {
            crate::ui::to_front(bar);
            pump(100);
            let front = unsafe { GetForegroundWindow() };
            say(&format!("taskbar is in front {front:?} {bar:?}"), front == bar);
        }
        let closed = panel::state().is_none();
        let (b, c) = (launch(), launch());
        say(&format!("second click closes, third opens {a:?} {closed} {b:?} {c:?}"), a == Some(6) && closed && b.is_none() && c == Some(6));
        panel::close_all();
    }

    // Memory after opening the big folder again and again.
    with(|a| Ok(a.note("before opening 20 times")));
    for _ in 0..20 {
        panel::open(&dir.join("many"));
        pump(350);
        panel::close_all();
    }
    pump(300);
    with(|a| Ok(a.note("after opening 20 times")));
    Ok(())
}

/// What the windows leave behind in memory, with no help from here.
pub fn ram() -> Result<()> {
    use crate::prefs;
    let mb = |step: &str| {
        with(|a| Ok(a.note(&format!("ram {step}"))));
        shell::memory_mb().0
    };
    let timed = |what: &str| {
        let t = Instant::now();
        prefs::show(Some(prefs::DESKTOP));
        with(|a| Ok(a.note(&format!("{what}: {:.1} ms", t.elapsed().as_secs_f32() * 1000.0))));
    };
    pump(9000);
    let rest = mb("rest");
    let mut last = 0.0;
    for _ in 0..3 {
        for page in 0..6 {
            prefs::show(Some(page));
            if let Some(h) = prefs::window() {
                let _ = unsafe { ShowWindow(h, if page % 2 == 0 { SW_MAXIMIZE } else { SW_RESTORE }) };
            }
            pump(500);
        }
        timed("a picture in use");
        mb("settings used");
        pump(2500);
        mb("settings left open");
        timed("first picture after it");
        if let Some(h) = prefs::window() {
            let _ = unsafe { SendMessageW(h, WM_CLOSE, None, None) };
        }
        pump(2500);
        last = mb("settings closed");
    }
    say(&format!("memory is back after the windows: {rest:.1} -> {last:.1} MB"), last < rest + 3.0);
    Ok(())
}

/// The search box with the contents button; names from --dir, contents from the user's own desktop. A few seconds, takes no focus.
pub fn contents(hwnd: HWND, shots: PathBuf) -> Result<()> {
    use crate::{key, search, settings};
    use windows::Win32::UI::Input::KeyboardAndMouse::VK_DELETE;
    pump(700);
    settings::update(|s| (s.stack_open, s.search_top, s.search_contents, s.search_width, s.search_actions, s.search_in_folders) = (2, true, false, 580, 31, true));
    "báo".encode_utf16().for_each(|c| send(hwnd, WM_CHAR, c as usize, 0, 0));
    pump(500);
    let Some((h, names)) = search::state() else { return Ok(say("search opens", false)) };
    let own = |name: &str| {
        let mut r = RECT::default();
        let _ = unsafe { GetWindowRect(h, &mut r) };
        let _ = picture(r, Some(h), shots.join(format!("{name}.bmp")));
    };
    own("off");
    let k = crate::ui::scale(h);
    let at = |x: f32, y: f32| ((x * k) as i32, (y * k) as i32);
    let dirs = with(|a| Ok(std::mem::replace(&mut a.dirs, vec![PathBuf::from(std::env::var("USERPROFILE").unwrap()).join("Desktop")])));
    let (x, y) = at(530.0, 22.0);
    let before = shell::memory_mb().0;
    send(h, WM_LBUTTONDOWN, 1, x, y);
    send(h, WM_LBUTTONUP, 0, x, y);
    say("names stay while it looks inside", search::state().is_some_and(|s| s.1 == names));
    pump(1500);
    with(|a| Ok(a.dirs = dirs));
    let all = search::state().map_or(0, |s| s.1);
    say(&format!("contents: {names} -> {all} files, {before:.1} -> {:.1} MB", shell::memory_mb().0), all > names);
    own("on");
    // The tips are not tried: Windows says at once that the mouse is elsewhere.
    key(hwnd, VK_DELETE, false);
    pump(1200);
    say(&format!("delete keeps the list: {:?}", search::state().map(|s| s.1)), search::state().is_some_and(|s| s.1 == all - 1));
    search::close();
    Ok(())
}

/// The search box as the screen shows it, see-through and edge included. About a second, takes no focus.
pub fn looks(hwnd: HWND, shots: PathBuf) -> Result<()> {
    pump(500);
    send(hwnd, WM_CHAR, 'b' as usize, 0, 0);
    pump(500);
    if let Some((h, _)) = crate::search::state() {
        let mut r = RECT::default();
        unsafe { GetWindowRect(h, &mut r)? };
        picture(RECT { left: r.left - 20, top: r.top - 20, right: r.right + 20, bottom: r.bottom + 20 }, None, shots.join("looks.bmp"))?;
    }
    crate::search::close();
    Ok(())
}

/// --accent: badges drawn in an old accent colour take the one of now when Windows says its colours changed.
pub fn accent(hwnd: HWND) -> Result<()> {
    pump(500);
    crate::settings::update(|s| s.badge_accent = true);
    for (msg, name) in [(WM_SETTINGCHANGE, "setting change"), (WM_DWMCOLORIZATIONCOLORCHANGED, "colour change")] {
        with(|a| Ok(a.look.badge = !crate::ui::accent() & 0xFFFFFF)); // as if drawn before the change
        send(hwnd, msg, 0, 0, 0);
        pump(700);
        say(&format!("badge follows the accent colour ({name})"), with(|a| Ok(a.look.badge == crate::ui::accent())));
    }
    Ok(())
}
