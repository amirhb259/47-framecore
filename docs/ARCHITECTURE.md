# 47 FRAMECORE – Architecture

.NET 8 WPF app for Windows 10 (19041+) / 11, x64 (`src/FrameCore`, `net8.0-windows10.0.19041.0`, C# 12, nullable).
Only NuGet dependency of the app: `Microsoft.Diagnostics.Tracing.TraceEvent` (ETW). Everything else is documented
Win32 / DXGI / PDH / AMD ADLX. Version: single source `Directory.Build.props` (`<Version>`), read at runtime through
`AppInfo.Version`. Shared types (paths, logging, journal, config, telemetry records) live in `Core/Contracts.cs`.

```
src/FrameCore/        the app (modules below)
tests/FrameCore.Tests xUnit tests (app + ManifestSigner)
tools/ManifestSigner      builds, signs and verifies the update manifest (release workflow)
installer/                Inno Setup 6 script + Authenticode hook
.github/workflows         ci.yml (build, test, installer smoke test), release.yml (tag → signed release)
docs/                     this file, DOWNLOADS.md (stable download interface)
```

## Rules that hold everywhere

- Documented APIs only. No kernel drivers, no realtime priority, no clocks/voltages/power limits, no service start-type
  changes, no interaction with anti-cheat, Defender or system processes. Processes for which
  `BoosterConfig.IsNeverTouch(name)` is true are never touched.
- **Write-ahead journaling**: read the original → `journal.Record(kind, description, data)` (throws
  `JournalWriteException` when it cannot be persisted) → apply → on failure `journal.Remove(id)`. Every change is reverted
  through an `IRestoreHandler` for its `ChangeKinds` kind; handlers are idempotent, never throw and work in a fresh
  process that only has the journal entry.
- **Replay guards** (`Optimization/RestoreGuards.cs`): the journal lives in the user-writable data dir, so each handler
  validates its entry against constants compiled into the binary (allow-listed services, processor power settings only,
  sane priority transitions, existing CPU set ids, HKCU GPU preference values only, …) before acting elevated.
- **Elevated writes in the data dir** go through `Core/DataDirGuard.cs` (folder chain pinned without following reparse
  points, files opened without following links, hard links refused). Used by the logger, journal, config, GPU preference
  backup, session CSVs, kernel-logger marker and the updater's version floor.
- Public methods log and return false/null instead of throwing unless documented otherwise. User-facing text is German.
- Low self-load: UI updates ≤ 4 Hz in front, 1 Hz in the background, kernel tracing is duty-cycled. Measuring and
  presenting are separate: session threads only publish the newest snapshot (`_pendingSnapshot` / `_pendingAdaptive`,
  latest wins), the single UI timer (`MainViewModel._uiTimer`) turns it into bindings. While the window is minimized or
  in the notification area that timer is stopped (`ViewActivity.Hidden`), all decoration (aurora, particles, pulses,
  storyboards, onboarding countdown ring) is stopped, and the game search polls every 5 s; measuring, Adaptive Core,
  ELITE, stabilizer, bottleneck analysis, the in-game overlay (own timer, reads the snapshot directly) and the watchdog
  are unaffected. Showing the window again applies the newest snapshot in the same dispatcher turn and restarts the one
  timer – no backlog, no second timer. Checked at runtime by `ZB_UI_ZEROWASTE_SELFTEST` (Debug).
- Start screen (`UI/StartupSplash.cs`) runs on its own STA thread and only shows milestones `App.OnStartup` actually
  reached; it closes when the main window has rendered (no minimum time).

## Data directory `%LOCALAPPDATA%\47FrameCore`

| Path | Owner | Survives update / uninstall |
|---|---|---|
| `config.json` | `BoosterConfig` | yes / yes |
| `journal.json` | `ChangeJournal` (pending system changes) | yes / yes |
| `gpu_preference_backup.json` | `GpuPreferenceStore` | yes / yes |
| `logs\`, `sessions\` | `FileLogger`, `CsvSessionLogger` | yes / yes |
| `update-version-floor.json` | `VersionFloorStore` (highest verified update version) | yes / yes |
| `update-cache.json`, `updates\`, `rollback\`, `update-helper\`, `health-*.ok` | updater | managed by the updater / removed |

Setup and update only ever replace files inside the install directory; the uninstaller removes only the updater caches.

## Process modes (`App.xaml.cs`)

- normal: single instance (`Local\47FrameCore.App`), crash recovery of a previous session, main window.
  `--elevated-start --consented-game <pid>:<start>` (relaunched elevated after consent, auto-start once within 60 s),
  `--recover` (elevated recovery), `--post-update <old>` (writes the health marker once the window is rendered),
  `--update-failed "<reason>"`.
- `--watchdog <pid>`: hidden; waits for the booster process to exit and restores whatever is left in the journal.
- `--update-helper <plan>`: installs a verified update (see below); small status window only.
- `--restore-all`: headless restore of all pending entries + stale ETW sessions (run by the uninstaller).

## Modules

**Core** – `ChangeJournal` (atomic, write-through persistence, corrupt file quarantined), `RestoreCoordinator`
(`RestoreAll` / `RestoreEntries`: owner-checked restore mutex `Global\47FrameCore.Restore.<SID>`, reverse creation
order, failed entries kept), `Watchdog`, `Elevation`, `FileLogger` (daily files, 14 kept), `DataDirGuard`.

**Engine** – `GameDetector` (polls for configured game processes), `Preflight` (findings such as game on the iGPU,
GPU preference, power plan, Radeon Chill/FRTC; fix action `gpu-pref`), `RestoreHandlerRegistry` (all handlers, no
duplicate kinds), `BoostSession`: watchdog → GPU driver settings (Chill off) → pause allow-listed background services →
frame monitor → monitoring loop + Adaptive Core Engine. Stop cancels and awaits both before restoring. A process-wide
activation gate keeps a late restore from reverting a newer session.

**Adaptive** – `KernelSchedulerMonitor` (own kernel ETW session `47FrameCore-Kernel`, 3 s capture windows: context
switches, involuntary preemptions, ready latency p50/p99, DPC/ISR share, top contenders and drivers),
`AdaptiveCoreEngine` and `ExperimentDecision`: candidates `power-plan`, `game-priority`, `game-qos`, `contender-ecoqos`,
`contender-cpusets` (the last two only when enabled in the config) are tried one at a time with an A/B/A protocol
(baseline 15 s → apply → settle 3 s → trial 15 s → revert → control 10 s). Kept only on a measured gain (mean FPS ≥ +2 %
without 1 % low regression, or 1 % low ≥ +4 % without FPS regression; scheduler metrics ≥ 10 % when no frame data);
windows with < 200 frames, a > 250 ms stall or the game not in the foreground are inconclusive. Kept changes are
re-validated every 10 min. `RealtimeStabilizer` (ELITE REALTIME STABILIZER): fed by the monitoring loop (1 Hz) and by
`FrameMonitor.SpikeObserved` (per-frame spike rule on the DXGI ETW thread → bounded channel → `OnSpike`), one lock.
Spike cluster or P99 rise against a frozen calm reference; culprit from two process snapshots (≥ 1.5× the next; CPU only
when new load and the system busy via GetSystemTimes; disk, memory, GPU via contender monitor); no culprit and no outside
signal → classified game-internal; DPC/VRAM → diagnosis only (top driver, `VramConsumers`). Journaled contender action
(GPU: `EliteSystemMode.LowerContenderGpuPriority`, D3DKMT, same restore handler), 10-s P99-first verification while the
culprit stays active, session learning by program name, cooldowns and back-off; each change bumps the engine's change
epoch so a running A/B/A window is discarded. `KernelLoggerOwnership` only stops a stale global kernel logger that provably belongs to a
dead booster process of the current boot.

**Optimization** – `PowerManager`, `CpuOptimizer` (priority class, High-QoS, CPU set topology), `BackgroundManager`
(service pause, EcoQoS/BelowNormal for contenders, CPU set confinement, optional OneDrive close), `RestoreGuards`. Each
returns the journal entry ids it created so the engine can revert exactly one experiment.

**Gpu** – `GpuManager`: DXGI adapter enumeration, game adapter by PDH GPU-engine utilisation per LUID, telemetry via
ADLX (`AdlxSession`, vtable calls by header index) with PDH fallback, Radeon Chill handling, persistent per-game GPU
preference (`GpuPreferenceStore`, backed up before the first change).

**Monitoring** – `FrameMonitor` (ETW `Microsoft-Windows-DXGI` Present events → frame times), `FrameStatistics`,
`SystemMonitor` (CPU total/per core/game/hottest thread), `BottleneckAnalyzer`, `CsvSessionLogger`, `EtwSessionCleanup`.

**UI / ViewModels** – single borderless window (`UI/MainWindow`) driven by `MainViewModel.State`
(Searching / Ready / Boosting / Restoring / Error), consent dialog (`WarningDialog`), click-through overlay
(`OverlayWindow`), Adaptive Core panel (`AdaptiveCoreViewModel`), update icon + overlay (`UpdateViewModel`,
`UpdateStepsViewModel`).

## Auto-updater (`Update/`)

```
GitHub release vX.Y.Z ─ update-manifest.json      version, publishedAt, channel, installer{name,url,size,sha256}, changelog, minimumVersion
                      ─ update-manifest.json.sig  ECDSA P-256 / SHA-256, base64 DER, over the exact manifest bytes
                      ─ 47FrameCore-Setup-x64.exe
```

1. **Check** (`UpdateService.CheckAsync`, 10 s after start, then every 6 h; unauthenticated GitHub API with ETag
   cache): latest release → refuse a tag below the recorded version floor (freeze/replay) → nothing to do when not newer
   than the installed version → download manifest + signature → signature must verify with **any** key of
   `ManifestVerifier.TrustedPublicKeys` → parse → `UpdatePolicy.EnsureAcceptable`: strictly newer than installed, installer
   name and URL exactly `https://github.com/amirhb259/47-framecore/releases/download/v{version}/47FrameCore-Setup-x64.exe`,
   not below the highest version seen → `VersionFloorStore.Raise(version)`.
2. **Download** (only after the user clicks "Jetzt installieren"): HTTPS from `github.com`,
   `objects.githubusercontent.com` or `release-assets.githubusercontent.com` only (every redirect checked), streamed to
   `updates\<version>\`, size and SHA-256 checked against the signed manifest while streaming. Progress, speed (3 s moving
   average) and ETA are computed from the bytes actually written; while no data arrives the byte count is re-sampled so
   speed and ETA fall to zero instead of freezing.
3. **Install**: an active boost is restored first (`MainViewModel.RestoreBeforeUpdateAsync`). The app writes
   `update-plan.json` (manifest + signature included) and starts `--update-helper` (UAC only for per-machine installs).
   Stage phase: re-verifies everything, copies itself and the installer to a staging folder (admin-only folder inside the
   install dir when elevated) and starts that copy. Install phase: waits for the app to exit, backs up the install dir
   with per-file SHA-256, re-checks that the version on disk is older than the one to install, runs the hash-locked
   installer silently, checks the installed version, starts the new version un-elevated and waits ≤ 45 s for its health
   marker. Any failure → kill the new instance, restore the backup (hash-checked), start the old version with
   `--update-failed`.
4. Copies not registered by the installer ("nicht über das Setup installiert") never update themselves; the overlay
   links to the release page instead. `minimumVersion` in the manifest can require a manual update for very old versions.

Key rotation, release signing and the downgrade rules are documented for maintainers in `SECURITY.md`; the download
interface for third parties in `docs/DOWNLOADS.md`.

## Release pipeline

- `ci.yml` (push to main, PRs): restore, Release build, tests; unsigned installer build with a silent per-user
  install/uninstall smoke test. Read-only token, actions pinned to commit SHAs.
- `release.yml` (tag `vX.Y.Z` or manual dispatch): the tag must equal `<Version>` in `Directory.Build.props` (fails
  before building) → build + tests (also a CHANGELOG gate) → self-contained publish → optional Authenticode signing →
  Inno Setup → install/uninstall smoke test → manifest (`ManifestSigner make`) → signature with the secret
  `UPDATE_SIGNING_KEY` → `ManifestSigner verify --trust-source src/FrameCore/Update/ManifestVerifier.cs` (must verify
  with one of the keys the app trusts) → publish job (the only job with `contents: write`): draft → upload exactly the
  three assets → asset check → publish. Existing releases are never overwritten.
- `.github/dependabot.yml`: weekly updates for GitHub Actions and NuGet.
