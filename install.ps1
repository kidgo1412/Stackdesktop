# Installs the version in dist where the pinned taskbar buttons look for it.
$ErrorActionPreference = 'Stop'
$to = Join-Path $env:LOCALAPPDATA 'Programs\DesktopStacks'
$from = Join-Path $PSScriptRoot 'dist'
if (Get-Process DesktopStacks -ErrorAction SilentlyContinue) {
    Write-Host 'The WPF version is running. Right-click its tray icon, choose Exit, then run this again.' -ForegroundColor Yellow
    return
}
# Its guard process puts the Windows icons back and ends by itself.
Get-CimInstance Win32_Process -Filter "Name='stacks-rust.exe'" | Where-Object { $_.CommandLine -notmatch '--guard' } | ForEach-Object { Stop-Process -Id $_.ProcessId }
Start-Sleep -Seconds 2
New-Item -ItemType Directory -Force $to | Out-Null
Copy-Item (Join-Path $from 'stacks-rust.exe'), (Join-Path $from 'DesktopStacksOpen.exe') $to -Force
Copy-Item (Join-Path $PSScriptRoot 'uninstall.ps1') $to -Force
# Listed in Windows Settings > Apps > Installed apps, with an Uninstall button.
$key = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\DesktopStacks'
New-Item $key -Force | Out-Null
$exe = Join-Path $to 'stacks-rust.exe'
@{
    DisplayName = 'Desktop Stacks'; DisplayIcon = $exe; DisplayVersion = (Get-Item $exe).VersionInfo.ProductVersion; Publisher = 'Nguyen Duc'; InstallLocation = $to
    UninstallString = "powershell.exe -NoProfile -ExecutionPolicy Bypass -File `"$to\uninstall.ps1`""
}.GetEnumerator() | ForEach-Object { Set-ItemProperty $key $_.Key $_.Value }
Set-ItemProperty $key NoModify 1 -Type DWord
Set-ItemProperty $key NoRepair 1 -Type DWord
# Through Explorer, so it does not belong to the terminal this runs in.
explorer.exe (Join-Path $to 'stacks-rust.exe')
Write-Host "Installed in $to and started. Turn on 'Start with Windows' in its Settings." -ForegroundColor Green
