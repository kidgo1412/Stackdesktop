# Desktop Stacks

[![Download](https://img.shields.io/badge/download-latest%20release-blue?style=for-the-badge)](https://github.com/kidgo1412/Stackdesktop/releases/latest)

**A cleaner, faster, more productive Windows 11 desktop.** Desktop Stacks groups loose desktop files into stacks, finds anything as you type, and keeps your folders and a temporary shelf (the Bag) one click away on the taskbar. The desktop stays tidy without you tidying it, and you reach a file faster than through Explorer.

Standalone WPF app (.NET 8). English and Tiếng Việt.

Built by Nguyen Duc with the help of [Claude](https://claude.ai) (Anthropic).

## Install

1. Download `DesktopStacks-<version>-win-x64.zip` from the **[latest release](https://github.com/kidgo1412/Stackdesktop/releases/latest)**.
2. Unzip it anywhere, for example `%LOCALAPPDATA%\Programs\DesktopStacks`.
3. Run `DesktopStacks.exe`. The tray icon opens Settings (autostart is there too).

Windows 11, 64-bit. .NET is included, nothing else to install. See the [changelog](CHANGELOG.md) for what changed in each version.

**Tested on one machine only**, so other setups may show problems:
- Windows 11 Enterprise, build 26300 (64-bit)
- Intel Core Ultra 7 255H, 31 GB RAM, Intel Arc 140T graphics
- One display (1755 x 1097 after scaling); taskbar at the bottom, and a vertical taskbar for taskbar stacks

Not tested: Windows 10, other Windows 11 builds, several monitors (desktop stacks work on the primary monitor only), ARM64, other display scaling. Please open an issue if something breaks.

## Features

**Clean: desktop stacks**
- Files group by kind (or date) into stacks: three tilted icons with a count badge. Click to open; items fly out and back.
- Big stacks (over 12 items by default) can open as a panel beside the tile. Settings > Desktop > Open stacks: Spread / Panel / Auto.
- Multi-select, drag and drop, rename (F2), cut / copy / paste, delete, arrow keys, Recycle Bin tile.
- Your look: an own icon per stack, or only its newest item; all icons in one colour, with a glass, gel or silk effect, or in the same rounded frame.
- Windows 11 look-alike right-click menu, plus the classic menu on Shift+right-click.

**Useful: search**
- Just type on the desktop: a search panel lists every match from all stacks, with the typed words in bold.
- Filters: several words must all match; `:` plus a file type or kind (for example `:pdf`, `:folder`) narrows the results; a lone `:` lists recent files.
- Quick-action icons on each result (run as administrator, open location, Terminal, copy path, delete, properties; you choose which), a Windows 11 right-click menu, multi-select, drag a result out.
- Optional search inside the desktop folders.

**Productive: taskbar stacks and the Bag**
- Right-click a folder > "Make taskbar stack", then pin the shortcut. A click opens the folder as a fan, grid or list above the taskbar. Drag out, sort, filter by typing, multi-select, resize, spring-open while dragging files over the button; new files glow the button and add a count badge.
- The Bag is a taskbar shelf of file references. Drop files in, drag them out as copies (Shift = move). Several named bags, undo for removals.

Settings use the Windows 11 Settings layout.

## Build

```powershell
dotnet build -c Release -p:BaseOutputPath=bin2/
```

The native launcher `launcher/DesktopStacksOpen.exe` (source `launcher/open.c`) is copied to the output. It makes taskbar clicks open fast:

```powershell
clang++ -x c -target x86_64-w64-mingw32 -O2 -municode -mwindows open.c -o DesktopStacksOpen.exe -lshell32 -luser32
```

## Notes

- The app hides the real desktop icons while it runs. If it crashes, start it again and exit normally to restore them.
- Logs and settings are in `%LOCALAPPDATA%\DesktopStacks` (`health.log`, `hang.log`).

## License

[MIT](LICENSE)
