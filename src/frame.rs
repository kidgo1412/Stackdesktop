//! The frame around a desktop icon: every icon gets the same rounded shape. As IconFrame.cs of the WPF version.
//! 1 white, 2 black (both slightly see-through), 3 in the icon's own colour.
use crate::shell::Pixels;

const INNER: f32 = 0.66; // the icon's share of the frame
const MARGIN: f32 = 0.01; // room for the soft edge
const NARROW: f32 = 2.5; // a longer picture is shown whole inside the frame, not cut to fill it

type Rgb = [f32; 3]; // b, g, r; 0 to 255
const WHITE: Rgb = [255.0; 3];

fn mix(a: Rgb, b: Rgb, t: f32) -> Rgb {
    std::array::from_fn(|i| a[i] + (b[i] - a[i]) * t)
}

/// photo: a picture or video, shown in its own colours.
pub fn framed(icon: Pixels, frame: i32, photo: bool) -> Pixels {
    if frame == 0 || icon.w == 0 || icon.h == 0 {
        return icon;
    }
    let (w, h) = (icon.w as usize, icon.h as usize);
    // The drawn part, without the empty space around it.
    let (mut full, mut x0, mut x1, mut y0, mut y1) = (0, w, 0, h, 0);
    for (i, p) in icon.bits.chunks_exact(4).enumerate() {
        full += (p[3] == 255) as usize;
        if p[3] > 40 {
            let (x, y) = (i % w, i / w);
            (x0, x1, y0, y1) = (x0.min(x), x1.max(x + 1), y0.min(y), y1.max(y + 1));
        }
    }
    if x1 == 0 {
        return icon;
    }
    if full as f32 > 0.98 * (w * h) as f32 {
        if w.max(h) as f32 / w.min(h) as f32 <= NARROW {
            return fill(&icon);
        }
        return on_frame(&icon, (0, 0, w, h), 0.84, frame, true);
    }
    on_frame(&icon, (x0, y0, x1 - x0, y1 - y0), INNER, frame, photo)
}

/// The middle square of a picture, cut to the outline.
fn fill(p: &Pixels) -> Pixels {
    let n = p.w.min(p.h) as usize;
    let (left, up) = ((p.w as usize - n) / 2, (p.h as usize - n) / 2);
    let shape = mask(n);
    let mut bits = Vec::with_capacity(n * n * 4);
    for y in 0..n {
        for x in 0..n {
            let at = ((y + up) * p.w as usize + x + left) * 4;
            bits.extend(p.bits[at..at + 4].iter().map(|&c| (c as f32 * shape[y * n + x]) as u8));
        }
    }
    Pixels { w: n as u32, h: n as u32, bits }
}

fn on_frame(p: &Pixels, (x0, y0, w, h): (usize, usize, usize, usize), share: f32, frame: i32, photo: bool) -> Pixels {
    let long = w.max(h) as f32;
    let n = ((long / share).round() as usize).clamp(32, 512);
    let k = n as f32 * share / long;
    let (iw, ih) = (((w as f32 * k).round() as usize).max(1), ((h as f32 * k).round() as usize).max(1));
    let mut ic = resized(p, (x0, y0, w, h), iw, ih);
    let white = frame == 1 || frame == 3 && photo; // a picture on its own colour would be hard to see
    let main = if frame == 3 { main_colour(&ic) } else { WHITE };
    if frame == 3 && !photo {
        on_colour(&mut ic, main);
    }
    let (top, bottom) = if white {
        (WHITE, [244.0, 239.0, 236.0])
    } else if frame == 2 {
        ([68.0, 61.0, 58.0], [33.0, 28.0, 26.0])
    } else {
        (mix(main, WHITE, 0.22), mix(main, [0.0; 3], 0.18))
    };
    let cover = if white && frame == 1 { 0.90 } else if frame == 2 { 0.74 } else { 1.0 };
    let shape = mask(n);
    let at = |x: isize, y: isize| if x < 0 || y < 0 || x >= n as isize || y >= n as isize { 0.0 } else { shape[y as usize * n + x as usize] };
    let (left, up, rim) = ((n - iw) / 2, (n - ih) / 2, (n / 96).max(1) as isize);
    let mut bits = vec![0u8; n * n * 4];
    for y in 0..n {
        let back = mix(top, bottom, y as f32 / n as f32);
        for x in 0..n {
            let s = shape[y * n + x];
            if s == 0.0 {
                continue;
            }
            let mut c = back;
            if frame == 2 {
                // A faint light edge keeps the black frame visible on a dark wallpaper.
                let (x, y) = (x as isize, y as isize);
                let far = at(x - rim, y).min(at(x + rim, y)).min(at(x, y - rim)).min(at(x, y + rim));
                c = mix(c, WHITE, 0.22 * (1.0 - far));
            }
            let mut a = 0.0;
            if x >= left && y >= up && x < left + iw && y < up + ih {
                let i = ic[(y - up) * iw + x - left];
                a = i[3] / 255.0;
                c = std::array::from_fn(|j| i[j] + c[j] * (1.0 - a)); // premultiplied
            }
            let alpha = s * (cover + (1.0 - cover) * a); // the icon itself stays solid
            let o = (y * n + x) * 4;
            (0..3).for_each(|j| bits[o + j] = (c[j].min(255.0) * alpha) as u8);
            bits[o + 3] = (255.0 * alpha) as u8;
        }
    }
    Pixels { w: n as u32, h: n as u32, bits }
}

/// A part of a picture at another size, still premultiplied.
fn resized(p: &Pixels, (x0, y0, w, h): (usize, usize, usize, usize), nw: usize, nh: usize) -> Vec<[f32; 4]> {
    let get = |x: usize, y: usize| -> [f32; 4] {
        let i = ((y0 + y) * p.w as usize + x0 + x) * 4;
        std::array::from_fn(|j| p.bits[i + j] as f32)
    };
    let spot = |i: usize, n: usize, of: usize| {
        let v = ((i as f32 + 0.5) * of as f32 / n as f32 - 0.5).clamp(0.0, of as f32 - 1.0);
        (v as usize, (v as usize + 1).min(of - 1), v.fract())
    };
    let mut out = Vec::with_capacity(nw * nh);
    for y in 0..nh {
        let (ya, yb, ty) = spot(y, nh, h);
        for x in 0..nw {
            let (xa, xb, tx) = spot(x, nw, w);
            let (a, b, c, d) = (get(xa, ya), get(xb, ya), get(xa, yb), get(xb, yb));
            out.push(std::array::from_fn(|j| (a[j] + (b[j] - a[j]) * tx) * (1.0 - ty) + (c[j] + (d[j] - c[j]) * tx) * ty));
        }
    }
    out
}

/// The colour an icon is known by: the average of its strongest hue. Grey icons give a neutral grey.
fn main_colour(px: &[[f32; 4]]) -> Rgb {
    const HUES: usize = 24;
    let mut sum = [[0f32; 4]; HUES]; // b, g, r, weight
    for p in px.iter().filter(|p| p[3] > 0.0) {
        let [b, g, r]: Rgb = std::array::from_fn(|j| p[j] * 255.0 / p[3]);
        let max = b.max(g).max(r);
        let d = max - b.min(g).min(r);
        if d < 1.0 {
            continue;
        }
        let hue = if max == r { (g - b) / d } else if max == g { (b - r) / d + 2.0 } else { (r - g) / d + 4.0 };
        let m = (d / 255.0) * (d / 255.0) * p[3] / 255.0;
        let s = &mut sum[((hue + 6.0) % 6.0 / 6.0 * HUES as f32) as usize % HUES];
        [b * m, g * m, r * m, m].iter().zip(s).for_each(|(v, s)| *s += v);
    }
    let near = |k: usize| -> [f32; 4] { std::array::from_fn(|c| sum[(k + HUES - 1) % HUES][c] + sum[k][c] + sum[(k + 1) % HUES][c]) };
    let best = (0..HUES).map(near).max_by(|a, b| a[3].total_cmp(&b[3])).unwrap_or_default();
    if best[3] < px.len() as f32 * 0.004 { [143.0, 134.0, 128.0] } else { std::array::from_fn(|c| best[c] / best[3]) }
}

/// On a coloured frame the icon goes from a dark shade of that colour to white, so letters stay readable.
fn on_colour(px: &mut [[f32; 4]], main: Rgb) {
    let dark = mix(main, [0.0; 3], 0.5);
    for p in px.iter_mut().filter(|p| p[3] > 0.0) {
        let light = (0.114 * p[0] + 0.587 * p[1] + 0.299 * p[2]) / p[3];
        let c = mix(dark, WHITE, ((light - 0.18) / 0.44).clamp(0.0, 1.0));
        (0..3).for_each(|j| p[j] = c[j] * p[3] / 255.0);
    }
}

/// How much of each pixel lies inside the outline, |x|^5 + |y|^5 = 1.
fn mask(n: usize) -> Vec<f32> {
    const SUB: usize = 4;
    let p: Vec<f32> = (0..n * SUB).map(|i| ((((i as f32 + 0.5) / SUB as f32 - n as f32 / 2.0) / (n as f32 * (0.5 - MARGIN))).abs()).powi(5)).collect();
    let mut m = vec![0f32; n * n];
    for y in 0..n * SUB {
        for x in 0..n * SUB {
            if p[x] + p[y] <= 1.0 {
                m[y / SUB * n + x / SUB] += 1.0 / (SUB * SUB) as f32;
            }
        }
    }
    m
}
