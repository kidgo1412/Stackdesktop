//! The shortcuts of taskbar stacks. Windows lets only the user pin, so a shortcut is made and shown in Explorer.
//! A pinned button runs DesktopStacksOpen.exe --folder "<path>", which hands the path to this program (taskbar.rs).
use crate::{bag, settings, shell::{self, Pixels}};
use std::path::{Path, PathBuf};
use windows::{
    core::*,
    Win32::{
        Foundation::*,
        System::{Com::{StructuredStorage::*, *}, Variant::VT_LPWSTR},
        UI::Shell::{PropertiesSystem::*, *},
    },
};

pub fn dir() -> PathBuf {
    settings::dir().join("Taskbar")
}

#[derive(Clone)]
pub struct Link {
    pub name: String, // also of the taskbar button
    pub lnk: PathBuf,
    pub folder: PathBuf,
}

fn open(lnk: &Path) -> Result<IShellLinkW> {
    unsafe {
        let link: IShellLinkW = CoCreateInstance(&ShellLink, None, CLSCTX_INPROC_SERVER)?;
        link.cast::<IPersistFile>()?.Load(&HSTRING::from(lnk), STGM_READ)?;
        Ok(link)
    }
}

/// Every taskbar stack and bag that has a shortcut and whose folder exists.
pub fn all() -> Vec<Link> {
    let mut v = Vec::new();
    for e in std::fs::read_dir(dir()).into_iter().flatten().flatten() {
        let lnk = e.path();
        if lnk.extension().is_none_or(|x| x != "lnk") {
            continue;
        }
        let mut b = [0u16; 1024];
        if open(&lnk).and_then(|l| unsafe { l.GetArguments(&mut b) }).is_err() {
            continue;
        }
        let args = String::from_utf16_lossy(&b[..b.iter().position(|&c| c == 0).unwrap_or(b.len())]);
        let Some((_, rest)) = args.split_once('"') else { continue };
        let folder = whole(rest.trim_end_matches('"'));
        if folder.is_dir() {
            v.push(Link { name: lnk.file_stem().unwrap_or_default().to_string_lossy().into_owned(), lnk, folder });
        }
    }
    v
}

/// "C:" is a drive's current folder: its root is meant.
pub fn whole(folder: &str) -> PathBuf {
    let f = folder.trim().trim_matches('"');
    PathBuf::from(if f.ends_with(':') { format!("{f}\\") } else { f.to_string() })
}

/// The same for the same folder on every run (as the WPF version).
fn id(folder: &Path) -> String {
    let h = folder.to_string_lossy().to_lowercase().encode_utf16().fold(2166136261u32, |h, c| (h ^ c as u32).wrapping_mul(16777619));
    format!("{h:08x}")
}

/// One 256 px picture as an .ico.
fn write_icon(p: &Pixels, to: &Path) -> Result<()> {
    const N: usize = 256;
    let mut b = Vec::with_capacity(N * N * 4 + 9000);
    let bytes = 40 + N * N * 4 + N * N / 8;
    b.extend([0, 0, 1, 0, 1, 0, 0, 0, 0, 0, 1, 0, 32, 0]);
    b.extend((bytes as u32).to_le_bytes());
    b.extend(22u32.to_le_bytes());
    b.extend(40u32.to_le_bytes());
    b.extend((N as u32).to_le_bytes());
    b.extend((2 * N as u32).to_le_bytes()); // picture and mask
    b.extend([1, 0, 32, 0]);
    b.extend([0; 24]);
    // Centred; bottom row first; colours not multiplied with the opacity.
    let (w, h) = (p.w as usize, p.h as usize);
    let (left, top) = (N.saturating_sub(w) / 2, N.saturating_sub(h) / 2);
    for y in (0..N).rev() {
        for x in 0..N {
            let inside = x >= left && x - left < w && y >= top && y - top < h;
            let c = if inside { let i = ((y - top) * w + x - left) * 4; [p.bits[i], p.bits[i + 1], p.bits[i + 2], p.bits[i + 3]] } else { [0; 4] };
            let a = c[3] as u32;
            b.extend([0, 1, 2].map(|i| if a == 0 { 0 } else { (c[i] as u32 * 255 / a).min(255) as u8 }));
            b.push(c[3]);
        }
    }
    b.extend(vec![0; N * N / 8]);
    Ok(std::fs::write(to, b)?)
}

fn set_app_id(link: &IShellLinkW, name: &str) -> Result<()> {
    // The app id must be a VT_LPWSTR; the crate has no maker for one.
    #[repr(C)]
    struct Raw(u16, [u16; 3], *const u16, usize);
    const { assert!(size_of::<Raw>() == size_of::<PROPVARIANT>()) };
    let text = HSTRING::from(name);
    let raw = Raw(VT_LPWSTR.0, [0; 3], text.as_ptr(), 0);
    let key = PROPERTYKEY { fmtid: GUID::from_u128(0x9F4C2855_9F79_4B39_A8D0_E1D42DE1D5F3), pid: 5 };
    unsafe {
        let store: IPropertyStore = link.cast()?;
        store.SetValue(&key, &raw as *const Raw as *const PROPVARIANT)?; // copied; ours is not freed
        store.Commit()
    }
}

/// Writes "<name>.lnk" with its icon (none: the folder's own) and shows it in Explorer.
pub fn make(folder: &Path, name: &str, icon: Option<Pixels>) -> Result<PathBuf> {
    std::fs::create_dir_all(dir())?;
    let id = id(folder);
    let mine = |l: &Path| open(l).is_ok() && all().iter().any(|x| x.lnk == l && bag::same(&x.folder, folder));
    let mut lnk = dir().join(format!("{name}.lnk"));
    if lnk.exists() && !mine(&lnk) {
        // Another folder of this name has it.
        let parent = folder.parent().and_then(|p| p.file_name()).map_or(id.clone(), |n| n.to_string_lossy().into_owned());
        lnk = dir().join(format!("{name} ({parent}).lnk"));
    }
    let ico = new_icon(&lnk, folder, icon, folder)?;
    unsafe {
        let link: IShellLinkW = CoCreateInstance(&ShellLink, None, CLSCTX_INPROC_SERVER)?;
        let exe = std::env::current_exe()?;
        let launcher = exe.with_file_name("DesktopStacksOpen.exe");
        link.SetPath(&HSTRING::from(if launcher.exists() { launcher } else { exe }.as_path()))?;
        let plain = folder.to_string_lossy().trim_end_matches('\\').to_string(); // no \ before the closing quote
        link.SetArguments(&HSTRING::from(format!("--folder \"{plain}\"")))?;
        link.SetDescription(&HSTRING::from(folder))?;
        link.SetIconLocation(&HSTRING::from(ico.as_path()), 0)?;
        // Without an id of its own Windows takes all these shortcuts for one program: one pin only.
        set_app_id(&link, &format!("DesktopStacks.Folder.{id}"))?;
        link.cast::<IPersistFile>()?.Save(&HSTRING::from(lnk.as_path()), true)?;
    }
    shell::show_in_folder(&lnk);
    crate::taskbar::reload();
    Ok(lnk)
}

fn new_icon(lnk: &Path, folder: &Path, icon: Option<Pixels>, source: &Path) -> Result<PathBuf> {
    // A new file name each time: the taskbar keeps old icons by name.
    let ico = dir().join(format!("{} {} {}.ico", lnk.file_stem().unwrap_or_default().to_string_lossy(), id(folder), shell::now()));
    let p = match icon {
        Some(p) => p,
        None => unsafe { shell::icon(source, 256) }.ok_or(Error::new(E_FAIL, settings::l("Không đọc được icon từ file này.", "Could not read an icon from this file.")))?,
    };
    write_icon(&p, &ico)?;
    Ok(ico)
}

/// Another icon for a shortcut and its pinned copy: a picture, .ico or program, or none for the folder's own.
pub fn change_icon(l: &Link, source: Option<&Path>, icon: Option<Pixels>) -> Result<()> {
    let ico = new_icon(&l.lnk, &l.folder, icon, source.unwrap_or(&l.folder))?;
    let pinned = PathBuf::from(std::env::var_os("APPDATA").unwrap_or_default())
        .join("Microsoft\\Internet Explorer\\Quick Launch\\User Pinned\\TaskBar").join(l.lnk.file_name().unwrap_or_default());
    // The pinned copy belongs to this shortcut only if both open the same folder.
    let args = |p: &Path| -> Option<Vec<u16>> {
        let mut b = [0u16; 1024];
        unsafe { open(p).ok()?.GetArguments(&mut b) }.ok()?;
        Some(b.to_vec())
    };
    for target in [&l.lnk, &pinned] {
        if !target.exists() || args(target) != args(&l.lnk) {
            continue;
        }
        unsafe {
            let link = open(target)?;
            link.SetIconLocation(&HSTRING::from(ico.as_path()), 0)?;
            let name = HSTRING::from(target.as_path());
            link.cast::<IPersistFile>()?.Save(&name, true)?;
            SHChangeNotify(SHCNE_UPDATEITEM, SHCNF_PATHW, Some(name.as_ptr() as _), None);
        }
    }
    let start = format!("{} {}", l.lnk.file_stem().unwrap_or_default().to_string_lossy(), id(&l.folder));
    for e in std::fs::read_dir(dir())?.flatten() {
        let n = e.file_name().to_string_lossy().into_owned();
        if n.starts_with(&start) && n.ends_with(".ico") && e.path() != ico {
            let _ = std::fs::remove_file(e.path());
        }
    }
    unsafe { SHChangeNotify(SHCNE_ASSOCCHANGED, SHCNF_IDLIST, None, None) };
    Ok(())
}
