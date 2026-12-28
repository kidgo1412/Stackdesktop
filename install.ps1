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
# Through Explorer, so it does not belong to the terminal this runs in.
explorer.exe (Join-Path $to 'stacks-rust.exe')
Write-Host "Installed in $to and started. Turn on 'Start with Windows' in its Settings." -ForegroundColor Green
