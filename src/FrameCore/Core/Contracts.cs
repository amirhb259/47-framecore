// =====================================================================================
//  47 FRAMECORE – shared contracts.
//  Every module compiles against the types in this file. Do not change signatures here
//  without updating all implementers.
// =====================================================================================
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.IO;

namespace FrameCore.Core;

// ------------------------------------------------------------------ paths
public static class AppPaths
{
    public static string DataDir { get; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "47FrameCore");
    public static string LogDir => Path.Combine(DataDir, "logs");
    public static string SessionDir => Path.Combine(DataDir, "sessions");
    public static string JournalPath => Path.Combine(DataDir, "journal.json");
    public static string ConfigPath => Path.Combine(DataDir, "config.json");
    public static string GpuPreferenceBackupPath => Path.Combine(DataDir, "gpu_preference_backup.json");

    /// <summary>
    /// Creates the data folders. Goes through <see cref="DataDirGuard"/> so an elevated process never creates folders
    /// through a planted junction; a folder chain that fails the check is simply not created (the following guarded file
    /// operation then refuses as well).
    /// </summary>
    public static void EnsureCreated()
    {
        DataDirGuard.Pin(DataDir)?.Dispose();
        DataDirGuard.Pin(LogDir)?.Dispose();
        DataDirGuard.Pin(SessionDir)?.Dispose();
    }
}

// ------------------------------------------------------------------ logging
public enum LogLevel { Debug, Info, Warn, Error }

public sealed record LogLine(DateTime Time, LogLevel Level, string Source, string Message);

public interface ILog
{
    void Write(LogLevel level, string source, string message, Exception? ex = null);
    event Action<LogLine>? LineWritten;
}

/// <summary>Static facade. App sets Log.Instance at startup (FileLogger). Never throws.</summary>
public static class Log
{
    public static ILog? Instance { get; set; }
    public static void Debug(string src, string msg) => Safe(LogLevel.Debug, src, msg, null);
    public static void Info(string src, string msg) => Safe(LogLevel.Info, src, msg, null);
    public static void Warn(string src, string msg, Exception? ex = null) => Safe(LogLevel.Warn, src, msg, ex);
    public static void Error(string src, string msg, Exception? ex = null) => Safe(LogLevel.Error, src, msg, ex);

    private static void Safe(LogLevel l, string s, string m, Exception? e)
    {
        try { Instance?.Write(l, s, m, e); } catch { /* logging must never crash the app */ }
    }
}

// ------------------------------------------------------------------ change journal (write-ahead)
/// <summary>Kinds of reversible system changes. Data keys documented per kind.</summary>
public static class ChangeKinds
{
    /// Data: "originalScheme" (GUID string)
    public const string PowerScheme = "PowerScheme";
    /// Data: "scheme","subgroup","setting" (GUID strings), "acValue","dcValue" (uint as string)
    public const string PowerSettingValue = "PowerSettingValue";
    /// Data: "serviceName"   (service was Running before and was stopped by us; restore = start it)
    public const string ServiceStopped = "ServiceStopped";
    /// Data: "pid","startTime" (FILETIME long), "originalPriorityClass" (uint)
    public const string ProcessPriority = "ProcessPriority";
    /// Data: "pid","startTime","originalControlMask","originalStateMask" (uint) – PROCESS_POWER_THROTTLING_STATE
    public const string ProcessPowerThrottling = "ProcessPowerThrottling";
    /// Data: "pid","startTime"  – we tagged all threads High-QoS; restore = reset every thread's throttling state to system default
    public const string ThreadPowerThrottling = "ThreadPowerThrottling";
    /// Data: "pid","startTime","originalCpuSetIds" (comma separated uint, empty = no default CPU sets)
    public const string ProcessDefaultCpuSets = "ProcessDefaultCpuSets";
    /// Data: "imagePath","arguments"   (process gracefully closed by us; restore = relaunch un-elevated)
    public const string ProcessClosed = "ProcessClosed";
    /// Data: "hive" ("HKCU"/"HKLM"),"keyPath","valueName","existed" ("true"/"false"),"originalValue","valueKind" (RegistryValueKind name)
    public const string RegistryValue = "RegistryValue";
    /// Data: "gpuIndex" (int), "wasEnabled" ("true"/"false")   – ADLX global Radeon Chill
    public const string AdlxChill = "AdlxChill";
    /// Data: "pid","startTime","originalMemoryPriority" (uint, MEMORY_PRIORITY_* 1..5) – SetProcessInformation(ProcessMemoryPriority)
    public const string ProcessMemoryPriority = "ProcessMemoryPriority";
    /// <summary>ELITE: GPU scheduling priority class of the game process (D3DKMT).</summary>
    public const string EliteGpuPriority = "EliteGpuPriority";
    /// <summary>ELITE: default CPU sets of the game / an active background process (core partition).</summary>
    public const string EliteCpuSets = "EliteCpuSets";
    /// <summary>ELITE: AC value of EPP / boost mode / core parking in the active power scheme.</summary>
    public const string ElitePowerSetting = "ElitePowerSetting";
    /// Data: "gpuIndex" (int), "uniqueId" (int), "deviceId" (hex), "gpuName", "wasEnabled" ("true"/"false"),
    /// "originalFps" (int, empty = unknown), "appliedFps" (int) – ADLX global Frame Rate Target Control (AMD)
    public const string AdlxFrtc = "AdlxFrtc";
    /// Data: "profileName" (DRS profile the setting was written to), "scope" ("app"/"global"), "appName" (exe file name),
    /// "existed" ("true" = user value in that profile before, "false" = absent/inherited/predefined → delete on restore),
    /// "originalValue" (uint, FRL_FPS value before), "appliedValue" (uint) – NVAPI DRS "Frame Rate Limiter" (FRL_FPS_ID)
    public const string NvDrsFrameLimit = "NvDrsFrameLimit";
    /// Data: "deviceId" (hex), "gpuName", "luid" (hint only, changes across reboots), "wasEnabled" ("true"/"false"),
    /// "originalValue" (int), "appliedFps" (int) – IGCL global CTL_3D_FEATURE_FRAME_LIMIT (Intel)
    public const string IgclFrameLimit = "IgclFrameLimit";
}

public sealed class JournalEntry
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Kind { get; set; } = "";
    public string Description { get; set; } = "";
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
    public Dictionary<string, string> Data { get; set; } = new();

    public string Get(string key, string fallback = "") => Data.TryGetValue(key, out var v) ? v : fallback;
}

public interface IChangeJournal
{
    string FilePath { get; }
    IReadOnlyList<JournalEntry> Entries { get; }
    bool HasPendingEntries { get; }

    /// <summary>
    /// Records a change and flushes the journal to disk atomically BEFORE the caller applies the change
    /// (write-ahead). If the caller then fails to apply the change it must call Remove(entry.Id).
    /// Thread-safe.
    /// </summary>
    /// <exception cref="JournalWriteException">
    /// The entry could not be persisted; it is discarded and the caller must NOT apply the change.
    /// </exception>
    JournalEntry Record(string kind, string description, IDictionary<string, string> data);

    /// <summary>Removes an entry (after successful restore or failed apply) and flushes. Thread-safe.</summary>
    void Remove(string entryId);

    /// <summary>Reloads entries from disk (used by the watchdog process).</summary>
    void Reload();
}

public interface IRestoreHandler
{
    string Kind { get; }
    /// <summary>
    /// Reverts one change. Return true when reverted OR no longer applicable (e.g. process gone) – the entry
    /// is then removed. Return false on a transient failure – the entry is kept for a later retry.
    /// Must never throw.
    /// </summary>
    bool Restore(JournalEntry entry);
}

public sealed record RestoreReport(int Restored, int Failed, IReadOnlyList<string> Messages);

// ------------------------------------------------------------------ process identity
/// <summary>pid + creation FILETIME uniquely identifies a process (pids are recycled).</summary>
public static class ProcessIdentity
{
    private const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint access, bool inherit, int pid);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetProcessTimes(IntPtr h, out long creation, out long exit, out long kernel, out long user);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr h);

    /// <summary>Creation time as FILETIME, 0 if the process cannot be queried.</summary>
    public static long GetStartTime(int pid)
    {
        IntPtr h = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (h == IntPtr.Zero) return 0;
        try { return GetProcessTimes(h, out var c, out _, out _, out _) ? c : 0; }
        finally { CloseHandle(h); }
    }

    public static bool IsSameProcess(int pid, long startTime) => startTime != 0 && GetStartTime(pid) == startTime;
}

// ------------------------------------------------------------------ game
/// <summary>Detection stage of the game: no validated instance / validated but no game window yet / window exists.</summary>
public enum GameDetectionStage { Searching, Starting, Running }

/// <summary>How a game instance ended.</summary>
public enum GameExitKind { Unknown, Normal, Crash }

/// <summary>Exit classification of a game instance. <see cref="Reason"/> is German, for the log / UI.</summary>
public sealed record GameExitInfo(GameExitKind Kind, int? ExitCode, string Reason)
{
    public bool IsCrash => Kind == GameExitKind.Crash;
}

/// <summary>
/// One game instance, identified by <see cref="Pid"/> + <see cref="StartTime"/> (creation FILETIME; pids are recycled).
/// The init-only properties are filled by the detector; their defaults keep instances created elsewhere (tests, design
/// preview) on their previous meaning – in particular <see cref="Stage"/> defaults to <see cref="GameDetectionStage.Running"/>.
/// </summary>
public sealed record GameProcessInfo(int Pid, string Name, string? ImagePath, long StartTime)
{
    /// <summary>Starting = validated process without a game window yet (loading), Running = game window exists.</summary>
    public GameDetectionStage Stage { get; init; } = GameDetectionStage.Running;
    /// <summary>True when <see cref="ImagePath"/> passed the install-layout validation.</summary>
    public bool IsPathValidated { get; init; }
    /// <summary>Install root (folder containing Engine\ and NanosWorld\), null when not validated.</summary>
    public string? InstallRoot { get; init; }
    /// <summary>Visible top-level game window (Running only), IntPtr.Zero otherwise.</summary>
    public IntPtr WindowHandle { get; init; }
    /// <summary>Window class of <see cref="WindowHandle"/> (expected: "UnrealWindow").</summary>
    public string? WindowClass { get; init; }
    /// <summary>ProductVersion from the exe's version resource (e.g. "++UE5+Release-5.7-CL-…"), null when absent.</summary>
    public string? ProductVersion { get; init; }
    /// <summary>German note on the version-resource check (soft signal), e.g. "bestätigt (nanos world)".</summary>
    public string? MetadataNote { get; init; }
    /// <summary>3D engine utilization of the process in % (informational sample when the window appeared), null if unknown.</summary>
    public double? RenderActivityPercent { get; init; }
    /// <summary>Set only on the instance passed to <see cref="IGameDetector.GameExited"/>.</summary>
    public GameExitInfo? Exit { get; init; }

    /// <summary>Validated and the game window exists – the only state in which a boost may start.</summary>
    public bool IsReadyForBoost => Stage == GameDetectionStage.Running;
}

public interface IGameDetector : IDisposable
{
    GameProcessInfo? Current { get; }
    /// <summary>Searching when <see cref="Current"/> is null, otherwise its stage.</summary>
    GameDetectionStage Stage { get; }
    /// <summary>A new validated instance (Stage Starting, or Running when its window already exists).</summary>
    event Action<GameProcessInfo>? GameStarted;
    /// <summary>The current instance moved from Starting to Running (its game window appeared). Raised at most once per instance.</summary>
    event Action<GameProcessInfo>? GameStageChanged;
    /// <summary>The instance exited; the argument carries <see cref="GameProcessInfo.Exit"/>.</summary>
    event Action<GameProcessInfo>? GameExited;
    void Start();
    /// <summary>True while the main window is minimised/hidden: the search polls less often. Never throws.</summary>
    void SetIdle(bool idle);
}

// ------------------------------------------------------------------ GPU
public sealed record GpuAdapter(string Name, long Luid, uint VendorId, uint DeviceId, ulong DedicatedVideoMemoryBytes, bool IsIntegrated);

/// <summary>Windows per-app graphics preference (HKCU\Software\Microsoft\DirectX\UserGpuPreferences).</summary>
public enum GpuPreference { NotSet = -1, LetWindowsDecide = 0, PowerSaving = 1, HighPerformance = 2 }

public sealed record GpuTelemetry(
    bool Available,
    string Source,              // "ADLX" (AMD), "NVML" (NVIDIA), "PDH", "none"
    string? Name,
    double? UtilizationPercent,
    double? ClockMhz,
    double? MemoryClockMhz,
    double? TemperatureC,
    double? HotspotC,
    double? PowerW,
    double? VramUsedMb,
    double? VramTotalMb,
    bool? ChillEnabled,
    bool? FrtcEnabled,
    int? FrtcMaxFps)
{
    public static GpuTelemetry None { get; } = new(false, "none", null, null, null, null, null, null, null, null, null, null, null, null);

    /// <summary>
    /// Clock reduction reasons: direct from NVML / IGCL, derived from sensors for ADLX (<see cref="GpuThrottleInfo.Derived"/>);
    /// null when the source has neither.
    /// </summary>
    public GpuThrottleInfo? Throttle { get; init; }

    public double? FanRpm { get; init; }
    public double? VoltageMv { get; init; }
}

// ------------------------------------------------------------------ monitoring
public sealed record FrameStats(
    double Fps,
    double AvgFrameTimeMs,
    double OnePercentLowFps,
    double PointOnePercentLowFps,
    double MaxFrameTimeMs,
    int SampleCount,
    IReadOnlyList<double> RecentFrameTimesMs)    // newest last, max ~240 entries for graphing
{
    /// <summary>Frames of the window longer than 2× the rolling median (and ≥ 4 ms above it) – stutter spikes.</summary>
    public int SpikeCount { get; init; }

    /// <summary><see cref="SpikeCount"/> scaled to one minute of covered time.</summary>
    public double SpikesPerMinute { get; init; }

    /// <summary>Frame-time percentiles (ms, nearest rank over the window); 0 when not computed.</summary>
    public double P95FrameTimeMs { get; init; }
    public double P99FrameTimeMs { get; init; }
    public double P999FrameTimeMs { get; init; }

    /// <summary>Frame-time jitter: mean absolute difference of consecutive frame times (ms). Lower = more even pacing.</summary>
    public double JitterMs { get; init; }

    /// <summary>Frames longer than the hitch threshold (250 ms) and their summed length. Pauses &gt; 1 s never reach the buffer.</summary>
    public int HitchCount { get; init; }
    public double HitchTimeMs { get; init; }

    /// <summary>
    /// True when the window holds enough frames for a meaningful 0.1 % low / P99.9 (at least
    /// <c>FrameStatistics.MinFramesForTail</c> frames, i.e. two or more frames in the 0.1 % tail).
    /// </summary>
    public bool TailReliable { get; init; }
}

public sealed record CpuTelemetry(
    double TotalPercent,                 // whole machine 0..100
    double GameProcessPercent,           // game share of whole machine 0..100
    double HottestGameThreadPercent,     // busiest game thread as % of ONE logical core 0..100
    int HottestGameThreadId,
    double BackgroundPercent,            // Total - Game, clamped >= 0
    IReadOnlyList<double> PerLogicalProcessorPercent,
    double? EffectiveClockMhz);          // average processor frequency if available

public enum Bottleneck { Unknown, GpuBound, CpuGameThreadBound, CpuBound, WrongGpu, FrameCapped, BackgroundLoad, Balanced }

public sealed record MetricsSnapshot(
    DateTime Time,
    FrameStats? Frames,
    CpuTelemetry? Cpu,
    GpuTelemetry? Gpu,
    Bottleneck Verdict,
    string VerdictText)
{
    /// <summary>Evidence-based bottleneck report with hysteresis (primary + secondary limits); null before the first sample.</summary>
    public BottleneckReport? Report { get; init; }

    /// <summary>System pressure counters of this sample (RAM, disk, CPU performance limit); null when not sampled.</summary>
    public SystemPressure? Pressure { get; init; }
}

// ------------------------------------------------------------------ configuration
public sealed partial class BoosterConfig
{
    public List<string> GameProcessNames { get; set; } = new() { "NanosWorld-Win64-Shipping" };

    // power
    public bool SwitchToHighPerformancePlan { get; set; } = true;
    public bool ForceMinProcessorState100 { get; set; } = true;

    // CPU
    public bool SetGameHighQos { get; set; } = true;
    /// "Normal" | "AboveNormal" | "High"   (Realtime is intentionally not supported)
    public string GamePriority { get; set; } = "AboveNormal";
    /// Confine deprioritized background processes via CPU Sets (which ones: see TopologyAwareBackgroundCpuSets; otherwise
    /// the last N logical processors).
    public bool UseCpuSetsForBackground { get; set; } = false;
    public int BackgroundLogicalProcessorCount { get; set; } = 2;

    // background
    public bool PauseServices { get; set; } = true;
    public List<string> ServicesToPause { get; set; } = new() { "wuauserv", "UsoSvc", "BITS", "DoSvc", "WSearch", "DiagTrack" };
    public bool DeprioritizeBackgroundProcesses { get; set; } = true;
    public List<string> BackgroundProcessesToDeprioritize { get; set; } = new()
    {
        "OneDrive", "msedge", "chrome", "firefox", "opera", "brave", "Teams", "ms-teams",
        "EpicGamesLauncher", "EADesktop", "Battle.net", "steamwebhelper", "Spotify", "Dropbox", "GoogleDriveFS"
    };
    public bool CloseOneDriveDuringSession { get; set; } = false;

    /// Processes that are never touched (anti-cheat, security, core OS). Matched case-insensitively without ".exe".
    public List<string> NeverTouchProcesses { get; set; } = new()
    {
        "System", "Idle", "Registry", "smss", "csrss", "wininit", "winlogon", "services", "lsass", "lsaiso", "svchost",
        "dwm", "fontdrvhost", "audiodg", "explorer", "sihost", "ctfmon", "conhost", "MsMpEng", "NisSrv",
        "SecurityHealthService", "SecurityHealthSystray", "MpDefenderCoreService", "smartscreen",
        "EasyAntiCheat", "EasyAntiCheat_EOS", "BEService", "BEDaisy", "vgc", "vgtray", "FACEIT", "faceitservice",
        "NanosWorld", "NanosWorldCrashHelper", "NanosWorldWebUIHelper", "crashpad_handler",
        // locally hosted game server and the Steam overlay/service (other game helpers: install-folder rule in BackgroundManager)
        "NanosWorldServer", "steamservice", "GameOverlayUI",
        "steam", "Discord", "47FrameCore", "47ZenkaiBooster",
        // voice chat (all Discord variants: PTB, Canary, Development …)
        "Discord*",
        // audio stack: mixers, virtual devices, vendor audio services (a stutter here is heard at once)
        "Voicemeeter*", "SteelSeriesSonar", "Nahimic*", "RtkAudUService64", "RtkAudioService64", "RAVBg64", "RAVCpl64",
        "RtkNGUI64", "Realtek*",
        // input / peripheral software (macros, DPI, lighting, analog keyboards)
        "lghub*", "Razer*", "iCUE*", "Corsair*", "SteelSeries*", "Wooting*", "Wootility*",
        // streaming / recording
        "obs64", "obs32", "obs-*", "Streamlabs*",
        // accessibility
        "Narrator", "Magnify", "osk", "TabTip", "TextInputHost", "AtBroker", "utilman", "sethc", "nvda", "nvda_slave",
        "jfw", "ZoomText",
        // GPU driver / control panel helpers – AMD
        "amdow", "AMDRSServ", "RadeonSoftware", "atieclxx", "atiesrxx",
        // NVIDIA
        "NVDisplay.Container", "nvcontainer", "NVIDIA Overlay", "NVIDIA app", "NVIDIA Share", "NVIDIA Web Helper",
        "nvsphelper64", "nvcplui",
        // Intel
        "igfxEM", "igfxHK", "igfxTray", "igfxCUIService", "IGCCTray", "IGCC", "OneApp.IGCC.WinService",
        "IntelGraphicsSoftware", "ArcControl", "IntelCpHDCPSvc", "IntelCpHeciSvc"
    };

    // GPU
    public bool DisableRadeonChill { get; set; } = true;

    // monitoring
    public bool EnableOverlay { get; set; } = true;
    public bool EnableCsvLog { get; set; } = true;
    public bool EnableAdaptive { get; set; } = true;
    public int MonitorIntervalMs { get; set; } = 1000;

    // SMART FPS STABILIZER (part of the Adaptive Core Engine – no separate engine)
    /// <summary>Stutter analysis, stability objective in the A/B/A experiments and the guard for kept changes.</summary>
    public bool EnableSmartStabilizer { get; set; } = true;
    /// <summary>Opt-in: driver frame-rate limiter as an A/B/A candidate (lowers the average FPS on purpose for even pacing).</summary>
    public bool EnableSmartLimiter { get; set; }

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never
    };

    /// <summary>Loads %LOCALAPPDATA%\47FrameCore\config.json, creating it with defaults on first run.</summary>
    public static BoosterConfig LoadOrCreate()
    {
        try
        {
            AppPaths.EnsureCreated();
            if (File.Exists(AppPaths.ConfigPath))
            {
                var cfg = FromJson(File.ReadAllText(AppPaths.ConfigPath));
                if (cfg != null) return cfg;
            }
            var def = CreateForFirstRun();
            def.Save();
            return def;
        }
        catch (Exception ex)
        {
            Log.Warn("Config", "config.json unreadable – using defaults", ex);
            return new BoosterConfig();
        }
    }

    /// <summary>Parses config.json content (null for a JSON <c>null</c>); unknown properties are ignored, missing ones keep
    /// their defaults. Throws on malformed JSON.</summary>
    internal static BoosterConfig? FromJson(string json) => JsonSerializer.Deserialize<BoosterConfig>(json, JsonOpts)?.Sanitize();

    internal string ToJson() => JsonSerializer.Serialize(this, JsonOpts);

    /// <summary>
    /// Defaults for the very first config.json of this Windows user: the first-launch onboarding is due. An unreadable or
    /// migrated config never goes through here, so existing installations are never sent through the onboarding again.
    /// </summary>
    internal static BoosterConfig CreateForFirstRun()
    {
        var cfg = new BoosterConfig();
        cfg.Settings.OnboardingCompleted = false;
        return cfg;
    }

    /// <summary>Writes config.json atomically (write-through temp file, then rename). Returns false (and logs) on failure.</summary>
    public bool Save()
    {
        try
        {
            // Elevated callers write into the user-writable data dir: pin the folder chain (no junctions) for the whole
            // write + rename, write the temp file through the guard (no reparse point / hard link), then replace atomically.
            using var pin = DataDirGuard.Pin(AppPaths.DataDir)
                ?? throw new IOException("Datenordner hat die Sicherheitsprüfung nicht bestanden.");
            var tmp = AppPaths.ConfigPath + ".tmp";
            using (var fs = DataDirGuard.OpenWrite(pin, tmp, FileMode.Create, FileShare.None, writeThrough: true))
            using (var w = new StreamWriter(fs, new System.Text.UTF8Encoding(false)))
                w.Write(ToJson());
            File.Move(tmp, AppPaths.ConfigPath, true);
            return true;
        }
        catch (Exception ex)
        {
            Log.Warn("Config", "config.json could not be saved", ex);
            return false;
        }
    }

    private BoosterConfig Sanitize()
    {
        if (GamePriority is not ("Normal" or "AboveNormal" or "High")) GamePriority = "AboveNormal";
        BackgroundLogicalProcessorCount = Math.Clamp(BackgroundLogicalProcessorCount, 1, 4);
        MonitorIntervalMs = Math.Clamp(MonitorIntervalMs, 250, 5000);
        GameProcessNames ??= new() { "NanosWorld-Win64-Shipping" };
        ServicesToPause ??= new();
        BackgroundProcessesToDeprioritize ??= new();
        NeverTouchProcesses ??= new();
        Settings = (Settings ?? new AppSettings()).Sanitize();
        Overlay = (Overlay ?? new()).Sanitize();
        return this;
    }

    /// <summary>
    /// True for a process on <see cref="NeverTouchProcesses"/> or <see cref="GameProcessNames"/>. A never-touch entry that
    /// ends with <c>*</c> is a prefix pattern (e.g. <c>Discord*</c> covers Discord, DiscordPTB, DiscordCanary).
    /// </summary>
    public bool IsNeverTouch(string processName)
    {
        string name = StripExe(processName ?? "");
        return NeverTouchProcesses.Any(n => MatchesProcessPattern(n, name))
               || GameProcessNames.Any(n => string.Equals(n, name, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Case-insensitive match of a process name (without ".exe") against a list entry: exact name, or a prefix pattern
    /// ending with <c>*</c> (at least two characters before the star; a lone <c>*</c> never matches).
    /// </summary>
    public static bool MatchesProcessPattern(string? pattern, string processName)
    {
        if (string.IsNullOrWhiteSpace(pattern) || string.IsNullOrEmpty(processName)) return false;
        string p = StripExe(pattern.Trim());
        if (p.EndsWith('*'))
        {
            string prefix = p.TrimEnd('*');
            return prefix.Length >= 2 && processName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
        }
        return string.Equals(p, processName, StringComparison.OrdinalIgnoreCase);
    }

    public static string StripExe(string name) =>
        name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? name[..^4] : name;
}

// ------------------------------------------------------------------ preflight diagnostics
public enum FindingSeverity { Ok, Info, Warning, Critical }

public sealed record DiagnosticFinding(string Id, FindingSeverity Severity, string Title, string Detail, string? FixActionId);

// ------------------------------------------------------------------ app info (v2)
public static class AppInfo
{
    public const string ProductName = "47 FRAMECORE";
    public const string Subtitle = "Independent Performance Engine for Zenkai RP";
    public const string Slogan = "ONE ENGINE. MAXIMUM PERFORMANCE.";
    /// <summary>Product identity notice: an independent community project; Zenkai RP / nanos world only describe compatibility.</summary>
    public const string IndependenceNotice = "Unabhängiges Community-Projekt – nicht mit Zenkai RP, nanos world oder deren Betreibern verbunden.";
    public const string GitHubOwner = "amirhb259";
    public const string GitHubRepo = "47-framecore";

    /// <summary>Public GitHub repository – the only official source (releases, license, security policy).</summary>
    public const string RepoUrl = "https://github.com/" + GitHubOwner + "/" + GitHubRepo;

    /// <summary>Embedded copy of LICENSE.md (proprietary freeware terms) shown under Einstellungen → Rechtliches.</summary>
    public const string LicenseResourceName = "FrameCore.LICENSE.md";

    /// <summary>Full license terms as Markdown; a short notice if the resource is unexpectedly missing.</summary>
    public static string LicenseText => _licenseText ??= ReadLicense();
    private static string? _licenseText;

    private static string ReadLicense()
    {
        using var stream = typeof(AppInfo).Assembly.GetManifestResourceStream(LicenseResourceName);
        if (stream is null) return $"Die Lizenzbedingungen sind unter {RepoUrl}/blob/main/LICENSE.md abrufbar.";
        using var reader = new StreamReader(stream, System.Text.Encoding.UTF8);
        return reader.ReadToEnd();
    }

    /// <summary>SemVer from AssemblyInformationalVersion (without "+commit" build metadata), e.g. "2.0.0".</summary>
    public static string Version { get; } = ReadVersion();

    /// <summary>"v2.0.0"</summary>
    public static string DisplayVersion => "v" + Version;

    private static string ReadVersion()
    {
        var asm = typeof(AppInfo).Assembly;
        var info = asm.GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
            .OfType<System.Reflection.AssemblyInformationalVersionAttribute>().FirstOrDefault()?.InformationalVersion;
        if (!string.IsNullOrWhiteSpace(info))
        {
            int plus = info.IndexOf('+');
            return plus > 0 ? info[..plus] : info;
        }
        var v = asm.GetName().Version;
        return v is null ? "0.0.0" : $"{v.Major}.{v.Minor}.{Math.Max(0, v.Build)}";
    }
}

// ------------------------------------------------------------------ Adaptive Core Engine (v2)
/// <summary>A process that takes CPU time away from the game's hot threads (measured via kernel context switches).</summary>
public sealed record ContentionSample(string ProcessName, int Pid, double StolenMsPerSec, double SharePercent);

/// <summary>Resource a background process competes with the game for (see BackgroundManager.GetContenders).</summary>
public enum ResourceKind { Cpu, Memory, DiskIo, Gpu }

/// <summary>
/// One measured background process (BackgroundManager contender monitor). Rates are averaged over the last scan interval.
/// <paramref name="CpuPercent"/> = % of ONE logical processor; <paramref name="WorkingSetGrowthMbPerMin"/> may be
/// negative; <paramref name="GpuPercent"/> is null while GPU sampling is off or unavailable. <paramref name="IsNew"/> =
/// started after monitoring began; <paramref name="IsConfigured"/> = listed in BackgroundProcessesToDeprioritize.
/// </summary>
public sealed record ContenderInfo(
    int Pid,
    string ProcessName,
    long StartTime,
    double CpuPercent,
    double WorkingSetMb,
    double WorkingSetGrowthMbPerMin,
    double DiskMbPerSec,
    double? GpuPercent,
    bool IsNew,
    bool IsConfigured,
    DateTime FirstSeenUtc);

/// <summary>DPC/ISR load attributed to a kernel module (driver).</summary>
public sealed record DriverLatency(string Module, double DpcMsPerSec, double IsrMsPerSec, double MaxDpcUs, double MaxIsrUs);

/// <summary>One scheduler analysis window (kernel ETW: CSwitch, ReadyThread, DPC, ISR).</summary>
public sealed record SchedulerStats(
    DateTime TimeUtc,
    double WindowSeconds,
    bool Available,
    string? Error,
    double GameContextSwitchesPerSec,
    double GameInvoluntaryPreemptionsPerSec,     // game thread switched out while still runnable, replaced by a thread of another process
    double ReadyLatencyP50Us,                    // game threads: ReadyThread → switched in
    double ReadyLatencyP99Us,
    double DpcIsrPercentTotal,                   // all CPUs, % of total CPU time
    double DpcIsrPercentMaxCpu,                  // worst single logical CPU
    IReadOnlyList<ContentionSample> TopContenders,
    IReadOnlyList<DriverLatency> TopDrivers);

public enum ExperimentOutcome { Running, Kept, Reverted, Inconclusive, Failed, Skipped }

public sealed record ExperimentRecord(
    string Id,
    string Name,                // German, short
    string Description,         // German
    DateTime StartedUtc,
    ExperimentOutcome Outcome,
    double? BaselineFps,
    double? TrialFps,
    double? BaselineLow1Fps,
    double? TrialLow1Fps,
    double? DeltaPercent,       // primary metric change, positive = better
    string Verdict);            // German explanation

public sealed record AdaptiveCoreStatus(
    string Phase,                                   // German, e.g. "Messe Basislinie (12/15 s)"
    SchedulerStats? Scheduler,
    IReadOnlyList<ExperimentRecord> Experiments,
    IReadOnlyList<string> ActiveOptimizations)      // German, currently kept changes
{
    /// <summary>The limit the engine currently plans its experiments for (Unknown = no bottleneck report yet).</summary>
    public LimitKind Focus { get; init; } = LimitKind.Unknown;

    /// <summary>German notes of the current action plan (why actions are skipped, what decides instead).</summary>
    public IReadOnlyList<string> PlanNotes { get; init; } = Array.Empty<string>();

    /// <summary>SMART FPS STABILIZER state (null when the engine runs without a stabilizer context).</summary>
    public FrameCore.Adaptive.StabilizerStatus? Stabilizer { get; init; }
}
