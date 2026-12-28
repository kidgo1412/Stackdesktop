//! Files kept at the start of their stack: pinned.txt beside the settings, one path a line.
use crate::{bag::same, settings, shell::Item};
use std::{
    cell::RefCell,
    path::{Path, PathBuf},
};

thread_local!(static PINS: RefCell<Option<Vec<PathBuf>>> = const { RefCell::new(None) });

fn file() -> PathBuf {
    settings::dir().join("pinned.txt")
}

fn with<T>(f: impl FnOnce(&mut Vec<PathBuf>) -> T) -> T {
    PINS.with(|p| {
        let mut p = p.borrow_mut();
        f(p.get_or_insert_with(|| std::fs::read_to_string(file()).unwrap_or_default().lines().map(PathBuf::from).collect()))
    })
}

fn save(v: &[PathBuf]) {
    let text: String = v.iter().map(|p| format!("{}\r\n", p.display())).collect();
    let tmp = file().with_extension("tmp");
    if std::fs::create_dir_all(settings::dir()).and_then(|_| std::fs::write(&tmp, text)).is_ok() {
        let _ = std::fs::rename(tmp, file());
    }
}

pub fn has(p: &Path) -> bool {
    with(|v| v.iter().any(|x| same(x, p)))
}

/// Brings the pinned ones to the start; the order stays otherwise.
pub fn first(items: &mut [Item]) {
    for i in items.iter_mut() {
        i.pinned = has(&i.path);
    }
    items.sort_by_key(|i| !i.pinned);
}

pub fn set(paths: &[PathBuf], on: bool) {
    with(|v| {
        // Files deleted since are forgotten here; those on a drive that is away are not.
        v.retain(|x| !paths.iter().any(|p| same(x, p)) && (x.exists() || !x.parent().is_some_and(Path::exists)));
        if on {
            v.extend_from_slice(paths);
        }
        save(v);
    });
    crate::settings_changed();
}

pub fn renamed(from: &Path, to: &Path) {
    with(|v| {
        if let Some(x) = v.iter_mut().find(|x| same(x, from)) {
            *x = to.into();
            save(v);
        }
    });
}
