//! Drag and drop and the clipboard. What a drop does is left to Explorer's own drop targets: move or copy, Ctrl and
//! Shift, dropping on a program or a ZIP, the Recycle Bin.
use crate::{desktop, ghost::Ghost, shell, ui, Hit};
use std::{
    cell::{Cell, RefCell},
    path::PathBuf,
    rc::Rc,
    sync::{atomic::{AtomicBool, Ordering::Relaxed}, Arc},
};
use windows::{
    core::*,
    Win32::{
        Foundation::*,
        System::{Com::*, DataExchange::*, Memory::*, Ole::*, SystemServices::*},
        UI::{Shell::*, WindowsAndMessaging::*},
    },
};

// ---- dragging out ----

#[implement(IDropSource)]
struct Source {
    home: bool, // the files are on the desktop already: letting go over it does nothing
    effect: Rc<Cell<DROPEFFECT>>, // what the window under the mouse would do
    dropped: Rc<Cell<bool>>,
    up: Arc<AtomicBool>, // tells the ghost
}

impl IDropSource_Impl for Source_Impl {
    fn QueryContinueDrag(&self, esc: BOOL, keys: MODIFIERKEYS_FLAGS) -> HRESULT {
        if esc.as_bool() || !keys.contains(MK_LBUTTON) {
            self.up.store(true, Relaxed);
        }
        if esc.as_bool() {
            DRAGDROP_S_CANCEL
        } else if keys.contains(MK_LBUTTON) {
            S_OK
        } else if self.home && desktop::under_mouse() {
            DRAGDROP_S_CANCEL // Explorer would try to move them onto themselves
        } else {
            // Settled here: a finished move is often reported as nothing done.
            self.dropped.set(self.effect.get() != DROPEFFECT_NONE);
            DRAGDROP_S_DROP
        }
    }
    fn GiveFeedback(&self, effect: DROPEFFECT) -> HRESULT {
        self.effect.set(DROPEFFECT(effect.0 & !DROPEFFECT_SCROLL.0));
        if !self.home || !desktop::under_mouse() {
            return DRAGDROP_S_USEDEFAULTCURSORS;
        }
        unsafe { SetCursor(LoadCursorW(None, IDC_ARROW).ok()) };
        S_OK
    }
}

/// Runs until the files are dropped or the drag is given up; icon: size of the icons under the mouse, in pixels.
/// newest: the only icon to show, if not the first three. Gives whether something took the files, and those icons, to be sent home or away.
/// copy: a plain drop copies, Shift moves (out of a bag).
pub fn drag(hwnd: HWND, paths: &[PathBuf], home: bool, copy: bool, icon: f32, newest: Option<PathBuf>) -> Result<(bool, Ghost)> {
    unsafe {
        let data: IDataObject = shell::for_files(paths, &BHID_DataObject)?;
        if copy {
            prefer(&data, DROPEFFECT_COPY | DROPEFFECT_LINK)?;
        }
        let dropped = Rc::new(Cell::new(false));
        let ghost = Ghost::new(newest.as_ref().map_or(paths, std::slice::from_ref), paths.len(), icon, ui::scale(hwnd), if home { crate::settings::get().icon_frame } else { 0 });
        let source: IDropSource = Source { home, up: ghost.1.clone(), effect: Rc::new(Cell::new(DROPEFFECT_NONE)), dropped: dropped.clone() }.into();
        let mut effect = DROPEFFECT_NONE;
        DoDragDrop(&data, &source, DROPEFFECT_COPY | DROPEFFECT_MOVE | DROPEFFECT_LINK, &mut effect).ok()?;
        Ok((dropped.get(), ghost))
    }
}

// ---- dropping on a tile ----

/// What a window does with files over it.
pub struct Hooks {
    /// The item at a screen point, and the file or folder whose drop target is to be asked.
    pub spot: fn(HWND, POINT) -> (Option<Hit>, Option<PathBuf>),
    pub hover: fn(HWND, Option<Hit>, bool),
    pub done: fn(HWND),
    /// Takes the paths themselves where `spot` gives no file: a bag. False: not here.
    pub keep: Option<fn(HWND, Vec<PathBuf>, bool) -> bool>, // true: they are dropped, false: only asking
}

#[implement(IDropTarget)]
struct Target {
    hwnd: HWND,
    hooks: &'static Hooks,
    files: RefCell<Vec<PathBuf>>,
    helper: Option<IDropTargetHelper>, // draws the picture under the mouse over our window
    data: RefCell<Option<IDataObject>>,
    keeping: Cell<Option<fn(HWND, Vec<PathBuf>, bool) -> bool>>,
    on: Cell<Option<Hit>>,
    inner: RefCell<Option<IDropTarget>>, // Explorer's drop target of the file under the mouse
}

pub fn accept_drops(hwnd: HWND, hooks: &'static Hooks) -> Result<IDropTarget> {
    unsafe {
        let helper = CoCreateInstance(&CLSID_DragDropHelper, None, CLSCTX_INPROC_SERVER).ok();
        let t: IDropTarget = Target { hwnd, hooks, files: RefCell::new(vec![]), helper, data: RefCell::new(None), keeping: Cell::new(None), on: Cell::new(None), inner: RefCell::new(None) }.into();
        RegisterDragDrop(hwnd, &t)?;
        Ok(t)
    }
}

impl Target {
    fn leave_inner(&self) {
        let old = self.inner.borrow_mut().take();
        if let Some(t) = old {
            let _ = unsafe { t.DragLeave() };
        }
    }

    /// What dropping here would do, asked of the file under the mouse.
    fn over(&self, keys: MODIFIERKEYS_FLAGS, pt: &POINTL, allowed: DROPEFFECT) -> DROPEFFECT {
        let (hit, path) = (self.hooks.spot)(self.hwnd, POINT { x: pt.x, y: pt.y });
        if path.is_none() {
            if let Some(keep) = self.hooks.keep.filter(|k| k(self.hwnd, self.files.borrow().clone(), false)) {
                self.leave_inner();
                self.on.set(hit);
                self.keeping.set(Some(keep));
                return [DROPEFFECT_LINK, DROPEFFECT_COPY].into_iter().find(|&e| allowed.contains(e)).unwrap_or(DROPEFFECT_NONE);
            }
        }
        self.keeping.set(None);
        // Files already in that folder, or a folder on itself: nothing to do.
        let path = path.filter(|p| !self.files.borrow().iter().any(|f| f == p || f.parent() == Some(p)));
        let mut effect = allowed;
        let answer = if hit != self.on.get() {
            self.leave_inner();
            self.on.set(hit);
            let target = path.and_then(|p| shell::for_files::<IDropTarget>(&[p], &BHID_SFUIObject).ok());
            *self.inner.borrow_mut() = target.clone();
            let data = self.data.borrow().clone();
            match (target, data) {
                (Some(t), Some(d)) => unsafe { t.DragEnter(&d, keys, *pt, &mut effect) },
                _ => Err(E_FAIL.into()),
            }
        } else {
            let target = self.inner.borrow().clone();
            target.map_or(Err(E_FAIL.into()), |t| unsafe { t.DragOver(keys, *pt, &mut effect) })
        };
        if answer.is_err() {
            effect = DROPEFFECT_NONE;
        }
        (self.hooks.hover)(self.hwnd, hit, effect != DROPEFFECT_NONE);
        effect
    }
}

impl IDropTarget_Impl for Target_Impl {
    fn DragEnter(&self, data: Ref<'_, IDataObject>, keys: MODIFIERKEYS_FLAGS, pt: &POINTL, effect: *mut DROPEFFECT) -> Result<()> {
        unsafe {
            *self.data.borrow_mut() = data.cloned();
            *self.files.borrow_mut() = data.as_ref().map(files_of).unwrap_or_default();
            self.on.set(None);
            *effect = self.over(keys, pt, *effect);
            if let (Some(h), Some(d)) = (&self.helper, data.as_ref()) {
                let _ = h.DragEnter(self.hwnd, d, &POINT { x: pt.x, y: pt.y }, *effect);
            }
        }
        Ok(())
    }
    fn DragOver(&self, keys: MODIFIERKEYS_FLAGS, pt: &POINTL, effect: *mut DROPEFFECT) -> Result<()> {
        unsafe {
            *effect = self.over(keys, pt, *effect);
            if let Some(h) = &self.helper {
                let _ = h.DragOver(&POINT { x: pt.x, y: pt.y }, *effect);
            }
        }
        Ok(())
    }
    fn DragLeave(&self) -> Result<()> {
        self.leave_inner();
        self.on.set(None);
        self.data.replace(None);
        (self.hooks.hover)(self.hwnd, None, false);
        if let Some(h) = &self.helper {
            let _ = unsafe { h.DragLeave() };
        }
        Ok(())
    }
    fn Drop(&self, data: Ref<'_, IDataObject>, keys: MODIFIERKEYS_FLAGS, pt: &POINTL, effect: *mut DROPEFFECT) -> Result<()> {
        unsafe {
            if let (Some(h), Some(d)) = (&self.helper, data.as_ref()) {
                let _ = h.Drop(d, &POINT { x: pt.x, y: pt.y }, *effect);
            }
            let target = self.inner.borrow_mut().take();
            self.on.set(None);
            self.data.replace(None);
            let done = match (target, data.as_ref()) {
                (Some(t), Some(d)) => t.Drop(d, keys, *pt, effect),
                _ => {
                    let kept = self.keeping.take().is_some_and(|keep| keep(self.hwnd, self.files.take(), true));
                    *effect = if !kept { DROPEFFECT_NONE } else if (*effect).contains(DROPEFFECT_LINK) { DROPEFFECT_LINK } else { DROPEFFECT_COPY };
                    Ok(())
                }
            };
            (self.hooks.hover)(self.hwnd, None, false);
            (self.hooks.done)(self.hwnd);
            done
        }
    }
}

// ---- clipboard ----

fn preferred() -> FORMATETC {
    let f = unsafe { RegisterClipboardFormatW(CFSTR_PREFERREDDROPEFFECT) };
    FORMATETC { cfFormat: f as u16, ptd: std::ptr::null_mut(), dwAspect: DVASPECT_CONTENT.0, lindex: -1, tymed: TYMED_HGLOBAL.0 as u32 }
}

/// Says on the data what a plain drop or paste should do.
unsafe fn prefer(data: &IDataObject, effect: DROPEFFECT) -> Result<()> {
    let mem = GlobalAlloc(GMEM_MOVEABLE, 4)?;
    *(GlobalLock(mem) as *mut u32) = effect.0;
    let _ = GlobalUnlock(mem);
    let medium = STGMEDIUM { tymed: TYMED_HGLOBAL.0 as u32, u: STGMEDIUM_0 { hGlobal: mem }, pUnkForRelease: std::mem::ManuallyDrop::new(None) };
    data.SetData(&preferred(), &medium, true)
}

/// The files a drag or the clipboard carries.
pub fn files_of(data: &IDataObject) -> Vec<PathBuf> {
    let mut v = Vec::new();
    unsafe {
        let list = FORMATETC { cfFormat: CF_HDROP.0, ..preferred() };
        if let Ok(mut m) = data.GetData(&list) {
            let drop = HDROP(m.u.hGlobal.0);
            for i in 0..DragQueryFileW(drop, u32::MAX, None) {
                let mut b = vec![0u16; DragQueryFileW(drop, i, None) as usize + 1];
                let n = DragQueryFileW(drop, i, Some(&mut b)) as usize;
                v.push(PathBuf::from(String::from_utf16_lossy(&b[..n])));
            }
            ReleaseStgMedium(&mut m);
        }
    }
    v
}

pub fn copy(paths: &[PathBuf], cut: bool) -> Result<()> {
    unsafe {
        let data: IDataObject = shell::for_files(paths, &BHID_DataObject)?;
        prefer(&data, if cut { DROPEFFECT_MOVE } else { DROPEFFECT_COPY | DROPEFFECT_LINK })?;
        OleSetClipboard(&data)?;
        OleFlushClipboard() // stays after we are gone
    }
}

/// Files on the clipboard waiting to be moved: drawn faded.
pub fn cut_files() -> Vec<PathBuf> {
    unsafe {
        let v = Vec::new();
        if IsClipboardFormatAvailable(CF_HDROP.0 as u32).is_err() {
            return v;
        }
        let Ok(data) = OleGetClipboard() else { return v };
        let Ok(mut m) = data.GetData(&preferred()) else { return v };
        let p = GlobalLock(m.u.hGlobal) as *const u32;
        let cut = !p.is_null() && *p & DROPEFFECT_MOVE.0 != 0;
        let _ = GlobalUnlock(m.u.hGlobal);
        ReleaseStgMedium(&mut m);
        if cut { files_of(&data) } else { v }
    }
}

pub fn clear_clipboard() {
    let _ = unsafe { OleSetClipboard(None) };
}
