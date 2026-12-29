# Takes Desktop Stacks off this PC. The files on the desktop are not touched.
$ErrorActionPreference = 'Stop'
$program = Join-Path $env:LOCALAPPDATA 'Programs\DesktopStacks'
$data = Join-Path $env:LOCALAPPDATA 'DesktopStacks'
$exe = Join-Path $program 'stacks-rust.exe'
Set-Location $env:TEMP # not inside the folder that goes
if (-not (Test-Path $exe)) {
    Write-Host "Desktop Stacks is not in $program. If you unzipped it elsewhere: turn off Start with Windows in its Settings, exit it from its tray icon and delete that folder." -ForegroundColor Yellow
    $null = Read-Host 'Enter closes this window'
    return
}

if ((Read-Host 'Remove Desktop Stacks from this PC? Your files stay where they are. (y/n)') -ne 'y') { return }
$all = (Read-Host 'Also remove settings, rules and bag lists? They go to the Recycle Bin. (y/n)') -eq 'y'

# The guard process puts the Windows icons back and then ends by itself.
$mine = { Get-CimInstance Win32_Process -Filter "Name='stacks-rust.exe'" | Where-Object { $_.ExecutablePath -eq $exe } }
& $mine | Where-Object { $_.CommandLine -notmatch '--guard' } | ForEach-Object { Stop-Process -Id $_.ProcessId }
for ($i = 0; $i -lt 20 -and (& $mine); $i++) { Start-Sleep -Milliseconds 500 }
if (& $mine) { Write-Host 'Desktop Stacks is still running. Close it from its tray icon and run this again.' -ForegroundColor Yellow; Read-Host 'Enter closes this window'; return }

# Start with Windows, only if it starts this copy.
$task = Get-ScheduledTask -TaskName DesktopStacks -ErrorAction SilentlyContinue
if ($task -and $task.Actions[0].Execute.Trim('"') -eq $exe) { $task | Unregister-ScheduledTask -Confirm:$false }

# Shortcuts of the bags in "Send to"; Windows lets no program unpin taskbar buttons.
$shell = New-Object -ComObject WScript.Shell
$links = { param($dir) Get-ChildItem $dir -Filter *.lnk -ErrorAction SilentlyContinue | Where-Object { $shell.CreateShortcut($_.FullName).TargetPath -like "$program\*" } }
& $links ([Environment]::GetFolderPath('SendTo')) | Remove-Item
$pinned = & $links (Join-Path $env:APPDATA 'Microsoft\Internet Explorer\Quick Launch\User Pinned\TaskBar')

if ($all -and (Test-Path $data)) {
    Add-Type -AssemblyName Microsoft.VisualBasic
    [Microsoft.VisualBasic.FileIO.FileSystem]::DeleteDirectory($data, 'OnlyErrorDialogs', 'SendToRecycleBin')
}
Remove-Item 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\DesktopStacks' -ErrorAction SilentlyContinue
foreach ($f in 'stacks-rust.exe', 'DesktopStacksOpen.exe', 'DesktopStacksOpen.wpf.exe', 'stacks-rust.log', 'LICENSE', 'uninstall.ps1') {
    Remove-Item (Join-Path $program $f) -ErrorAction SilentlyContinue
}
if ((Test-Path $program) -and -not (Get-ChildItem $program -Force)) { Remove-Item $program }

Write-Host 'Desktop Stacks is removed.' -ForegroundColor Green
if (-not $all) { Write-Host "Your settings are kept in $data" }
if ($pinned) { Write-Host "Unpin these from the taskbar yourself (right-click): $($pinned.BaseName -join ', ')" -ForegroundColor Yellow }
$null = Read-Host 'Enter closes this window'
