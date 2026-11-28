# Installs NetPulse Core to Program Files (run from the published folder). Asks for administrator permission.
$ErrorActionPreference = 'Stop'
$principal = [Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()
if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    Start-Process powershell -Verb RunAs -ArgumentList "-NoProfile -ExecutionPolicy Bypass -File `"$PSCommandPath`""
    return
}

$source = $PSScriptRoot
$target = Join-Path $env:ProgramFiles 'NetPulseCore'
if (-not (Test-Path (Join-Path $source 'NetPulse.exe'))) { throw 'Run this from the published NetPulseCore folder.' }

Get-Process NetPulse, NetPulse.Worker -ErrorAction SilentlyContinue | Stop-Process -Force
if (Test-Path $target) { Remove-Item $target -Recurse -Force }
Copy-Item $source $target -Recurse

# Program Files inherits an admin-only write ACL, which the worker relies on (PRD §7).
$shell = New-Object -ComObject WScript.Shell
$link = $shell.CreateShortcut((Join-Path ([Environment]::GetFolderPath('CommonPrograms')) 'NetPulse Core.lnk'))
$link.TargetPath = Join-Path $target 'NetPulse.exe'
$link.WorkingDirectory = $target
$link.Save()

Write-Host "Installed to $target. Start it from the Start menu: NetPulse Core."
