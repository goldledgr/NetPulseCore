# NetPulse Core

A measurement-first Windows network utility: live connection health, real diagnostics, DNS benchmarking, and safe, reversible network optimizations. See [docs/PRD.md](docs/PRD.md) for the full specification.

## Status

| Milestone | State |
|---|---|
| M0 Environment & scaffold | ✅ Done |
| M1 Core domain (catalog, journal, protected list, metrics, health, DNS codec, diagnostic rules) | ✅ Done, 169 unit tests |
| M2 IPC + elevated worker | Next |
| M3–M9 | Planned (PRD §10) |

The app doesn't change any system settings yet. The window opens, but there are no screens beyond the shell.

## Requirements

- Windows 11 (x64 or ARM64)
- .NET 10 SDK (10.0.404 or later 10.0.x feature band)

## Build & test

```powershell
dotnet build NetPulseCore.slnx
```

```powershell
dotnet test --project tests\NetPulse.Core.Tests\NetPulse.Core.Tests.csproj
```

## Run

```powershell
dotnet run --project src\NetPulse.App\NetPulse.App.csproj
```

## Layout

```
src/NetPulse.Core     Domain logic, no Windows APIs (fully unit-tested)
src/NetPulse.App      WinUI 3 UI (runs as a standard user)
tests/                Unit tests
docs/PRD.md           Requirements and architecture
```

Further projects (`NetPulse.Platform`, `NetPulse.Ipc`, `NetPulse.Worker`) are added in their milestones.
