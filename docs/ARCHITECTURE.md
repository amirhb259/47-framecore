# 47 ZENKAI BOOSTER – Architecture & module contracts

Target: Windows 11, .NET 8 WPF (`src/ZenkaiBooster/ZenkaiBooster.csproj`, net8.0-windows10.0.19041.0, x64,
C# 12, nullable enabled, ImplicitUsings, AllowUnsafeBlocks). Only NuGet dependency:
`Microsoft.Diagnostics.Tracing.TraceEvent` (ETW). Everything else is documented Win32 / DXGI / PDH / AMD ADLX.

Shared types live in `src/ZenkaiBooster/Core/Contracts.cs` (namespace `ZenkaiBooster.Core`). Read it first.
Do NOT edit Contracts.cs or the csproj.

## Hard rules (all modules)
- Only documented APIs. No Realtime priority, no overclock/undervolt, no anti-cheat interaction, no kernel drivers,
  no undocumented registry tweaks. Never touch processes for which `BoosterConfig.IsNeverTouch(name)` is true.
- Every system change follows **write-ahead journaling**: read the original value → `journal.Record(kind, description, data)`
  → apply the change → if applying fails, `journal.Remove(entry.Id)`. Restores go through `IRestoreHandler`s.
- Restore handlers must be idempotent, never throw, and must work in a fresh process (the watchdog) that only
  has the journal entry – so all information needed to restore must be in `entry.Data`.
- Process entries store `pid` + `startTime` (`ProcessIdentity.GetStartTime`). On restore, if
  `!ProcessIdentity.IsSameProcess(pid, startTime)` → process is gone → return true (nothing to do).
- Public methods never throw to the caller (catch, `Log.Warn/Error`, return false/0/null) unless stated otherwise.
- P/Invoke: each file declares its own private/internal `static class ...Native` with the imports it needs
  (duplicates across files are fine). Use `[DllImport]` with `SetLastError = true` and check results.
- Logging via the static `Log` facade: `Log.Info("Power", "...")`. Log every applied and restored change.
- User-facing strings are German.

## Module map (file ownership – each implementer writes ONLY its own files)

### A – Core runtime (`Core/`, `App.xaml`, `App.xaml.cs`, `app.manifest`, `config.default.json`)
- `Core/FileLogger.cs` – `public sealed class FileLogger : ILog, IDisposable` ctor `(string logDir)`. Daily file
  `zenkai-yyyyMMdd.log`, thread-safe, flushes each line, raises `LineWritten`. Keep last 14 files.
- `Core/ChangeJournal.cs` – `public sealed class ChangeJournal : IChangeJournal` ctor `(string filePath)`; loads existing
  file (corrupt file → renamed to `.corrupt-<ticks>` and start empty, logged). Atomic persistence
  (write `*.tmp`, `File.Replace`/`File.Move(overwrite)`, FileOptions.WriteThrough), lock-protected.
- `Core/RestoreCoordinator.cs` – `public static class RestoreCoordinator` with
  `public static RestoreReport RestoreAll(IChangeJournal journal, IEnumerable<IRestoreHandler> handlers)`:
  takes named mutex `Global\47ZenkaiBooster.Restore.<UserSID>` (owner-verified, DACL-restricted; fallback `Local\…<UserSID>`; handle
  `AbandonedMutexException` as acquired), `journal.Reload()`, restores entries in **reverse creation order**,
  dispatches by `Kind`, removes entry on success, keeps on failure, entries with unknown kind are kept & logged.
- `Core/Elevation.cs` – `public static class Elevation { bool IsElevated {get;} bool RelaunchElevated(string arguments); }`
  (ShellExecute verb "runas" on `Environment.ProcessPath`; returns false if user cancels UAC – Win32 error 1223).
- `Core/Watchdog.cs` – `public static class Watchdog`
  - `public static bool SpawnFor(int parentPid)` – starts `Environment.ProcessPath --watchdog <parentPid>` hidden
    (CreateNoWindow, UseShellExecute=false; inherits elevation). Returns true if started.
  - `public static int Run(int parentPid, IChangeJournal journal, Func<IEnumerable<IRestoreHandler>> handlerFactory)` –
    opens parent with SYNCHRONIZE, waits for it to exit (if it cannot open, parent already gone). Then if
    `journal.Reload(); journal.HasPendingEntries` → `RestoreCoordinator.RestoreAll`. Retries failed entries up to 3×
    with 2 s pause. Single instance per parent via named mutex `Local\47ZenkaiBooster.Watchdog.<parentPid>`.
- `App.xaml` / `App.xaml.cs` – `ShutdownMode=OnMainWindowClose`, merges `UI/Theme.xaml`. Startup:
  1. `AppPaths.EnsureCreated()`, `Log.Instance = new FileLogger(AppPaths.LogDir)`, load `BoosterConfig.LoadOrCreate()`,
     `var journal = new ChangeJournal(AppPaths.JournalPath)`.
  2. `--watchdog <pid>` → `Watchdog.Run(pid, journal, () => Engine.RestoreHandlerRegistry.CreateAll(config))`,
     then `Shutdown(exitCode)`; no window.
  3. Single-instance mutex `Local\47ZenkaiBooster.App` (second instance → message box + exit).
  4. Crash recovery: if `journal.HasPendingEntries`: if elevated → `RestoreCoordinator.RestoreAll(...)` and log;
     if not elevated → MessageBox (German) explaining that a previous session was not fully restored, offer to restart
     elevated (`Elevation.RelaunchElevated("--recover")`) and exit if accepted. `--recover` = run recovery then continue normally.
  5. `bool autoStart = args.Contains("--elevated-start") && Elevation.IsElevated`.
  6. `MainWindow = new UI.MainWindow(new ViewModels.MainViewModel(config, journal, autoStart)); MainWindow.Show();`
  - Global handlers (`DispatcherUnhandledException`, `AppDomain.CurrentDomain.UnhandledException`,
    `TaskScheduler.UnobservedTaskException`): log; for fatal ones call `EmergencyRestore()` = `RestoreCoordinator.RestoreAll`
    with `Engine.RestoreHandlerRegistry.CreateAll(config)` (guarded, once) and show a German error box.
    Dispatcher exceptions: mark handled, restore, shutdown. `SessionEnding` + `OnExit` → `MainViewModel.Shutdown()` is
    called by MainWindow; App.OnExit additionally restores pending entries if elevated (belt and braces).
  - Expose `public static BoosterConfig Config` and `public static IChangeJournal Journal` on `App` for convenience.
- `app.manifest` – `asInvoker`, Windows 10/11 supportedOS GUID, PerMonitorV2 DPI awareness, longPathAware.
- `config.default.json` – serialized defaults of BoosterConfig with comments-free JSON (documentation copy).

### B – Optimization (`Optimization/`) namespace `ZenkaiBooster.Optimization`
- `PowerManager.cs` – `public sealed class PowerManager` ctor `(BoosterConfig cfg)`
  - `public static Guid? GetActiveScheme()`; `public static string GetSchemeName(Guid scheme)`
  - `public bool Apply(IChangeJournal journal)` – if `SwitchToHighPerformancePlan`: journal current active scheme
    (`PowerScheme`), `PowerSetActiveScheme(IntPtr.Zero, 8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c)` (if this scheme is missing
    on the system, duplicate it via `PowerDuplicateScheme` is NOT done – log + skip). If `ForceMinProcessorState100`: on the
    *now active* scheme read `PROCTHROTTLEMIN` (subgroup 54533251-82be-4824-96c1-47b60b740d00,
    setting 893dee8e-2bef-41e0-89c6-b55d0929964c) AC+DC via `PowerReadACValueIndex/PowerReadDCValueIndex`;
    if AC < 100 journal (`PowerSettingValue`) and `PowerWriteACValueIndex(...,100)` + `PowerSetActiveScheme` to apply.
    Also same for `PROCTHROTTLEMAX` (bc5038f7-23e0-4960-96da-33abaf5935ec) if < 100. Never touch DC unless AC changed.
  - `public IEnumerable<IRestoreHandler> CreateRestoreHandlers()` – handlers for `PowerScheme`, `PowerSettingValue`.
- `CpuOptimizer.cs` – `public sealed class CpuOptimizer` ctor `(BoosterConfig cfg)`
  - `public CpuTopologyInfo Topology { get; }` where `public sealed record CpuTopologyInfo(int LogicalProcessors,
    int PhysicalCores, IReadOnlyList<CpuSetEntry> CpuSets)` and
    `public sealed record CpuSetEntry(uint Id, byte Group, byte LogicalProcessorIndex, byte CoreIndex,
    byte LastLevelCacheIndex, byte EfficiencyClass, bool Parked, bool Allocated)` – from `GetSystemCpuSetInformation`.
  - `public bool ApplyToGame(GameProcessInfo game, IChangeJournal journal)` – priority class per `GamePriority`
    (`ProcessPriority`, original stored), HighQoS for the process (`SetProcessInformation(ProcessPowerThrottling)`,
    Version=1, ControlMask=PROCESS_POWER_THROTTLING_EXECUTION_SPEED(0x1), StateMask=0) → kind `ProcessPowerThrottling`
    (original state cannot be queried reliably → store originalControlMask=0, originalStateMask=0, i.e. system-managed),
    then all threads HighQoS via `SetThreadInformation(ThreadPowerThrottling)` (ControlMask=THREAD_POWER_THROTTLING_EXECUTION_SPEED 0x1,
    StateMask=0) → one `ThreadPowerThrottling` entry. Opening handles may fail (protected game / anti-cheat) → log, skip, continue.
  - `public int RefreshGameThreads(GameProcessInfo game)` – tags threads not yet seen (keeps a HashSet of tids). Returns count.
  - `public IEnumerable<IRestoreHandler> CreateRestoreHandlers()` – `ProcessPriority`, `ProcessPowerThrottling`
    (restore: ControlMask=0/StateMask=0 = system managed), `ThreadPowerThrottling` (enumerate threads via Toolhelp32,
    set ControlMask=0/StateMask=0).
- `BackgroundManager.cs` – `public sealed class BackgroundManager` ctor `(BoosterConfig cfg, CpuOptimizer cpu)`
  - `public int PauseServices(IChangeJournal journal)` – for each name in `ServicesToPause` (if `PauseServices`): if
    the service exists and is Running and can be stopped (`ServiceController`, AcceptStop / try), journal `ServiceStopped`
    then stop with 15 s timeout. Failures (access denied / protected services like UsoSvc, DoSvc) → log, remove entry, continue.
    Never touch start type. Returns number stopped.
  - `public int DeprioritizeProcesses(GameProcessInfo game, IChangeJournal journal)` – re-callable; for processes whose
    name is in `BackgroundProcessesToDeprioritize`, not never-touch, not the game, in the user's session, and not already
    handled (pid+startTime set): if priority is Normal or higher → journal `ProcessPriority` and set BELOW_NORMAL;
    and EcoQoS (`ProcessPowerThrottling` with ControlMask=StateMask=EXECUTION_SPEED) journaled. Returns count newly handled.
    If `CloseOneDriveDuringSession`: OneDrive is closed via `OneDrive.exe /shutdown` (journal `ProcessClosed` with image path,
    arguments "/background"); restore relaunches it un-elevated via `explorer.exe "<path>"` – arguments are not supported
    through explorer, acceptable.
  - `public int SetBackgroundConfinement(bool enabled, GameProcessInfo game, IChangeJournal journal)` – when enabled: assigns
    `SetProcessDefaultCpuSets` of every deprioritized background process to the last `BackgroundLogicalProcessorCount`
    logical processors' CPU set ids (from `cpu.Topology`; original read via `GetProcessDefaultCpuSets` and journaled as
    `ProcessDefaultCpuSets`). When disabled: restores those entries immediately (and removes them from the journal).
    Returns number of processes changed.
  - `public bool BackgroundConfinementActive { get; }`
  - `public IEnumerable<IRestoreHandler> CreateRestoreHandlers()` – `ServiceStopped` (start + wait 15 s; already running = true),
    `ProcessDefaultCpuSets` (restore original ids or NULL/0 to clear), `ProcessClosed`. NOTE: `ProcessPriority` and
    `ProcessPowerThrottling` handlers are provided by CpuOptimizer – do not duplicate kinds. To restore an EcoQoS process
    the CpuOptimizer `ProcessPowerThrottling` handler must restore `originalControlMask/originalStateMask` exactly as stored.

### C – GPU (`Gpu/`) namespace `ZenkaiBooster.Gpu`
- `GpuManager.cs` (+ any helper files under `Gpu/`) – `public sealed class GpuManager : IDisposable` ctor `(BoosterConfig cfg)`
  - `public void Initialize()` – initializes ADLX (`amdadlx64.dll`, `ADLXInitialize`) – never throws; sets `AdlxAvailable`.
  - `public bool AdlxAvailable { get; }`
  - `public IReadOnlyList<GpuAdapter> EnumerateAdapters()` – DXGI (`CreateDXGIFactory1`, `IDXGIFactory1::EnumAdapters1`,
    `IDXGIAdapter1::GetDesc1`; skip software adapter flag). IsIntegrated: AMD/Intel adapter with DedicatedVideoMemory < 1 GiB
    (the Ryzen 7000 iGPU "AMD Radeon(TM) Graphics" has ~512 MB).
  - `public GpuAdapter? DetectGameAdapter(int pid)` – PDH wildcard counter
    `\GPU Engine(pid_<pid>_*engtype_3D)\Utilization Percentage` sampled twice ~1 s apart; group by `luid_0x%08X_0x%08X`
    (high_low) and pick the luid with highest summed utilization (if all 0, pick luid that appears at all). Map to adapter
    by LUID. Returns null if unknown.
  - `public GpuTelemetry ReadTelemetry(GpuAdapter? gameAdapter)` – prefers ADLX for the discrete AMD GPU
    (`IADLXPerformanceMonitoringServices::GetCurrentGPUMetrics` → usage, clock, VRAM clock, temperature, hotspot, power,
    VRAM; total VRAM from IADLXGPU::TotalVRAM). Chill and FRTC state from `IADLX3DSettingsServices` (`GetChill`,
    `GetFrameRateTargetControl`). Fallback: PDH `\GPU Engine(*engtype_3D)\Utilization Percentage` summed for the adapter LUID
    (max 100) and `\GPU Adapter Memory(*)\Dedicated Usage`. Never throws; returns `GpuTelemetry.None` on total failure.
  - `public bool ApplyDriverSettings(IChangeJournal journal)` – if `DisableRadeonChill` and Chill is supported and enabled on
    the discrete AMD GPU: journal `AdlxChill` (wasEnabled=true) then `SetEnabled(false)`. Nothing else (no FRTC change,
    no clocks, no power limits).
  - `public GpuPreference GetGpuPreference(string exePath)` – parse `GpuPreference=N;` from
    `HKCU\Software\Microsoft\DirectX\UserGpuPreferences` value named exactly the exe path. Missing value or no
    GpuPreference token → `NotSet`.
  - `public bool SetHighPerformancePreference(string exePath)` – PERSISTENT user-requested fix (the same thing Settings →
    System → Display → Graphics does): backs up the original string (or "absent") into `AppPaths.GpuPreferenceBackupPath`
    (JSON map exePath → original) **only if no backup exists yet for that path**, then writes `GpuPreference=2;` while
    preserving other `key=value;` tokens in the string (e.g. `AppStatus=0;`). Not journaled (intentionally persistent).
  - `public bool RevertGpuPreference(string exePath)` – restores from backup file and removes backup entry.
  - `public IEnumerable<IRestoreHandler> CreateRestoreHandlers()` – `AdlxChill` (re-enable if wasEnabled; creating its own
    ADLX init if needed in the watchdog process), and `RegistryValue` (generic HKCU/HKLM value restore: existed=false →
    delete value; else write originalValue with valueKind).
  - ADLX interop: ADLX is a C/C++ SDK whose interfaces are plain vtables (see GPUOpen `ADLX` repo, `SDK/Include/*.h`, the C
    variants `ISystem.h`, `IPerformanceMonitoring.h`, `I3DSettings.h`, `ICollections.h`, `IGPU...`). Call through
    function pointers (`delegate* unmanaged[Stdcall]<...>`) by **exact vtable index taken from the headers**. Load via
    `NativeLibrary.TryLoad("amdadlx64.dll")`, `ADLXQueryFullVersion`/`ADLXInitialize(ADLX_FULL_VERSION, &system)`,
    `ADLXTerminate()` on Dispose. Release every interface you acquire. Any failure → `AdlxAvailable=false` and PDH fallback.
    Wrap every native call in try/catch; an access violation cannot be caught, so validate pointers and indices carefully.

### D – Monitoring (`Monitoring/`) namespace `ZenkaiBooster.Monitoring`
- `FrameMonitor.cs` – `public sealed class FrameMonitor : IDisposable` ctor `()`
  - `public bool Start(int pid)` – real-time ETW session `47ZenkaiBooster-Frames` via TraceEvent (`TraceEventSession`,
    stop stale session with same name first). Enable provider `Microsoft-Windows-DXGI` (CA11C036-0102-4A2D-A6AD-F03CFED5D3C9),
    keyword 0x1 (or all), level Informational, process the `Present_Start` events (event id 42; via `source.Dynamic.All`
    filter by ProviderGuid+ID) for the given pid; timestamp deltas between consecutive Present_Start = frame times
    (same as PresentMon "MsBetweenPresents"). Also enable `Microsoft-Windows-D3D9` is NOT needed. Processing runs on a
    background thread. Requires admin – return false with `LastError` if not elevated.
  - `public void Stop()`, `public bool IsRunning`, `public string? LastError`
  - `public FrameStats? GetStats(TimeSpan window)` – stats over frames in the last `window` (avg FPS = frames/sum,
    1% low = FPS of the 99th-percentile frame time … use the "average of the slowest 1 %" method; 0.1 % likewise).
    `RecentFrameTimesMs` = last ≤240 frame times. Null if < 2 frames.
- `SystemMonitor.cs` – `public sealed class SystemMonitor : IDisposable` ctor `()`
  - `public CpuTelemetry Sample(int? gamePid)` – stateful deltas: `GetSystemTimes` for total; per-logical-processor load
    via PDH `\Processor Information(*)\% Processor Utility` (fallback `% Processor Time`); effective clock via
    `\Processor Information(_Total)\% Processor Performance` × `Processor Frequency` / 100; game process share via
    `GetProcessTimes`; hottest game thread via thread enumeration + `GetThreadTimes` deltas (OpenThread
    THREAD_QUERY_LIMITED_INFORMATION). First call returns zeros.
- `BottleneckAnalyzer.cs` – `public static class BottleneckAnalyzer`
  `public static (Bottleneck Verdict, string Text) Analyze(FrameStats? frames, CpuTelemetry? cpu, GpuTelemetry? gpu, GpuAdapter? gameAdapter)`
  Rules (German text): gameAdapter?.IsIntegrated → WrongGpu (critical: "Spiel läuft auf der iGPU …"); FRTC enabled & FPS ≈ cap
  → FrameCapped; GPU util ≥ 92 % → GpuBound; hottest game thread ≥ 85 % of one core and GPU util < 80 % → CpuGameThreadBound
  ("Engine/Game-Thread limitiert – typisch für Server-Skripte/Lua, viele Entities"); total CPU ≥ 90 % → CpuBound;
  background ≥ 15 % and GPU < 80 % → BackgroundLoad; else Balanced/Unknown (no frames).
- `CsvSessionLogger.cs` – `public sealed class CsvSessionLogger : IDisposable` ctor `(string directory)` creating
  `session-yyyyMMdd-HHmmss.csv` (invariant culture, `;`-free comma CSV with header) and `public void Append(MetricsSnapshot s)`.

### E – Engine (`Engine/`) namespace `ZenkaiBooster.Engine`
- `GameDetector.cs` – `public sealed class GameDetector : IGameDetector` ctor `(BoosterConfig cfg)`; polls every 1 s on a
  background timer (`Process.GetProcessesByName` for each configured name); raises events (on thread pool – UI marshals).
  Fills ImagePath via `QueryFullProcessImageName` (may be null when not permitted) and StartTime via ProcessIdentity.
- `RestoreHandlerRegistry.cs` – `public static class RestoreHandlerRegistry { public static IReadOnlyList<IRestoreHandler> CreateAll(BoosterConfig cfg); }`
  – concatenates handlers of PowerManager, CpuOptimizer, BackgroundManager, GpuManager (GpuManager created without ADLX init
  – its AdlxChill handler initializes lazily). Assert no duplicate kinds (log if any).
- `Preflight.cs` – `public static class Preflight { public static IReadOnlyList<DiagnosticFinding> Run(GameProcessInfo game, GpuManager gpu, BoosterConfig cfg); }`
  Findings: game adapter (iGPU → Critical with FixActionId "gpu-pref"); GPU preference not HighPerformance on a system with
  >1 adapter → Warning, FixActionId "gpu-pref"; active power plan name; Radeon Chill on (Info, fixed during boost);
  FRTC on with cap (Warning – "FPS-Limit im Treiber aktiv: N"); ADLX unavailable (Info). German text.
  Also `public static bool ExecuteFix(string fixActionId, GameProcessInfo game, GpuManager gpu)` – "gpu-pref" →
  `gpu.SetHighPerformancePreference(game.ImagePath)` (requires ImagePath; note: takes effect after game restart).
- `AdaptiveEngine.cs` – `public sealed class AdaptiveEngine` ctor `(BoosterConfig cfg, BackgroundManager bg, CpuOptimizer cpu, IChangeJournal journal)`
  `public IReadOnlyList<string> Evaluate(MetricsSnapshot s, GameProcessInfo game)` – hysteresis (condition must hold for 5
  consecutive snapshots, at most one action per 10 s): CpuBound/BackgroundLoad/CpuGameThreadBound with background ≥ 10 % →
  `bg.SetBackgroundConfinement(true, …)` (if not yet active); GpuBound or Balanced for 30 s while confinement active and
  config `UseCpuSetsForBackground` false → disable confinement again; every evaluation `cpu.RefreshGameThreads(game)` and every
  10 s `bg.DeprioritizeProcesses(game, journal)` (catch new background processes). Returns German action descriptions.
  Never changes clocks/voltages.
- `BoostSession.cs` – `public sealed class BoostSession : IDisposable`
  ctor `(BoosterConfig cfg, IChangeJournal journal)` – creates PowerManager, CpuOptimizer, BackgroundManager, GpuManager
  (Initialize), FrameMonitor, SystemMonitor, AdaptiveEngine. Exposes `public GpuManager Gpu { get; }`.
  - `public bool IsActive { get; }`, `public GameProcessInfo? Game { get; }`, `public GpuAdapter? GameAdapter { get; }`
  - `public event Action<MetricsSnapshot>? MetricsUpdated; public event Action<string>? ActionLogged;` (raised on thread pool)
  - `public Task<bool> StartAsync(GameProcessInfo game, IProgress<string>? progress, CancellationToken ct = default)` – requires
    elevation (returns false + ActionLogged message otherwise). Order: `Watchdog.SpawnFor(Environment.ProcessId)` →
    power → GPU driver settings → services → game CPU → background processes (+ confinement if config) → detect game
    adapter → FrameMonitor.Start → CSV → monitoring loop (Task, `MonitorIntervalMs`): stats over last 5 s, CPU sample,
    GPU telemetry, analyzer, adaptive (if enabled), CSV append, raise MetricsUpdated. Each step reports German progress text
    and failures are logged + reported but do not abort the session.
  - `public Task<RestoreReport> StopAndRestoreAsync()` – stops loop & monitors, `RestoreCoordinator.RestoreAll(journal,
    RestoreHandlerRegistry.CreateAll(cfg))`, idempotent.
  - `public IReadOnlyList<DiagnosticFinding> RunPreflight(GameProcessInfo game)` → `Preflight.Run`.
  - Dispose → StopAndRestoreAsync().GetAwaiter().GetResult() if active.

### F – UI (`UI/`, `ViewModels/`) namespaces `ZenkaiBooster.UI`, `ZenkaiBooster.ViewModels`
- `UI/Theme.xaml` – ResourceDictionary: colors (near-black #07080C background, neon accent #FF6A00 → #FFB300 gradient
  "Zenkai orange", secondary cyan #00E5FF, danger #FF3B5C, ok #2BFF88), fonts (Segoe UI Variable / Bahnschrift for numbers),
  styles for Buttons, tiles (Border), TextBlocks, ScrollViewer, a "GlowButton" style.
- `UI/MainWindow.xaml(.cs)` – single dark borderless window (WindowChrome, custom title bar with min/close, 1180×760,
  resizable). Animated background: slowly drifting blurred radial gradient blobs (Storyboards) + a lightweight particle
  canvas (`UI/ParticleField.cs`, CompositionTarget.Rendering, ~60 particles). States driven by `MainViewModel.State`:
  - `Searching`: centered pulsing text "nanos world wird gesucht …" (opacity+scale pulse) with a radar/spinner ring.
  - `Ready`: game found (name + PID), preflight findings list (colored by severity, fix buttons bound to `FixCommand`),
    big circular animated START button (rotating gradient ring, glow pulse, hover scale).
  - `Boosting`: dashboard tiles – FPS (big), 1 % low, 0.1 % low, frametime ms, live frametime graph
    (`UI/FrameTimeGraph.cs` FrameworkElement drawing polyline from `RecentFrameTimesMs`), CPU total / game / hottest thread,
    per-core bars, GPU util/clock/temp/hotspot/power/VRAM (show "—" when null), bottleneck verdict banner (color by verdict),
    scrolling action log, overlay toggle, button "BOOST BEENDEN & WIEDERHERSTELLEN".
  - `Restoring` / `Error` states with text.
  On close: `vm.Shutdown()` (restores synchronously if active) before window closes.
- `UI/WarningDialog.xaml(.cs)` – modal dark dialog, warning icon, text exactly:
  "Dieses Tool führt tiefgreifende Systemänderungen aus und benötigt Administratorrechte. Stimmt ihr zu, wird der gesamte PC
  auf maximale Leistung für nanos world gesetzt." plus a bullet list of what will change (from config) and that everything is
  reverted automatically. Checkbox "Ich habe verstanden und stimme zu" must be checked to enable "ZUSTIMMEN & STARTEN";
  "Abbrechen". `public static bool Confirm(Window owner, BoosterConfig cfg)`.
- `UI/OverlayWindow.xaml(.cs)` – small topmost, transparent, click-through (WS_EX_TRANSPARENT | WS_EX_LAYERED |
  WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE via SetWindowLongPtr), top-left corner, shows FPS / 1 % low / frametime / CPU / GPU / temp;
  `public void Update(MetricsSnapshot s)`.
- `ViewModels/MainViewModel.cs` – `public sealed class MainViewModel : INotifyPropertyChanged, IDisposable`
  ctor `(BoosterConfig config, IChangeJournal journal, bool autoStart)`. Own tiny `RelayCommand` in `ViewModels/RelayCommand.cs`.
  Creates `GameDetector` + lazily `BoostSession`. Properties for all bindings, `State` enum `AppState { Searching, Ready,
  Boosting, Restoring, Error }`, `ObservableCollection<string> ActionLog`, `ObservableCollection<DiagnosticFinding> Findings`.
  Commands: `StartCommand` (WarningDialog.Confirm → if not elevated: `Elevation.RelaunchElevated("--elevated-start")` and
  `Application.Current.Shutdown()`; else `session.StartAsync`), `StopCommand`, `FixCommand` (param = DiagnosticFinding),
  `ToggleOverlayCommand`, `OpenLogFolderCommand`. When `autoStart` and a game is detected → start without dialog (consent given
  in the un-elevated instance). Game exit while boosting → automatic restore, back to Searching. Marshal events via
  `Application.Current.Dispatcher`. `public void Shutdown()` – idempotent synchronous restore + dispose.
  Preflight runs when the game is detected (on a background Task; needs a temporary GpuManager when not boosting).
