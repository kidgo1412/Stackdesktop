# Desktop Stacks

**A cleaner, faster Windows 11 desktop.** Desktop Stacks groups loose desktop files into stacks, finds files as you type, and keeps your folders and a temporary shelf (the Bag) one click away on the taskbar.

Written in Rust and drawn with Direct2D and DirectComposition: smooth animations, about 45 MB of memory, no runtime to install. In English and Tiếng Việt.

[![Download](https://img.shields.io/badge/download-latest%20release-blue?style=for-the-badge)](https://github.com/kidgo1412/Stackdesktop/releases/latest)

[![Watch the 48-second intro](docs/intro.jpg)](https://github.com/kidgo1412/Stackdesktop/releases/download/v2.6.1/Desktop-Stacks-intro.mp4)

*Click the picture for the 48-second intro (video, 27 MB).*

Built by Nguyen Duc with the help of [Claude](https://claude.ai) (Anthropic).

## Install

1. Download `DesktopStacks-<version>-win-x64.zip` from the [latest release](https://github.com/kidgo1412/Stackdesktop/releases/latest).
2. Unzip it into a folder that stays, for example `%LOCALAPPDATA%\Programs\DesktopStacks`, and run `stacks-rust.exe`.
3. To have it start with Windows, switch that on in its Settings (right-click the tray icon).

To update, exit the app (tray icon > Exit) and unzip the new version over the old one.

Windows 11, 64-bit. Nothing else to install. The programs are not signed, so SmartScreen may ask first.

## Features

**Desktop stacks**
- Files group by kind, by date or by your own rules (words in the name, file endings). A Recent stack can hold today's files.
- Click a stack to open it: spread over the desktop, or as a panel beside it. A count badge shows how many files it holds, in the Windows accent colour or one you pick.
- Pin files to the start of their stack.
- Multi-select, drag and drop, rename (F2), cut / copy / paste, delete, arrow keys, Recycle Bin tile.
- Windows 11 style menus, with 7-Zip and PowerRename if they are installed. Shift + right-click opens Explorer's own menu.
- Selecting a file with a long name shows all of it; resting the mouse on a file shows its full name, time and size.

**Quick look**
- Space shows the selected file: pictures and PDF pages, other files as their icon.
- Open, copy, rotate, or drag the file out from there. Rotate saves the file.

**Your look**
- Icons on the left or right of the screen, names left of, right of or below them; every distance can be set.
- Icon size, font, text size and text shadow. A wide Settings window shows a live preview.
- Icon frame: every icon in the same rounded shape, white, black or in its own colour.
- Menus and panels are see-through, like the right-click menu of the Windows desktop.

**Search**
- Just type on the desktop. `:` plus a file type or kind (`:pdf`, `:folder`) narrows the results; a lone `:` lists recent files.
- The Contents button also finds words inside Word, Excel, PDF and text files, through Windows' search index. Settings > Search can make it always do so.

**Taskbar stacks**
- Right-click a folder > Make taskbar stack, then pin the shortcut. A click opens the folder as a grid, a list or a fan.
- The button glows and shows a count when new files arrive.
- Hold files over the button to open the stack, then drop them in.

**The Bag**
- A taskbar shelf of file references: drop files in, drag them out as copies. You can have several, each with its own name and colour.

Settings > About lists everything with the version history. See also the [changelog](CHANGELOG.md).

## Build

Needs Rust (MSVC) and the Windows SDK.

```powershell
cargo build --release
mkdir dist -Force
copy target\release\stacks-rust.exe, target\release\DesktopStacksOpen.exe dist
.\install.ps1
```

`install.ps1` copies the two programs to `%LOCALAPPDATA%\Programs\DesktopStacks`, starts them and lists the app in Windows Settings.

## Uninstall

Run `uninstall.ps1`, or, if you used `install.ps1`, Windows Settings > Apps > Installed apps > Desktop Stacks > Uninstall. It asks before it removes your settings.

## Notes

- The real desktop icons are hidden while it runs. A small second process puts them back if the app ends unexpectedly.
- Settings are in `%LOCALAPPDATA%\DesktopStacks`.

## License

[MIT](LICENSE)
