//! The Settings window (SettingsWindow.cs of the WPF version), with the options this program has.
//! What a control does runs outside the borrow of OPEN: settings::update comes back here through refresh().
use crate::{bag, gfx::Look, links, menus, rename, report, settings, settings::Settings, shell::{self, Pixels}, taskbar, ui, ui::{entry, r, At, Entry, Paint, Surface, R}};
use std::{
    cell::RefCell,
    os::windows::process::CommandExt,
    path::{Path, PathBuf},
    rc::Rc,
};
use windows::{
    core::*,
    Win32::{
        Foundation::*,
        Graphics::{Dwm::*, Gdi::ClientToScreen},
        System::Com::*,
        UI::{
            Controls::{Dialogs::*, MARGINS, WM_MOUSELEAVE},
            Input::KeyboardAndMouse::*,
            Shell::{Common::COMDLG_FILTERSPEC, *},
            WindowsAndMessaging::*,
        },
    },
};

pub const DESKTOP: usize = 1;
const SEARCH: usize = 2;
pub const TASKBAR: usize = 3;
pub const BAG: usize = 4;
const ABOUT: usize = 5;

const NAV: f32 = 200.0;
const TOP: f32 = 64.0; // the page's title
const CARD: f32 = 62.0;
const TRACK: f32 = 180.0;
const PREVIEW: f32 = 320.0; // least width of the picture beside the Desktop page
const GUIDE: f32 = 180.0; // left column of the About page

type Set<T> = Rc<dyn Fn(&mut Settings, T)>;
type Run = Rc<dyn Fn()>;

#[derive(Clone)]
enum Ctl {
    Toggle(bool, Run),
    Choice(String, Rc<dyn Fn() -> Vec<Entry>>),
    Slide { min: i32, max: i32, step: i32, now: i32, unit: &'static str, set: Set<i32> },
    Color(u32, Set<String>),
    Button(String, Run),
    Text(String),
}

enum Row {
    Head(String),
    Note(String),
    Text(String),
    Guide(&'static str, String), // what you do, what it does
    Card { glyph: &'static str, icon: Option<Pixels>, title: String, desc: String, ctls: Vec<Ctl> },
}

struct Prefs {
    hwnd: HWND,
    surface: Surface,
    page: usize,
    rows: Vec<Row>,
    autostart: bool,
    scroll: f32,
    hover: Option<(usize, usize)>, // row, control; row NAV_ROW: a page
    pressed: Option<(usize, usize)>,
    typing: bool, // the press was on the number of a slider
    grab: Option<(f32, f32)>, // the scrollbar is held: mouse and scroll at the start
}
const NAV_ROW: usize = usize::MAX;

thread_local!(static OPEN: RefCell<Option<Prefs>> = const { RefCell::new(None) });

fn on<T: Default>(f: impl FnOnce(&mut Prefs) -> Result<T>) -> T {
    let res = OPEN.with(|o| match o.try_borrow_mut() {
        Ok(mut o) => o.as_mut().map_or(Ok(T::default()), f),
        Err(_) => Ok(T::default()),
    });
    res.unwrap_or_else(|e| {
        report("settings window", Err(e));
        T::default()
    })
}

pub fn show(page: Option<usize>) {
    if OPEN.with(|o| o.borrow().is_none()) {
        report("settings window", start());
    }
    let hwnd = on(|p| {
        if let Some(n) = page {
            (p.page, p.scroll) = (n, 0.0);
        }
        p.build();
        p.paint()?;
        Ok(p.hwnd.0 as isize)
    });
    if hwnd != 0 {
        let hwnd = HWND(hwnd as _);
        unsafe {
            let _ = ShowWindow(hwnd, if IsIconic(hwnd).as_bool() { SW_RESTORE } else { SW_SHOW });
        }
        ui::to_front(hwnd);
    }
}

/// Something shown may have changed.
pub fn refresh() {
    on(|p| {
        p.build();
        p.paint()
    });
}

pub fn new_bag() {
    if let Err(e) = bag::create() {
        menus::tell(&e.message());
    }
    show(Some(BAG));
}

fn start() -> Result<()> {
    let at = ui::mouse();
    let work = ui::monitor(at);
    let hwnd = ui::window(w!("StacksRustSettings"), settings::l("Cài đặt Desktop Stacks", "Desktop Stacks settings"), WS_EX_APPWINDOW, WS_OVERLAPPEDWINDOW, POINT { x: work.left, y: work.top }, proc)?;
    let k = ui::scale(hwnd);
    let (w, h) = (((900.0 * k) as i32).min(work.right - work.left), ((680.0 * k) as i32).min(work.bottom - work.top));
    unsafe {
        let _ = DwmExtendFrameIntoClientArea(hwnd, &MARGINS { cxLeftWidth: -1, cxRightWidth: -1, cyTopHeight: -1, cyBottomHeight: -1 });
        ui::dark_frame(hwnd, ui::apps_light());
        let _ = DwmSetWindowAttribute(hwnd, DWMWA_SYSTEMBACKDROP_TYPE, &DWMSBT_MAINWINDOW as *const _ as _, 4);
        if let Ok(icon) = menus::tray_icon() {
            SendMessageW(hwnd, WM_SETICON, Some(WPARAM(ICON_SMALL as usize)), Some(LPARAM(icon.0 as isize)));
        }
        SetWindowPos(hwnd, None, (work.left + work.right - w) / 2, (work.top + work.bottom - h) / 2, w, h, SWP_NOZORDER | SWP_NOACTIVATE)?;
    }
    let p = Prefs { hwnd, surface: Surface::new(hwnd)?, page: 0, rows: vec![], autostart: autostart(), scroll: 0.0, hover: None, pressed: None, typing: false, grab: None };
    OPEN.with(|o| *o.borrow_mut() = Some(p));
    Ok(())
}

// ---- start with Windows ----

// The WPF version's task has the same name: the two must not both start.
const TASK: &str = "DesktopStacks";

fn schtasks(args: &[&str]) -> Option<String> {
    let out = std::process::Command::new("schtasks.exe").args(args).creation_flags(0x08000000).output().ok()?; // no console window
    out.status.success().then(|| String::from_utf8_lossy(&out.stdout).into_owned())
}

fn escape(s: &str) -> String {
    s.replace('&', "&amp;").replace('<', "&lt;").replace('>', "&gt;")
}

/// The task is there and starts this very program.
fn autostart() -> bool {
    let exe = std::env::current_exe().unwrap_or_default();
    schtasks(&["/query", "/tn", TASK, "/xml"]).is_some_and(|x| x.to_lowercase().contains(&format!("{}\"</command>", escape(&exe.to_string_lossy()).to_lowercase())))
}

fn set_autostart(on: bool) {
    let done = if on { make_task() } else { schtasks(&["/delete", "/tn", TASK, "/f"]).is_some() };
    if !done {
        menus::tell(settings::l("Không đổi được mục khởi động cùng Windows.", "Could not change the start with Windows entry."));
    }
}

fn make_task() -> bool {
    let var = |n: &str| std::env::var(n).unwrap_or_default();
    let user = escape(&format!("{}\\{}", var("USERDOMAIN"), var("USERNAME")));
    let exe = escape(&std::env::current_exe().unwrap_or_default().to_string_lossy());
    let xml = format!(r#"<?xml version="1.0" encoding="UTF-16"?>
<Task version="1.2" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
  <Triggers><LogonTrigger><Enabled>true</Enabled><UserId>{user}</UserId></LogonTrigger></Triggers>
  <Principals><Principal id="Author"><UserId>{user}</UserId><LogonType>InteractiveToken</LogonType><RunLevel>LeastPrivilege</RunLevel></Principal></Principals>
  <Settings>
    <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
    <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
    <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
    <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>
    <Priority>4</Priority>
  </Settings>
  <Actions Context="Author"><Exec><Command>"{exe}"</Command></Exec></Actions>
</Task>"#);
    let file = std::env::temp_dir().join("DesktopStacksTask.xml");
    let bytes: Vec<u8> = [0xFEFF].into_iter().chain(xml.encode_utf16()).flat_map(u16::to_le_bytes).collect();
    let made = std::fs::write(&file, bytes).is_ok() && schtasks(&["/create", "/tn", TASK, "/xml", &file.to_string_lossy(), "/f"]).is_some();
    let _ = std::fs::remove_file(file);
    made
}

// ---- pages ----

fn toggle(on: bool, set: fn(&mut Settings, bool)) -> Ctl {
    Ctl::Toggle(on, Rc::new(move || settings::update(|s| set(s, !on))))
}

/// One of a few names; `set` gets the number chosen.
fn choice(names: &[&str], now: usize, set: fn(&mut Settings, usize)) -> Ctl {
    let names: Vec<String> = names.iter().map(|n| n.to_string()).collect();
    let shown = names.get(now).cloned().unwrap_or_default();
    Ctl::Choice(shown, Rc::new(move || names.iter().enumerate().map(|(i, n)| entry(n.as_str(), i == now, move || settings::update(|s| set(s, i)))).collect()))
}

fn nearest(all: &[i32], v: i32) -> usize {
    (0..all.len()).min_by_key(|&i| (all[i] - v).abs()).unwrap_or(0)
}

fn slide(min: i32, max: i32, step: i32, now: i32, unit: &'static str, set: fn(&mut Settings, i32)) -> Ctl {
    Ctl::Slide { min, max, step, now, unit, set: Rc::new(set) }
}

fn sorted(by: i32, down: bool, added: bool, set: fn(&mut Settings, i32, bool)) -> Vec<Ctl> {
    let l = settings::l;
    let first = l("Thứ tự thêm vào", "Order added");
    let name = menus::SORTS.get(by as usize).map_or(first, |s| l(s.0, s.1));
    let text = format!("{name}, {}", if down { l("giảm dần", "descending") } else { l("tăng dần", "ascending") });
    vec![Ctl::Choice(text, Rc::new(move || {
        let mut v = menus::sort_menu(by, down, set);
        if added {
            v.insert(0, entry(settings::l("Thứ tự thêm vào", "Order added"), by < 0, move || settings::update(|s| set(s, -1, down))));
        }
        v
    }))]
}

const LEVELS: [i32; 4] = [24, 32, 48, 72];

impl Prefs {
    fn build(&mut self) {
        let s = settings::get();
        let l = |vi: &'static str, en: &'static str| if s.english { en } else { vi };
        let mut v: Vec<Row> = Vec::new();
        let card = |glyph: &'static str, title: &str, desc: &str, ctls: Vec<Ctl>| Row::Card { glyph, icon: None, title: title.into(), desc: desc.into(), ctls };
        let head = |t: &str| Row::Head(t.into());
        let small = [l("Rất nhỏ", "Tiny"), l("Nhỏ", "Small"), l("Vừa", "Medium"), l("Lớn", "Large")];
        match self.page {
            DESKTOP => {
                v.push(head(l("Bố cục", "Layout")));
                v.push(card("\u{E8E3}", l("Vị trí icon", "Icon position"), l("Xếp icon từ bên trái hoặc bên phải màn hình", "Line the icons up from the left or the right"),
                    vec![choice(&[l("Bên trái", "Left"), l("Bên phải", "Right")], !s.align_left as usize, |s, i| s.align_left = i == 0)]));
                v.push(card("\u{E8D2}", l("Vị trí chữ", "Text position"), l("Tên file nằm ở phía nào của icon", "The side of the icon the name is on"),
                    vec![choice(&[l("Bên trái icon", "Left of the icon"), l("Bên phải icon", "Right of the icon"), l("Bên dưới icon", "Below the icon")], s.text_side as usize, |s, i| s.text_side = i as i32)]));
                v.push(card("\u{E740}", l("Cỡ icon", "Icon size"), l("Ctrl + lăn chuột trên desktop cũng đổi được", "Ctrl + scroll on the desktop changes it too"),
                    vec![choice(&small, nearest(&LEVELS, s.icon_size), |s, i| s.icon_size = LEVELS[i])]));
                v.push(card("\u{E91B}", l("Khung icon", "Icon frame"), l("Mọi icon cùng một hình bo góc; trắng và đen hơi trong", "Every icon in the same rounded shape; white and black are slightly see-through"),
                    vec![choice(&[l("Không", "None"), l("Trắng", "White"), l("Đen", "Black"), l("Màu", "Colour")], s.icon_frame as usize, |s, i| s.icon_frame = i as i32)]));
                v.push(head(l("Khoảng cách", "Spacing")));
                v.push(card("\u{E9E9}", l("Giữa các icon", "Between icons"), l("Khoảng trống thêm giữa icon này với icon kia", "Extra room between one icon and the next"), vec![slide(0, 48, 4, s.spacing, " px", |s, v| s.spacing = v)]));
                let gap = if s.text_side == settings::BELOW { slide(0, 64, 1, s.text_gap_below, " px", |s, v| s.text_gap_below = v) } else { slide(0, 64, 1, s.text_gap, " px", |s, v| s.text_gap = v) };
                v.push(card("\u{E8D2}", l("Giữa icon và chữ", "Between icon and text"), l("Từ icon đến tên của chính nó", "From an icon to its own name"), vec![gap]));
                v.push(card("\u{E8E4}", l("Từ icon đến mép màn hình", "From icons to screen edge"), l("Từ cả cụm icon (gồm chữ) đến mép bên, mép trên và dưới", "From the icons and their names to the side, top and bottom edges"), vec![slide(0, 200, 4, s.edge_gap, " px", |s, v| s.edge_gap = v)]));
                v.push(head(l("Chữ và badge", "Text and badges")));
                let font = s.text_font.clone();
                v.push(card("\u{E8D2}", l("Font chữ", "Text font"), l("Nên chọn font có dấu tiếng Việt, như Segoe UI, Arial, Tahoma", "Pick a font with Vietnamese accents, e.g. Segoe UI, Arial, Tahoma"),
                    vec![Ctl::Choice(if font.is_empty() { l("Mặc định (Windows)", "Default (Windows)").into() } else { font.clone() }, Rc::new(move || {
                        let one = |shown: String, name: String| { let on = name == font; entry(shown, on, move || settings::update(|s| s.text_font = name)) };
                        let mut all = vec![one(settings::l("Mặc định (Windows)", "Default (Windows)").into(), String::new())];
                        all.extend(ui::font_names().into_iter().map(|n| one(n.clone(), n)));
                        all
                    }))]));
                v.push(card("\u{E8E9}", l("Cỡ chữ", "Text size"), "", vec![choice(&small[1..], ((s.font_size - 12) / 2) as usize, |s, i| s.font_size = 12 + i as i32 * 2)]));
                v.push(card("\u{E706}", l("Độ đậm bóng chữ", "Text shadow"), l("0% là không có bóng", "0% means no shadow"), vec![slide(0, 300, 5, s.shadow_level, "%", |s, v| s.shadow_level = v)]));
                v.push(card("\u{E706}", l("Độ nhòe bóng chữ", "Text shadow softness"), l("0 px là bóng sắc nét", "0 px gives a sharp shadow"), vec![slide(0, 8, 1, s.shadow_blur, " px", |s, v| s.shadow_blur = v)]));
                let mut c = vec![choice(&[l("Theo Windows", "Windows accent"), l("Tự chọn", "Custom")], !s.badge_accent as usize, |s, i| s.badge_accent = i == 0)];
                if !s.badge_accent {
                    c.push(Ctl::Color(s.badge(), Rc::new(|s, c| s.badge_color = c)));
                }
                v.push(card("\u{E790}", l("Màu badge số lượng", "Count badge colour"), "", c));
                v.push(head("Stacks"));
                v.push(card("\u{F168}", l("Nhóm theo", "Group by"), "", vec![choice(&[l("Loại file", "Kind"), l("Ngày sửa", "Date modified")], s.group_by_date as usize, |s, i| s.group_by_date = i == 1)]));
                v.push(card("\u{E823}", l("Stack \"Mới gần đây\"", "\"Recent\" stack"), l("Đứng đầu, gom file thêm hoặc sửa trong hôm nay", "Comes first and holds the files added or changed today"), vec![toggle(s.recent, |s, on| s.recent = on)]));
                v.push(card("\u{E8CB}", l("Sắp xếp theo", "Sort by"), "", sorted(s.sort_by, s.sort_desc, false, |s, by, down| (s.sort_by, s.sort_desc) = (by, down))));
                v.push(if s.icon_frame == 0 {
                    card("\u{E8B9}", l("Icon của stack", "Stack icon"), "", vec![choice(&[l("3 icon", "Three icons"), l("1 icon mới nhất", "Newest icon only")], s.one_icon as usize, |s, i| s.one_icon = i == 1)])
                } else {
                    card("\u{E8B9}", l("Icon của stack", "Stack icon"), l("Có khung icon thì stack luôn hiện 1 icon cho gọn", "With an icon frame a stack always shows one icon"), vec![Ctl::Text(l("1 icon mới nhất", "Newest icon only").into())])
                });
                v.push(card("\u{E8A9}", l("Mở stack kiểu", "Open stacks as"), l("Bảng: một khung lưới cạnh stack, đóng như menu", "Panel: a grid beside the stack that closes like a menu"),
                    vec![choice(&[l("Xoè ra", "Spread"), l("Bảng", "Panel"), l("Tự động", "Auto")], s.stack_open as usize, |s, i| s.stack_open = i as i32)]));
                if s.stack_open == 2 {
                    v.push(card("\u{E8CB}", l("Bảng khi stack có hơn", "Panel when a stack has more than"), "", vec![slide(4, 50, 1, s.panel_over, l(" mục", " items"), |s, v| s.panel_over = v)]));
                }
                v.push(head(l("Stack theo quy tắc", "Stacks by rule")));
                v.push(Row::Note(l("Viết: Tên stack: từ trong tên file, .đuôi file. Ví dụ: Báo cáo: BCTC, báo cáo, .pptx. Khớp một điều kiện là đủ; quy tắc ở trên được xét trước. Không phân biệt hoa thường và dấu.",
                    "Write: Stack name: word in the file name, .ending. For example: Reports: Q4, report, .pptx. One match is enough; upper rules come first. Case and accents do not matter.").into()));
                let rules: Vec<String> = s.stack_rules.lines().map(String::from).collect();
                for (i, (name, words)) in s.rules().into_iter().enumerate() {
                    let row = v.len();
                    let rules = rules.clone();
                    v.push(card("\u{E8EC}", &name, &words.join(", "), vec![Ctl::Choice(l("Tuỳ chọn", "Options").into(), Rc::new(move || rule_menu(&rules, i, row)))]));
                }
                if rules.len() < settings::MAX_RULES {
                    let (row, n) = (v.len(), rules.len());
                    v.push(card("\u{E710}", l("Thêm quy tắc", "Add a rule"), "", vec![Ctl::Button(l("Thêm", "Add").into(), Rc::new(move || edit_rule(n, row)))]));
                }
                v.push(head(l("Khác", "Other")));
                v.push(card("\u{E74D}", l("Hiện Thùng rác", "Show Recycle Bin"), "", vec![toggle(s.show_bin, |s, on| s.show_bin = on)]));
            }
            SEARCH => {
                v.push(head(l("Gõ để tìm trên desktop", "Type to search on the desktop")));
                let names = [l("Chọn trên desktop", "Select on desktop"), l("Bảng tìm kiếm", "Search panel")];
                v.push(if s.stack_open == 0 {
                    card("\u{E721}", l("Kiểu tìm kiếm", "Search style"), l("Bảng tìm kiếm: liệt kê mọi file khớp, desktop giữ nguyên", "Search panel: lists every match, the desktop stays as it is"),
                        vec![choice(&names, s.search_style as usize, |s, i| s.search_style = i as i32)])
                } else {
                    card("\u{E721}", l("Kiểu tìm kiếm", "Search style"), l("Stack kiểu Bảng / Tự động luôn dùng bảng tìm kiếm", "Panel / Auto stacks always use the search panel"), vec![Ctl::Text(names[1].into())])
                });
                v.push(card("\u{E8A1}", l("Vị trí ô tìm kiếm", "Search box position"), l("Gõ tên trên desktop để tìm file", "Type a name on the desktop to find a file"),
                    vec![choice(&[l("Phía trên", "Top"), l("Phía dưới", "Bottom")], !s.search_top as usize, |s, i| s.search_top = i == 0)]));
                if s.stack_open != 0 || s.search_style == 1 {
                    v.push(head(l("Bảng tìm kiếm", "Search panel")));
                    v.push(card("\u{E746}", l("Độ rộng", "Width"), l("Rộng hơn để vừa tên file dài", "Wider to fit long file names"), vec![slide(320, 900, 20, s.search_width, " px", |s, v| s.search_width = v)]));
                    v.push(card("\u{E8CB}", l("Chiều dài", "Length"), l("Số kết quả hiện trước khi cuộn", "Results shown before it scrolls"), vec![slide(4, 24, 1, s.search_rows, l(" dòng", " rows"), |s, v| s.search_rows = v)]));
                    v.push(card("\u{E838}", l("Tìm cả trong thư mục trên desktop", "Search inside desktop folders"), l("Liệt kê cả file nằm trong các thư mục (tối đa 5000 mục)", "Also lists files inside the folders (up to 5000 items)"),
                        vec![toggle(s.search_in_folders, |s, on| s.search_in_folders = on)]));
                    v.push(card("\u{E8A5}", l("Luôn tìm cả trong nội dung file", "Always search inside files"), l("Word, Excel, PDF… Tắt: vẫn bật được từng lần bằng nút Nội dung trên ô tìm", "Word, Excel, PDF… Off: the Contents button in the search box still does it once"),
                        vec![toggle(s.search_contents, |s, on| s.search_contents = on)]));
                    v.push(head(l("Nút ở cuối mỗi kết quả", "Buttons at the end of a result")));
                    for (bit, glyph, name) in [
                        (1, "\u{E7EF}", l("Chạy với quyền quản trị", "Run as administrator")), (2, "\u{E838}", l("Mở vị trí file", "Open file location")), (4, "\u{E756}", l("Mở trong Terminal", "Open in Terminal")),
                        (8, "\u{E8C8}", l("Sao chép đường dẫn", "Copy as path")), (16, "\u{E74D}", l("Xoá (Thùng rác)", "Delete (Recycle Bin)")), (32, "\u{E946}", l("Thuộc tính", "Properties")),
                    ] {
                        v.push(card(glyph, name, "", vec![Ctl::Toggle(s.search_actions & bit != 0, Rc::new(move || settings::update(|s| s.search_actions ^= bit)))]));
                    }
                }
            }
            TASKBAR => {
                v.push(head(l("Hiển thị", "Display")));
                v.push(card("\u{E8FD}", l("Kiểu xem", "View"), "", vec![choice(&[l("Lưới", "Grid"), l("Danh sách", "List")], s.stack_list as usize, |s, i| s.stack_list = i == 1)]));
                v.push(card("\u{E80A}", l("Kiểu hiện", "Layout"), l("Quạt chỉ có khi taskbar ở dưới", "The fan needs a bottom taskbar"),
                    vec![choice(&[l("Tự động", "Auto"), l("Luôn lưới", "Always grid"), l("Luôn quạt", "Always fan")], s.stack_layout as usize, |s, i| s.stack_layout = i as i32)]));
                v.push(card("\u{E740}", l("Cỡ icon (dạng lưới)", "Icon size (grid)"), l("Ctrl + lăn chuột trong stack cũng đổi được", "Ctrl + scroll in a stack changes it too"),
                    vec![choice(&small, nearest(&LEVELS, s.stack_icon), |s, i| s.stack_icon = LEVELS[i])]));
                v.push(card("\u{E8CB}", l("Sắp xếp theo", "Sort by"), "", sorted(s.stack_sort_by, s.stack_sort_desc, false, |s, by, down| (s.stack_sort_by, s.stack_sort_desc) = (by, down))));
                v.push(head(l("Khi có file mới", "New files")));
                v.push(card("\u{E734}", l("Hiệu ứng trên nút", "Button effect"), "", vec![choice(&[l("Không", "None"), l("Vầng sáng", "Glow"), l("Gợn sóng", "Ripple")], s.flash as usize, |s, i| s.flash = i as i32)]));
                let mut c = vec![choice(&[l("Tự động", "Auto"), l("Tự chọn", "Custom")], !s.fx_color.is_empty() as usize, |s, i| s.fx_color = if i == 0 { String::new() } else { "#007AFF".into() })];
                if !s.fx_color.is_empty() {
                    c.push(Ctl::Color(s.taskbar_color(), Rc::new(|s, c| s.fx_color = c)));
                }
                v.push(card("\u{E790}", l("Màu hiệu ứng", "Effect colour"), "", c));
                v.push(card("\u{E91C}", l("Badge số file mới", "New-file count badge"), l("Hiện tới khi mở stack", "Shown until you open the stack"), vec![toggle(s.stack_badge, |s, on| s.stack_badge = on)]));
                v.push(card("\u{E7C2}", l("Giữ file trên nút để mở stack", "Hold files on the button to open"), l("Kéo file tới nút taskbar, chờ một chút rồi thả vào", "Drag files onto the button, wait a moment, then drop them in"),
                    vec![toggle(s.spring_open, |s, on| s.spring_open = on)]));
                v.push(head(l("Stack của bạn", "Your stacks")));
                v.push(card("\u{E710}", l("Thêm stack mới", "New stack"), l("Chọn một thư mục, rồi kéo shortcut vừa tạo vào taskbar để ghim", "Pick a folder, then drag the new shortcut onto the taskbar to pin it"),
                    vec![Ctl::Button(l("Chọn thư mục…", "Choose folder…").into(), Rc::new(|| {
                        if let Some(f) = pick(true) {
                            menus::make_link(&f);
                            refresh();
                        }
                    }))]));
                for x in links::all().into_iter().filter(|x| !bag::is(&x.folder)) {
                    let (a, b) = (x.clone(), x.clone());
                    v.push(card("\u{E8B7}", &x.name, &x.folder.to_string_lossy(), vec![
                        Ctl::Button(l("Mặc định", "Default").into(), Rc::new(move || told(links::change_icon(&a, None, None)))),
                        Ctl::Button(l("Đổi icon…", "Change icon…").into(), Rc::new(move || new_icon(&b))),
                    ]));
                }
            }
            BAG => {
                v.push(Row::Note(l("Bỏ file / thư mục vào bag để mở nhanh hoặc mang sang chỗ khác sau. Bag chỉ nhớ đường dẫn, không chép file.",
                    "Put files and folders in a bag to open them quickly or take them elsewhere later. A bag keeps paths only, it copies nothing.").into()));
                v.push(card("\u{E710}", l("Tạo bag mới", "New bag"), l("Rồi kéo shortcut vừa tạo vào taskbar để ghim; đổi tên, đổi màu ở dưới", "Then drag the new shortcut onto the taskbar to pin it; rename and colour below"),
                    vec![Ctl::Button(l("Tạo bag", "New bag").into(), Rc::new(new_bag))]));
                v.push(card("\u{E8CB}", l("Sắp xếp trong bag", "Sort in bags"), l("Dùng chung cho mọi bag", "Shared by all bags"), sorted(s.bag_sort_by, s.bag_sort_desc, true, |s, by, down| (s.bag_sort_by, s.bag_sort_desc) = (by, down))));
                let bags = bag::all();
                if !bags.is_empty() {
                    v.push(head(l("Bag của bạn", "Your bags")));
                }
                let links = links::all();
                for f in bags {
                    let link = links.iter().find(|x| bag::same(&x.folder, &f)).cloned();
                    let n = bag::load(&f).0.len();
                    let row = v.len();
                    v.push(Row::Card {
                        glyph: "", icon: bag::icon(64, bag::color_of(&f)).ok(), title: bag::name_of(&f), desc: format!("{n} {}", l("mục", "items")),
                        ctls: vec![Ctl::Choice(l("Tuỳ chọn", "Options").into(), Rc::new(move || bag_menu(&f, link.clone(), row)))],
                    });
                }
            }
            ABOUT => about(&mut v),
            _ => {
                let on_now = self.autostart;
                v.push(card("\u{E7E8}", l("Khởi động cùng Windows", "Start with Windows"), l("Mở Desktop Stacks khi đăng nhập", "Open Desktop Stacks when you sign in"), vec![Ctl::Toggle(on_now, Rc::new(move || {
                    set_autostart(!on_now);
                    let now = autostart();
                    on(|p| Ok(p.autostart = now));
                    refresh();
                }))]));
                v.push(card("\u{E774}", l("Ngôn ngữ", "Language"), "", vec![choice(&["Tiếng Việt", "English"], s.english as usize, |s, i| s.english = i == 1)]));
                const SPEEDS: [i32; 3] = [420, 250, 150];
                v.push(card("\u{E916}", l("Tốc độ hiệu ứng", "Animation speed"), l("Dùng chung cho stack trên desktop, stack trên taskbar và bag", "For desktop stacks, taskbar stacks and bags alike"),
                    vec![choice(&[l("Chậm", "Slow"), l("Vừa", "Normal"), l("Nhanh", "Fast")], nearest(&SPEEDS, s.anim_ms), |s, i| s.anim_ms = SPEEDS[i])]));
                v.push(head(l("Menu chuột phải ở khay hệ thống", "System tray right-click menu")));
                let group = |bit: i32| Ctl::Toggle(s.tray_groups & bit != 0, Rc::new(move || settings::update(|s| s.tray_groups ^= bit)));
                v.push(card("\u{E7F4}", "Desktop", l("Vị trí icon, cỡ icon, tên file bên phải icon", "Icon position, icon size, name beside the icon"), vec![group(1)]));
                v.push(card("\u{E75B}", l("Stack trên taskbar", "Taskbar stacks"), l("Kiểu xem, cỡ icon trong lưới, đóng tất cả stack", "View, grid icon size, close all stacks"), vec![group(2)]));
                v.push(card("\u{E7BF}", "The Bag", l("Mở từng bag, tạo bag mới", "Open each bag, make a new one"), vec![toggle(s.tray_bags, |s, on| s.tray_bags = on)]));
                v.push(card("\u{E769}", l("Tạm dừng", "Pause"), l("Tạm dừng app và hiện lại icon của Windows", "Pause the app and show the Windows icons"), vec![group(4)]));
                v.push(Row::Note(l("Chọn nhóm nào hiện trong menu. Cài đặt… và Thoát luôn có.", "Pick the groups the menu shows. Settings… and Exit are always there.").into()));
            }
        }
        self.rows = v;
        self.scroll = self.scroll.clamp(0.0, self.deepest());
    }
}

/// Version, author, how to use it, and what changed (CHANGELOG.md).
fn about(v: &mut Vec<Row>) {
    let l = settings::l;
    let exe = std::env::current_exe().unwrap_or_default();
    let built = shell::when(shell::Item::of(exe.clone()).stamp);
    v.push(Row::Card {
        glyph: "\u{E946}", icon: unsafe { shell::icon(&exe, 64) },
        title: format!("Desktop Stacks Rust {}", env!("CARGO_PKG_VERSION")),
        desc: format!("{} {built}  ·  {} Nguyen Duc  ·  RAM {:.0} MB", l("Build", "Built"), l("Người tạo:", "Created by"), shell::memory_mb().0),
        ctls: vec![Ctl::Button(l("Mở thư mục app", "Open app folder").into(), Rc::new(move || shell::show_in_folder(&exe)))],
    });
    v.push(Row::Text(l("Gom các file trên desktop thành từng chồng (stack) theo loại hoặc theo ngày để desktop luôn gọn gàng, và tìm file chỉ bằng cách gõ tên. Ngoài ra có thể ghim một thư mục bất kỳ lên taskbar: bấm vào là thư mục sổ ra dạng lưới, danh sách hoặc hình quạt.",
        "Groups the files on your desktop into stacks by kind or by date so the desktop stays tidy, and finds any file as you type. You can also pin any folder to the taskbar: click it and the folder pops up as a grid, a list or a fan.").into()));
    let mut part = |title: &str, lines: &[[&'static str; 4]]| {
        v.push(Row::Head(title.into()));
        v.extend(lines.iter().map(|x| Row::Guide(l(x[0], x[1]), l(x[2], x[3]).into())));
    };
    part(l("Trên desktop", "On the desktop"), &[
        ["Bấm vào stack", "Click a stack", "Mở / đóng stack; stack lớn mở thành bảng bên cạnh. Esc đóng tất cả.", "Opens / closes it; a big one opens as a panel beside it. Esc closes all stacks."],
        ["Bấm / bấm đúp file", "Click / double-click", "Chọn / mở file. Enter cũng mở.", "Selects / opens the file. Enter opens too."],
        ["Ctrl / Shift + bấm", "Ctrl / Shift + click", "Chọn nhiều file. Ctrl+A chọn tất cả; kéo trên chỗ trống để quét chọn.", "Selects several files. Ctrl+A selects all; drag on empty space to select an area."],
        ["Kéo file", "Drag files", "Kéo ra app khác, hoặc thả vào thư mục / Thùng rác. Giữ Ctrl để copy.", "Into another app, or onto a folder / the Recycle Bin. Hold Ctrl to copy."],
        ["Phím", "Keys", "Mũi tên di chuyển, F2 đổi tên, Delete xoá, Ctrl+C / X / V, Alt+Enter thuộc tính.", "Arrows move, F2 renames, Delete deletes, Ctrl+C / X / V, Alt+Enter properties."],
        ["Phím Space", "Space", "Xem nhanh file đang chọn: ảnh, PDF (lăn chuột hoặc Page Up / Down để lật trang). Kéo file ra app khác được. Mũi tên chuyển file, Space hoặc Esc để đóng.", "A quick look at the selected file: pictures, PDF (wheel or Page Up / Down turns pages). Drag the file out into another app. Arrows go to other files, Space or Esc closes."],
        ["Ghim file", "Pin a file", "Chuột phải vào file > Ghim lên đầu stack.", "Right-click a file > Pin to start of stack."],
        ["Rê chuột vào file", "Rest on a file", "Hiện tên đầy đủ, ngày sửa và dung lượng.", "Shows the full name, time and size."],
        ["Lăn chuột", "Scroll", "Cuộn khi có nhiều icon hơn màn hình. Ctrl + lăn đổi cỡ icon.", "Scrolls when the icons do not fit. Ctrl + scroll changes the icon size."],
    ]);
    part(l("Tìm kiếm", "Search"), &[
        ["Gõ trên desktop", "Type on the desktop", "Liệt kê mọi file khớp từ tất cả stack. ↑ ↓ chọn, Enter mở, Esc đóng.", "Lists every match from all stacks. Up / Down choose, Enter opens, Esc closes."],
        ["Lọc", "Filter", "Gõ : rồi đuôi file hoặc loại (:pdf, :docx, :folder), kèm từ khoá cũng được. Chỉ gõ : để xem file mới sửa gần đây.", "Type : then a file type or kind (:pdf, :docx, :folder), with words if you like. Just : shows recent files."],
        ["Nút Nội dung", "Contents button", "Tìm cả chữ bên trong file Word, Excel, PDF, text ở những nơi Windows đã lập chỉ mục. File vừa lưu có thể phải chờ một lúc.", "Also finds words inside Word, Excel, PDF and text files, where Windows has indexed them. A file just saved may take a while."],
    ]);
    part(l("Stack trên taskbar", "Taskbar stacks"), &[
        ["Tạo stack", "Make a stack", "Trang Taskbar > Chọn thư mục…, rồi kéo shortcut vừa tạo vào taskbar để ghim.", "Taskbar page > Choose folder…, then drag the new shortcut onto the taskbar to pin it."],
        ["Bấm nút trên taskbar", "Click the button", "Sổ thư mục ra; bấm lại hoặc Esc để đóng. Bấm thư mục con để vào trong, Backspace để lùi.", "Pops the folder open; click again or Esc to close. Click a subfolder to go in, Backspace to go back."],
        ["Gõ chữ, Ctrl + lăn", "Type, Ctrl + scroll", "Gõ để lọc theo tên. Ctrl + lăn chuột đổi cỡ icon.", "Type to filter by name. Ctrl + scroll changes the icon size."],
        ["Thả file vào stack", "Drop files in", "Giữ file đang kéo trên nút taskbar một lúc: stack mở ra để thả vào.", "Hold dragged files over the taskbar button for a moment: the stack opens so you can drop them in."],
        ["File mới", "New files", "Nút sáng lên và hiện số file mới cho tới khi mở stack.", "The button glows and shows a count of new files until you open the stack."],
    ]);
    part("The Bag", &[
        ["Thêm vào bag", "Add to the bag", "Giữ file đang kéo trên nút bag rồi thả vào; hoặc chuột phải trên desktop > Thêm vào bag. Bag chỉ nhớ đường dẫn, không chép file.", "Hold dragged files over the bag button and drop them in; or right-click on the desktop > Add to bag. A bag keeps paths only, it copies nothing."],
        ["Kéo ra", "Drag out", "Kéo thường = copy, file vẫn ở trong bag. Nút ở đầu bag kéo tất cả ra một lần.", "Plain drag = copy, the item stays in the bag. The button at the top drags everything out at once."],
        ["Bỏ khỏi bag", "Remove", "Nút × khi rê chuột, phím Delete, hoặc Xoá hết. File gốc vẫn nguyên; bấm Hoàn tác trong 6 giây nếu bỏ nhầm.", "The × on hover, Delete, or Clear all. The files stay where they are; Undo within 6 seconds."],
    ]);
    v.push(Row::Head(l("Lịch sử phiên bản", "Version history").into()));
    let mut version: Option<(&'static str, String)> = None;
    for line in include_str!("../CHANGELOG.md").lines().chain(["## "]) {
        if let Some(name) = line.strip_prefix("## ") {
            if let Some((name, text)) = version.replace((name, String::new())) {
                v.push(Row::Guide(name, text.trim_end().into()));
            }
        } else if let (Some(t), Some((_, text))) = (line.strip_prefix("- "), version.as_mut()) {
            *text += &format!("• {t}\n");
        }
    }
}

fn told(done: Result<()>) {
    if let Err(e) = done {
        menus::tell(&e.message());
    }
    refresh();
}

fn set_rules(rules: Vec<String>) {
    settings::update(|s| s.stack_rules = rules.join("\n"));
}

fn rule_menu(rules: &[String], i: usize, row: usize) -> Vec<Entry> {
    let l = settings::l;
    let changed = |f: fn(&mut Vec<String>, usize)| { let mut v = rules.to_vec(); move || { f(&mut v, i); set_rules(v) } };
    let mut v = vec![entry(l("Sửa…", "Edit…"), false, move || edit_rule(i, row))];
    if i > 0 {
        v.push(entry(l("Chuyển lên", "Move up"), false, changed(|v, i| v.swap(i, i - 1))));
    }
    if i + 1 < rules.len() {
        v.push(entry(l("Chuyển xuống", "Move down"), false, changed(|v, i| v.swap(i, i + 1))));
    }
    v.push(Entry::Line);
    v.push(entry(l("Xoá quy tắc", "Delete rule"), false, changed(|v, i| _ = v.remove(i))));
    v
}

/// A text box over a card; i: the rule, or one past the last for a new one.
fn edit_rule(i: usize, row: usize) {
    let Some((at, w, k)) = on(|p| {
        let (c, k) = (p.places()[row], ui::scale(p.hwnd));
        let mut at = POINT { x: ((c.x + 52.0) * k) as i32, y: ((c.y + c.h / 2.0) * k) as i32 };
        let _ = unsafe { ClientToScreen(p.hwnd, &mut at) };
        Ok(Some((at, ((c.w - 200.0) * k) as i32, k)))
    }) else { return };
    let old = settings::get().stack_rules.lines().nth(i).map_or(settings::l("Tên stack: từ khoá, .đuôi", "Stack name: word, .ending").into(), String::from);
    rename::start(at.x, at.y, w, k, &old.clone(), old.encode_utf16().count(), move |new| {
        let Some(new) = new.filter(|n| *n != old && !n.is_empty()) else { return };
        if settings::rule(&new).is_none() {
            return menus::tell(settings::l("Quy tắc cần có tên stack, dấu hai chấm và ít nhất một điều kiện.\nVí dụ: Báo cáo: BCTC, .pptx", "A rule needs a stack name, a colon and at least one condition.\nFor example: Reports: Q4, .pptx"));
        }
        let mut v: Vec<String> = settings::get().stack_rules.lines().map(String::from).collect();
        if i < v.len() { v[i] = new } else { v.push(new) }
        set_rules(v);
    });
}

/// A text box over the number of a slider.
fn type_number(at: (usize, usize)) {
    let Some((p, w, k, now, min, max, set)) = on(|p| {
        let Some(Ctl::Slide { min, max, now, set, .. }) = p.ctl(at) else { return Ok(None) };
        let Row::Card { ctls, .. } = &p.rows[at.0] else { return Ok(None) };
        let (b, k) = (number(ctl_places(p.places()[at.0], ctls)[at.1]), ui::scale(p.hwnd));
        let mut spot = POINT { x: (b.x * k) as i32, y: ((b.y + b.h / 2.0) * k) as i32 };
        let _ = unsafe { ClientToScreen(p.hwnd, &mut spot) };
        Ok(Some((spot, (b.w * k) as i32, k, now, min, max, set)))
    }) else { return };
    let old = now.to_string();
    rename::start(p.x, p.y, w, k, &old, old.len(), move |new| {
        let digits: String = new.unwrap_or_default().chars().filter(char::is_ascii_digit).take(6).collect();
        if let Some(v) = digits.parse::<i32>().ok().map(|v| v.clamp(min, max)).filter(|v| *v != now) {
            settings::update(|s| set(s, v));
        }
    });
}

fn new_icon(link: &links::Link) {
    if let Some(f) = pick(false) {
        told(links::change_icon(link, Some(&f), None));
    }
}

fn bag_menu(folder: &Path, link: Option<links::Link>, row: usize) -> Vec<Entry> {
    let s = settings::get();
    let l = |vi: &'static str, en: &'static str| if s.english { en } else { vi };
    let f = || folder.to_path_buf();
    let (a, b, c) = (f(), f(), f());
    let mut v = vec![
        entry(l("Đổi tên…", "Rename…"), false, move || rename_bag(a, row)),
        entry(l("Tạo lại shortcut để ghim", "Make the shortcut to pin again"), false, move || told(bag::make_link(&b))),
        Entry::Sub(l("Đổi màu", "Colour").into(), bag::PALETTE.iter().enumerate().map(|(i, p)| {
            let (f, link) = (f(), link.clone());
            entry(l(p.0, p.1), bag::color_of(folder) == i, move || {
                bag::set_color(&f, i);
                told(link.map_or(Ok(()), |x| links::change_icon(&x, None, Some(bag::icon(256, i)?))));
            })
        }).collect()),
    ];
    if let Some(x) = link.clone() {
        v.push(entry(l("Đổi icon bằng ảnh…", "Use a picture as the icon…"), false, move || new_icon(&x)));
    }
    v.push(Entry::Line);
    v.push(entry(l("Xoá bag…", "Delete bag…"), false, move || {
        let name = bag::name_of(&c);
        let text = if settings::get().english { format!("Delete the bag \"{name}\"?\nThe files in it stay where they are.") } else { format!("Xoá bag \"{name}\"?\nCác file trong đó vẫn giữ nguyên.") };
        if menus::ask(HWND(on(|p| Ok(p.hwnd.0 as isize)) as _), &text) {
            bag::delete(&c, link.as_ref().map(|x| x.lnk.as_path()));
            taskbar::reload();
            refresh();
        }
    }));
    v
}

fn rename_bag(folder: PathBuf, row: usize) {
    let Some((at, w, k)) = on(|p| {
        let (c, k) = (p.places()[row], ui::scale(p.hwnd));
        let mut at = POINT { x: ((c.x + 52.0) * k) as i32, y: ((c.y + c.h / 2.0) * k) as i32 };
        let _ = unsafe { ClientToScreen(p.hwnd, &mut at) };
        Ok(Some((at, (260.0 * k) as i32, k)))
    }) else { return };
    let old = bag::name_of(&folder);
    rename::start(at.x, at.y, w, k, &old.clone(), old.encode_utf16().count(), move |new| {
        if let Some(new) = new.filter(|n| *n != old) {
            match bag::bad_name(&new, Some(&folder)) {
                Some(why) => menus::tell(why),
                None => bag::rename(&folder, &new),
            }
        }
        refresh();
    });
}

/// Asks for a folder, or for a file with an icon.
fn pick(folder: bool) -> Option<PathBuf> {
    let owner = HWND(on(|p| Ok(p.hwnd.0 as isize)) as _);
    unsafe {
        let d: IFileOpenDialog = CoCreateInstance(&FileOpenDialog, None, CLSCTX_INPROC_SERVER).ok()?;
        if folder {
            d.SetOptions(d.GetOptions().ok()? | FOS_PICKFOLDERS | FOS_FORCEFILESYSTEM).ok()?;
        } else {
            let name = HSTRING::from(settings::l("Ảnh, icon, chương trình", "Images, icons, programs"));
            d.SetFileTypes(&[COMDLG_FILTERSPEC { pszName: PCWSTR(name.as_ptr()), pszSpec: w!("*.png;*.jpg;*.jpeg;*.bmp;*.gif;*.ico;*.exe;*.dll") }]).ok()?;
        }
        d.Show(Some(owner)).ok()?;
        let p = d.GetResult().ok()?.GetDisplayName(SIGDN_FILESYSPATH).ok()?;
        let s = p.to_string().ok();
        CoTaskMemFree(Some(p.0 as _));
        s.map(PathBuf::from)
    }
}

fn pick_color(now: u32) -> Option<u32> {
    thread_local!(static CUSTOM: RefCell<[COLORREF; 16]> = const { RefCell::new([COLORREF(0xFFFFFF); 16]) });
    let swap = |c: u32| (c & 255) << 16 | c & 0xFF00 | c >> 16 & 255;
    let mut custom = CUSTOM.with(|c| *c.borrow());
    let mut c = CHOOSECOLORW {
        lStructSize: size_of::<CHOOSECOLORW>() as u32, hwndOwner: HWND(on(|p| Ok(p.hwnd.0 as isize)) as _), rgbResult: COLORREF(swap(now)),
        lpCustColors: custom.as_mut_ptr(), Flags: CC_RGBINIT | CC_FULLOPEN, ..Default::default()
    };
    let done = unsafe { ChooseColorW(&mut c) }.as_bool();
    CUSTOM.with(|x| *x.borrow_mut() = custom);
    done.then(|| swap(c.rgbResult.0))
}

// ---- layout and painting ----

fn pages() -> [(&'static str, &'static str); 6] {
    let l = settings::l;
    [("\u{E713}", l("Chung", "General")), ("\u{E7F4}", "Desktop"), ("\u{E721}", l("Tìm kiếm", "Search")), ("\u{E75B}", "Taskbar"), ("\u{E7BF}", "Bag"), ("\u{E946}", l("Giới thiệu", "About"))]
}

fn width(c: &Ctl) -> f32 {
    match c {
        Ctl::Toggle(..) => 84.0,
        Ctl::Choice(t, _) => ui::measure(t, 13.0, false, 400.0).0.clamp(80.0, 200.0) + 44.0,
        Ctl::Slide { .. } => TRACK + 70.0,
        Ctl::Color(..) => 44.0,
        Ctl::Button(t, _) | Ctl::Text(t) => ui::measure(t, 13.0, false, 400.0).0 + 28.0,
    }
}

/// From the right end of a card.
fn ctl_places(card: R, ctls: &[Ctl]) -> Vec<R> {
    let mut right = card.x + card.w - 16.0;
    let mut v: Vec<R> = ctls.iter().rev().map(|c| {
        let w = width(c);
        right -= w + 8.0;
        r(right + 8.0, card.y + (card.h - 32.0) / 2.0, w, 32.0)
    }).collect();
    v.reverse();
    v
}

/// The line a slider's knob moves on.
fn track(b: R) -> R {
    r(b.x + 8.0, b.y, TRACK - 16.0, b.h)
}

/// The number beside a slider; a click on it lets you type.
fn number(b: R) -> R {
    r(b.x + TRACK + 6.0, b.y + 2.0, 64.0, b.h - 4.0)
}

impl Prefs {
    fn size(&self) -> (f32, f32) {
        let mut b = RECT::default();
        let _ = unsafe { GetClientRect(self.hwnd, &mut b) };
        let k = ui::scale(self.hwnd);
        (b.right as f32 / k, b.bottom as f32 / k)
    }

    fn view(&self) -> R {
        let (w, h) = self.size();
        r(NAV, TOP, (w - NAV).max(0.0), (h - TOP).max(0.0))
    }

    /// Left end and width of the rows, and the place of the preview: only where the Desktop page leaves room for it.
    fn columns(&self) -> (f32, f32, Option<R>) {
        let v = self.view();
        let room = v.w - 40.0;
        if self.page == DESKTOP && room >= 660.0 + 24.0 + PREVIEW {
            let side = (room * 0.36).clamp(PREVIEW, room - 24.0 - 660.0).min(900.0);
            let w = (room - 24.0 - side).min(900.0);
            let x = v.x + 16.0 + (room - w - 24.0 - side) / 2.0;
            return (x, w, Some(r(x + w + 24.0, v.y + 40.0, side, (v.h - 64.0).min(side))));
        }
        let w = room.clamp(100.0, 900.0);
        (v.x + 16.0 + ((room - w) / 2.0).max(0.0), w, None)
    }

    /// Where each row is, scrolled.
    fn places(&self) -> Vec<R> {
        let v = self.view();
        let (x, w, _) = self.columns();
        let mut y = v.y - self.scroll;
        self.rows.iter().map(|row| {
            let h = match row {
                Row::Head(_) => 40.0,
                Row::Note(t) => ui::measure(t, 12.0, false, w - 8.0).1 + 14.0,
                Row::Text(t) => ui::measure(t, 13.0, false, w - 8.0).1 + 10.0,
                Row::Guide(a, b) => ui::measure(b, 13.0, false, w - GUIDE - 8.0).1.max(ui::measure(a, 13.0, false, GUIDE - 14.0).1) + 6.0,
                Row::Card { .. } => CARD,
            };
            let b = r(x, y, w, h);
            y += h + 4.0;
            b
        }).collect()
    }

    fn deepest(&self) -> f32 {
        let end = self.places().last().map_or(0.0, |b| b.y + b.h + self.scroll);
        (end + 24.0 - TOP - self.view().h).max(0.0)
    }

    fn thumb(&self) -> Option<R> {
        let (v, deep) = (self.view(), self.deepest());
        (deep > 0.0).then(|| {
            let h = (v.h * v.h / (v.h + deep)).max(24.0);
            r(v.x + v.w - 9.0, v.y + (v.h - h) * self.scroll / deep, 6.0, h)
        })
    }

    fn zone(&self, x: f32, y: f32) -> Option<(usize, usize)> {
        if x < NAV {
            return (0..6).find(|&i| nav(i).has((x, y))).map(|i| (NAV_ROW, i));
        }
        if !self.view().has((x, y)) {
            return None;
        }
        self.places().iter().enumerate().find_map(|(i, at)| match &self.rows[i] {
            Row::Card { ctls, .. } => ctl_places(*at, ctls).iter().position(|b| b.has((x, y))).map(|c| (i, c)),
            _ => None,
        })
    }

    fn on_number(&self, at: Option<(usize, usize)>, x: f32, y: f32) -> bool {
        let Some(at) = at else { return false };
        let (Some(Ctl::Slide { .. }), Some(Row::Card { ctls, .. })) = (self.ctl(at), self.rows.get(at.0)) else { return false };
        number(ctl_places(self.places()[at.0], ctls)[at.1]).has((x, y))
    }

    fn ctl(&self, at: (usize, usize)) -> Option<Ctl> {
        match self.rows.get(at.0) {
            Some(Row::Card { ctls, .. }) => ctls.get(at.1).cloned(),
            _ => None,
        }
    }

    fn paint(&mut self) -> Result<()> {
        let (w, h) = self.size();
        if w < 1.0 || h < 1.0 {
            return Ok(()); // minimised
        }
        let light = ui::apps_light();
        let accent = ui::accent();
        let (ink, card, edge, hover) = if light { (0xFF1A1A1Au32, 0xB3FFFFFF, 0x0F000000, 0x0A000000) } else { (0xFFFFFFFFu32, 0x0DFFFFFF, 0x19000000, 0x0FFFFFFF) };
        let dim = ink & 0xFFFFFF | 0x9A000000;
        let (view, places, thumb, (left, _, preview)) = (self.view(), self.places(), self.thumb(), self.columns());
        let (rows, over, page) = (&self.rows, self.hover, self.page);
        self.surface.paint(w, h, |p| {
            for (i, (glyph, name)) in pages().iter().enumerate() {
                let b = nav(i);
                if i == page || over == Some((NAV_ROW, i)) {
                    p.fill(b, 4.0, hover)?;
                }
                if i == page {
                    p.fill(r(b.x, b.y + 10.0, 3.0, 16.0), 1.5, 0xFF000000 | accent)?;
                }
                p.glyph(glyph, r(b.x + 10.0, b.y, 24.0, b.h), 16.0, ink)?;
                p.line(name, r(b.x + 44.0, b.y, b.w - 48.0, b.h), 14.0, false, At::Left, ink, &[])?;
            }
            p.line(pages()[page].1, r(left + 2.0, 8.0, w - left - 14.0, 44.0), 26.0, true, At::Left, ink, &[])?;
            p.clip(view, || {
                for (i, (row, at)) in rows.iter().zip(&places).enumerate() {
                    if at.y > view.y + view.h || at.y + at.h < view.y {
                        continue;
                    }
                    match row {
                        Row::Head(t) => p.line(t, r(at.x + 2.0, at.y + 8.0, at.w, at.h - 8.0), 14.0, true, At::Left, ink, &[])?,
                        Row::Note(t) => p.block(t, r(at.x + 2.0, at.y + 4.0, at.w - 4.0, at.h), 12.0, At::Left, dim)?,
                        Row::Text(t) => p.block(t, r(at.x + 2.0, at.y + 4.0, at.w - 4.0, at.h), 13.0, At::Left, ink)?,
                        Row::Guide(a, b) => {
                            p.block(a, r(at.x + 2.0, at.y + 3.0, GUIDE - 14.0, at.h), 13.0, At::Left, dim)?;
                            p.block(b, r(at.x + GUIDE, at.y + 3.0, at.w - GUIDE - 4.0, at.h), 13.0, At::Left, ink)?;
                        }
                        Row::Card { glyph, icon, title, desc, ctls } => {
                            p.fill(*at, 5.0, card)?;
                            p.border(*at, 5.0, edge, 1.0)?;
                            let left = r(at.x + 14.0, at.y, 24.0, at.h);
                            match icon {
                                Some(px) => p.image(px, r(left.x, at.y + 19.0, 24.0, 24.0), 1.0)?,
                                None => p.glyph(glyph, left, 18.0, ink)?,
                            }
                            let spots = ctl_places(*at, ctls);
                            let room = spots.first().map_or(at.w, |s| s.x) - at.x - 64.0;
                            if desc.is_empty() {
                                p.line(title, r(at.x + 52.0, at.y, room, at.h), 14.0, false, At::Left, ink, &[])?;
                            } else {
                                p.line(title, r(at.x + 52.0, at.y + 11.0, room, 20.0), 14.0, false, At::Left, ink, &[])?;
                                p.line(desc, r(at.x + 52.0, at.y + 31.0, room, 18.0), 12.0, false, At::Left, dim, &[])?;
                            }
                            for (n, (c, b)) in ctls.iter().zip(spots).enumerate() {
                                draw(p, c, b, over == Some((i, n)), light, accent, ink, dim)?;
                            }
                        }
                    }
                }
                Ok(())
            })?;
            if let Some(b) = preview.filter(|b| b.h > 100.0) {
                p.line(settings::l("Xem trước", "Preview"), r(b.x + 2.0, view.y + 8.0, b.w, 32.0), 14.0, true, At::Left, ink, &[])?;
                p.clip(b, || desktop_picture(p, b))?;
                p.border(b, 5.0, edge, 1.0)?;
            }
            if let Some(t) = thumb {
                p.fill(t, 3.0, if light { 0x55000000 } else { 0x66FFFFFF })?;
            }
            Ok(())
        })
    }
}

/// The corner of the screen the icons start from, at 70%, with sample files placed as on the desktop.
fn desktop_picture(p: &Paint, b: R) -> Result<()> {
    const K: f32 = 0.7;
    let s = settings::get();
    let l = settings::l;
    let files = [
        ("\u{E8B7}", 0xFFE0A030, l("Thư mục", "Folders")), ("\u{E8A5}", 0xFF3F7FD0, l("Tài liệu", "Documents")), ("\u{E8B9}", 0xFF3FA66B, l("Hình ảnh", "Pictures")),
        ("\u{E8A5}", 0xFF3F7FD0, l("Báo cáo T12.docx", "Year report.docx")), ("\u{E8D6}", 0xFFC0507A, l("Nhạc.mp3", "Song.mp3")), ("\u{E8A5}", 0xFF3F7FD0, l("Ghi chú.txt", "Notes.txt")),
    ];
    let mut look = Look::new(K, &s);
    let size = s.font_size as f32 * K;
    let wide = |t: &str| ui::measure(t, size, false, 1000.0).0;
    if look.snug {
        look.narrow(files.iter().map(|f| wide(f.2)).fold(0.0, f32::max));
    }
    p.fill(b, 5.0, 0xFF2B4A6F)?;
    let short: Vec<bool> = files.iter().map(|f| ui::measure(f.2, size, false, look.label.2).1 < size * 2.0).cycle().take(100).collect();
    for (n, (col, y)) in look.flow(b.h, &short).into_iter().enumerate().take_while(|s| s.1.0 < look.cols(b.w).min(2)) {
        let (glyph, color, name) = files[n % files.len()];
        let (x, y) = (b.x + look.left_of(col as f32, b.w) - look.trim(), b.y + y);
        let icon = r(x + look.icon_at.0, y + look.icon_at.1, look.icon, look.icon);
        p.fill(icon, look.icon * 0.2, color)?;
        p.glyph(glyph, icon, look.icon * 0.55, 0xFFFFFFFF)?;
        let (lx, ly, lw, lh) = look.label;
        if s.text_side == settings::BELOW {
            p.block(name, r(x + lx, y + ly, lw, lh), size, At::Middle, 0xFFFFFFFF)?;
        } else {
            let w = (wide(name) + 1.0).min(lw);
            p.line(name, r(if look.mirror { x + lx + lw - w } else { x + lx }, y + ly, w, lh), size, false, At::Left, 0xFFFFFFFF, &[])?;
        }
    }
    Ok(())
}

fn nav(i: usize) -> R {
    r(8.0, 12.0 + i as f32 * 38.0, NAV - 16.0, 36.0)
}

#[allow(clippy::too_many_arguments)]
fn draw(p: &Paint, c: &Ctl, b: R, over: bool, light: bool, accent: u32, ink: u32, dim: u32) -> Result<()> {
    let l = settings::l;
    let (face, line) = match (light, over) {
        (true, false) => (0xCCFFFFFF, 0x24000000),
        (true, true) => (0x80F9F9F9, 0x24000000),
        (false, false) => (0x12FFFFFF, 0x18FFFFFF),
        (false, true) => (0x1EFFFFFF, 0x18FFFFFF),
    };
    let accent = 0xFF000000 | accent;
    match c {
        Ctl::Toggle(on, _) => {
            p.line(if *on { l("Bật", "On") } else { l("Tắt", "Off") }, r(b.x, b.y, 36.0, b.h), 13.0, false, At::Left, ink, &[])?;
            let t = r(b.x + b.w - 40.0, b.y + 6.0, 40.0, 20.0);
            if *on {
                p.fill(t, 10.0, accent)?;
                p.fill(r(t.x + 24.0, t.y + 4.0, 12.0, 12.0), 6.0, 0xFFFFFFFF)
            } else {
                p.fill(t, 10.0, if over { face } else { 0x0A808080 })?;
                p.border(t, 10.0, dim, 1.0)?;
                p.fill(r(t.x + 4.0, t.y + 4.0, 12.0, 12.0), 6.0, dim)
            }
        }
        Ctl::Choice(t, _) => {
            p.fill(b, 4.0, face)?;
            p.border(b, 4.0, line, 1.0)?;
            p.line(t, r(b.x + 12.0, b.y, b.w - 40.0, b.h), 13.0, false, At::Left, ink, &[])?;
            p.glyph("\u{E70D}", r(b.x + b.w - 28.0, b.y, 20.0, b.h), 10.0, dim)
        }
        Ctl::Button(t, _) => {
            p.fill(b, 4.0, face)?;
            p.border(b, 4.0, line, 1.0)?;
            p.line(t, b, 13.0, false, At::Middle, ink, &[])
        }
        Ctl::Text(t) => p.line(t, b, 13.0, false, At::Middle, dim, &[]),
        Ctl::Color(c, _) => {
            p.fill(b, 4.0, 0xFF000000 | c)?;
            p.border(b, 4.0, if over { ink } else { line }, 1.0)
        }
        Ctl::Slide { min, max, now, unit, .. } => {
            let t = track(b);
            let (y, x) = (b.y + b.h / 2.0, t.x + t.w * ((*now).clamp(*min, *max) - min) as f32 / (max - min) as f32);
            p.fill(r(t.x, y - 2.0, t.w, 4.0), 2.0, dim)?;
            p.fill(r(t.x, y - 2.0, x - t.x, 4.0), 2.0, accent)?;
            p.fill(r(x - 10.0, y - 10.0, 20.0, 20.0), 10.0, if light { 0xFFFFFFFF } else { 0xFF454545 })?;
            p.border(r(x - 10.0, y - 10.0, 20.0, 20.0), 10.0, line, 1.0)?;
            let d = if over { 7.0 } else { 5.0 };
            p.fill(r(x - d, y - d, 2.0 * d, 2.0 * d), d, accent)?;
            let n = number(b);
            p.fill(n, 4.0, face)?;
            p.border(n, 4.0, line, 1.0)?;
            p.line(&format!("{now}{unit}"), n, 13.0, false, At::Middle, ink, &[])
        }
    }
}

// ---- mouse ----

/// Sets the pressed slider to where the mouse is.
fn slide_to(x: f32) {
    let Some((set, v)) = on(|p| {
        let Some((at, Ctl::Slide { min, max, step, now, set, .. })) = p.pressed.and_then(|at| Some((at, p.ctl(at)?))) else { return Ok(None) };
        let Row::Card { ctls, .. } = &p.rows[at.0] else { return Ok(None) };
        if p.typing {
            return Ok(None);
        }
        let t = track(ctl_places(p.places()[at.0], ctls)[at.1]);
        let part = ((x - t.x) / t.w).clamp(0.0, 1.0) * (max - min) as f32;
        let v = (min + (part / step as f32).round() as i32 * step).min(max);
        Ok((v != now).then_some((set, v)))
    }) else { return };
    settings::update(|s| set(s, v));
}

fn click(x: f32, y: f32) {
    let Some((at, c, hwnd, below)) = on(|p| {
        let pressed = p.pressed.take();
        let Some(at) = p.zone(x, y).filter(|z| pressed == Some(*z)) else { return Ok(None) };
        if at.0 == NAV_ROW {
            (p.page, p.scroll) = (at.1, 0.0);
            p.build();
            p.paint()?;
            return Ok(None);
        }
        let Row::Card { ctls, .. } = &p.rows[at.0] else { return Ok(None) };
        let (b, k) = (ctl_places(p.places()[at.0], ctls)[at.1], ui::scale(p.hwnd));
        let mut below = POINT { x: (b.x * k) as i32, y: ((b.y + b.h + 2.0) * k) as i32 };
        let _ = unsafe { ClientToScreen(p.hwnd, &mut below) };
        Ok(Some((at, p.ctl(at), p.hwnd.0 as isize, below)))
    }) else { return };
    if on(|p| Ok(std::mem::take(&mut p.typing) && p.on_number(Some(at), x, y))) {
        return type_number(at);
    }
    match c {
        Some(Ctl::Toggle(_, run) | Ctl::Button(_, run)) => run(),
        Some(Ctl::Choice(_, list)) => ui::menu(HWND(hwnd as _), below, list()),
        Some(Ctl::Color(now, set)) => {
            if let Some(c) = pick_color(now) {
                settings::update(|s| set(s, format!("#{c:06X}")));
            }
        }
        _ => {}
    }
}

unsafe extern "system" fn proc(hwnd: HWND, msg: u32, w: WPARAM, l: LPARAM) -> LRESULT {
    let k = ui::scale(hwnd);
    let (x, y) = ((l.0 & 0xFFFF) as i16 as f32 / k, ((l.0 >> 16) & 0xFFFF) as i16 as f32 / k);
    match msg {
        WM_SIZE => on(|p| {
            p.scroll = p.scroll.clamp(0.0, p.deepest());
            p.paint()
        }),
        WM_ERASEBKGND => return LRESULT(1),
        WM_GETMINMAXINFO => (*(l.0 as *mut MINMAXINFO)).ptMinTrackSize = POINT { x: (720.0 * k) as i32, y: (400.0 * k) as i32 },
        WM_DPICHANGED => {
            let b = &*(l.0 as *const RECT);
            let _ = SetWindowPos(hwnd, None, b.left, b.top, b.right - b.left, b.bottom - b.top, SWP_NOZORDER | SWP_NOACTIVATE);
        }
        WM_SETTINGCHANGE => {
            ui::dark_frame(hwnd, ui::apps_light());
            refresh();
        }
        WM_LBUTTONDOWN | WM_LBUTTONDBLCLK => {
            on(|p| {
                p.grab = p.thumb().filter(|t| t.inset(-4.0, 0.0).has((x, y))).map(|_| (y, p.scroll));
                p.pressed = p.zone(x, y).filter(|_| p.grab.is_none());
                p.typing = p.on_number(p.pressed, x, y);
                Ok(())
            });
            SetCapture(hwnd);
            slide_to(x);
        }
        WM_LBUTTONUP => {
            let _ = ReleaseCapture();
            on(|p| Ok(p.grab = None));
            click(x, y);
        }
        WM_MOUSEMOVE => {
            let scrolled = on(|p| {
                let (Some((from, scroll)), Some(t)) = (p.grab.filter(|_| w.0 & 1 != 0), p.thumb()) else { return Ok(false) };
                let (v, deep) = (p.view(), p.deepest());
                p.scroll = (scroll + (y - from) * deep / (v.h - t.h)).clamp(0.0, deep);
                p.paint()?;
                Ok(true)
            });
            if scrolled {
                return LRESULT(0);
            }
            if w.0 & 1 != 0 {
                slide_to(x);
            }
            let mut t = TRACKMOUSEEVENT { cbSize: size_of::<TRACKMOUSEEVENT>() as u32, dwFlags: TME_LEAVE, hwndTrack: hwnd, dwHoverTime: 0 };
            let _ = TrackMouseEvent(&mut t);
            on(|p| {
                let z = p.zone(x, y);
                if std::mem::replace(&mut p.hover, z) != z { p.paint() } else { Ok(()) }
            });
        }
        WM_MOUSELEAVE => on(|p| if p.hover.take().is_some() { p.paint() } else { Ok(()) }),
        WM_MOUSEWHEEL => on(|p| {
            p.scroll = (p.scroll - (w.0 >> 16) as i16 as f32 / 120.0 * 100.0).clamp(0.0, p.deepest());
            p.hover = None;
            p.paint()
        }),
        WM_KEYDOWN if w.0 == VK_ESCAPE.0 as usize => return SendMessageW(hwnd, WM_CLOSE, None, None),
        WM_CLOSE => {
            let gone = OPEN.with(|o| o.try_borrow_mut().ok().and_then(|mut o| o.take()));
            drop(gone); // its pictures go before the window
            let _ = DestroyWindow(hwnd);
        }
        _ => return DefWindowProcW(hwnd, msg, w, l),
    }
    LRESULT(0)
}

/// For --check.
pub fn window() -> Option<HWND> {
    OPEN.with(|o| o.borrow().as_ref().map(|p| p.hwnd))
}

/// For --check: the middle of a page's first visible control of a kind, in pixels ("toggle", "slide").
pub fn find(kind: &str) -> Option<(i32, i32)> {
    OPEN.with(|o| {
        let o = o.borrow();
        let p = o.as_ref()?;
        let k = ui::scale(p.hwnd);
        p.rows.iter().zip(p.places()).filter(|(_, at)| p.view().has((at.x, at.y + at.h / 2.0))).find_map(|(row, at)| {
            let Row::Card { ctls, .. } = row else { return None };
            let n = ctls.iter().position(|c| matches!((kind, c), ("toggle", Ctl::Toggle(..)) | ("slide" | "number", Ctl::Slide { .. }) | ("button", Ctl::Button(..))))?;
            let b = ctl_places(at, ctls)[n];
            Some((((b.x + if kind == "slide" { TRACK / 2.0 } else if kind == "number" { TRACK + 38.0 } else { b.w / 2.0 }) * k) as i32, ((b.y + b.h / 2.0) * k) as i32))
        })
    })
}
