# NetPulse Core — Product Requirements & Technical Architecture

| | |
|---|---|
| **Document** | PRD + architecture, Phase 1 deliverable |
| **Version** | 0.1 (draft for approval) |
| **Date** | 2026-11-29 |
| **Status** | Awaiting approval. No application code is written until this is approved. |

---

## 1. Vision, Problem Statement & Integrity Boundaries

### 1.1 Problem
Windows PCs on Wi-Fi often show latency spikes, jitter, and stutter that users blame on their ISP. The usual causes are local and fixable:
- background transfers competing for the uplink (Delivery Optimization peer uploads, sync clients, updaters),
- adapter power saving putting the radio to sleep,
- poor channel or band choice,
- a slow DNS resolver,
- or occasionally a misconfigured TCP setting.

The current "network booster" tools make this worse. They apply dozens of undocumented registry tweaks, many of which current Windows ignores. They can't be undone, and they claim speed gains they never measure.

### 1.2 Vision
NetPulse Core is a **measurement-first** network utility. It shows what's actually happening, explains the likely cause in plain English, offers only changes that are supported by the hardware and backed by evidence, measures the result, and can undo every change, including after a crash.

### 1.3 Integrity boundaries (what we will never claim or do)
| We never… | Instead we… |
|---|---|
| claim to increase ISP bandwidth | report measured throughput and say whether it changed |
| promise lower ping | report latency/jitter/loss before and after, including "No measurable change" |
| apply tweaks Windows ignores, by default | grade every tweak (Proven / Situational / Legacy-Minimal) and exclude Legacy-Minimal ones from presets |
| disable core networking, security, or update services | enforce a protected list inside the elevated worker |
| change settings silently | show a diff, require confirmation, verify, and log |
| send analytics anywhere | make network calls only for tests the user starts |

---

## 2. Personas & Core Workflows

| Persona | Goal | Primary workflow |
|---|---|---|
| **Everyday user** ("my Wi-Fi keeps lagging") | Make it stable without understanding networking | Dashboard → *Run Diagnostics* → read findings → apply the **Light** profile → see before/after |
| **Gamer** | Consistent ping and no spikes mid-match | Pick game `.exe` → *Bufferbloat test* → enable **Gaming Mode** (automatic on game launch) → watch the contention view |
| **Power user / IT-savvy** | Precise control and evidence | **Custom** profile → inspect raw driver values → apply single entries → compare diagnostic runs → export the report |

**Core workflows (W1–W6):**
- **W1** First run: scan, establish a baseline snapshot, show health.
- **W2** Diagnose: run the segmented test, then show findings and next steps.
- **W3** Optimize: choose a profile or entries, then diff → confirm → UAC → apply → verify → measure.
- **W4** Gaming session: auto-activate on game launch, auto-revert on exit.
- **W5** DNS: benchmark → choose → apply → verify, or revert to DHCP.
- **W6** Undo: History timeline → roll back one entry, one profile application, or everything.

---

## 3. Functional Requirements

Each requirement has testable acceptance criteria (AC). "Worker" means the elevated worker process (§5).

### 3.1 Telemetry Dashboard (FR-DASH)

| ID | Requirement | Mechanism | Acceptance criteria |
|---|---|---|---|
| DASH-1 | Show the active adapter: name, type, status, driver provider/version/date, MAC, IPv4/IPv6, gateway, DNS servers | `GetAdaptersAddresses` (iphlpapi), CIM `MSFT_NetAdapter`, `Win32_PnPSignedDriver` | Values match `Get-NetAdapter` / `Get-NetIPConfiguration` on the test matrix. Unplugging or switching adapters updates the view within 3 s. |
| DASH-2 | Show Wi-Fi details: SSID, BSSID, PHY (Wi-Fi 4–7), band, channel, Tx/Rx link rate, RSSI dBm, quality % | `WlanOpenHandle`, `WlanEnumInterfaces`, `WlanQueryInterface(wlan_intf_opcode_current_connection, …_rssi)`, `WlanGetNetworkBssList` | Matches the `netsh wlan show interfaces` reference on the test matrix (used only to check, never called by the app). Shows "Not available" on Ethernet. |
| DASH-3 | Show download/upload throughput every 500 ms with a 60 s sparkline | `GetIfEntry2` 64-bit `InOctets`/`OutOctets` deltas over `Stopwatch` time | Within ±5% of Task Manager over a 30 s steady transfer. Handles counter reset and adapter change without negative or absurd spikes. |
| DASH-4 | Show RTT, loss, and jitter for the gateway and an external target every 1000 ms | `IcmpSendEcho2` (async); TCP-connect RTT fallback; loss over a 60-sample window; RFC 3550 jitter | Synthetic RTT sequences in unit tests produce the expected jitter. With ICMP blocked, the fallback engages and is labeled. |
| DASH-5 | Health status (Optimal / Degraded / Critical / Offline) with a one-line reason | Deterministic rules (§3.1.1) | Rule table unit-tested on every boundary. Status is never shown by color alone. |
| DASH-6 | Performance budget | — | < 1% average CPU and < 150 MB RAM over 10 min of monitoring on a reference 4-core laptop. UI frame time stays < 16 ms during updates. |

#### 3.1.1 Default health thresholds (user-adjustable)
| Status | Loss (60 s) | Jitter | Gateway RTT | RSSI (Wi-Fi only) |
|---|---|---|---|---|
| Optimal | < 0.5% | < 10 ms | < 10 ms | ≥ −67 dBm |
| Degraded | 0.5–2% | 10–30 ms | 10–40 ms | −67 to −75 dBm |
| Critical | > 2% | > 30 ms | > 40 ms | < −75 dBm |
| Offline | No default route, or 100% loss to the gateway for 5 s | | | |

The worst metric decides the status. The reason string names that metric and its likely cause.

### 3.2 Debloater (FR-DBL)

| ID | Requirement | Mechanism | Acceptance criteria |
|---|---|---|---|
| DBL-1 | Per-process traffic, in bytes | Worker: real-time ETW session on `Microsoft-Windows-Kernel-Network` (TCP/UDP send/recv events, aggregated by PID) | Bytes per process within ±10% of Resource Monitor over 60 s. |
| DBL-2 | Fallback when not elevated | `GetExtendedTcpTable` / `GetExtendedUdpTable` (owner PID) | Labeled "Connections only — no byte counts". Never shows invented numbers. |
| DBL-3 | Scan services and scheduled tasks for known network consumers | `ServiceController`, `Win32_Service`, Task Scheduler COM (`ITaskService`) | Each finding shows measured traffic, explanation, risk, and available action. |
| DBL-4 | Delivery Optimization: LAN-only / HTTP-only mode and a background bandwidth cap | Same settings store the Windows Settings UI uses (see Open Question Q3) | After applying, `Get-DeliveryOptimizationStatus` / DO settings reflect it. The service is never disabled. |
| DBL-5 | Suspend BITS jobs only during Gaming Mode | BITS COM (`IBackgroundCopyManager` → `EnumJobs(BG_JOB_ENUM_ALL_USERS)` → `Suspend`/`Resume`) | Jobs resume when Gaming Mode ends, or on the next worker start after a crash. |
| DBL-6 | Third-party auto-start services: change start type | Service Control Manager via the worker | Microsoft-signed services and the protected list are refused by the worker (unit and integration tested). |
| DBL-7 | DiagTrack and Xbox services are report-only by default | — | No one-click disable. Xbox entries warn that Xbox app, Game Pass sign-in, and cloud saves break. |
| DBL-8 | Restore per item and globally | Journal (§6) | Restoring returns the exact original values (verified). |

**Important limitation, surfaced in the UI:** Windows policy-based QoS throttling (`ThrottleRateActionBitsPerSecond`) limits **outbound** traffic only. It can't cap an app's downloads. NetPulse uses it only to stop background **uploads** from saturating the uplink, which is the most common cause of gaming lag. It never presents it as a download limiter.

### 3.3 Optimizer Catalog (FR-OPT)

| ID | Requirement | Acceptance criteria |
|---|---|---|
| OPT-1 | Every optimization is a catalog entry defined as data (§3.3.1) | Adding an entry needs no UI code changes. |
| OPT-2 | Check driver capability before showing an entry (`MSFT_NetAdapterAdvancedPropertySettingData.RegistryKeyword`, `ValidRegistryValues`, `ValidDisplayValues`) | An unsupported entry shows "Unsupported by this adapter/driver". The worker rejects any value not in `ValidRegistryValues` (fault-injection test). |
| OPT-3 | Show current raw value → proposed value, mechanism, trade-offs, reboot or adapter-restart requirement | Covered by UI tests on the confirmation dialog. |
| OPT-4 | Detect Group Policy/MDM-managed values (values under `HKLM\SOFTWARE\Policies\…`, `MSFT_NetQosPolicy` from GPO store) | Shown as "Managed by your organization" and not writable. |
| OPT-5 | Every apply is followed by `verify()`; a failure auto-reverts | Simulated verify failure leads to a `RolledBack` journal state. |
| OPT-6 | MTU: change only if the measured path MTU is below the configured MTU | DF-ICMP binary search: 1200–1500 (IPv4), ≥ 1280 (IPv6). Result reproducible ±8 bytes across 3 runs. |

#### 3.3.1 Catalog (v1)
Evidence grades: **P** = Proven, **S** = Situational, **L** = Legacy/Minimal.

| Entry ID | Title | Mechanism | Applies to | Grade | Risk | Reboot / restart | Measurement plan |
|---|---|---|---|---|---|---|---|
| `adapter.power.allowTurnOff` | Stop Windows turning the adapter off to save power | `MSFT_NetAdapterPowerManagementSettingData.AllowComputerToTurnOffDevice` | Wi-Fi, Ethernet | P | Safe (battery note) | Adapter restart | 10 min gateway RTT p99 + disconnect count, before vs. after |
| `power.wireless.mode` | Wireless adapter power plan: Maximum Performance (on AC power) | Power scheme subgroup `19cbb8fa-…` / setting `12bbebe6-…` via `PowerWriteACValueIndex` | Wi-Fi | P | Safe | None | Same as above |
| `adapter.interruptModeration` | Interrupt Moderation | `*InterruptModeration` | Ethernet (some Wi-Fi) | S | Moderate | Adapter restart | Idle and loaded RTT jitter + CPU % + throughput |
| `adapter.eee` | Energy Efficient Ethernet | `*EEE`, plus vendor keywords discovered at runtime | Ethernet | S | Safe | Adapter restart | Gateway RTT p99 |
| `adapter.flowControl` | Flow Control | `*FlowControl` | Ethernet | S | Moderate | Adapter restart | Throughput + loss under load |
| `adapter.rss` | Receive Side Scaling | `MSFT_NetAdapterRssSettingData.Enabled` | Ethernet / multi-queue | S (usually a check) | Safe | Adapter restart | CPU per-core distribution under load |
| `wifi.roamAggressiveness` | Roaming aggressiveness | `*RoamAggressiveness` (or vendor keyword) | Wi-Fi | S | Safe | Adapter restart | Disconnect/roam event count (WLAN notifications) |
| `wifi.preferredBand` | Prefer 5/6 GHz | Vendor keywords (`*PreferredBand`, `RoamingPreferredBandType`, …) | Wi-Fi | S | Safe | Adapter restart | Band, link rate, RTT |
| `tcp.autotuning` | TCP receive auto-tuning | `MSFT_NetTCPSetting.AutoTuningLevelLocal` | OS | **Check only**: recommend `Normal`; flag `Disabled`/`HighlyRestricted` | Moderate | None | Single-stream download throughput |
| `tcp.ecn` | ECN | `MSFT_NetTCPSetting.EcnCapability` | OS | S | Safe | None | Loaded RTT |
| `os.networkThrottlingIndex` | Multimedia network throttling | `HKLM\SOFTWARE\Microsoft\Windows NT\CurrentVersion\Multimedia\SystemProfile\NetworkThrottlingIndex`, `SystemResponsiveness` | OS | **L** | Safe | Reboot | Documented as having minimal effect outside MMCSS media playback. Off by default. |
| `ip.mtu` | Interface MTU | `MSFT_NetIPInterface.NlMtu` | Per interface | Check first | Moderate | None | PMTU re-test plus a large-transfer success check |
| `ipv6.transition` | Teredo / 6to4 / ISATAP status | `MSFT_NetTeredoConfiguration`, etc. | OS | **Check only** | — | — | Never disables native IPv6. Warns that disabling Teredo breaks Xbox party chat and some P2P games. |
| `tcp.nagle` | Nagle / delayed ACK (`TcpAckFrequency`, `TCPNoDelay`) | Per-interface Tcpip registry | OS | **L** (education only) | — | — | Not writable in v1. Explains that `TCPNoDelay` is ignored and that most games use UDP. |

### 3.4 Gaming Engine (FR-GAME)

| ID | Requirement | Acceptance criteria |
|---|---|---|
| GAME-1 | The user selects game executables (file picker; the path is canonicalized and must be an existing `.exe`) | Paths are stored normalized. Symlink/junction tricks are resolved. |
| GAME-2 | Auto-activate on game process start (WMI `__InstanceCreationEvent` on `Win32_Process`, or ETW process start) and deactivate on exit | Activation latency < 3 s. Deactivation reverts every Gaming Mode action. |
| GAME-3 | Gaming Mode actions: suspend BITS jobs, cap Delivery Optimization, apply outbound QoS throttles to user-selected background apps | All are transient journal entries (`Transient = true`). A crash leads to restore on the next worker start (integration test kills both processes). |
| GAME-4 | Contention view: per-process bandwidth while the game runs | Uses DBL-1/DBL-2 data. The game itself is highlighted. |
| GAME-5 | Optional DSCP 46 QoS policy per game | Created via `MSFT_NetQosPolicySettingData` (ActiveStore + persistent store). Verification: an optional `pktmon` capture filtered to the game's PID/port reports whether DSCP actually appears in packets. The UI reports "Tagging confirmed" or "Windows is not applying tags on this network". |
| GAME-6 | Bufferbloat test: idle RTT baseline (10 s), then RTT during a saturated download (10 s) and a saturated upload (10 s) | Reports +ms added latency and a grade. Shows estimated data volume and requires confirmation, with an extra confirmation on metered connections. The endpoint is configurable (default: a public speed-test endpoint, Q5). |

**Bufferbloat grades (added latency under load):** A < 5 ms, B < 30 ms, C < 60 ms, D < 200 ms, F ≥ 200 ms.

### 3.5 DNS Benchmark & Switcher (FR-DNS)

| ID | Requirement | Acceptance criteria |
|---|---|---|
| DNS-1 | Hand-built RFC 1035 queries (A and AAAA) over UDP/53 sent directly to each resolver, with TCP fallback when the TC bit is set | Packet encoder/decoder unit-tested against captured real responses. Query IDs are randomized and responses are matched by ID and question. |
| DNS-2 | Providers: current/DHCP, Cloudflare, Google, Quad9, OpenDNS, AdGuard (v4 and v6), plus custom entries | Custom input is validated as an IP literal. |
| DNS-3 | Cached pass (10 popular domains after warm-up) and uncached pass (random 16-char label under a stable test zone), n ≥ 20 per pass, randomized order, ≤ 10 queries/s per resolver | Reports median, p95, min, max, jitter, failure %. Ranking is by median, then p95. |
| DNS-4 | Apply per adapter (`MSFT_DNSClientServerAddress`), then `DnsFlushResolverCache`, then a verification query through the system resolver | The adapter's DNS shows the new servers and resolution works. Failure leads to auto-revert. |
| DNS-5 | Revert to DHCP in one click | DNS is set back to automatic and verified. |
| DNS-6 | Warn or refuse when a VPN is active, the PC is domain-joined, split-DNS/NRPT rules exist, or a captive portal is detected | The integration matrix covers VPN and domain-joined cases. |
| DNS-7 | Optional DoH on Windows 11 (`Add-DnsClientDohServerAddress` equivalent via CIM `MSFT_DnsClientDohServerAddress`) | Only for providers with a known DoH template. |

### 3.6 Diagnostics & Bottleneck Analyzer (FR-DIAG)

| ID | Requirement | Acceptance criteria |
|---|---|---|
| DIAG-1 | Traceroute (ICMP with increasing TTL) to find the **first public-IP hop**, skipping RFC 1918, CGNAT (100.64/10), and link-local addresses | Correct on double-NAT and mesh setups in the test lab. |
| DIAG-2 | Concurrent probes to the gateway, first public hop, and external target for a configurable duration (default 60 s) | Per-segment RTT, loss, and jitter are reported. |
| DIAG-3 | Rule engine with deterministic findings (§3.6.1) | Each rule is unit-tested with synthetic segment data. |
| DIAG-4 | ICMP rate-limit awareness: loss at an intermediate hop that doesn't appear at later hops or the destination is not a finding | Unit test: 30% loss at hop 2 with 0% at the destination produces no finding. |
| DIAG-5 | Extra checks: channel congestion (BSS count and RSSI on the same and overlapping channels), driver age (> 24 months triggers a note), PMTU, DNS health, auto-tuning state | Each check produces a finding or "OK". |
| DIAG-6 | History in SQLite; compare two runs; export HTML/JSON | The export contains no data beyond what's shown on screen. |

#### 3.6.1 Example rules
| Condition | Finding |
|---|---|
| Gateway loss > 1% or gateway jitter > 15 ms on Wi-Fi | "Problem is between this PC and your router (Wi-Fi). Try 5/6 GHz, move closer, or change channel." |
| Gateway clean, first public hop loss > 1% at the destination too | "Problem is at your modem/ISP connection. Contact your ISP with this report." |
| Gateway + first hop clean, external target bad | "Problem is beyond your ISP (route or server). Usually outside your control." |
| Bufferbloat grade ≥ D | "Your router's queue fills under load. Enabling SQM/QoS on the router helps most. This PC can only reduce its own uploads." |
| ≥ 6 strong BSSs on the same 2.4 GHz channel | "Crowded channel. Prefer 5 GHz or change the router channel." |

### 3.7 Profiles (FR-PROF)

| Profile | Entries | Notes |
|---|---|---|
| **Light** | `adapter.power.allowTurnOff` (off), `power.wireless.mode` (Max Performance on AC power), DO LAN-only, plus a DNS **suggestion** | DNS is applied only if it's measurably faster (median at least 20% and 5 ms better than the current resolver) and the user accepts. |
| **Gaming** | Light + Gaming Mode + any Situational adapter entries the user ticks after seeing measurements | No Legacy-Minimal entries. |
| **Custom** | Every entry individually | — |

- **PROF-1:** applying a profile shows the full diff, then confirm → apply → verify → before/after measurement (a 60 s diagnostic on each side).
- **PROF-2:** a profile application is one journal "batch" and can be rolled back as a unit.
- **PROF-3:** the result screen states the measured deltas. If none is significant (outside noise, using a Mann-Whitney U test on RTT samples, p < 0.05), it says **"No measurable change"**.

### 3.8 Backup, Journal & Restore — see §6.

---

## 4. Non-Functional Requirements

| Area | Requirement |
|---|---|
| Platform | Windows 11 24H2+ (primary); Windows 10 22H2 best effort (out of support, so features degrade gracefully). x64 and ARM64. |
| Performance | Cold start < 2 s to first dashboard frame. Monitoring < 1% CPU / < 150 MB. No UI-thread I/O. Every long operation is cancellable. |
| Reliability | No unhandled exception may leave a system setting half-changed (the journal guarantees recovery). A worker crash never crashes the UI. |
| Degradation | Works with no Wi-Fi adapter, Ethernet only, VPN adapters, ICMP blocked, no admin rights, unsupported driver properties, or a WLAN service that's stopped. Each case shows a reason. |
| Accessibility | Keyboard-only operation, UIA names, High Contrast, 100–200% DPI, and the "Animation effects" setting respected. |
| Privacy | No telemetry. Network traffic only from user-initiated tests and live probes to gateway/target. |
| Logging | Serilog rolling files (7 days, 10 MB each) in `%LOCALAPPDATA%\NetPulseCore\logs`. The worker logs to `%ProgramData%\NetPulseCore\logs`. No personal data. |
| Maintainability | Layered solution (§5.2). Core has no Windows dependencies, so it's testable on any OS. |
| Localization | English v1. All strings in `.resw` so the app is ready for translation. |

---

## 5. Technical Architecture

### 5.1 Stack (decided)
- C# 14 / **.NET 10 LTS**
- **WinUI 3** (Windows App SDK, current stable), **unpackaged** (see Q1)
- CommunityToolkit.Mvvm, Microsoft.Extensions.Hosting/DI
- Serilog
- Microsoft.Data.Sqlite
- Microsoft.Management.Infrastructure (CIM)
- Microsoft.Diagnostics.Tracing.TraceEvent (ETW)
- CsWin32 source generator for P/Invoke
- xUnit v3 on Microsoft.Testing.Platform (plain xUnit asserts; FluentAssertions dropped because v8 needs a commercial license)

### 5.2 Solution layout
```
NetPulseCore.sln
src/
  NetPulse.Core/            Domain models, catalog schema, journal state machine, rule engine,
                            health rules, jitter/loss math, DNS packet codec. No Windows APIs.
  NetPulse.Platform/        Windows implementations of Core interfaces: WLAN, IP Helper, ICMP,
                            CIM adapter/TCP/DNS/QoS, ETW, BITS, SCM, Task Scheduler, power.
                            Read-only operations usable from the UI process.
  NetPulse.Ipc/             Typed command contract, message framing, pipe client/server, auth.
  NetPulse.Worker/          Elevated exe: hosts the pipe server, write operations, journal owner,
                            protected list enforcement, ETW capture, crash recovery.
  NetPulse.App/             WinUI 3 UI: theme, views, viewmodels, navigation, dialogs.
tests/
  NetPulse.Core.Tests/
  NetPulse.Platform.IntegrationTests/   (opt-in, run on VMs)
  NetPulse.Worker.Tests/
installer/                  WiX v5 project
docs/
```

### 5.3 Component & privilege boundary
```mermaid
flowchart LR
  subgraph User["Standard user (Medium IL)"]
    App["NetPulse.App (WinUI 3)<br/>Views + ViewModels"]
    PlatR["Platform (read-only)<br/>WLAN, IP Helper, ICMP, CIM reads, DNS benchmark"]
    UDB[("%LOCALAPPDATA%<br/>settings.db, metrics.db")]
    App --> PlatR
    App --> UDB
  end
  subgraph Admin["Elevated (High IL)"]
    Worker["NetPulse.Worker<br/>Command dispatcher"]
    Guard["Policy guard<br/>protected list, catalog validation,<br/>driver valid-values check"]
    Journal["Journal engine"]
    PlatW["Platform (write)<br/>CIM writes, SCM, BITS, QoS, ETW, power"]
    JDB[("%ProgramData%\\NetPulseCore<br/>journal.db (Admins+SYSTEM: RW, Users: R)")]
    Worker --> Guard --> Journal --> PlatW
    Journal --> JDB
  end
  App -- "Named pipe (ACL: user SID + SYSTEM)<br/>typed commands only" --> Worker
  App -. "ShellExecute runas (UAC) on first write" .-> Worker
```

### 5.4 IPC command contract (closed set)
Messages are length-prefixed JSON (System.Text.Json source-generated). Each has a `requestId` and a `protocolVersion`.

| Command | Payload | Notes |
|---|---|---|
| `Hello` | client PID, protocol version | Worker validates the client (§7) |
| `GetJournal` | filter | Read journal / history |
| `PreviewBatch` | list of `{entryId, adapterId?, proposedValue}` | Worker re-reads current values, validates, and returns a diff |
| `ApplyBatch` | `previewToken` | Only a batch previewed within the last 5 min, unchanged since |
| `RollbackEntry` / `RollbackBatch` / `RollbackAll` / `RestoreBaseline` | ids | — |
| `StartGamingMode` / `StopGamingMode` | game profile id | Transient batch |
| `SetQosThrottle` | catalog-approved target app path, rate | Outbound only |
| `StartTrafficCapture` / `StopTrafficCapture` | — | ETW aggregation streamed back |
| `SetDns` / `RevertDnsToDhcp` | adapterId, validated IP list | — |
| `CreateRestorePoint` | — | `SRSetRestorePoint` |
| `Shutdown` | — | Idle timeout also ends the worker (5 min) |

There is **no** generic "write registry", "run cmdlet", "set service X", or "execute" command.

### 5.5 Data model (SQLite)
**`journal.db` (worker-owned)**
- `Batch(id, createdUtc, trigger[User|Profile|GamingMode|Recovery], profileId?, isTransient, state)`
- `Entry(id, batchId, catalogEntryId, targetKey, originalValueJson, proposedValueJson, appliedValueJson?, state, verifyResult, error?, requiresReboot, createdUtc, updatedUtc)`
- `Baseline(targetKey PK, catalogEntryId, valueJson, capturedUtc)`, written once and never deleted
- `Measurement(id, batchId, phase[Before|After], summaryJson)`

**`metrics.db` (user-owned)**
- `DiagnosticRun(id, startedUtc, durationS, adapterId, ssid?, summaryJson, findingsJson)`
- `DnsBenchmark(id, startedUtc, resultsJson)`
- `MetricSample(tsUtc, adapterId, rxBps, txBps, gwRtt, extRtt, loss, jitter, rssi)`, downsampled to 1/min after 24 h and pruned after 30 days

**`settings.db` (user-owned)** — thresholds, targets, game list, UI preferences.

`targetKey` uniquely identifies a target, e.g. `adapter:{InterfaceGuid}:*InterruptModeration`, `dns:{InterfaceGuid}:v4`, `power:{scheme}:{sub}:{setting}:AC`.

### 5.6 Journal state machine
```mermaid
stateDiagram-v2
  [*] --> Pending: original value recorded (fsync)
  Pending --> Applying
  Applying --> Verifying
  Verifying --> Applied: verify ok
  Verifying --> RollingBack: verify failed
  Applying --> RollingBack: write error
  RollingBack --> RolledBack: original restored + verified
  RollingBack --> NeedsAttention: restore failed
  Applied --> PendingReboot: requiresReboot
  PendingReboot --> Applied: verified after reboot
  PendingReboot --> Drifted: value changed by reboot / outside NetPulse
  Applied --> Reverting: user rollback / transient end
  Reverting --> Reverted
  Applied --> Drifted: current ≠ applied (detected on scan)
  Pending --> RollingBack: found on startup (crash recovery)
  Applying --> RollingBack: found on startup (crash recovery)
```

### 5.7 Key flows
- **Apply:** UI calls `PreviewBatch` (elevating the worker if needed) → shows the diff dialog → user confirms → `ApplyBatch` → worker writes a `Pending` row per entry (SQLite WAL, synchronous=FULL) → apply → verify → `Applied`. The UI then runs the "after" measurement.
- **Crash recovery:** worker start → find rows in `Pending`, `Applying`, `Verifying`, or transient `Applied` → restore the originals → `RolledBack`/`Reverted` → the UI shows a notice. The UI starts the worker at launch only if the worker's `status.json` (in the same folder, readable by Users) reports unresolved changes. The UI doesn't open `journal.db` directly, because a SQLite database in WAL mode can't be read safely from a folder where the reader has no write access.
- **Drift:** every scan compares live values to the `appliedValue` of `Applied` entries. A mismatch is marked `Drifted`, and the UI shows original / ours / current.

---

## 6. Backup & Recovery Strategy
1. **Write-ahead journal** before every write (§5.6). This is the single source of truth for undo.
2. **Baseline:** the first time any `targetKey` is touched, its value goes into `Baseline` (immutable). **Restore original state** applies every baseline value as a normal verified batch.
3. **Integrity:** `journal.db` lives in an Admins/SYSTEM-writable folder; Users can only read. On restore, the worker re-validates every row against the compiled catalog (target type, allowed values, protected list). A tampered or foreign database can't cause arbitrary writes. A SHA-256 checksum per row detects corruption.
4. **Granular rollback:** per entry, per batch, all, or baseline. Every rollback is itself journaled and verified.
5. **Reboot-required entries** become `PendingReboot` and are verified at the next worker start.
6. **Optional System Restore point** before the first Gaming/Custom batch (opt-in; it can fail when System Protection is off, which is reported).
7. **Export/import:** export a human-readable JSON of the baseline and history. Import is **view-only** in v1, so it can't be used as a write vector.

---

## 7. Security & Threat Model

| Threat | Mitigation |
|---|---|
| Another local process talks to the worker pipe | Pipe ACL: interactive user SID + SYSTEM only, plus `PIPE_REJECT_REMOTE_CLIENTS`. The worker checks the client via `GetNamedPipeClientProcessId`: its image path must be in the install directory (`%ProgramFiles%\NetPulseCore\`, admin-writable only) and, in signed builds, carry the same Authenticode signer as the worker. |
| Spoofed or malicious commands | Closed typed contract; catalog validation; driver valid-values check; protected list compiled into the worker; preview tokens that bind apply to a previewed, unchanged state. |
| Backup tampering for privilege escalation | ACLs (§6.3); restore re-validates against the catalog; no arbitrary targets exist in the schema. |
| DLL hijacking / planting | `SetDefaultDllDirectories(LOAD_LIBRARY_SEARCH_SYSTEM32)` at worker start; install to Program Files; no loading from the working directory. |
| Malicious game path used for QoS rules | Paths are canonicalized, must exist, and must be `.exe`. QoS rules only mark/throttle and never execute anything. |
| Installer/update integrity | Signed MSI. No auto-update in v1 (update check is a manual link). |
| Dev builds run from user-writable folders | **Dev mode** (Debug builds only) relaxes the path check and shows a red "DEV BUILD" banner. Release builds refuse to run outside Program Files. |

**Protected list** (compile-time, enforced in `NetPulse.Worker`):
`Dhcp, Dnscache, NlaSvc, netprofm, Netman, WlanSvc, WwanSvc, dot3svc, Wcmsvc, nsi, iphlpsvc, BFE, mpssvc, WinDefend, WdNisSvc, SecurityHealthService, wuauserv, UsoSvc, BITS (start type), DoSvc (start type), RpcSs, RpcEptMapper, DcomLaunch, EventLog, SamSs, LanmanWorkstation, CryptSvc, WinHttpAutoProxySvc`, plus any service whose image belongs to a detected VPN client, and any Microsoft-signed service for start-type changes.

---

## 8. UI/UX Blueprint

**Shell:** a 64 px left icon rail (expands to 220 px with labels), with content to the right. A title bar with the connection name and health glyph is always visible. Tokens are as specified in the build prompt §4. Numbers use bundled Cascadia Mono with `tnum`.

| Screen | Contents | Empty / error states |
|---|---|---|
| **Dashboard** | Health card (status glyph, reason). Throughput card (big ↓/↑ Mbps, 60 s sparkline). Latency card (gateway and external RTT, jitter, loss). Wi-Fi card (SSID, band/channel, RSSI bar, link rate). Adapter card (IPs, gateway, DNS, driver). | No adapter → "No active network connection". Ethernet → Wi-Fi card collapses to "Wired connection". |
| **Diagnostics** | Duration selector, *Run* button, live three-segment chart (PC→Router→ISP→Internet), findings list with severity glyphs and next steps, history list, compare, export. | ICMP blocked → banner "Using TCP timing — ICMP blocked on this network". |
| **DNS** | Provider table (median, p95, failure %, sortable), *Benchmark* (progress n/N), *Use this DNS* per row, *Revert to automatic*, custom add. | VPN/domain → explanatory lock state. |
| **Optimizer** | Entries grouped by Adapter / Power / TCP-IP / Checks. Each row: title, grade chip, current → proposed, *Details* drawer (mechanism, trade-offs, evidence). Bottom bar: "N changes selected → Review". | Unsupported entries greyed out with the reason. |
| **Debloater** | *Scan* → ranked list (process/service, measured traffic, action, risk). Elevation prompt to enable byte counts. | Not elevated → "Connections only" badge. |
| **Gaming** | Game list (add .exe), Gaming Mode toggle and status, contention view, DSCP option with verification result, Bufferbloat test card with grade. | — |
| **Profiles** | Three cards (Light / Gaming / Custom) with included entries. *Preview* → diff dialog. | — |
| **History** | Timeline of batches → entries (old → new, state, verify result, before/after metrics). Per-entry, per-batch, and *Restore everything* / *Restore original state* actions. Drift badges. | Empty → "No changes made yet". |
| **Settings** | Probe targets, thresholds, sampling interval, AC-only power options, data retention, logs folder, about. | — |

**Confirmation dialog (one component, used everywhere):**
- Title: "Apply N changes".
- Table of setting / current / new / reboot? / risk.
- Expandable "What this does".
- Checkbox "Create a System Restore point first" (Gaming/Custom only).
- Buttons: **Cancel** (default, Esc) and **Apply** (inverted primary).
- A note that Windows will ask for administrator permission.

**Result screen:** before/after metric table with significance markers, "No measurable change" when applicable, and an *Undo this* button.

**First run:** a 3-step intro (what it does / what it never does / start with Diagnostics). No changes until the user acts.

---

## 9. Testing Strategy

| Level | Scope | How |
|---|---|---|
| Unit (Core) | Jitter/loss math, health rules, diagnostic rules, DNS codec, catalog validation, journal state machine, significance test | xUnit, fast, every build; target ≥ 85% line coverage on Core |
| Worker unit | Guard rejects protected services, invalid driver values, unknown entries, stale preview tokens | Fakes for the platform layer |
| Integration | Real WLAN/IP Helper/CIM reads and writes, apply → verify → rollback round-trips | Opt-in (`NETPULSE_INTEGRATION=1`), on clean Windows 11 24H2 and Windows 10 22H2 VMs with snapshot reset |
| Fault injection | Kill the worker in each journal state; corrupt journal rows; out-of-range values; verify failures | Integration harness |
| Hardware matrix | Intel AX2xx/BE2xx, Realtek RTL8852/8125, MediaTek MT7921/7922, Qualcomm/Killer; laptop on battery; VPN; domain-joined/GPO; metered; no Wi-Fi; ICMP blocked; double NAT | Manual checklist per release |
| Accuracy | Throughput vs. Task Manager, per-process vs. Resource Monitor, RSSI vs. `netsh`, DNS timing vs. a packet capture | Documented procedure |
| UI | Navigation, dialog content, keyboard, High Contrast, DPI | Manual + Appium/WinAppDriver smoke tests |
| Measurement protocol | Per catalog entry: 3 × 60 s before, apply, settle 30 s, 3 × 60 s after, same location and time window | `docs/measurement-protocol.md` |

---

## 10. Roadmap

| Milestone | Deliverable | Exit criteria |
|---|---|---|
| **M0** | Environment: .NET 10 SDK, Windows App SDK, git; solution scaffold builds | `dotnet build` and `dotnet test` succeed |
| **M1** | Core domain: catalog schema, journal state machine, protected list, math, rules, DNS codec | Core unit tests green |
| **M2** | IPC + elevated worker: pipe security, dispatcher, guard, journal persistence, crash recovery | Worker tests + kill-test green |
| **M3** | Platform reads + Dashboard UI (theme, shell, dashboard) | DASH-1…6 AC met on this PC |
| **M4** | Diagnostics + DNS benchmark/switcher | DIAG-*, DNS-* AC |
| **M5** | Optimizer catalog + confirmation dialog + apply/verify/rollback | OPT-* AC; round-trip on the test matrix |
| **M6** | Debloater (ETW in the worker) | DBL-* AC |
| **M7** | Gaming engine + bufferbloat | GAME-* AC |
| **M8** | Profiles, History, Restore UI | PROF-* AC, §6 complete |
| **M9** | WiX installer, first-run, accessibility pass, docs | Install/uninstall clean; uninstall offers "Restore original state" first |

---

## 11. Risks & Open Questions

| # | Item | Proposal |
|---|---|---|
| **Q1** | WinUI 3 **packaged (MSIX)** vs **unpackaged** | **Unpackaged + WiX MSI.** MSIX makes launching an elevated companion exe and writing to `%ProgramData%` awkward (file-system virtualization), and it gains us little here. |
| **Q2** | Code signing | A trusted Authenticode certificate costs money (or use Azure Trusted Signing). Without one, SmartScreen warns on install and the worker's signer check relies on the install-path check alone. Fine for personal use; needed before sharing widely. |
| **Q3** | Delivery Optimization settings store | Writing `HKLM\SOFTWARE\Policies\…\DeliveryOptimization` makes Windows say "managed by your organization". Prefer the store the Settings app writes. The exact keys get a verification spike in M6 before implementation. If no non-policy store exists for a value, it's dropped rather than written as policy. |
| **Q4** | DSCP on non-domain PCs | Windows may not apply QoS policy DSCP marks on non-domain networks without an extra Tcpip\QoS setting. v1 creates the policy, verifies with pktmon, and reports honestly. Whether to offer that extra setting is decided after testing. |
| **Q5** | Bufferbloat load endpoint | Public speed-test endpoints have usage terms. Default to a well-known public endpoint, make it configurable, and keep tests short (≤ ~250 MB on a fast line). Confirm the endpoint choice before M7. |
| **Q6** | QoS throttling is outbound-only | Already reflected (DBL note). There's no supported per-app download limiter on Windows, so we won't fake one. |
| **Q7** | Kernel ETW network events require elevation | Byte counts appear only after the user elevates the worker. The non-elevated fallback is honest. |
| **Q8** | Windows 10 22H2 support | It's fully out of support (consumer ESU ended Oct 2026). Proposal: build for Windows 11 only and document Windows 10 as "may work, untested". |
| **R1** | Driver keyword inconsistency across vendors | Runtime discovery via `ValidRegistryValues`. Vendor-specific mapping table for band/roaming. Unknown keywords are never guessed. |
| **R2** | Changes on the developer's own PC during development | All write testing happens in a VM first, and the baseline is captured before any write. |
| **R3** | Measurement noise hides small effects | The significance test plus the "No measurable change" wording. |

---

## 12. Issues Found in the Build Prompt (and resolutions)
1. **"Authenticode-signed binaries" assumes a certificate is available.** Resolution: Q2. Dev builds use a path check plus a DEV banner.
2. **Policy-based QoS can't throttle downloads.** The Debloater/Gaming text implied general bandwidth capping. Resolution: uploads only, stated in the UI (Q6).
3. **Delivery Optimization via policy keys** has side effects. Resolution: Q3.
4. **pktmon verification of DSCP** works but is heavy. It's optional and on-demand, not always-on.
5. **MSIX** was listed as an installer option. It conflicts with the elevated worker and ProgramData design. Resolution: Q1.
6. **Windows 10 22H2** is fully out of support as of this date. Resolution: Q8.
7. **"Bypass the OS cache" for DNS:** sending directly to the resolver bypasses the local cache, but the resolver's own cache still applies. Hence separate cached and uncached passes, as specified.

---

## 13. Future Ideas (post-v1)
- Router-side guidance: detect common router admin pages and link to SQM/QoS setup docs (no automatic router changes).
- Wi-Fi heatmap mode: walk around and record RSSI/RTT per location.
- Scheduled background health checks with a notification on degradation.
- Per-game server latency probes, where game server lists are public.
- Report sharing (exported HTML) for ISP support tickets.
- Localization.
- An optional CLI (`netpulse diag --json`) using the same Core.

---

**Approval needed:** please confirm or change Q1 (unpackaged + WiX), Q2 (unsigned for now), Q5 (endpoint decided later), and Q8 (Windows 11 only). Implementation starts at M0 after approval.
