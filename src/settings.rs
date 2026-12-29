//! The user's options: the same settings.json as the WPF version. Keys this program does not know are kept as they are.
use std::{cell::RefCell, path::PathBuf, rc::Rc, sync::OnceLock};

trait Value: Sized {
    fn read(raw: &str) -> Option<Self>;
    fn write(&self) -> String;
}
impl Value for bool {
    fn read(raw: &str) -> Option<bool> { raw.parse().ok() }
    fn write(&self) -> String { self.to_string() }
}
impl Value for i32 {
    fn read(raw: &str) -> Option<i32> { raw.parse().ok() }
    fn write(&self) -> String { self.to_string() }
}
impl Value for f32 {
    fn read(raw: &str) -> Option<f32> { raw.parse().ok() }
    fn write(&self) -> String { self.to_string() }
}
impl Value for String {
    fn read(raw: &str) -> Option<String> {
        let mut out = Vec::new();
        let mut c = raw.strip_prefix('"')?.strip_suffix('"')?.chars();
        while let Some(x) = c.next() {
            if x != '\\' {
                out.extend(x.encode_utf16(&mut [0; 2]).iter());
                continue;
            }
            out.push(match c.next()? {
                'n' => 10,
                't' => 9,
                'r' => 13,
                'b' => 8,
                'f' => 12,
                'u' => u16::from_str_radix(&c.by_ref().take(4).collect::<String>(), 16).ok()?,
                x => x as u16,
            });
        }
        String::from_utf16(&out).ok()
    }
    fn write(&self) -> String {
        let mut s = String::from("\"");
        for c in self.chars() {
            match c {
                '"' | '\\' => s.extend(['\\', c]),
                c if (c as u32) < 32 => s += &format!("\\u{:04x}", c as u32),
                c => s.push(c),
            }
        }
        s + "\""
    }
}

macro_rules! settings {
    ($($name:ident $key:literal : $t:ty = $default:expr,)*) => {
        #[derive(Clone, PartialEq)]
        pub struct Settings { $(pub $name: $t,)* }
        impl Settings {
            fn from(pairs: &[(String, String)]) -> Settings {
                let find = |k: &str| pairs.iter().find(|p| p.0 == k).map(|p| p.1.as_str());
                Settings { $($name: find($key).and_then(<$t as Value>::read).unwrap_or($default),)* }
            }
            fn store(&self, pairs: &mut Vec<(String, String)>) {
                $(match pairs.iter_mut().find(|p| p.0 == $key) {
                    Some(p) => p.1 = self.$name.write(),
                    None => pairs.push(($key.into(), self.$name.write())),
                })*
            }
        }
    };
}

// Defaults and meaning as in AppSettings.cs.
settings! {
    align_left "AlignLeft": bool = false,
    text_side "TextSide": i32 = BELOW, // of the icon; older files: see side_of_old
    edge_gap "EdgeGap": i32 = 16,      // from the icons to the edges of the screen
    text_gap "TextGap": i32 = 16,           // from the icon to a name beside it
    text_gap_below "TextGapBelow": i32 = 4, // to a name below it
    icon_size "IconSize": i32 = 48,
    anim_ms "AnimMs": i32 = 250,
    spacing "Spacing": i32 = 0,
    english "English": bool = false,
    show_bin "ShowBin": bool = true,
    font_size "FontSize": i32 = 12,
    text_font "TextFont": String = String::new(),
    shadow_level "ShadowLevel": i32 = 50,
    shadow_blur "ShadowBlur": i32 = 3,
    search_top "SearchTop": bool = false,
    search_style "SearchStyle": i32 = 1,
    search_rows "SearchRows": i32 = 8,
    search_in_folders "SearchInFolders": bool = false,
    search_contents "SearchContents": bool = false,
    search_actions "SearchActions": i32 = 23,
    search_width "SearchWidth": i32 = 520,
    group_by_date "GroupByDate": bool = false,
    recent "StackRecent": bool = false,
    stack_rules "StackRules": String = String::new(), // see rules
    stack_open "StackOpen": i32 = 2,
    panel_over "PanelOver": i32 = 12,
    sort_by "SortBy": i32 = 0,
    sort_desc "SortDesc": bool = false,
    one_icon "StackOneIcon": bool = false,
    icon_frame "IconFrame": i32 = 0,
    stack_list "StackList": bool = false,
    stack_sort_by "StackSortBy": i32 = 0,
    stack_sort_desc "StackSortDesc": bool = false,
    bag_sort_by "BagSortBy": i32 = -1,
    bag_sort_desc "BagSortDesc": bool = true,
    flash "StackFlash": i32 = 1,
    stack_badge "StackBadge": bool = true,
    fx_color "StackFxColor": String = String::new(),
    spring_open "StackSpringOpen": bool = true,
    stack_layout "StackLayout": i32 = 0,
    stack_icon "StackIconSize": i32 = 56,
    stack_cols "StackCols": i32 = 0,
    stack_rows "StackRows": f32 = 0.0,
    tray_bags "TrayBags": bool = true,
    tray_groups "TrayGroups": i32 = 7,
    badge_accent "BadgeAccent": bool = false,
    badge_color "BadgeColor": String = "#007AFF".into(),
}

/// Where the name is, seen from its icon (text_side).
pub const LEFT: i32 = 0;
pub const RIGHT: i32 = 1;
pub const BELOW: i32 = 2;

/// Up to 2.3.0 the name's place was in two options.
fn side_of_old(pairs: &mut Vec<(String, String)>) {
    let is = |k: &str, v: &str| pairs.iter().any(|p| p.0 == k && p.1 == v);
    if !pairs.iter().any(|p| p.0 == "TextSide") {
        let side = if !is("TextRight", "true") { BELOW } else if !is("AlignLeft", "true") && is("EdgeFit", "1") { LEFT } else { RIGHT };
        pairs.push(("TextSide".into(), side.to_string()));
    }
}

pub const MAX_RULES: usize = 20;

/// Name and conditions of a rule as it is typed. None: one of them is missing.
pub fn rule(line: &str) -> Option<(String, Vec<String>)> {
    let (name, words) = line.split_once(':')?;
    let words: Vec<String> = words.split(',').map(|w| w.trim().to_string()).filter(|w| !w.trim_matches('.').is_empty()).collect();
    (!name.trim().is_empty() && !words.is_empty()).then(|| (name.trim().to_string(), words))
}

/// Steps of Ctrl + wheel.
pub const SIZES: [i32; 9] = [24, 32, 40, 48, 56, 64, 72, 80, 96];

impl Settings {
    fn clamped(mut self) -> Settings {
        self.icon_size = self.icon_size.clamp(24, 96);
        self.anim_ms = self.anim_ms.clamp(80, 1000);
        self.spacing = self.spacing.clamp(0, 48);
        self.font_size = self.font_size.clamp(12, 16);
        self.shadow_level = self.shadow_level.clamp(0, 300);
        self.shadow_blur = self.shadow_blur.clamp(0, 8);
        self.stack_icon = self.stack_icon.clamp(24, 80);
        self.text_side = self.text_side.clamp(LEFT, BELOW);
        self.text_gap = self.text_gap.clamp(0, 64);
        self.text_gap_below = self.text_gap_below.clamp(0, 64);
        self.edge_gap = self.edge_gap.clamp(0, 200);
        self.icon_frame = self.icon_frame.clamp(0, 3);
        self.search_width = self.search_width.clamp(320, 900);
        self
    }
    /// A closed stack shows only its newest icon. Three framed ones on top of each other are a mess.
    pub fn newest_only(&self) -> bool {
        self.one_icon || self.icon_frame != 0
    }
    /// The user's own stacks, one per line: "name: word, .ending". A file goes to the first that fits.
    pub fn rules(&self) -> Vec<(String, Vec<String>)> {
        self.stack_rules.lines().filter_map(rule).take(MAX_RULES).collect()
    }
    /// 0xRRGGBB of the count badge.
    pub fn badge(&self) -> u32 {
        if self.badge_accent { crate::ui::accent() } else { hex(&self.badge_color) }
    }
    /// Glow, ripple and badge on the taskbar. A greyish colour is hardly seen there: vivid blue then.
    pub fn taskbar_color(&self) -> u32 {
        if !self.fx_color.is_empty() {
            return hex(&self.fx_color);
        }
        let c = self.badge();
        let (r, g, b) = (c >> 16 & 255, c >> 8 & 255, c & 255);
        let (max, min) = (r.max(g).max(b), r.min(g).min(b));
        if max == 0 || (max - min) * 100 < max * 35 { 0x007AFF } else { c }
    }
    /// Shown name in the chosen language.
    pub fn l<'a>(&self, vi: &'a str, en: &'a str) -> &'a str {
        if self.english { en } else { vi }
    }
}

fn hex(s: &str) -> u32 {
    u32::from_str_radix(s.trim_start_matches('#'), 16).map_or(0x007AFF, |c| c & 0xFFFFFF)
}

static DIR: OnceLock<PathBuf> = OnceLock::new();

/// Where settings, bags and shortcuts are kept. Tests give another folder.
pub fn set_dir(dir: Option<PathBuf>) {
    let _ = DIR.set(dir.unwrap_or_else(|| PathBuf::from(std::env::var_os("LOCALAPPDATA").unwrap_or_default()).join("DesktopStacks")));
}

pub fn dir() -> PathBuf {
    DIR.get().cloned().unwrap_or_default()
}

/// A flat JSON object as keys and raw values.
fn parse(text: &str) -> Option<Vec<(String, String)>> {
    let body = text.trim_start_matches('\u{feff}').trim().strip_prefix('{')?.strip_suffix('}')?;
    let mut pairs = Vec::new();
    let (mut start, mut colon, mut quoted, mut escaped, mut depth) = (0, None, false, false, 0);
    for (i, c) in body.char_indices().chain([(body.len(), ',')]) {
        if quoted {
            (quoted, escaped) = (escaped || c != '"', !escaped && c == '\\');
            continue;
        }
        match c {
            '"' => quoted = true,
            '[' | '{' => depth += 1,
            ']' | '}' => depth -= 1,
            ':' if depth == 0 && colon.is_none() => colon = Some(i),
            ',' if depth == 0 => {
                if let Some(at) = colon.take() {
                    pairs.push((String::read(body[start..at].trim())?, body[at + 1..i].trim().to_string()));
                } else if !body[start..i].trim().is_empty() {
                    return None;
                }
                start = i + 1;
            }
            _ => {}
        }
    }
    (!quoted && depth == 0).then_some(pairs)
}

thread_local!(static NOW: RefCell<Rc<Settings>> = RefCell::new(Rc::new(Settings::from(&[]))));

/// None: the file is there but cannot be read.
fn read() -> Option<Vec<(String, String)>> {
    match std::fs::read_to_string(dir().join("settings.json")) {
        Ok(t) => parse(&t),
        Err(e) if e.kind() == std::io::ErrorKind::NotFound => Some(vec![]),
        Err(_) => None,
    }
}

pub fn load() {
    let mut pairs = read().unwrap_or_default();
    side_of_old(&mut pairs);
    NOW.with(|n| *n.borrow_mut() = Rc::new(Settings::from(&pairs).clamped()));
}

/// Main thread only.
pub fn get() -> Rc<Settings> {
    NOW.with(|n| n.borrow().clone())
}

/// Text in the chosen language.
pub fn l<'a>(vi: &'a str, en: &'a str) -> &'a str {
    get().l(vi, en)
}

/// Changes options, saves them and tells the desktop.
pub fn update(change: impl FnOnce(&mut Settings)) {
    let mut s = (*get()).clone();
    change(&mut s);
    let s = s.clamped();
    let pairs = read();
    NOW.with(|n| *n.borrow_mut() = Rc::new(s));
    // Never over a file that could not be read: the WPF version's own options are in it.
    let Some(mut pairs) = pairs else { return crate::settings_changed() };
    get().store(&mut pairs);
    let text = format!("{{\r\n{}\r\n}}", pairs.iter().map(|(k, v)| format!("  \"{k}\": {v}")).collect::<Vec<_>>().join(",\r\n"));
    // Written beside it, then swapped in: a crash half way must not lose the options.
    let file = dir().join("settings.json");
    let _ = std::fs::create_dir_all(dir());
    if std::fs::write(file.with_extension("tmp"), text).is_ok() {
        let _ = std::fs::rename(file.with_extension("tmp"), file);
    }
    crate::settings_changed();
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn keeps_unknown_keys_and_types() {
        let text = "{\r\n  \"AlignLeft\": true,\r\n  \"IconTint\": 2,\r\n  \"Odd\": \"a, \\\"b\\\": }\",\r\n  \"List\": [1, 2],\r\n  \"StackRows\": 4.5,\r\n  \"TextFont\": \"Ti\\u1EBFng\"\r\n}";
        let mut p = parse(text).unwrap();
        let mut s = Settings::from(&p);
        assert!(s.align_left && s.stack_rows == 4.5 && s.text_font == "Tiếng" && s.icon_size == 48);
        s.icon_size = 40;
        s.store(&mut p);
        let raw = |k: &str| p.iter().find(|x| x.0 == k).unwrap().1.clone();
        assert_eq!(raw("IconTint"), "2");
        assert_eq!(raw("Odd"), "\"a, \\\"b\\\": }\"");
        assert_eq!(raw("List"), "[1, 2]");
        assert_eq!(raw("IconSize"), "40");
        assert_eq!(raw("StackCols"), "0");
        assert!(parse("{ broken").is_none());
    }

    #[test]
    fn old_place_of_the_name() {
        let side = |text: &str| {
            let mut p = parse(text).unwrap();
            side_of_old(&mut p);
            Settings::from(&p).text_side
        };
        assert_eq!(side("{}"), BELOW);
        assert_eq!(side("{\"TextRight\": false, \"EdgeFit\": 1}"), BELOW);
        assert_eq!(side("{\"TextRight\": true}"), RIGHT);
        assert_eq!(side("{\"TextRight\": true, \"EdgeFit\": 1}"), LEFT);
        assert_eq!(side("{\"TextRight\": true, \"EdgeFit\": 2}"), RIGHT);
        assert_eq!(side("{\"TextRight\": true, \"EdgeFit\": 1, \"AlignLeft\": true}"), RIGHT);
        assert_eq!(side("{\"TextRight\": true, \"TextSide\": 0}"), LEFT);
    }

    #[test]
    fn users_look_is_what_it_was() {
        let mut s = Settings::from(&[]);
        (s.text_side, s.icon_size, s.font_size, s.spacing) = (RIGHT, 40, 14, 16);
        let l = crate::gfx::Look::new(1.0, &s);
        assert_eq!((l.icon, l.tile_w, l.tile_h, l.cell_w, l.cell_h), (40.0, 202.0, 58.0, 226.0, 74.0));
    }
}
