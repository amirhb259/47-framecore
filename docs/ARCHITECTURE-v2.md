# 47 ZENKAI BOOSTER v2.0 – Release architecture & module contracts

Base: v1 architecture in `docs/ARCHITECTURE.md` (journal, restore handlers, watchdog, modules). v1 review fixes are
in place (`docs/review-findings.json`). This document defines what changes for v2.0.0 and who owns which files.
Shared records (AppInfo, SchedulerStats, ExperimentRecord, AdaptiveCoreStatus, …) are in `src/ZenkaiBooster/Core/Contracts.cs`.

Repository (public): `https://github.com/amirhb259/47-zenkai-booster` (`AppInfo.GitHubOwner/GitHubRepo`).

## Global rules
- Everything from v1 "Hard rules" still applies (documented APIs only, write-ahead journaling via
  `OptimizationNative.TryRecord` / `journal.Record` which throws `JournalWriteException`, idempotent restore handlers,
  never touch `BoosterConfig.IsNeverTouch` processes, no realtime priority, no clocks/voltages/power limits).
- No placeholders, no simulated features, no TODOs. German user-facing strings.
- WPF projects lack the implicit `System.IO` using → add `using System.IO;` where needed.
- Minimal self-load is a feature: no polling faster than needed, UI updates ≤ 4 Hz, all animations stop while the
  window is minimized/hidden or the game is in the foreground, kernel tracing is duty-cycled.
- Version: single source `Directory.Build.props` (`<Version>2.0.0</Version>`), CI overrides with `-p:Version=<tag>`.
  Read at runtime via `AppInfo.Version` / `AppInfo.DisplayVersion`.

## Repository layout (v2)
```
Directory.Build.props            version + common props            (owner: R)
.gitignore, CHANGELOG.md, README.md, SECURITY.md                    (owner: R)
.github/workflows/ci.yml         build + test on push/PR           (owner: R)
.github/workflows/release.yml    tag v*.*.* → installer + release  (owner: R)
installer/ZenkaiBooster.iss      Inno Setup 6 script               (owner: R)
tools/ManifestSigner/            signs update manifests (console)  (owner: R)
tests/ZenkaiBooster.Tests/       xUnit tests                       (owner: R)
src/ZenkaiBooster/               the app
```

## Module ownership for v2 (each implementer edits ONLY its files)
| Owner | Files |
|---|---|
| **U** UI redesign | `UI/**` (all XAML + code-behind, new views), `ViewModels/MainViewModel.cs`, `ViewModels/RelayCommand.cs`, new `ViewModels/*` except `UpdateViewModel.cs` |
| **A** Adaptive Core Engine | new `Adaptive/**`, `Engine/BoostSession.cs`, `Engine/AdaptiveEngine.cs` (replace/delete), `Optimization/**`, `Core/RestoreCoordinator.cs` |
| **P** Updater | new `Update/**`, `ViewModels/UpdateViewModel.cs`, `App.xaml.cs`, `App.xaml`, `app.manifest` |
| **R** Release infra | repo-root files above, `installer/**`, `tools/**`, `tests/**`, `.github/**`, `src/ZenkaiBooster/ZenkaiBooster.csproj` |
| **E** Engine audit | `Monitoring/**`, `Gpu/**`, `Core/**` except `Contracts.cs`/`RestoreCoordinator.cs`, `Engine/GameDetector.cs`, `Engine/Preflight.cs`, `Engine/RestoreHandlerRegistry.cs` |

`Core/Contracts.cs` is owned by the lead – do not edit (ask in your report if you need a change).

---

## A – Adaptive Core Engine (namespace `ZenkaiBooster.Adaptive`)

Goal: find real CPU bottlenecks and competing background load with kernel ETW, then apply CPU Sets / QoS / priority
changes **only if they measurably help**, revert otherwise. Every change is journaled (existing managers) and reverted on
session end like everything else.

### Kernel scheduler analysis – `Adaptive/KernelSchedulerMonitor.cs`
`public sealed class KernelSchedulerMonitor : IDisposable`
- ctor `(BoosterConfig cfg)`; `bool Start(int gamePid)`, `void Stop()`, `bool IsRunning`, `string? LastError`.
- Real-time kernel session via TraceEvent: session name `47ZenkaiBooster-Kernel` (system-logger mode, so it does not take
  the global "NT Kernel Logger"; Windows 10+). Keywords: `ContextSwitch | Dispatcher | DeferedProcedureCalls | Interrupt |
  Process | Thread | ImageLoad` (ImageLoad for driver attribution; alternatively map DPC/ISR routine addresses with
  `EnumDeviceDrivers`/`GetDeviceDriverBaseNameW`). Stop a stale session with the same name first.
- **Duty-cycled**: capture `cfg`-independent constant windows of 3 s, then pause; `Task<SchedulerStats> CaptureAsync(TimeSpan window, CancellationToken)`
  starts/stops the kernel providers for that window only (so the per-event cost is not paid continuously).
- Computes `SchedulerStats` (see Contracts): per window: game context switches/s, involuntary preemptions/s (game thread
  switched out in state Ready/Running and the incoming thread belongs to another process), ready latency p50/p99 for game
  threads (ReadyThread timestamp → CSwitch in), DPC+ISR time % total and worst CPU, top contenders (time other processes ran
  on the CPUs where the game's hot threads were preempted, ms/s, top 8, with process names), top drivers by DPC/ISR time
  with max durations (top 6).
- Must never throw out of public methods; returns `SchedulerStats` with `Available=false, Error=...` when the session
  cannot be created (not elevated, kernel logger limits).

### Experiment engine – `Adaptive/AdaptiveCoreEngine.cs` (+ helpers)
`public sealed class AdaptiveCoreEngine : IDisposable`
- ctor `(BoosterConfig cfg, IChangeJournal journal, CpuOptimizer cpu, BackgroundManager bg, PowerManager power,
  KernelSchedulerMonitor kernel, Func<TimeSpan, FrameStats?> frameStats)`.
- `Task RunAsync(GameProcessInfo game, CancellationToken ct)` – long-running loop owned by BoostSession.
- `event Action<AdaptiveCoreStatus>? StatusChanged` (raised on thread pool, ≤ 1 Hz).
- `void BeginStop()` – no new experiments/changes after this.
- Candidate actions (each = apply via managers → returns the journal entry ids it created, revert = restore exactly those
  entries via `RestoreCoordinator.RestoreEntries`):
  1. `power-plan` – High performance / keep Ultimate, min+max processor state 100 % (AC only) (PowerManager).
  2. `game-priority` – game priority class per config (AboveNormal default) (CpuOptimizer).
  3. `game-qos` – High-QoS for game process + threads (CpuOptimizer).
  4. `contender-ecoqos` – EcoQoS + BelowNormal for the top contenders from SchedulerStats (BackgroundManager, never-touch
     respected). Only when `DeprioritizeBackgroundProcesses` is true.
  5. `contender-cpusets` – confine top contenders to the last N logical processors via CPU Sets (BackgroundManager). Only
     when `UseCpuSetsForBackground` is true (default false).
  Contender source: the kernel scheduler window; without one, the processes in `BackgroundProcessesToDeprioritize` whose
  measured CPU time (GetProcessTimes, ≥ 5 s apart) reaches the same ≥ 5 % threshold. A/B/A still decides what is kept.
  Order: candidates are tried by expected value (contender actions only when contenders take ≥ 5 % of a hot-thread core
  or DPC/ISR is not the dominant cause; power-plan only if the active plan is not already high performance).
- **Measurement protocol (A/B/A)**: baseline window 15 s → apply → settle 3 s → trial 15 s → if trial looks better:
  revert → 10 s control → if control falls back towards baseline, re-apply and mark **Kept**; else **Inconclusive** (revert).
  Primary metric: mean FPS and 1 % low from `frameStats(window)`; decision: keep when mean FPS ≥ +2 % and 1 % low not
  worse than −1 %, OR 1 % low ≥ +4 % and mean FPS not worse than −1 %. Reject windows with < 200 frames, a stall
  (> 250 ms frame), or game not in foreground → Inconclusive. Fallback objective when no frame data: ready-latency p99 and
  involuntary preemptions (−10 % to keep). Max 1 running experiment; ≥ 20 s pause between experiments; each candidate is
  tried at most twice per session; re-validate kept changes every 10 min (revert if no longer helpful).
- Never touches clocks, voltages, power limits, drivers, kernel; never realtime; never the game's CPU affinity.

### Changes to existing files (owner A)
- `Core/RestoreCoordinator.cs`: add
  `public static RestoreReport RestoreEntries(IChangeJournal journal, IEnumerable<IRestoreHandler> handlers, IReadOnlyCollection<string> entryIds)`
  (same mutex, same ordering rules, only the given ids).
- `Optimization/*`: expose what the candidates need (e.g. `int ApplyEcoQos(IEnumerable<int> pids, GameProcessInfo game,
  IChangeJournal j, out IReadOnlyList<string> entryIds)`, `ConfineProcesses(...)`, `PowerManager.Apply(...)` returning entry ids).
  Keep `BeginStop/IsStopping` semantics.
- `Engine/BoostSession.cs`: session start no longer applies CPU/power tweaks blindly. Start = watchdog → GPU driver
  settings (Chill off – real FPS cap) → pause background-download services (real disk/network contention) → frame monitor
  → AdaptiveCoreEngine.RunAsync. New `public event Action<AdaptiveCoreStatus>? AdaptiveStatusUpdated;` forwarded from the
  engine. Keep all v1 public members. `Engine/AdaptiveEngine.cs` is replaced by the new engine (delete it).
- Config (`BoosterConfig`, read-only for you – it's in Contracts): use existing fields; `EnableAdaptive` = run experiments.

## P – Auto-updater (namespace `ZenkaiBooster.Update`)

- `Update/UpdateModels.cs`:
  - `public sealed record UpdateAsset(string Name, string Url, long Size, string Sha256)` (sha256 lowercase hex)
  - `public sealed record UpdateManifest(string Version, DateTimeOffset PublishedAt, string Channel, UpdateAsset Installer, string Changelog, string? MinimumVersion)`
    with `public static UpdateManifest Parse(byte[] utf8Json)` (System.Text.Json, camelCase property names exactly:
    `version, publishedAt, channel, installer{name,url,size,sha256}, changelog, minimumVersion`; throws `FormatException`).
  - `public sealed record UpdateInfo(UpdateManifest Manifest, string TagName, string ReleaseUrl)`
  - `public sealed record DownloadProgress(long BytesReceived, long TotalBytes, double BytesPerSecond, TimeSpan? Eta)`
  - `public enum UpdateState { Idle, Checking, UpToDate, Available, Downloading, Verifying, ReadyToInstall, Installing, Failed }`
- `Update/SemVer.cs`: `public static class SemVer { bool TryParse(string s, out (int Major,int Minor,int Patch,string? Pre) v); int Compare(string a, string b); }`
  (leading "v" allowed; prerelease < release; numeric prerelease identifiers compared numerically).
- `Update/ManifestVerifier.cs`: `public static class ManifestVerifier { public const string PublicKeySpki = "<see below>"; public static bool Verify(byte[] manifestBytes, string signatureBase64, string publicKeySpkiBase64); }`
  ECDSA P-256, SHA-256, signature = base64 of DER (Rfc3279DerSequence) over the **exact manifest file bytes**.
  Public key (SubjectPublicKeyInfo, base64):
  `MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAE+5ITAAwKYfOdh8rw6sxipjHyESp7Z/NrqGOCglpy7uIXfgsitetDYlECFkJfUGDdOF7VZC+AIYStrwdlnq1SQQ==`
- `Update/UpdateService.cs`: `public sealed class UpdateService : IDisposable`
  - `Task<UpdateInfo?> CheckAsync(CancellationToken)` – `GET https://api.github.com/repos/{owner}/{repo}/releases/latest`
    (headers: `User-Agent: 47ZenkaiBooster/<version>`, `Accept: application/vnd.github+json`, `X-GitHub-Api-Version: 2022-11-28`,
    ETag/If-None-Match cache in `%LOCALAPPDATA%\47ZenkaiBooster\update-cache.json`), find assets `update-manifest.json` and
    `update-manifest.json.sig`, download both, **verify signature**, parse, ignore drafts/prereleases, return info only if
    manifest version > `AppInfo.Version`. Handle 403/429 rate limits (60/h unauthenticated) gracefully. No tokens.
  - `Task<string> DownloadAsync(UpdateInfo info, IProgress<DownloadProgress> progress, CancellationToken)` – streams the
    installer to `%LOCALAPPDATA%\47ZenkaiBooster\updates\<version>\`, real progress + speed (moving average) + ETA,
    resume not required, verifies size + SHA-256 against the signed manifest (incremental hash), deletes on mismatch and
    throws `UpdateVerificationException`. Only `https://github.com/` / `https://objects.githubusercontent.com/` /
    `https://release-assets.githubusercontent.com/` hosts allowed for downloads.
  - `bool StartInstall(UpdateInfo info, string verifiedInstallerPath)` – writes an update plan JSON, starts the
    **update helper** (`47ZenkaiBooster.exe --update-helper <planPath>` from a temp copy of the current install dir so the
    installer can replace files), elevated (`runas`) only if the install dir is not user-writable (per-machine install).
    Caller then shuts the app down (after restoring any active boost).
- `Update/UpdateHelper.cs` (`--update-helper <plan>` mode, no UI except a small progress window is optional):
  wait for the old app to exit → back up the install directory to `%LOCALAPPDATA%\47ZenkaiBooster\rollback\<oldVersion>\`
  (per-user, un-elevated) or, when elevated (per-machine), to the admin-only `<installDir>\.update-helper\rollback\<oldVersion>\`
  so the elevated helper never writes or deletes inside the user-writable data dir →
  re-verify installer hash → run `Setup.exe /VERYSILENT /SUPPRESSMSGBOXES /NORESTART /CLOSEAPPLICATIONS /NOCANCEL /DIR="<installDir>"`
  (+ `/CURRENTUSER` when the existing install is per-user) → exit code 0 → start new version un-elevated with
  `--post-update <oldVersion>` → wait ≤ 45 s for health marker `%LOCALAPPDATA%\47ZenkaiBooster\health-<newVersion>.ok`
  (written by the new app once its main window is shown) → success: delete backup after keeping the last one. Failure at any
  step: kill new instance, restore backup directory, start old version with `--update-failed "<reason>"`. Log everything.
- `ViewModels/UpdateViewModel.cs` (INotifyPropertyChanged) – bindable contract for owner U:
  `UpdateState State`, `bool IsUpdateAvailable`, `bool IsBusy` (Checking/Downloading/Verifying/Installing),
  `string? AvailableVersion`, `string? Changelog` (markdown text), `double ProgressPercent` (0–100), `string ProgressText`
  (e.g. "12,4 / 48,0 MB"), `string SpeedText` ("6,2 MB/s"), `string EtaText` ("noch 6 s"), `string StatusText`,
  `string? ErrorText`, `bool IsOverlayOpen`, `string CurrentVersion` (= AppInfo.DisplayVersion),
  commands: `CheckCommand`, `OpenOverlayCommand`, `CloseOverlayCommand`, `DownloadAndInstallCommand` (only after explicit
  click = user consent), `CancelCommand`, `OpenReleasePageCommand`.
  ctor `(Func<Task> restoreBeforeInstall)` – the MainViewModel passes a delegate that stops/restores an active boost.
  Automatic check: 10 s after start, then every 6 h while running; never downloads without consent.
- `App.xaml.cs` (owner P): handle `--update-helper <plan>`, `--post-update <oldVersion>` (write health marker after main
  window shown, show "Update auf vX installiert" toast via MainViewModel hook `public void NotifyUpdated(string oldVersion)`
  – owner U implements that method), `--update-failed "<reason>"` (MainViewModel `public void NotifyUpdateFailed(string reason)`),
  `--restore-all` (restore pending journal entries, stop stale ETW sessions, exit; used by the uninstaller, elevated).

## U – UI redesign (black/red premium)
- Palette: background #07070A / #0E0E12 surfaces, primary red #E10600, hot red #FF2A2A, deep crimson #7A0010 for
  gradients, text #F4F4F6 / secondary #9A9AA6, ok #2BD67B, warn #FFB020. Font Segoe UI Variable; numbers Bahnschrift.
  Restrained: red as accent, not everywhere.
- Keep all v1 flows/states (Searching / Ready with preflight + START / Boosting dashboard / Restoring / Error), the
  warning dialog with the exact German text, overlay window, Ctrl+O (a window key binding of the booster window, not a
  global hotkey – it does nothing while the game has focus).
- Animated background: reuse/retint `UI/AuroraBackground.cs` (opaque bitmap, ≤ 12 fps) + particles (≤ 40) — must stop when
  minimized / not visible / game in foreground. Smooth transitions between states (fade/slide, ≤ 300 ms).
- Title bar right: **animated update icon** (circular arrows; spins while `Update.IsBusy`, red pulsing dot when
  `Update.IsUpdateAvailable`; tooltip with status) bound to `MainViewModel.Update` (`UpdateViewModel`); click →
  `Update.OpenOverlayCommand`. Footer: current version (`Update.CurrentVersion`).
- **Update overlay** (in-window modal panel, not a separate window): version, changelog (render simple markdown: headings,
  bullets, bold), "Jetzt installieren" / "Später", real progress bar bound to `ProgressPercent`, bytes, speed, ETA, status
  steps (Download → Signatur prüfen → Installation → Neustart), error state with retry.
- **Adaptive Core panel** in the Boosting dashboard bound to `MainViewModel.Adaptive` (`AdaptiveCoreStatus?`): phase,
  scheduler stats (ready latency p50/p99, preemptions/s, DPC/ISR % + worst CPU), top contenders list, top drivers list,
  experiment timeline (name, outcome chip Kept/Reverted/Inconclusive, Δ %, verdict), active optimizations.
- `MainViewModel`: add `public UpdateViewModel Update { get; }` (created in ctor with restore delegate),
  `public AdaptiveCoreStatus? Adaptive` (from `BoostSession.AdaptiveStatusUpdated`, marshalled to UI ≤ 1 Hz),
  `NotifyUpdated(string oldVersion)`, `NotifyUpdateFailed(string reason)`. Remove dependency on the deleted
  `AdaptiveEngine`.

## R – Release infrastructure
- `Directory.Build.props`: Version 2.0.0, Company/Product/Copyright, `Deterministic`, `ContinuousIntegrationBuild` in CI.
- `ZenkaiBooster.csproj`: self-contained win-x64 publish profile settings (`SelfContained`, `PublishReadyToRun` true,
  no trimming — WPF), `IncludeNativeLibrariesForSelfExtract` not needed (folder publish).
- `installer/ZenkaiBooster.iss` (Inno Setup 6): AppId fixed GUID, `{autopf}\47 ZENKAI BOOSTER`, `PrivilegesRequired=admin`
  with `PrivilegesRequiredOverridesAllowed=commandline dialog` (so `/CURRENTUSER` works), x64 only, Win10 19041+,
  `CloseApplications=yes`, `RestartApplications=no`, German + English, start-menu + optional desktop icon, LZMA2 ultra,
  `[UninstallRun]` `47ZenkaiBooster.exe --restore-all` (runhidden, waituntilterminated) before files are removed,
  output `47ZenkaiBooster-Setup-x64.exe` (stable name → permanent link
  `https://github.com/amirhb259/47-zenkai-booster/releases/latest/download/47ZenkaiBooster-Setup-x64.exe`).
  Version via `/DAppVersion=...`.
- `tools/ManifestSigner` (net8.0 console): `make --version <v> --installer <file> --url <download url> --changelog <md file>
  [--channel stable] --out update-manifest.json` (writes camelCase JSON exactly per the manifest contract, UTF-8 no BOM,
  sha256 lowercase), `sign --manifest <file> --out <file.sig>` (private key PEM from env `UPDATE_SIGNING_KEY`, never from a
  file in the repo), `verify --manifest --sig --pub <spki base64>`, `keygen --out-dir <dir>`.
- `.github/workflows/ci.yml`: on push/PR → windows-latest, setup-dotnet 8, restore, build Release, `dotnet test`.
- `.github/workflows/release.yml`: on tag `v*.*.*` (+ `workflow_dispatch` with version input) → test → publish
  self-contained → optional Authenticode sign (only if secrets `CODESIGN_PFX_BASE64` + `CODESIGN_PASSWORD` exist) →
  Inno Setup (install via choco if ISCC missing) → portable zip → `SHA256SUMS.txt` → manifest via ManifestSigner with the
  changelog section for that version from `CHANGELOG.md` → sign with secret `UPDATE_SIGNING_KEY` → **self-verify** the
  signature against the public key in `ManifestVerifier.cs` → `gh release create` (GITHUB_TOKEN, `permissions: contents: write`)
  with assets: Setup exe, portable zip, `update-manifest.json`, `update-manifest.json.sig`, `SHA256SUMS.txt`.
- External download interface (document in README): stable latest links, Releases API endpoint, manifest + signature
  format so third parties (website, launcher) can verify.
- `tests/ZenkaiBooster.Tests` (xUnit, net8.0-windows, references the app project): SemVer, manifest parse + signature
  verify (sign with a test key generated in the test), tampered manifest rejected, ChangeJournal write/reload/remove/
  corrupt-file handling (temp dir), RestoreCoordinator ordering (fake handlers), FrameMonitor/frame-stats math if exposed,
  BottleneckAnalyzer rules, Adaptive decision function if exposed as a pure static method (`ExperimentDecision.Evaluate(...)`).

## E – Engine audit
- Review and improve Monitoring/, Gpu/, Core/ (except Contracts/RestoreCoordinator), GameDetector, Preflight,
  RestoreHandlerRegistry for: correctness, resource use (PDH query reuse, no per-second process enumeration where a
  cheaper API exists, handle leaks, allocations in hot paths, ETW frame session cost), and placebo removal. Keep public
  signatures that other modules use; you may add members. Also expose for tests: a pure static frame-stats function if the
  math lives in FrameMonitor (`FrameStatistics.Compute(ReadOnlySpan<double> frameTimesMs, ...)`).

## H – Hardening (review round 2)
- **Replay guards – `Optimization/RestoreGuards.cs`**: the journal lives in the user-writable data dir, so every restore
  handler validates its entry against constants compiled into the binary before doing anything elevated. Rejected entries
  are logged (WARN), reported as handled and dropped (no retry loop). Rules: services only from the compiled allow-list
  (`PausableServices`, = the default `ServicesToPause`) and only restarted when the start type is Auto/Manual; power scheme
  only if installed (unreadable list → retry); power setting only processor subgroup ProcThrottleMin/Max, 0..100, existing
  scheme; process entries only for pid > 4, not our own pid, same non-zero session, readable image, not on the compiled
  never-touch list; priority originals never Realtime/High (raise only BelowNormal → Normal/AboveNormal, lower only from
  Normal/AboveNormal/High); throttling only EXECUTION_SPEED/IGNORE_TIMER_RESOLUTION and only while our change is in place;
  CPU sets only clear or restore distinct ids that exist on this system; Chill only re-enabled; GPU preference values only
  HKCU UserGpuPreferences REG_SZ with a fully qualified path and `Key=Value;` data.
  `config.json` can only narrow these lists: `BackgroundManager.GetEffectiveServicesToPause(cfg)` = configured ∩ allow-list,
  and the compiled never-touch list always applies. High-priority contenders are no longer demoted.
- **Elevated writes in the data dir – `Core/DataDirGuard.cs`**: `Pin(dir)` opens each folder from the data dir down without
  following reparse points, checks final paths and holds the handles without FILE_SHARE_DELETE; `OpenWrite`/
  `OpenAppendHandle` refuse reparse points and hard links. Used by FileLogger, ChangeJournal, GpuPreferenceStore,
  KernelSchedulerMonitor, CsvSessionLogger, App startup folder creation, "Ordner öffnen", `AppPaths.EnsureCreated`
  (pins DataDir/LogDir/SessionDir) and `BoosterConfig.Save` (pins DataDir, temp file via `OpenWrite`). Active only when
  elevated; a failed check refuses the operation.
- **Restore mutex**: `Global\47ZenkaiBooster.Restore.<UserSID>` (fallback `Local\…<SID>`), created with a DACL for SYSTEM,
  Administrators and the user; an existing object is used only if its owner is one of those. If neither name is usable the
  restore runs without the cross-process lock.
- **"NT Kernel Logger" owner marker v2 – `Adaptive/KernelLoggerOwnership.cs`**: pid, process start, boot time, logger thread
  id + creation time. A stale global logger is stopped only when the marker is from the current boot, the owner is dead and
  the running logger's thread id and creation time match exactly; otherwise only the marker is deleted.
- **Boost sessions**: a process-wide activation gate ensures a late restore after a stuck loop can never revert a newer boost.
- **Elevated auto-start**: `--elevated-start --consented-game <pid>:<starttime>`; the boost auto-starts only for that game
  instance, once, within 60 s of startup. Anything else shows the consent dialog again.
- **Update overlay**: after a failed check the retry button checks again ("Erneut prüfen"); installing a still-known verified
  update needs its own explicitly labelled button. After `--post-update` the health marker is written before any recovery
  prompt or elevated relaunch.
