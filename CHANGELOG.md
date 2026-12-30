# Changelog

## 2.6.2 - 2026-12-30
- Badges set to the Windows accent colour, on the desktop and the taskbar, change with it right away.

## 2.6.1 - 2026-12-29
- Menus, the search box, stack panels, taskbar stacks, the Bag, quick look and tips are as see-through as the Windows desktop's own right-click menu, with the same faint edge.

## 2.6.0 - 2026-12-29
- Search inside files (Word, Excel, PDF, text): the Contents button in the search box, or always (Settings > Search). Uses Windows' search index; the matches come below those by name.
- Search results show their full name and path when the mouse rests on them, and the buttons their names.
- Deleting from the search results keeps the list open.
- Alt + Enter shows the properties of the selected result.

## 2.5.2 - 2026-12-29
- Uses less memory after Settings, menus and popups were open: what drawing them took is handed back after 2 seconds without drawing.

## 2.5.1 - 2026-12-29
- Names below the icons: the icons stand closer together, as room for a second line is kept only under names that need it.
- Names below the icons have more width, and a long word goes on in the next line instead of being cut ("Spreadsheets").

## 2.5.0 - 2026-12-29
- Your own stacks by rule (Settings > Desktop > Stacks by rule): words in the file name, endings, or both.
- A "Recent" stack, first on the desktop, for the files added or changed today (off until you switch it on).
- The room between an icon and its name can be set.
- Click the number beside any slider to type it.
- The text shadow goes up to 300%.
- Can be uninstalled from Windows Settings > Apps when it was installed with `install.ps1`.

## 2.4.0 - 2026-12-29
- The name can be left of its icon, right of it or below it, with the icons on either side of the screen (Settings > Desktop > Text position).
- Two spacings: between the icons, and from the icons to the edge of the screen.
- Names towards the edge of the screen: the columns are as narrow as the longest name shown, so no room is lost there.
- A wide Settings window shows a live preview beside the Desktop options; the other pages are centred.

## 2.2.4 - 2026-12-29
- Selecting a file with a long name no longer hides the icon below: the icons below slide down to make room. Where the screen has no room left, or the name reaches the next column, the icon under it turns faint instead.

## 2.2.3 - 2026-12-29
- The desktop icons stay visible while Windows previews a window (mouse on a taskbar thumbnail, Win + comma).

## 2.2.2 - 2026-12-28
- The scrollbar of Settings and of the quick look can be dragged.

## 2.2.1 - 2026-12-28
- The scrollbar of the search panel looks and works like that of the other panels: always shown, beside the rows, can be dragged.
- Settings and the quick look have the same scrollbar.

## 2.2.0 - 2026-12-28
- Selecting a file with a long name shows all of it in a larger highlight: to the right when names are beside the icons, downwards when they are below.

## 2.1.0 - 2026-12-28
- Icon frame, as in 1.1.0: every desktop icon in the same rounded shape, white, black or in the icon's own colour (Settings > Desktop). With a frame a stack shows only its newest icon.

## 2.0.0 - 2026-12-28
- First release of the Rust version. It follows 1.1.0, the last WPF version; the numbers below are its test builds.
- Runs on PCs without the Visual C++ runtime.

## 0.7.0 - 2026-12-28
- Quick look: buttons to open, copy and (pictures) rotate the file.
- Files can be dragged out of the quick look, as a copy.
- Pin to the start of the stack, in the menu of files.

## 0.6.0 - 2026-12-28
- 7-Zip and PowerRename in the menu of files.
- Resting the mouse on a file shows its full name, time and size.
- Space shows a quick look: pictures, PDF pages (wheel or Page Up / Down), other files as their icon.
- The memory use moved from the tray menu to this page.

## 0.5.0 - 2026-12-28
- Menus of files, stacks, the Recycle Bin and the tray look like those of Windows 11; Shift + right-click or Show more options opens the old one.
- Dragged icons follow the mouse without a white box, fly back home when nothing takes them, and shrink into the folder they are dropped on.

## 0.4.1 - 2026-12-28
- Settings > About: version, build date, author, how to use the app, version history.
- The exe files show their version and icon in Explorer (Properties > Details).

## 0.4.0 - 2026-12-28
- Scrolling with the wheel and edge arrows when the icons do not fit.
- Big desktop stacks open as a panel.
- Taskbar stacks as grid, list or fan; glow and count for new files.
- The Bag, type to search, the Settings window, start with Windows.
- Fixed: typing in the rename box did nothing.

## 0.3.0 - 2026-12-28
- Drag and drop, rename, clipboard keys, Recycle Bin.

## 0.2.0 - 2026-12-28
- First version on the real desktop: stacks, selection, file menus, Win+D.
