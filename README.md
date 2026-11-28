# NetPulse Core

A measurement-first Windows network utility: live connection health, real diagnostics, DNS benchmarking, and safe, reversible network optimizations. See [docs/PRD.md](docs/PRD.md) for the full specification.

## Status

| Milestone | State |
|---|---|
| M0 Environment & scaffold | ✅ Done |
| M1 Core domain (catalog, journal rules, protected list, metrics, health, DNS codec, diagnostic rules) | ✅ Done |
| M2 IPC + elevated worker (secure pipe, change engine, SQLite journal, crash recovery) | ✅ Done |
| M3 Platform reads + live Dashboard UI | ✅ Done |
| M4 Diagnostics + DNS benchmark/switcher | Next |
| M5–M9 | Planned (PRD §10) |

234 automated tests pass (169 Core, 65 Worker, including a real process-kill recovery test).

The app shows a live dashboard (health, throughput, latency/jitter/loss, Wi-Fi, adapter) from real system data. The UI doesn't call the worker yet. The worker can change exactly one real setting so far (`NetworkThrottlingIndex` in the registry). The other catalog entries get their writers in M5.

## Requirements

- Windows 11 (x64 or ARM64)
- .NET 10 SDK (10.0.404 or a later 10.0.x feature band)

## Build & test

```powershell
dotnet build NetPulseCore.slnx
```

```powershell
dotnet test --solution NetPulseCore.slnx
```

## Run the app

```powershell
dotnet run --project src\NetPulse.App\NetPulse.App.csproj
```

## Layout

```
src/NetPulse.Core      Domain logic, no Windows APIs (fully unit-tested)
src/NetPulse.Platform  Read-only Windows integrations: adapter, WLAN, ICMP/TCP probes, connection monitor
src/NetPulse.Ipc       Typed command contract, message framing, pipe client, UAC launcher
src/NetPulse.Worker    Elevated worker: pipe server, change engine, journal, crash recovery
src/NetPulse.App       WinUI 3 UI (runs as a standard user)
tests/                 Unit tests, plus a kill-test helper process
docs/PRD.md            Requirements and architecture
```

## How a change happens

1. The app sends `PreviewBatch` with catalog entry IDs only. The worker reads live values, validates them against the catalog and the driver, and returns a diff plus a single-use token.
2. The user confirms, and the app sends `ApplyBatch(token)`.
3. For each change, the worker records the original value (on disk, fsync'd), writes the new value, and reads it back. If the read-back doesn't match, it restores the original value.
4. If one change in a batch fails, the others in that batch are undone.
5. If the worker dies mid-change, the next start finds the unfinished entry and restores the original value.

Worker data lives in `%ProgramData%\NetPulseCore` (Administrators/SYSTEM write, Users read).
