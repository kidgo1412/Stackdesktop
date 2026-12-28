//! Drawing (Direct2D) and motion (DirectComposition) of the tiles.
use crate::{settings::Settings, shell::Pixels};
use std::time::Instant;
use windows::{
    core::*,
    Win32::{
        Foundation::*,
        Graphics::{
            Direct2D::{Common::*, *},
            Direct3D::*,
            Direct3D11::*,
            DirectComposition::*,
            DirectWrite::*,
            Dxgi::{Common::*, *},
        },
    },
};
use windows_numerics::{Matrix3x2, Vector2};

/// Sizes in pixels and the looks of a tile, from the user's settings. The same measures as the WPF version.
pub struct Look {
    pub scale: f32,
    pub icon: f32,
    pub pad: f32,
    pub tile_w: f32,
    pub tile_h: f32,
    pub cell_w: f32,
    pub cell_h: f32,
    pub icon_at: (f32, f32),
    pub label: (f32, f32, f32, f32), // place, width, height
    pub anim: f32,                   // seconds
    right: bool,                     // the name beside the icon, not under it
    font: (HSTRING, f32),
    shadow: (f32, f32), // of the name: blur, strength
    badge: u32,
}

impl Look {
    pub fn new(scale: f32, s: &Settings) -> Look {
        let r = |v: f32| (v * scale).round();
        let (icon, font, gap) = (s.icon_size as f32, s.font_size as f32, s.spacing as f32);
        let base = if s.text_right { icon + 170.0 } else { icon + 44.0 + (font - 12.0) * 3.0 };
        let two = (font * 2.8).ceil(); // lines of the name
        let w = base - 8.0;
        let h = if s.text_right { icon.max(two) + 18.0 } else { icon + 26.0 + two };
        let (icon_at, label) = if s.text_right {
            ((8.0, (h - icon) / 2.0), (icon + 24.0, (h - icon.max(two)) / 2.0, w - icon - 28.0, icon.max(two)))
        } else {
            (((w - icon) / 2.0, 12.0), (4.0, icon + 16.0, w - 8.0, two + 2.0))
        };
        Look {
            scale, icon: r(icon), pad: r(16.0), tile_w: r(w), tile_h: r(h), cell_w: r(base + gap), cell_h: r(h + gap),
            icon_at: (r(icon_at.0), r(icon_at.1)),
            label: (r(label.0), r(label.1), r(label.2), r(label.3)),
            anim: s.anim_ms as f32 / 1000.0,
            right: s.text_right,
            font: (HSTRING::from(if s.text_font.is_empty() { "Segoe UI" } else { &s.text_font }), font),
            shadow: (s.shadow_blur as f32, s.shadow_level as f32 / 100.0),
            badge: s.badge(),
        }
    }
}

/// Size of an edge arrow, unscaled.
pub const ARROW: (f32, f32) = (28.0, 56.0);

#[derive(Clone, Copy)]
pub struct Anim {
    from: f32,
    pub to: f32,
    start: Option<Instant>,
    len: f32,
}

impl Anim {
    fn still(v: f32) -> Anim {
        Anim { from: v, to: v, start: None, len: 0.25 }
    }
    /// Value now, so an interrupted move goes on from where the tile is.
    fn now(&self) -> f32 {
        let u = self.start.map_or(1.0, |s| (s.elapsed().as_secs_f32() / self.len).min(1.0));
        self.from + (self.to - self.from) * (1.0 - (1.0 - u).powi(4))
    }
}

#[derive(Clone, Copy, PartialEq)]
pub enum Mark {
    None,
    Hover,
    Selected,
}

pub struct Tile {
    visual: IDCompositionVisual2, // its own content is the highlight, behind the face
    face: IDCompositionVisual2,
    full: Option<IDCompositionVisual2>, // a larger highlight with the whole name, behind the face
    mark: Mark,
    fresh: bool, // not placed yet
    dim: f32,    // opacity while shown: less when cut or being dragged
    effect: IDCompositionEffectGroup,
    zoom: IDCompositionScaleTransform,
    closed: Option<IDCompositionSurface>,
    opened: Option<IDCompositionSurface>,
    pub x: Anim,
    pub y: Anim,
    alpha: Anim,
    size: Anim,
    pub shown: bool,
}

impl Tile {
    pub fn swollen(&self) -> bool {
        self.size.to > 1.0
    }
    pub fn pos(&self) -> (f32, f32) {
        (self.x.now(), self.y.now())
    }
}

pub struct Gfx {
    d3d: ID3D11Device,
    pen: ID2D1DeviceContext, // records the drawing; the surfaces have their own context
    pub dcomp: IDCompositionDesktopDevice,
    _target: IDCompositionTarget,
    files: IDCompositionVisual2,  // layer of the files, behind the stacks they fly out of
    stacks: IDCompositionVisual2,
    band: IDCompositionVisual2, // selection rectangle: a fill and four edges
    band_parts: Vec<IDCompositionVisual2>,
    marks: [IDCompositionSurface; 2],
    arrows: [IDCompositionVisual2; 2], // more columns that way
    fonts: Fonts,
    pub dwrite: IDWriteFactory,
    pub anim: f32,
}

struct Fonts {
    text: IDWriteTextFormat,
    small: IDWriteTextFormat,
    symbol: IDWriteTextFormat,
    pin: IDWriteTextFormat,
}

fn rgba(r: f32, g: f32, b: f32, a: f32) -> D2D1_COLOR_F {
    D2D1_COLOR_F { r, g, b, a }
}

impl Fonts {
    fn new(dwrite: &IDWriteFactory, look: &Look) -> Result<Fonts> {
        unsafe {
            let format = |font: PCWSTR, weight, size: f32| {
                dwrite.CreateTextFormat(font, None, weight, DWRITE_FONT_STYLE_NORMAL, DWRITE_FONT_STRETCH_NORMAL, size * look.scale, w!(""))
            };
            let text = format(PCWSTR(look.font.0.as_ptr()), DWRITE_FONT_WEIGHT_NORMAL, look.font.1)?;
            if look.right {
                text.SetParagraphAlignment(DWRITE_PARAGRAPH_ALIGNMENT_CENTER)?;
            } else {
                text.SetTextAlignment(DWRITE_TEXT_ALIGNMENT_CENTER)?;
            }
            let dots = dwrite.CreateEllipsisTrimmingSign(&text)?;
            text.SetTrimming(&DWRITE_TRIMMING { granularity: DWRITE_TRIMMING_GRANULARITY_CHARACTER, ..Default::default() }, &dots)?;
            let small = format(w!("Segoe UI"), DWRITE_FONT_WEIGHT_SEMI_BOLD, 11.0)?;
            let symbol = format(w!("Segoe Fluent Icons"), DWRITE_FONT_WEIGHT_NORMAL, look.icon / look.scale * 0.42)?;
            let pin = format(w!("Segoe Fluent Icons"), DWRITE_FONT_WEIGHT_NORMAL, 9.0)?;
            for f in [&small, &symbol, &pin] {
                f.SetTextAlignment(DWRITE_TEXT_ALIGNMENT_CENTER)?;
                f.SetParagraphAlignment(DWRITE_PARAGRAPH_ALIGNMENT_CENTER)?;
            }
            Ok(Fonts { text, small, symbol, pin })
        }
    }
}

/// A small surface of one colour, to be stretched.
fn solid(dcomp: &IDCompositionDesktopDevice, c: D2D1_COLOR_F) -> Result<IDCompositionSurface> {
    unsafe {
        let s = dcomp.CreateSurface(8, 8, DXGI_FORMAT_B8G8R8A8_UNORM, DXGI_ALPHA_MODE_PREMULTIPLIED)?;
        let dc: ID2D1DeviceContext = s.BeginDraw(None, &mut POINT::default())?;
        dc.Clear(Some(&c));
        s.EndDraw()?;
        Ok(s)
    }
}

/// Highlight behind a tile.
fn mark(dcomp: &IDCompositionDesktopDevice, look: &Look, strength: f32) -> Result<IDCompositionSurface> {
    unsafe {
        let s = dcomp.CreateSurface(look.tile_w as u32, look.tile_h as u32, DXGI_FORMAT_B8G8R8A8_UNORM, DXGI_ALPHA_MODE_PREMULTIPLIED)?;
        let mut at = POINT::default();
        let dc: ID2D1DeviceContext = s.BeginDraw(None, &mut at)?;
        dc.SetTransform(&Matrix3x2::translation(at.x as f32, at.y as f32));
        dc.Clear(Some(&rgba(0.0, 0.0, 0.0, 0.0)));
        let rect = D2D_RECT_F { left: 0.0, top: 0.0, right: look.tile_w, bottom: look.tile_h };
        let shape = D2D1_ROUNDED_RECT { rect, radiusX: 6.0 * look.scale, radiusY: 6.0 * look.scale };
        dc.FillRoundedRectangle(&shape, &dc.CreateSolidColorBrush(&rgba(1.0, 1.0, 1.0, strength), None)?);
        s.EndDraw()?;
        Ok(s)
    }
}

fn stretch(v: &IDCompositionVisual2, x: f32, y: f32, w: f32, h: f32) -> Result<()> {
    unsafe {
        v.SetOffsetX2(x)?;
        v.SetOffsetY2(y)?;
        v.SetTransform2(&Matrix3x2::scale(w / 8.0, h / 8.0))
    }
}

impl Gfx {
    pub fn new(hwnd: HWND, look: &Look, gpu: bool, backdrop: Option<(f32, f32)>) -> Result<Gfx> {
        unsafe {
            let mut d3d = None;
            // Each tile is drawn once; the movement is the compositor's work, so the processor is fast enough here.
            let kind = if gpu { D3D_DRIVER_TYPE_HARDWARE } else { D3D_DRIVER_TYPE_WARP };
            let flags = D3D11_CREATE_DEVICE_BGRA_SUPPORT | D3D11_CREATE_DEVICE_SINGLETHREADED;
            D3D11CreateDevice(None, kind, HMODULE::default(), flags, None, D3D11_SDK_VERSION, Some(&mut d3d), None, None)?;
            let d3d: ID3D11Device = d3d.unwrap();
            let d2d = D2D1CreateDevice(&d3d.cast::<IDXGIDevice>()?, None)?;
            let pen = d2d.CreateDeviceContext(D2D1_DEVICE_CONTEXT_OPTIONS_NONE)?;
            let dcomp: IDCompositionDesktopDevice = DCompositionCreateDevice2(&d2d)?;
            let target = dcomp.CreateTargetForHwnd(hwnd, false)?;
            let root = dcomp.CreateVisual()?;
            target.SetRoot(&root)?;
            if let Some((w, h)) = backdrop {
                // One small dark surface stretched over the window.
                let v = dcomp.CreateVisual()?;
                v.SetContent(&solid(&dcomp, rgba(0.10, 0.16, 0.24, 1.0))?)?;
                stretch(&v, 0.0, 0.0, w, h)?;
                root.AddVisual(&v, false, None)?;
            }

            let dwrite: IDWriteFactory = DWriteCreateFactory(DWRITE_FACTORY_TYPE_SHARED)?;
            let layer = || -> Result<IDCompositionVisual2> {
                let v = dcomp.CreateVisual()?;
                root.AddVisual(&v, false, None)?;
                Ok(v)
            };
            let (files, stacks, band) = (layer()?, layer()?, layer()?);
            let (fill, edge) = (solid(&dcomp, rgba(1.0, 1.0, 1.0, 0.18))?, solid(&dcomp, rgba(1.0, 1.0, 1.0, 0.78))?);
            let mut band_parts = Vec::new();
            for i in 0..5 {
                let v = dcomp.CreateVisual()?;
                v.SetContent(if i == 0 { &fill } else { &edge })?;
                band_parts.push(v);
            }
            let marks = [mark(&dcomp, look, 0.16)?, mark(&dcomp, look, 0.31)?];
            let fonts = Fonts::new(&dwrite, look)?;
            let arrows = [layer()?, layer()?];
            Ok(Gfx { d3d, pen, dcomp, _target: target, files, stacks, band, band_parts, marks, arrows, fonts, dwrite, anim: look.anim })
        }
    }

    pub fn commit(&self) -> Result<()> {
        unsafe { self.dcomp.Commit() }
    }

    /// Hands back driver memory kept from drawing the tiles.
    pub fn trim(&self) {
        unsafe {
            if let Ok(d) = self.pen.GetDevice() {
                d.ClearResources(0);
            }
            if let Ok(d) = self.d3d.cast::<IDXGIDevice3>() {
                d.Trim();
            }
        }
    }

    /// Another display scale or look: every tile must be made again.
    pub fn rescale(&mut self, look: &Look) -> Result<()> {
        self.anim = look.anim;
        self.fonts = Fonts::new(&self.dwrite, look)?;
        self.marks = [mark(&self.dcomp, look, 0.16)?, mark(&self.dcomp, look, 0.31)?];
        Ok(())
    }

    /// Edge arrow i (0 more, 1 back) at this place, or none.
    pub fn arrow(&self, look: &Look, i: usize, at: Option<(f32, f32, &str)>) -> Result<()> {
        let v = &self.arrows[i];
        let Some((x, y, glyph)) = at else { return unsafe { v.SetContent(None) } };
        let k = look.scale;
        unsafe {
            let s = self.dcomp.CreateSurface((ARROW.0 * k) as u32, (ARROW.1 * k) as u32, DXGI_FORMAT_B8G8R8A8_UNORM, DXGI_ALPHA_MODE_PREMULTIPLIED)?;
            let mut at = POINT::default();
            let dc: ID2D1DeviceContext = s.BeginDraw(None, &mut at)?;
            dc.SetTransform(&Matrix3x2::translation(at.x as f32, at.y as f32));
            dc.Clear(Some(&rgba(0.0, 0.0, 0.0, 0.0)));
            let rect = D2D_RECT_F { left: 0.0, top: 0.0, right: ARROW.0 * k, bottom: ARROW.1 * k };
            dc.FillRoundedRectangle(&D2D1_ROUNDED_RECT { rect, radiusX: 8.0 * k, radiusY: 8.0 * k }, &dc.CreateSolidColorBrush(&rgba(0.125, 0.125, 0.125, 0.67), None)?);
            dc.SetTextAntialiasMode(D2D1_TEXT_ANTIALIAS_MODE_GRAYSCALE);
            let wide: Vec<u16> = glyph.encode_utf16().collect();
            dc.DrawText(&wide, &self.fonts.symbol, &rect, &dc.CreateSolidColorBrush(&rgba(1.0, 1.0, 1.0, 1.0), None)?, D2D1_DRAW_TEXT_OPTIONS_NONE, DWRITE_MEASURING_MODE_NATURAL);
            s.EndDraw()?;
            v.SetOffsetX2(x)?;
            v.SetOffsetY2(y)?;
            v.SetContent(&s)
        }
    }

    /// Where the whole name goes when a tile at (x, y) is too small for it. None: it fits.
    pub fn full_name(&self, look: &Look, name: &str, (x, y): (f32, f32), window: (f32, f32)) -> Result<Option<crate::ui::R>> {
        let (lx, ly, lw, lh) = look.label;
        let wide: Vec<u16> = name.encode_utf16().collect();
        let high = |w: f32| -> Result<f32> {
            unsafe {
                let mut m = DWRITE_TEXT_METRICS::default();
                self.dwrite.CreateTextLayout(&wide, &self.fonts.text, w, 10000.0)?.GetMetrics(&mut m)?;
                Ok(m.height.ceil())
            }
        };
        if high(lw)? <= lh {
            return Ok(None);
        }
        let (step, edge) = (8.0 * look.scale, 12.0 * look.scale);
        let (most, room) = if look.right {
            (window.0 - x - lx - edge, lh) // as many lines as before, only longer
        } else {
            (window.0 - 2.0 * edge, window.1 - y - ly - edge) // wider only where the screen ends below
        };
        let mut w = lw;
        while w < most && high(w)? > room {
            w = (w + step).min(most);
        }
        let h = high(w)?.max(if look.right { lh } else { 0.0 });
        let left = if look.right { x + lx } else { (x + lx + (lw - w) / 2.0).min(window.0 - w - edge).max(edge.min(x + lx)) };
        Ok(Some(crate::ui::r(left, y + ly, w, h)))
    }

    /// The tile's highlight grows to `all` and holds the whole name at `text` (both in the window), or is as usual again.
    pub fn show_full(&self, look: &Look, t: &mut Tile, name: Option<(&str, crate::ui::R, crate::ui::R)>) -> Result<()> {
        unsafe {
            if let Some(v) = t.full.take() {
                t.visual.RemoveVisual(&v)?;
            }
            let Some((name, text, all)) = name else {
                return t.face.SetClip2(&D2D_RECT_F { left: 0.0, top: 0.0, right: look.tile_w, bottom: look.tile_h });
            };
            // The short name is cut off the face; the icon stays.
            let (lx, ly, ..) = look.label;
            let (right, bottom) = if look.right { (lx, look.tile_h) } else { (look.tile_w, ly) };
            t.face.SetClip2(&D2D_RECT_F { left: 0.0, top: 0.0, right, bottom })?;
            let ground = self.record(|dc| {
                let rect = D2D_RECT_F { left: 0.0, top: 0.0, right: all.w, bottom: all.h };
                let shape = D2D1_ROUNDED_RECT { rect, radiusX: 6.0 * look.scale, radiusY: 6.0 * look.scale };
                dc.FillRoundedRectangle(&shape, &dc.CreateSolidColorBrush(&rgba(1.0, 1.0, 1.0, 0.31), None)?);
                Ok(())
            })?;
            let name = self.name(look, name, (text.x - all.x, text.y - all.y, text.w, text.h + 1.0))?;
            let v = self.dcomp.CreateVisual()?;
            v.SetContent(&self.surface(look, (all.w, all.h), &[(ground, None), name])?)?;
            v.SetOffsetX2(all.x - t.x.to)?;
            v.SetOffsetY2(all.y - t.y.to)?;
            t.visual.AddVisual(&v, false, &t.face)?;
            t.full = Some(v);
            // Over the other files.
            self.files.RemoveVisual(&t.visual)?;
            self.files.AddVisual(&t.visual, true, None)
        }
    }

    /// Selection rectangle (left, top, right, bottom), or none.
    pub fn show_band(&self, r: Option<(f32, f32, f32, f32)>) -> Result<()> {
        unsafe {
            self.band.RemoveAllVisuals()?;
            if let Some((l, t, r, b)) = r {
                let (w, h) = (r - l, b - t);
                for (v, (x, y, w, h)) in self.band_parts.iter().zip([(l, t, w, h), (l, t, w, 1.0), (l, b - 1.0, w, 1.0), (l, t, 1.0, h), (r - 1.0, t, 1.0, h)]) {
                    stretch(v, x, y, w, h)?;
                    self.band.AddVisual(v, false, None)?;
                }
            }
        }
        self.commit()
    }

    pub fn mark(&self, t: &mut Tile, m: Mark) -> Result<()> {
        if t.mark != m {
            t.mark = m;
            unsafe {
                match m {
                    Mark::None => t.visual.SetContent(None)?,
                    Mark::Hover => t.visual.SetContent(&self.marks[0])?,
                    Mark::Selected => t.visual.SetContent(&self.marks[1])?,
                }
            }
        }
        Ok(())
    }

    pub fn remove(&self, t: &Tile, stack: bool) -> Result<()> {
        unsafe { if stack { &self.stacks } else { &self.files }.RemoveVisual(&t.visual) }
    }

    pub fn tile(&self, look: &Look, stack: bool) -> Result<Tile> {
        unsafe {
            let visual = self.dcomp.CreateVisual()?;
            let effect = self.dcomp.CreateEffectGroup()?;
            let zoom = self.dcomp.CreateScaleTransform()?;
            zoom.SetCenterX2(look.tile_w / 2.0)?;
            zoom.SetCenterY2(look.tile_h / 2.0)?;
            effect.SetOpacity2(0.0)?;
            visual.SetEffect(&effect)?;
            visual.SetTransform(&zoom)?;
            let face = self.dcomp.CreateVisual()?;
            visual.AddVisual(&face, false, None)?;
            if stack { &self.stacks } else { &self.files }.AddVisual(&visual, false, None)?;
            Ok(Tile { visual, face, full: None, mark: Mark::None, fresh: true, dim: 1.0, effect, zoom, closed: None, opened: None, x: Anim::still(0.0), y: Anim::still(0.0), alpha: Anim::still(0.0), size: Anim::still(1.0), shown: false })
        }
    }

    /// Slides a tile to p, fading and zooming it when it appears or goes away. start: where a new tile flies out from.
    pub fn place(&self, t: &mut Tile, p: (f32, f32), shown: bool, animate: bool, start: Option<(f32, f32)>) -> Result<()> {
        if let Some(s) = start.or(t.fresh.then_some(p)) {
            (t.x, t.y) = (Anim::still(s.0), Anim::still(s.1));
        }
        t.fresh = false;
        t.shown = shown;
        let (alpha, size) = if shown { (t.dim, 1.0) } else { (0.0, 0.6) };
        unsafe {
            if let Some(a) = self.go(&mut t.x, p.0, animate)? { t.visual.SetOffsetX(&a)? } else { t.visual.SetOffsetX2(t.x.to)? }
            if let Some(a) = self.go(&mut t.y, p.1, animate)? { t.visual.SetOffsetY(&a)? } else { t.visual.SetOffsetY2(t.y.to)? }
            if let Some(a) = self.go(&mut t.alpha, alpha, animate)? { t.effect.SetOpacity(&a)? } else { t.effect.SetOpacity2(alpha)? }
        }
        self.zoom(t, size, animate)
    }

    pub fn zoom(&self, t: &mut Tile, size: f32, animate: bool) -> Result<()> {
        unsafe {
            if let Some(a) = self.go(&mut t.size, size, animate)? {
                t.zoom.SetScaleX(&a)?;
                t.zoom.SetScaleY(&a)
            } else {
                t.zoom.SetScaleX2(size)?;
                t.zoom.SetScaleY2(size)
            }
        }
    }

    pub fn dim(&self, t: &mut Tile, dim: f32) -> Result<()> {
        if t.dim == dim {
            return Ok(());
        }
        t.dim = dim;
        if t.shown {
            unsafe {
                if let Some(a) = self.go(&mut t.alpha, dim, true)? { t.effect.SetOpacity(&a)? } else { t.effect.SetOpacity2(dim)? }
            }
        }
        Ok(())
    }

    /// Quartic ease-out as eight cubic pieces, played by Windows.
    fn go(&self, a: &mut Anim, to: f32, animate: bool) -> Result<Option<IDCompositionAnimation>> {
        let from = a.now();
        if !animate || (from - to).abs() < 0.001 {
            *a = Anim::still(to);
            return Ok(None);
        }
        let len = self.anim;
        *a = Anim { from, to, start: Some(Instant::now()), len };
        const N: usize = 8;
        let h = len / N as f32;
        let value = |u: f32| from + (to - from) * (1.0 - (1.0 - u).powi(4));
        let speed = |u: f32| (to - from) * 4.0 * (1.0 - u).powi(3) / len;
        unsafe {
            let c = self.dcomp.CreateAnimation()?;
            for i in 0..N {
                let (u0, u1) = (i as f32 / N as f32, (i + 1) as f32 / N as f32);
                let (v0, d0, d1, dv) = (value(u0), speed(u0), speed(u1), (value(u1) - value(u0)) / h);
                c.AddCubic((i as f32 * h) as f64, v0, d0, (3.0 * dv - 2.0 * d0 - d1) / h, (d0 + d1 - 2.0 * dv) / (h * h))?;
            }
            c.End(len as f64, to)?;
            Ok(Some(c))
        }
    }

    pub fn show_open(&self, t: &Tile, open: bool) -> Result<()> {
        match if open { &t.opened } else { &t.closed } {
            Some(s) => unsafe { t.face.SetContent(s) },
            None => Ok(()), // not drawn yet
        }
    }

    // ---- drawing ----

    fn record(&self, f: impl FnOnce(&ID2D1DeviceContext) -> Result<()>) -> Result<ID2D1CommandList> {
        unsafe {
            let list = self.pen.CreateCommandList()?;
            self.pen.SetTarget(&list);
            self.pen.BeginDraw();
            let res = f(&self.pen);
            self.pen.SetTransform(&Matrix3x2::identity());
            self.pen.EndDraw(None, None)?;
            self.pen.SetTarget(None);
            res?;
            list.Close()?;
            Ok(list)
        }
    }

    /// Draws layers with their shadow (blur, drop, strength) into a new surface.
    fn surface(&self, look: &Look, (w, h): (f32, f32), layers: &[(ID2D1CommandList, Option<(f32, f32, f32)>)]) -> Result<IDCompositionSurface> {
        unsafe {
            let s = self.dcomp.CreateSurface(w.ceil() as u32, h.ceil() as u32, DXGI_FORMAT_B8G8R8A8_UNORM, DXGI_ALPHA_MODE_PREMULTIPLIED)?;
            let mut at = POINT::default();
            let dc: ID2D1DeviceContext = s.BeginDraw(None, &mut at)?;
            dc.SetTransform(&Matrix3x2::translation(at.x as f32, at.y as f32));
            dc.Clear(Some(&rgba(0.0, 0.0, 0.0, 0.0)));
            for (list, shadow) in layers {
                if let Some((blur, drop, strength)) = shadow {
                    let e = dc.CreateEffect(&CLSID_D2D1Shadow)?;
                    e.SetInput(0, list, true);
                    e.SetValue(D2D1_SHADOW_PROP_BLUR_STANDARD_DEVIATION.0 as u32, D2D1_PROPERTY_TYPE_FLOAT, &(blur * look.scale / 3.0).to_ne_bytes())?;
                    let color: Vec<u8> = [0.0, 0.0, 0.0, *strength].iter().flat_map(|v: &f32| v.to_ne_bytes()).collect();
                    e.SetValue(D2D1_SHADOW_PROP_COLOR.0 as u32, D2D1_PROPERTY_TYPE_VECTOR4, &color)?;
                    let by = Vector2 { X: 0.0, Y: drop * look.scale };
                    dc.DrawImage(&e.GetOutput()?, Some(&by), None, D2D1_INTERPOLATION_MODE_LINEAR, D2D1_COMPOSITE_MODE_SOURCE_OVER);
                }
                dc.DrawImage(list, None, None, D2D1_INTERPOLATION_MODE_LINEAR, D2D1_COMPOSITE_MODE_SOURCE_OVER);
            }
            s.EndDraw()?;
            Ok(s)
        }
    }

    /// The name, with its shadow.
    fn name(&self, look: &Look, name: &str, (x, y, w, h): (f32, f32, f32, f32)) -> Result<(ID2D1CommandList, Option<(f32, f32, f32)>)> {
        let list = self.record(|dc| unsafe {
            let wide: Vec<u16> = name.encode_utf16().collect();
            let l = self.dwrite.CreateTextLayout(&wide, &self.fonts.text, w, h)?;
            let white = dc.CreateSolidColorBrush(&rgba(1.0, 1.0, 1.0, 1.0), None)?;
            dc.SetTextAntialiasMode(D2D1_TEXT_ANTIALIAS_MODE_GRAYSCALE);
            dc.DrawTextLayout(Vector2 { X: x, Y: y }, &l, &white, D2D1_DRAW_TEXT_OPTIONS_CLIP);
            Ok(())
        })?;
        let (blur, strength) = look.shadow;
        Ok((list, (strength > 0.0).then_some((blur, 1.0, strength))))
    }

    /// Picture fitted into a square of this size, sitting on its bottom edge.
    unsafe fn picture(&self, dc: &ID2D1DeviceContext, px: &Pixels, x: f32, y: f32, size: f32) -> Result<()> {
        let format = D2D1_PIXEL_FORMAT { format: DXGI_FORMAT_B8G8R8A8_UNORM, alphaMode: D2D1_ALPHA_MODE_PREMULTIPLIED };
        let props = D2D1_BITMAP_PROPERTIES1 { pixelFormat: format, dpiX: 96.0, dpiY: 96.0, ..Default::default() };
        let bmp = dc.CreateBitmap(D2D_SIZE_U { width: px.w, height: px.h }, Some(px.bits.as_ptr() as _), px.w * 4, &props)?;
        let k = size / px.w.max(px.h) as f32;
        let (w, h) = (px.w as f32 * k, px.h as f32 * k);
        let left = x + (size - w) / 2.0;
        let r = D2D_RECT_F { left, top: y + size - h, right: left + w, bottom: y + size };
        dc.DrawBitmap(&bmp, Some(&r), 1.0, D2D1_INTERPOLATION_MODE_HIGH_QUALITY_CUBIC, None, None);
        Ok(())
    }

    pub fn draw_file(&self, look: &Look, t: &mut Tile, name: &str, icon: Option<&Pixels>, new: bool, pinned: bool) -> Result<()> {
        let (x, y) = look.icon_at;
        let pic = self.record(|dc| unsafe { icon.map_or(Ok(()), |p| self.picture(dc, p, x, y, look.icon)) })?;
        let mut layers = vec![(pic, Some((6.0, 1.0, 0.5))), self.name(look, name, look.label)?];
        if new {
            // A dot on what was not there at the last look.
            let k = look.scale;
            layers.push((self.record(|dc| unsafe {
                let dot = |r: f32| D2D1_ELLIPSE { point: Vector2 { X: x + look.icon, Y: y }, radiusX: r * k, radiusY: r * k };
                dc.FillEllipse(&dot(5.0), &dc.CreateSolidColorBrush(&rgba(1.0, 1.0, 1.0, 1.0), None)?);
                dc.FillEllipse(&dot(3.8), &dc.CreateSolidColorBrush(&crate::ui::color(0xFF000000 | look.badge), None)?);
                Ok(())
            })?, Some((3.0, 0.0, 0.6))));
        }
        if pinned {
            let k = look.scale;
            layers.push((self.record(|dc| unsafe {
                let (cx, cy) = (x + 5.0 * k, y + 5.0 * k);
                let r = 8.5 * k;
                dc.FillEllipse(&D2D1_ELLIPSE { point: Vector2 { X: cx, Y: cy }, radiusX: r, radiusY: r }, &dc.CreateSolidColorBrush(&rgba(0.2, 0.2, 0.2, 0.92), None)?);
                dc.SetTextAntialiasMode(D2D1_TEXT_ANTIALIAS_MODE_GRAYSCALE);
                let white = dc.CreateSolidColorBrush(&rgba(1.0, 1.0, 1.0, 1.0), None)?;
                dc.DrawText(&[0xE840], &self.fonts.pin, &D2D_RECT_F { left: cx - r, top: cy - r, right: cx + r, bottom: cy + r }, &white, D2D1_DRAW_TEXT_OPTIONS_NONE, DWRITE_MEASURING_MODE_NATURAL);
                Ok(())
            })?, Some((3.0, 0.0, 0.5))));
        }
        t.closed = Some(self.surface(look, (look.tile_w, look.tile_h), &layers)?);
        self.show_open(t, false)
    }

    /// Both faces of a stack: closed (three tilted icons and a count) and open (a plain symbol).
    pub fn draw_stack(&self, look: &Look, t: &mut Tile, name: &str, glyph: &str, count: usize, icons: &[&Pixels]) -> Result<()> {
        let k = look.scale;
        let (x, y) = look.icon_at;
        let size = if icons.len() == 1 { look.icon } else { (look.icon * 0.86).round() };
        let fan = self.record(|dc| unsafe {
            let (cx, bottom) = (x + look.icon / 2.0, y + look.icon);
            for (px, (angle, dx)) in icons.iter().zip([(-4.0, -4.0), (3.0, 4.0), (0.0, 0.0)].iter().skip(3 - icons.len().min(3))) {
                let turn = Matrix3x2::rotation_around(*angle, Vector2 { X: cx, Y: bottom });
                dc.SetTransform(&(turn * Matrix3x2::translation(dx * k, 0.0)));
                self.picture(dc, px, cx - size / 2.0, bottom - size, size)?;
            }
            Ok(())
        })?;
        let label = |fill: D2D1_COLOR_F, border: f32, r: D2D_RECT_F, round: f32, s: &str, font: &IDWriteTextFormat| {
            self.record(|dc| unsafe {
                let shape = D2D1_ROUNDED_RECT { rect: r, radiusX: round, radiusY: round };
                dc.FillRoundedRectangle(&shape, &dc.CreateSolidColorBrush(&fill, None)?);
                let line = dc.CreateSolidColorBrush(&rgba(1.0, 1.0, 1.0, border), None)?;
                dc.DrawRoundedRectangle(&shape, &line, k, None);
                let white = dc.CreateSolidColorBrush(&rgba(1.0, 1.0, 1.0, 1.0), None)?;
                dc.SetTextAntialiasMode(D2D1_TEXT_ANTIALIAS_MODE_GRAYSCALE);
                let wide: Vec<u16> = s.encode_utf16().collect();
                dc.DrawText(&wide, font, &r, &white, D2D1_DRAW_TEXT_OPTIONS_NONE, DWRITE_MEASURING_MODE_NATURAL);
                Ok(())
            })
        };
        let n = count.to_string();
        let bw = (10.0 + 6.5 * n.len() as f32).max(18.0) * k;
        let right = x + look.icon + 4.0 * k;
        let badge = label(crate::ui::color(0xFF000000 | look.badge), 0.0, D2D_RECT_F { left: right - bw, top: y - 4.0 * k, right, bottom: y + 14.0 * k }, 9.0 * k, &n, &self.fonts.small)?;
        t.closed = Some(self.surface(look, (look.tile_w, look.tile_h), &[(fan, Some((6.0, 1.0, 0.5))), (badge, None), self.name(look, name, look.label)?])?);

        let s = look.icon * 0.93;
        let left = x + (look.icon - s) / 2.0;
        let block = label(rgba(1.0, 1.0, 1.0, 0.27), 0.59, D2D_RECT_F { left, top: y + look.icon - s, right: left + s, bottom: y + look.icon }, look.icon * 0.18, glyph, &self.fonts.symbol)?;
        t.opened = Some(self.surface(look, (look.tile_w, look.tile_h), &[(block, Some((8.0, 1.0, 0.35))), self.name(look, name, look.label)?])?);
        Ok(())
    }
}
