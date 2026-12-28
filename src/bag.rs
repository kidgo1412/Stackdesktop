//! Bags: shelves on the taskbar that keep the paths of files, never copies. Same files on disk as the WPF version (Bag.cs):
//! each bag is an empty folder its pinned button points at, with <folder>.txt (the paths), .color and .name beside it.
//! The first one is "The Bag" with bag.txt.
use crate::{links, settings, shell, ui, ui::{r, Entry}};
use std::path::{Path, PathBuf};
use windows::{
    core::*,
    Win32::{
        Graphics::Direct2D::{Common::*, *},
        UI::Shell::{FOLDERID_SendTo, SHGetKnownFolderPath, KF_FLAG_DEFAULT},
    },
};
use windows_numerics::Vector2;

fn bags_dir() -> PathBuf {
    settings::dir().join("Bags")
}
fn first() -> PathBuf {
    settings::dir().join("The Bag")
}

pub fn same(a: &Path, b: &Path) -> bool {
    let f = |p: &Path| p.to_string_lossy().trim_end_matches('\\').to_lowercase();
    f(a) == f(b)
}

pub fn is(folder: &Path) -> bool {
    same(folder, &first()) || folder.parent().is_some_and(|p| same(p, &bags_dir()))
}

/// "<folder>.txt" and so on: the folder's name may have a dot itself.
fn beside(folder: &Path, ext: &str) -> PathBuf {
    PathBuf::from(format!("{}.{ext}", folder.to_string_lossy().trim_end_matches('\\')))
}

pub fn name_of(folder: &Path) -> String {
    let own = std::fs::read_to_string(beside(folder, "name")).unwrap_or_default();
    match own.trim_start_matches('\u{feff}').trim() {
        "" => folder.file_name().unwrap_or_default().to_string_lossy().into_owned(),
        n => n.to_string(),
    }
}

/// Every bag, the oldest first.
pub fn all() -> Vec<PathBuf> {
    let mut v: Vec<_> = std::fs::read_dir(bags_dir()).into_iter().flatten().flatten().filter(|e| e.path().is_dir()).collect();
    v.sort_by_key(|e| e.metadata().and_then(|m| m.created()).ok());
    first().is_dir().then(first).into_iter().chain(v.into_iter().map(|e| e.path())).collect()
}

fn list_file(folder: &Path) -> PathBuf {
    if same(folder, &first()) { settings::dir().join("bag.txt") } else { beside(folder, "txt") }
}

/// Its drive or share is not there: the item is kept.
fn offline(p: &Path) -> bool {
    p.ancestors().last().is_some_and(|root| !root.exists())
}

/// The paths, oldest first, and those whose file was moved or deleted: the open bag drops these and says so.
pub fn load(folder: &Path) -> (Vec<PathBuf>, Vec<PathBuf>) {
    let text = std::fs::read_to_string(list_file(folder)).unwrap_or_default();
    let all = text.trim_start_matches('\u{feff}').lines().filter(|l| !l.is_empty()).map(PathBuf::from);
    all.partition(|p| p.exists() || offline(p))
}

pub fn save(folder: &Path, paths: &[PathBuf]) {
    let _ = std::fs::write(list_file(folder), paths.iter().map(|p| format!("{}\r\n", p.display())).collect::<String>());
}

/// Adds what is not there yet; the bag's button flashes as for a new file.
pub fn add(folder: &Path, paths: &[PathBuf]) {
    let (mut list, gone) = load(folder);
    let mut new = Vec::new();
    for p in paths {
        if p.exists() && !is(p) && !list.iter().any(|x| same(x, p)) {
            list.push(p.clone());
            new.push(p.clone());
        }
    }
    if !new.is_empty() {
        save(folder, &[gone, list].concat());
        new.into_iter().for_each(|p| crate::taskbar::new_file(folder, p));
    }
}

/// Undo of a removal: the list as it was, and what was added since.
pub fn restore(folder: &Path, mut before: Vec<PathBuf>) {
    let (now, _) = load(folder);
    for p in now {
        if !before.iter().any(|x| same(x, &p)) {
            before.push(p);
        }
    }
    save(folder, &before);
}

/// "Add to <bag>" for a file menu: one line, or one per bag in a submenu.
pub fn entry(paths: Vec<PathBuf>) -> Option<Entry> {
    let s = settings::get();
    let mut bags = all();
    let to = |f: PathBuf, text: String, paths: Vec<PathBuf>| ui::entry(text, false, move || add(&f, &paths));
    match bags.len() {
        0 => None,
        1 => {
            let f = bags.remove(0);
            let text = format!("{} {}", s.l("Thêm vào", "Add to"), name_of(&f));
            Some(to(f, text, paths))
        }
        _ => Some(Entry::Sub(s.l("Thêm vào bag", "Add to bag").into(), bags.into_iter().map(|f| { let n = name_of(&f); to(f, n, paths.clone()) }).collect())),
    }
}

// ---- making, renaming, deleting ----

fn send_to(name: &str) -> PathBuf {
    let dir = unsafe { SHGetKnownFolderPath(&FOLDERID_SendTo, KF_FLAG_DEFAULT, None).ok().and_then(|p| {
        let s = p.to_string().ok();
        windows::Win32::System::Com::CoTaskMemFree(Some(p.0 as _));
        s
    }) };
    PathBuf::from(dir.unwrap_or_default()).join(format!("{name}.lnk"))
}

/// Why a bag cannot have this name.
pub fn bad_name(name: &str, except: Option<&Path>) -> Option<&'static str> {
    let s = settings::get();
    if !shell::good_name(name) {
        return Some(if s.english { "A name cannot be empty or have \\ / : * ? \" < > |" } else { "Tên không được trống hoặc có các ký tự \\ / : * ? \" < > |" });
    }
    let taken = all().iter().filter(|f| except.is_none_or(|e| !same(f, e))).any(|f| name_of(f).to_lowercase() == name.to_lowercase());
    let link = except.is_none() && links::dir().join(format!("{name}.lnk")).exists();
    (taken || link).then_some(if s.english { "There is a bag or stack with this name already." } else { "Đã có bag hoặc stack tên này." })
}

/// The next free "Bag N", in the first colour no bag has yet.
pub fn create() -> Result<()> {
    let name = (all().len() + 1..).map(|n| if n == 1 { "The Bag".into() } else { format!("Bag {n}") }).find(|n| bad_name(n, None).is_none()).unwrap();
    let folder = if name == "The Bag" { first() } else { bags_dir().join(&name) };
    let used: Vec<usize> = all().iter().map(|f| color_of(f)).collect();
    std::fs::create_dir_all(&folder)?;
    set_color(&folder, (0..PALETTE.len()).find(|c| !used.contains(c)).unwrap_or(0));
    make_link(&folder)
}

/// Its taskbar shortcut, and the same one in "Send to".
pub fn make_link(folder: &Path) -> Result<()> {
    let lnk = links::make(folder, &name_of(folder), Some(icon(256, color_of(folder))?))?;
    let _ = std::fs::copy(&lnk, send_to(&name_of(folder)));
    Ok(())
}

pub fn rename(folder: &Path, name: &str) {
    let old = send_to(&name_of(folder));
    if std::fs::write(beside(folder, "name"), name).is_ok() && old.exists() {
        let _ = std::fs::rename(old, send_to(name));
    }
}

/// Takes the bag away. The files in it are not touched.
pub fn delete(folder: &Path, lnk: Option<&Path>) {
    let _ = std::fs::remove_file(send_to(&name_of(folder)));
    for f in [list_file(folder), beside(folder, "color"), beside(folder, "name")].iter().map(|f| f.as_path()).chain(lnk) {
        let _ = std::fs::remove_file(f);
    }
    let _ = std::fs::remove_dir(folder); // empty by design; left alone if it is not
}

pub fn color_of(folder: &Path) -> usize {
    std::fs::read_to_string(beside(folder, "color")).ok().and_then(|t| t.trim().parse().ok()).unwrap_or(0) % PALETTE.len()
}

pub fn set_color(folder: &Path, color: usize) {
    let _ = std::fs::write(beside(folder, "color"), color.to_string());
}

/// Vietnamese and English name, light top, deep bottom, handle.
pub const PALETTE: [(&str, &str, u32, u32, u32); 6] = [
    ("Cam", "Amber", 0xFFC24D, 0xF27A1A, 0x9A5210), ("Xanh dương", "Blue", 0x6CC4FF, 0x1F7AE0, 0x144C8F), ("Xanh lá", "Green", 0x7EE08A, 0x22A04B, 0x14632E),
    ("Hồng", "Pink", 0xFF8FB1, 0xE53D74, 0x8F2045), ("Tím", "Purple", 0xC39BFF, 0x844CE8, 0x502A93), ("Xanh ngọc", "Teal", 0x6FE3D9, 0x14A39A, 0x0C625C),
];

/// A tote bag.
pub fn icon(px: i32, color: usize) -> Result<shell::Pixels> {
    let (_, _, top, bottom, handle) = PALETTE[color];
    ui::offscreen(px, px, px as f32 / 256.0, |p| unsafe {
        let factory = p.dc.GetFactory()?;
        let shape = |closed: bool, draw: &dyn Fn(&ID2D1GeometrySink)| -> Result<ID2D1PathGeometry> {
            let g = factory.CreatePathGeometry()?;
            let s = g.Open()?;
            draw(&s);
            s.EndFigure(if closed { D2D1_FIGURE_END_CLOSED } else { D2D1_FIGURE_END_OPEN });
            s.Close()?;
            Ok(g)
        };
        let at = |x: f32, y: f32| Vector2 { X: x, Y: y };
        let round = D2D1_STROKE_STYLE_PROPERTIES { startCap: D2D1_CAP_STYLE_ROUND, endCap: D2D1_CAP_STYLE_ROUND, miterLimit: 10.0, ..Default::default() };
        let pen = p.dc.CreateSolidColorBrush(&ui::color(0xFF000000 | handle), None)?;
        let arch = shape(false, &|s| {
            s.BeginFigure(at(88.0, 100.0), D2D1_FIGURE_BEGIN_HOLLOW);
            s.AddLine(at(88.0, 72.0));
            s.AddArc(&D2D1_ARC_SEGMENT { point: at(168.0, 72.0), size: D2D_SIZE_F { width: 40.0, height: 40.0 }, rotationAngle: 0.0, sweepDirection: D2D1_SWEEP_DIRECTION_CLOCKWISE, arcSize: D2D1_ARC_SIZE_SMALL });
            s.AddLine(at(168.0, 100.0));
        })?;
        p.dc.DrawGeometry(&arch, &pen, 15.0, &factory.CreateStrokeStyle(&round, None)?);
        let body = shape(true, &|s| {
            let curve = |a: Vector2, b: Vector2| s.AddQuadraticBezier(&D2D1_QUADRATIC_BEZIER_SEGMENT { point1: a, point2: b });
            s.BeginFigure(at(62.0, 84.0), D2D1_FIGURE_BEGIN_FILLED);
            s.AddLine(at(194.0, 84.0));
            curve(at(204.0, 84.0), at(205.0, 94.0));
            s.AddLine(at(218.0, 212.0));
            curve(at(220.0, 232.0), at(200.0, 232.0));
            s.AddLine(at(56.0, 232.0));
            curve(at(36.0, 232.0), at(38.0, 212.0));
            s.AddLine(at(51.0, 94.0));
            curve(at(52.0, 84.0), at(62.0, 84.0));
        })?;
        let stops = [D2D1_GRADIENT_STOP { position: 0.0, color: ui::color(0xFF000000 | top) }, D2D1_GRADIENT_STOP { position: 1.0, color: ui::color(0xFF000000 | bottom) }];
        let stops = p.dc.CreateGradientStopCollection(&stops, D2D1_GAMMA_2_2, D2D1_EXTEND_MODE_CLAMP)?;
        let fill = p.dc.CreateLinearGradientBrush(&D2D1_LINEAR_GRADIENT_BRUSH_PROPERTIES { startPoint: at(0.0, 84.0), endPoint: at(0.0, 232.0) }, None, &stops)?;
        p.dc.FillGeometry(&body, &fill, None);
        // A lighter band under the opening, as wide as the body there.
        p.fill(r(50.5, 88.0, 155.0, 18.0), 0.0, 0x55FFFFFF)?;
        p.fill(r(49.0, 106.0, 158.0, 3.0), 0.0, 0x30000000)?;
        p.fill(r(81.0, 93.0, 14.0, 14.0), 7.0, 0xFF000000 | handle)?;
        p.fill(r(161.0, 93.0, 14.0, 14.0), 7.0, 0xFF000000 | handle)
    })
}
