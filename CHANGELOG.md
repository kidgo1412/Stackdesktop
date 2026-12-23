# Changelog

Versions follow [Semantic Versioning](https://semver.org). Downloads are on the [Releases page](https://github.com/kidgo1412/Stackdesktop/releases).

Versions 0.1.0 to 0.5.0 were never released as downloads: they are reconstructed from the development notes so the history is easy to follow.

## [1.1.0] - 2026-12-23

### Added
- A desktop stack can have its own icon: right-click the stack > Change icon (picture, .ico, .exe, .dll).
- Closed stacks can show only their newest item instead of three icons.
- Icon colour: all desktop icons in shades of one colour (Windows accent or your own); pictures and videos keep theirs.
- Icon effect: liquid glass, gel or silk, with the original colours or with one colour.
- Icon frame: every icon in the same rounded shape, white or black (slightly see-through) or in the icon's own colour.
- Colour panel for any colour (icons, count badge, taskbar effect): the rainbow dot after the swatches.

## [1.0.7] - 2026-12-22

### Fixed
- The count badge on a taskbar stack no longer disappears while Start is open or for a moment after a taskbar click or Win+D: it is now part of the taskbar window.
- Selecting a single file no longer grows its tile over the next one: a cut-off name shows in full in a small card below it.

## [1.0.6] - 2026-12-21

### Added
- Update notice: once a day the app asks GitHub for the latest release. If it is newer, a tray balloon and a tray menu item open the Releases page (it never downloads or installs anything). Settings > General: on/off and "Check now"; "Skip this version" in the tray menu.

- Settings dropdowns with more than 8 entries (fonts) filter as you type (accents ignored); Backspace edits, Enter picks the first match, Esc clears the text.

### Fixed
- Search box and search panel sat off-centre (left corner) on another PC: they are now centred with a placement callback that works in the canvas's own pixels instead of DIP offsets from the window width. Not confirmed on that PC yet.
- Faint ghost names and icons behind big stacks (pre-built tiles were left at 1% opacity).
- Stack icons looked jagged: the three icons, tilt and shadow are now drawn once at 3x and shrunk. Non-square thumbnails (Images) keep their shape.
- Light fringe at the edge of some icons (straight-alpha bitmaps from the shell).

## [1.0.5] - 2026-12-18

### Security
- Launcher: fixed a buffer overflow with very long folder paths; it now only talks to the `DesktopStacks.exe` next to it.
- The app ignores malformed or oversized messages and only accepts dropped files for its own taskbar stacks and bags.
- Paths with a quote character are no longer passed to Explorer / Terminal.
- The crash dump `hang.dmp` is deleted after 7 days.
- Release notes list the SHA-256 of each zip.

## [1.0.4] - 2026-12-18

- About: modify some wording.

## [1.0.3] - 2026-12-18

- MIT license added, included in the download.

## [1.0.2] - 2026-12-18

- About: Search guide made more general.

## [1.0.1] - 2026-12-18

- About: added the Search guide.

## [1.0.0] - 2026-12-18 (first release)

Type-to-search rework and the first downloadable build.

### Added
- **Search panel**: typing on the desktop lists every match from all stacks in one panel, with icon, kind and the typed words in bold. Always used with Panel / Auto stacks; optional with Spread.
- Action icons at the end of each result (run as administrator, open file location, open in Terminal, copy path, delete to Recycle Bin, properties), each switchable in Settings.
- Windows 11 style right-click menu on results; multi-select (Ctrl/Shift click, Shift+arrows, Ctrl+A); drag results out.
- Filter syntax: several words must all match; `:xlsx` keeps an extension, `:folder` keeps a kind; a lone `:` lists the 20 most recently changed files.
- Optional search inside the desktop folders (Settings > Search, up to 5000 entries).
- New **Search** page in Settings with all search options; adjustable panel width and length.
- "Select on desktop" search style (Spread stacks only): selects all matches, Tab / Shift+Tab steps through them.
- Version number shown in Settings > About.

### Fixed
- Typing found only one of several files with the same name or in different stacks.
- A stack panel flipped to the other side slid in from the wrong side.
- Esc and switching to another app now close the search box.
- Slider value labels were clipped in Settings.

## [0.5.0] - 2026-12-17
- Desktop stack **panel**: big stacks open as a grid beside the tile (Settings > Open stacks as: Spread / Panel / Auto).
- Stability pass: icons made off the UI thread, watchdog writing `hang.log` / `health.log`.
- Big stacks open smoothly (tiles prepared in the background).
- Tray icon redrawn for light and dark taskbars.

## [0.4.0] - 2026-12-09 to 2026-12-10
- **The Bag**: a taskbar shelf of file references; several named bags, undo, send-to, offline items.
- Settings rewritten in the Windows 11 Settings style (left navigation, cards, toggles).
- Taskbar stacks: multi-select, resize grip, ghost while dragging, icon sizes, About tab.

## [0.3.0] - 2026-12-04 to 2026-12-06
- **Taskbar folder stacks**: pin a folder, click for a fan, grid or list popup above the taskbar; fast native launcher.
- New-file glow and count badge on the pinned button; spring-open while dragging files over it.
- Type to filter, subfolder navigation, vertical taskbar support.
- Fixed the icon blink on desktop clicks and the second Win+D.

## [0.2.0] - 2026-12-02
- Recycle Bin tile, whole-stack actions, group by date.
- Multi-select, cut fade, arrow keys, type to jump, undo / redo, new folder, F5 rescan.
- Drag ghost with fly-back, acrylic search box, software rendering (about 73 MB idle).
- Settings: language, animation speed, spacing, icon size; autostart.

## [0.1.0] - 2026-12-01
- First version: desktop files grouped into stacks by kind (left or right side), click to open with animation.
- Drag out, drop onto folders, rename, delete, copy / cut / paste.
- Windows 11 look-alike right-click menu.
