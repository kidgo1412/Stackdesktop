# Desktop Stacks

**A cleaner, faster Windows 11 desktop.** Desktop Stacks groups loose desktop files into stacks, finds anything as you type, and keeps your folders and a temporary shelf (the Bag) one click away on the taskbar.

This is the Rust version: Direct2D and DirectComposition, no runtime to install, about 45 MB of memory instead of several hundred. English and Tiếng Việt.

> **Download:** there is no packaged release of the Rust version yet; build it as below. The [releases](https://github.com/kidgo1412/Stackdesktop/releases) up to 1.1.0 are the earlier WPF (.NET 8) version. Its source is at the tag [v1.1.0](https://github.com/kidgo1412/Stackdesktop/tree/v1.1.0).

Built by Nguyen Duc with the help of [Claude](https://claude.ai) (Anthropic).

## Features

**Desktop stacks**
- Files group by kind or date. Click a stack to open it; a big one opens as a panel beside it.
- Multi-select, drag and drop, rename (F2), cut / copy / paste, delete, arrow keys, Recycle Bin tile.
- Pin files to the start of their stack.
- Windows 11 style menus, with 7-Zip and PowerRename if they are installed. Shift + right-click opens Explorer's own menu.
- Space shows a quick look: pictures and PDF pages, other files as their icon. Open, copy, rotate, or drag the file out from there. Rotate saves the file.
- Resting the mouse on a file shows its full name, time and size.

**Search**
- Just type on the desktop. `:` plus a file type or kind (`:pdf`, `:folder`) narrows the results; a lone `:` lists recent files.

**Taskbar stacks and the Bag**
- Right-click a folder > Make taskbar stack, then pin the shortcut. A click opens the folder as a grid, a list or a fan.
- The Bag is a taskbar shelf of file references: drop files in, drag them out as copies. Several named bags.

Settings > About lists everything with the version history. See also the [changelog](CHANGELOG.md).

## Build and install

Needs Rust (MSVC) and the Windows SDK.

```powershell
cargo build --release
mkdir dist -Force
copy target\release\stacks-rust.exe, target\release\DesktopStacksOpen.exe dist
.\install.ps1
```

`install.ps1` copies the two programs to `%LOCALAPPDATA%\Programs\DesktopStacks` and starts them. Exit the WPF version first if it is running. Settings, bags and taskbar stacks of the WPF version are kept and used.

## Notes

- Tested on one machine only: Windows 11 Enterprise build 26300, one display at 150 %, dark theme. The light theme, other scales, several monitors and Windows 10 are not tested.
- The real desktop icons are hidden while it runs. A small second process puts them back if the app ends unexpectedly.
- Settings are in `%LOCALAPPDATA%\DesktopStacks`.

## License

[MIT](LICENSE)
