# NetPulse Core

A measurement-first Windows network utility: live connection health, real diagnostics, DNS benchmarking, and safe, reversible network optimizations. See [docs/PRD.md](docs/PRD.md) for the full specification.

## Install

```powershell
powershell -ExecutionPolicy Bypass -File scripts\publish.ps1
```

```powershell
powershell -ExecutionPolicy Bypass -File dist\NetPulseCore\install.ps1
```

The installer asks for administrator permission once, copies the app to `C:\Program Files\NetPulseCore`, and adds **NetPulse Core** to the Start menu. Any change to a system setting shows a Windows UAC prompt the first time in each session.

## What works

| Area | State |
|---|---|
| Dashboard | Live health, throughput + 60 s graph, router/internet latency, jitter, loss, Wi-Fi details, adapter + driver |
| Diagnostics | Traceroute, router / first ISP hop / internet segments, path MTU, plain-English findings, history, HTML/JSON export |
| DNS | Real lookups against your current DNS + 5 public providers, ranked by measured speed; switch or revert to automatic |
| Optimizer | Every catalog setting your adapter supports, with its current value, evidence grade and risk; Light / Gaming presets; before/after latency comparison |
| Debloater | Delivery Optimization control, apps with open internet connections, known third-party updaters (Google, Brave, ASUS, Logitech G HUB, Adobe, Mozilla, Dropbox) switchable to Manual start, other services reported |
| Gaming | Gaming Mode (temporary, undone on stop/exit/crash), auto-stop when your game closes, contention view, bufferbloat test |
| Settings | Health-badge thresholds (loss, jitter, router latency, Wi-Fi signal, offline detection), validated, applied live, saved per user |
| History | Every change with before/after values; undo one setting, one batch, everything, or restore the original Windows state |
| Safety | Elevated worker with a closed command set, protected-service list, driver-value validation, write-ahead journal, crash recovery |

267 automated tests pass, including a real process-kill recovery test.

## Not done yet / not verified

- **Not run elevated yet.** Every change goes through the elevated worker, which hasn't been run through a real UAC prompt. The first real apply is the first live test of each writer.
- **Wi-Fi readings unverified.** The development PC is wired.
- **Per-app byte counts (ETW) aren't implemented.** The Debloater shows connection counts instead.
- **Service changes cover a fixed list of known third-party updaters only,** and only to Manual. Microsoft services are refused. BITS job suspension, QoS upload throttles and DSCP tagging aren't implemented.
- **Gaming Mode only switches off Delivery Optimization.** If a Group Policy controls that setting (as on the dev PC), Gaming Mode has nothing it may change and says so.
- **The installer is a PowerShell script, not an MSI.** Binaries aren't code-signed, so SmartScreen may warn.
- **Not built yet:** a bundled monospace font and a full accessibility / High Contrast pass.
- **Diagnostic history is stored as JSON files,** not SQLite.

## Develop

```powershell
dotnet build NetPulseCore.slnx
```

```powershell
dotnet test --solution NetPulseCore.slnx
```

```powershell
dotnet run --project src\NetPulse.App\NetPulse.App.csproj
```

## Layout

```
src/NetPulse.Core      Domain logic, no Windows APIs (fully unit-tested)
src/NetPulse.Platform  Windows integrations: adapter, WLAN, probes, setting readers/writers, DNS, diagnostics
src/NetPulse.Ipc       Typed command contract, message framing, pipe client, UAC launcher
src/NetPulse.Worker    Elevated worker: pipe server, change engine, journal, crash recovery
src/NetPulse.App       WinUI 3 UI (runs as a standard user)
tests/                 Unit tests, plus a kill-test helper process
scripts/               publish / install / uninstall
docs/PRD.md            Requirements and architecture
```
