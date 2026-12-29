# Desktop Stacks

**A cleaner, faster Windows 11 desktop.** Desktop Stacks groups loose desktop files into stacks, finds anything as you type, and keeps your folders and a temporary shelf (the Bag) one click away on the taskbar.

This is the Rust version: Direct2D and DirectComposition, no runtime to install, about 45 MB of memory instead of several hundred. English and Tiếng Việt.

[![Download](https://img.shields.io/badge/download-latest%20release-blue?style=for-the-badge)](https://github.com/kidgo1412/Stackdesktop/releases/latest)

[![Watch the 48-second intro](docs/intro.jpg)](https://github.com/kidgo1412/Stackdesktop/releases/download/v2.6.1/Desktop-Stacks-intro.mp4)

*Click the picture for the 48-second intro (video, 27 MB).*

Built by Nguyen Duc with the help of [Claude](https://claude.ai) (Anthropic).

## Install

1. Download `DesktopStacks-<version>-win-x64.zip` from the [latest release](https://github.com/kidgo1412/Stackdesktop/releases/latest).
2. Exit the WPF version (1.x) if it is running: right-click its tray icon > Exit, and turn off its Start with Windows.
3. Unzip into a folder that stays, for example `%LOCALAPPDATA%\Programs\DesktopStacks`, and run `stacks-rust.exe`.

Windows 11, 64-bit. Nothing else to install. The programs are not signed, so SmartScreen may ask first.

**Coming from 1.x:** settings, bags and taskbar stacks are kept. Not in this version: own icon per stack, icon colour and effects, and the update notice. They remain in [1.1.0](https://github.com/kidgo1412/Stackdesktop/releases/tag/v1.1.0) ([source](https://github.com/kidgo1412/Stackdesktop/tree/v1.1.0)).

## Features

**Desktop stacks**
- Files group by kind, by date or by your own rules (words in the name, file endings). A Recent stack can hold today's files. Click a stack to open it; a big one opens as a panel beside it.
- Icons on the left or right of the screen, names left of, right of or below them, and every distance can be set.
- Multi-select, drag and drop, rename (F2), cut / copy / paste, delete, arrow keys, Recycle Bin tile.
- Pin files to the start of their stack.
- Icon frame: every icon in the same rounded shape, white, black or in its own colour.
- Windows 11 style menus, with 7-Zip and PowerRename if they are installed. Shift + right-click opens Explorer's own menu.
- Space shows a quick look: pictures and PDF pages, other files as their icon. Open, copy, rotate, or drag the file out from there. Rotate saves the file.
- Selecting a file with a long name shows all of it.
- Resting the mouse on a file shows its full name, time and size.

**Search**
- Just type on the desktop. `:` plus a file type or kind (`:pdf`, `:folder`) narrows the results; a lone `:` lists recent files.
- The Contents button also finds words inside Word, Excel, PDF and text files, through Windows' search index. Off unless you switch it on.

**Taskbar stacks and the Bag**
- Right-click a folder > Make taskbar stack, then pin the shortcut. A click opens the folder as a grid, a list or a fan.
- The Bag is a taskbar shelf of file references: drop files in, drag them out as copies. Several named bags.

Settings > About lists everything with the version history. See also the [changelog](CHANGELOG.md).

## Build

Needs Rust (MSVC) and the Windows SDK.

```powershell
cargo build --release
mkdir dist -Force
copy target\release\stacks-rust.exe, target\release\DesktopStacksOpen.exe dist
.\install.ps1
```

`install.ps1` copies the two programs to `%LOCALAPPDATA%\Programs\DesktopStacks` and starts them. Exit the WPF version first if it is running. Settings, bags and taskbar stacks of the WPF version are kept and used.

To remove the app: Windows Settings > Apps > Installed apps > Desktop Stacks > Uninstall, or run `uninstall.ps1`. It asks before it removes your settings. The entry in Windows Settings is there only after `install.ps1`.

## Notes

- Tested on one machine only: Windows 11 Enterprise build 26300, one display at 150 %, dark theme. The light theme, other scales, several monitors and Windows 10 are not tested.
- The real desktop icons are hidden while it runs. A small second process puts them back if the app ends unexpectedly.
- Settings are in `%LOCALAPPDATA%\DesktopStacks`.

## License

[MIT](LICENSE)
