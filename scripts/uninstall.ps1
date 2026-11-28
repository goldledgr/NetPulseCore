# Removes NetPulse Core. Settings NetPulse changed are NOT reverted automatically:
# open NetPulse > History > "Restore original Windows state" first if you want them back.
$ErrorActionPreference = 'Stop'
$principal = [Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()
if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    Start-Process powershell -Verb RunAs -ArgumentList "-NoProfile -ExecutionPolicy Bypass -File `"$PSCommandPath`""
    return
}

$answer = Read-Host "Did you run History > 'Restore original Windows state' in NetPulse first? (y/n)"
if ($answer -ne 'y') { Write-Host 'Cancelled. Restore your settings in NetPulse first, then run this again.'; return }

Get-Process NetPulse, NetPulse.Worker -ErrorAction SilentlyContinue | Stop-Process -Force
Remove-Item (Join-Path $env:ProgramFiles 'NetPulseCore') -Recurse -Force -ErrorAction SilentlyContinue
Remove-Item (Join-Path ([Environment]::GetFolderPath('CommonPrograms')) 'NetPulse Core.lnk') -Force -ErrorAction SilentlyContinue
Write-Host 'NetPulse Core removed. Its change history stays in C:\ProgramData\NetPulseCore (delete it if you no longer need it).'
