# Builds a release folder: dist\NetPulseCore (app + worker, both self-contained, no .NET install needed).
param([ValidateSet('win-x64', 'win-arm64')][string]$Runtime = 'win-x64')
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$out = Join-Path $root 'dist\NetPulseCore'
if (Test-Path $out) { Remove-Item $out -Recurse -Force }

dotnet publish (Join-Path $root 'src\NetPulse.App\NetPulse.App.csproj') -c Release -r $Runtime --self-contained -o $out -nologo
if ($LASTEXITCODE) { throw 'App publish failed' }

# The app build copies a framework-dependent worker; replace it with a self-contained one.
$worker = Join-Path $out 'worker'
if (Test-Path $worker) { Remove-Item $worker -Recurse -Force }
dotnet publish (Join-Path $root 'src\NetPulse.Worker\NetPulse.Worker.csproj') -c Release -r $Runtime --self-contained -o $worker -nologo
if ($LASTEXITCODE) { throw 'Worker publish failed' }

Copy-Item (Join-Path $PSScriptRoot 'install.ps1'), (Join-Path $PSScriptRoot 'uninstall.ps1') $out
Write-Host "Published to $out"
