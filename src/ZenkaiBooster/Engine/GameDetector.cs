using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;
using ZenkaiBooster.Core;

namespace ZenkaiBooster.Engine;

/// <summary>
/// Multi-stage nanos world detector. A process counts as the game only if ALL hard checks pass:
/// <list type="number">
/// <item>image name equals the configured exe (default NanosWorld-Win64-Shipping.exe),</item>
/// <item>the full image path is readable (QueryFullProcessImageNameW, PROCESS_QUERY_LIMITED_INFORMATION) and has the
/// Unreal install layout (<see cref="GameInstallValidator"/>) – any install folder works,</item>
/// <item>the version resource does not name a different program (<see cref="GameMetadataCheck"/>; a missing resource is
/// only a soft signal and is recorded),</item>
/// <item>the identity (pid + creation time) is stable across the whole validation (pid reuse is never the same game).</item>
/// </list>
/// A validated instance is <see cref="GameDetectionStage.Starting"/> until it owns a visible top-level "UnrealWindow"
/// (<see cref="GameWindowPolicy"/>), then <see cref="GameDetectionStage.Running"/> – sticky until the process exits.
/// </summary>
/// <remarks>
/// Threading: events are raised on thread-pool threads, serialized (GameStarted → [GameStageChanged] → GameExited per
/// instance); subscribers marshal to the UI themselves.
/// Resource use: while searching, one <see cref="Process.GetProcessesByName(string)"/> lookup every 2 s (5 s while the
/// main window is minimised/hidden, <see cref="SetIdle"/>); full validation only for name matches; rejected instances are
/// remembered by identity and logged once. While loading, a window check every second. While running there is NO
/// polling: the exit is signalled by a thread-pool wait on a SYNCHRONIZE process handle (immune to pid reuse), which also
/// yields the exit code. Event-based start detection is not used: Win32_ProcessStartTrace and kernel ETW process events
/// require administrator rights, WMI instance-creation events need the System.Management package (and poll internally).
/// </remarks>
public sealed class GameDetector : IGameDetector
{
    private const string Src = "GameDetector";
    internal const int ActivePollMs = 2000;
    internal const int IdlePollMs = 5000;
    internal const int StartingPollMs = 1000;
    internal const int FallbackLivenessPollMs = 1000;
    internal static readonly TimeSpan RenderSampleInterval = TimeSpan.FromMilliseconds(500);

    private readonly BoosterConfig _cfg;
    private readonly IGameProcessProbe _probe;
    private readonly Func<DateTime> _utcNow;
    private readonly object _sync = new();       // lifecycle (timer, disposed)
    private readonly object _pollGate = new();   // serializes polling and exit handling → events never interleave
    private Timer? _timer;
    private bool _disposed;
    private volatile bool _idle;

    private volatile GameProcessInfo? _current;
    private IGameExitWatch? _watch;                   // guarded by _pollGate
    private RegisteredWaitHandle? _exitWait;          // guarded by _pollGate
    private (int Pid, long StartTime) _lastExited;    // never re-detect an instance that was just reported as exited
    private readonly Dictionary<(int Pid, long StartTime), string> _rejected = new();
    private readonly HashSet<(int Pid, long StartTime)> _reporterBaseline = new();
    private DateTime _detectedUtc;
    private bool _fallbackWindowLogged;
    private bool _knownInstallsScanned;
    private IReadOnlyList<string> _knownInstalls = Array.Empty<string>();

    public GameDetector(BoosterConfig cfg) : this(cfg, new WindowsGameProcessProbe(), null) { }

    internal GameDetector(BoosterConfig cfg, IGameProcessProbe probe, Func<DateTime>? utcNow)
    {
        _cfg = cfg ?? throw new ArgumentNullException(nameof(cfg));
        _probe = probe ?? throw new ArgumentNullException(nameof(probe));
        _utcNow = utcNow ?? (() => DateTime.UtcNow);
    }

    public GameProcessInfo? Current => _current;

    public GameDetectionStage Stage => _current?.Stage ?? GameDetectionStage.Searching;

    /// <summary>nanos world installs found in the Steam libraries (informational; filled after the first poll).</summary>
    public IReadOnlyList<string> KnownInstalls => Volatile.Read(ref _knownInstalls);

    public bool IsIdle => _idle;

    public event Action<GameProcessInfo>? GameStarted;
    public event Action<GameProcessInfo>? GameStageChanged;
    public event Action<GameProcessInfo>? GameExited;

    public void Start()
    {
        try
        {
            lock (_sync)
            {
                if (_disposed)
                {
                    Log.Warn(Src, "Start() nach Dispose ignoriert.");
                    return;
                }
                if (_timer != null) return;
                // One-shot timer that is re-armed after every poll → polls never overlap.
                _timer = new Timer(OnTick, null, 0, Timeout.Infinite);
                Log.Info(Src, $"Suche gestartet nach: {string.Join(", ", ExpectedExeNames())}");
            }
        }
        catch (Exception ex)
        {
            Log.Error(Src, "Spielerkennung konnte nicht gestartet werden", ex);
        }
    }

    public void SetIdle(bool idle)
    {
        try
        {
            if (_idle == idle) return;
            _idle = idle;
            Log.Debug(Src, idle ? $"Hauptfenster verborgen – Suche alle {IdlePollMs / 1000} s." : $"Hauptfenster sichtbar – Suche alle {ActivePollMs / 1000} s.");
            // Becoming visible while searching: look right away instead of waiting out the long idle interval.
            if (!idle && _current == null) Rearm(0);
        }
        catch (Exception ex)
        {
            Log.Debug(Src, "SetIdle fehlgeschlagen: " + ex.Message);
        }
    }

    // ================================================================== polling
    private void OnTick(object? state)
    {
        int next = ActivePollMs;
        try
        {
            lock (_pollGate)
            {
                PollCore();
                next = NextDelayMs();
            }
        }
        catch (Exception ex)
        {
            Log.Error(Src, "Fehler bei der Prozesssuche", ex);
        }
        finally
        {
            if (next >= 0) Rearm(next);
        }
    }

    /// <summary>Delay until the next poll; -1 while the exit wait covers the running game. Caller holds _pollGate.</summary>
    private int NextDelayMs()
    {
        var cur = _current;
        if (cur == null) return _idle ? IdlePollMs : ActivePollMs;
        if (_exitWait == null) return FallbackLivenessPollMs;
        return cur.Stage == GameDetectionStage.Starting ? StartingPollMs : -1;
    }

    private void Rearm(int dueMs)
    {
        lock (_sync)
        {
            if (_disposed) return;
            try { _timer?.Change(dueMs, Timeout.Infinite); }
            catch (ObjectDisposedException) { /* disposed concurrently */ }
        }
    }

    /// <summary>One synchronous detection step (used by the timer and by tests). Never throws.</summary>
    internal void PollNow()
    {
        try
        {
            lock (_pollGate) PollCore();
        }
        catch (Exception ex)
        {
            Log.Error(Src, "Fehler bei der Prozesssuche", ex);
        }
    }

    /// <summary>Caller holds _pollGate.</summary>
    private void PollCore()
    {
        if (IsDisposed()) return;
        if (!_knownInstallsScanned)
        {
            _knownInstallsScanned = true;
            ScanKnownInstalls();
        }

        var cur = _current;
        if (cur != null)
        {
            if (_exitWait == null && !IsWatchedAlive(cur))
            {
                HandleExit(cur, _watch?.TryGetExitCode());
            }
            else
            {
                if (cur.Stage == GameDetectionStage.Starting) CheckWindow(cur);
                return;
            }
        }
        Search();
    }

    private void ScanKnownInstalls()
    {
        try
        {
            var installs = _probe.FindKnownInstalls(ExpectedExeNames().FirstOrDefault());
            Volatile.Write(ref _knownInstalls, installs);
            Log.Info(Src, installs.Count == 0
                ? "Keine nanos-world-Installation in den Steam-Bibliotheken gefunden (nur informativ – erkannt wird jede gültige Installation)."
                : "Bekannte nanos-world-Installationen: " + string.Join("; ", installs));
        }
        catch (Exception ex)
        {
            Log.Debug(Src, "Steam-Bibliotheken nicht auswertbar: " + ex.Message);
        }
    }

    /// <summary>Caller holds _pollGate.</summary>
    private void Search()
    {
        var names = ConfiguredNames();
        if (names.Count == 0) return;

        var seen = new HashSet<(int, long)>();
        GameProcessInfo? best = null;
        foreach (var name in names)
        {
            foreach (int pid in _probe.FindProcessIds(name))
            {
                if (pid <= 4) continue;
                long start = _probe.GetStartTime(pid);
                var key = (pid, start);
                seen.Add(key);
                if (start != 0 && key == _lastExited) continue;   // exited, still referenced by another handle
                if (_rejected.ContainsKey(key)) continue;          // already rejected and logged once

                var info = Evaluate(pid, start, name, out string reason);
                if (info == null)
                {
                    _rejected[key] = reason;
                    Log.Info(Src, $"Prozess {name}.exe (PID {pid}) ist nicht das Spiel – {reason}");
                    continue;
                }
                // Several valid instances (rare): the most recently started one wins.
                if (best == null || info.StartTime > best.StartTime) best = info;
            }
        }

        // Forget rejections of instances that no longer exist (bounded memory; a recycled pid is a new key anyway).
        if (_rejected.Count > 0)
            foreach (var k in _rejected.Keys.Where(k => !seen.Contains(k)).ToList()) _rejected.Remove(k);

        if (best != null) Accept(best);
    }

    /// <summary>All hard checks for one candidate. Null + German reason when rejected.</summary>
    internal GameProcessInfo? Evaluate(int pid, long start, string name, out string reason)
    {
        string expectedExe = GameInstallValidator.NormalizeExeName(name);
        if (start == 0)
        {
            reason = "Startzeit nicht lesbar (Prozess geschützt oder bereits beendet)";
            return null;
        }

        string? rawPath = _probe.GetImagePath(pid);
        if (string.IsNullOrWhiteSpace(rawPath))
        {
            reason = "vollständiger Programmpfad nicht lesbar";
            return null;
        }

        var layout = GameInstallValidator.ValidateLayout(rawPath, expectedExe);
        if (!layout.IsValid || layout.NormalizedPath is null)
        {
            reason = $"{layout.Reason} (Pfad: {rawPath})";
            return null;
        }

        var md = _probe.ReadMetadata(layout.NormalizedPath);
        var (verdict, note) = GameMetadataCheck.Evaluate(md, expectedExe);
        if (verdict == GameMetadataVerdict.Contradicting)
        {
            reason = $"{note} (Pfad: {layout.NormalizedPath})";
            return null;
        }

        // The pid must still denote the same process after all checks.
        if (_probe.GetStartTime(pid) != start)
        {
            reason = "PID wurde während der Prüfung neu vergeben";
            return null;
        }

        reason = "";
        return new GameProcessInfo(pid, Path.GetFileNameWithoutExtension(layout.NormalizedPath), layout.NormalizedPath, start)
        {
            Stage = GameDetectionStage.Starting,
            IsPathValidated = true,
            InstallRoot = layout.InstallRoot,
            ProductVersion = md?.ProductVersion,
            MetadataNote = note,
        };
    }

    /// <summary>Caller holds _pollGate.</summary>
    private void Accept(GameProcessInfo candidate)
    {
        var key = (candidate.Pid, candidate.StartTime);
        var watch = _probe.OpenExitWatch(candidate.Pid);
        if (watch != null)
        {
            bool exited;
            try { exited = watch.HasExited; }
            catch (Exception) { exited = false; }
            // The handle was opened after the identity check: make sure it denotes the validated instance.
            if (exited || _probe.GetStartTime(candidate.Pid) != candidate.StartTime)
            {
                // A process that has exited but is still referenced elsewhere stays enumerable for a moment.
                Log.Debug(Src, $"PID {candidate.Pid} übersprungen ({(exited ? "bereits beendet" : "PID neu vergeben")})");
                watch.Dispose();
                _lastExited = key;
                return;
            }
        }
        else
        {
            Log.Debug(Src, $"Prozess-Handle (SYNCHRONIZE) für PID {candidate.Pid} nicht verfügbar – Lebendprüfung per Identität jede Sekunde.");
        }

        _detectedUtc = _utcNow();
        _fallbackWindowLogged = false;
        _reporterBaseline.Clear();
        AddReportersToBaseline();

        var info = candidate;
        var window = SafeFindWindow(candidate.Pid);
        if (GameWindowPolicy.IsEligible(window, TimeSpan.Zero) && window is { } w)
            info = info with { Stage = GameDetectionStage.Running, WindowHandle = w.Handle, WindowClass = w.ClassName };

        _current = info;
        ReplaceWatch(watch, key);
        Log.Info(Src, $"nanos world erkannt: PID {info.Pid}, Pfad {info.ImagePath}, Installation {info.InstallRoot}, " +
                      $"Version {info.ProductVersion ?? "unbekannt"}, Metadaten: {info.MetadataNote}, " +
                      (info.Stage == GameDetectionStage.Running ? $"Fenster '{info.WindowClass}' vorhanden" : "Spiel startet (noch kein Spielfenster)"));
        Raise(GameStarted, info);
        if (info.Stage == GameDetectionStage.Running) SampleRenderActivityAsync(info);
    }

    /// <summary>Starting → Running once the game window exists. Caller holds _pollGate.</summary>
    private void CheckWindow(GameProcessInfo cur)
    {
        var window = SafeFindWindow(cur.Pid);
        var since = _utcNow() - _detectedUtc;
        if (!GameWindowPolicy.IsEligible(window, since) || window is not { } w) return;

        if (!w.IsUnrealWindow && !_fallbackWindowLogged)
        {
            _fallbackWindowLogged = true;
            Log.Warn(Src, $"Kein Fenster der Klasse '{GameWindowPolicy.UnrealWindowClass}' nach {(int)since.TotalSeconds} s – " +
                          $"akzeptiere sichtbares Fenster der Klasse '{w.ClassName}'.");
        }

        var next = cur with { Stage = GameDetectionStage.Running, WindowHandle = w.Handle, WindowClass = w.ClassName };
        _current = next;
        AddReportersToBaseline();
        Log.Info(Src, $"Spielfenster erkannt (Klasse '{w.ClassName}', PID {cur.Pid}) nach {since.TotalSeconds:0.#} s – nanos world läuft.");
        Raise(GameStageChanged, next);
        SampleRenderActivityAsync(next);
    }

    private GameWindowInfo? SafeFindWindow(int pid)
    {
        try { return _probe.FindGameWindow(pid); }
        catch (Exception ex)
        {
            Log.Debug(Src, $"Fensterprüfung für PID {pid} fehlgeschlagen: {ex.Message}");
            return null;
        }
    }

    /// <summary>Informational PDH sample of the 3D engine – off the poll gate, never required.</summary>
    private void SampleRenderActivityAsync(GameProcessInfo info)
    {
        _ = Task.Run(() =>
        {
            try
            {
                double? pct = _probe.SampleRenderActivity(info.Pid, RenderSampleInterval);
                if (pct is null) return;
                lock (_pollGate)
                {
                    if (_current is { } cur && cur.Pid == info.Pid && cur.StartTime == info.StartTime)
                        _current = cur with { RenderActivityPercent = pct };
                }
                Log.Info(Src, $"Render-Aktivität (GPU 3D) von PID {info.Pid}: {pct.Value:0.#} % (nur informativ).");
            }
            catch (Exception ex)
            {
                Log.Debug(Src, "Render-Aktivität nicht messbar: " + ex.Message);
            }
        });
    }

    private void AddReportersToBaseline()
    {
        try
        {
            foreach (var r in _probe.FindCrashReporters()) _reporterBaseline.Add((r.Pid, r.StartTime));
        }
        catch (Exception ex)
        {
            Log.Debug(Src, "Absturzmelder-Prozesse nicht lesbar: " + ex.Message);
        }
    }

    // ================================================================== exit
    /// <summary>Caller holds _pollGate.</summary>
    private void HandleExit(GameProcessInfo cur, int? exitCode)
    {
        string? reporter = null;
        try
        {
            reporter = CrashReporterPolicy.FindNewReporter(_probe.FindCrashReporters(), cur.StartTime, _reporterBaseline);
        }
        catch (Exception ex)
        {
            Log.Debug(Src, "Absturzmelder-Prüfung fehlgeschlagen: " + ex.Message);
        }
        var exit = GameExitClassifier.Classify(exitCode, reporter);

        _current = null;
        _lastExited = (cur.Pid, cur.StartTime);
        _reporterBaseline.Clear();
        ReplaceWatch(null, default);

        if (exit.IsCrash) Log.Warn(Src, $"nanos world (PID {cur.Pid}) wurde unerwartet beendet: {exit.Reason}");
        else Log.Info(Src, $"nanos world (PID {cur.Pid}) beendet: {exit.Reason}");
        Raise(GameExited, cur with { Exit = exit });
    }

    /// <summary>Thread-pool callback of the registered exit wait.</summary>
    private void OnExitSignaled(object? state, bool timedOut)
    {
        try
        {
            lock (_pollGate)
            {
                if (IsDisposed()) return;
                var cur = _current;
                if (cur == null || state is not ExitWaitState s || s.Pid != cur.Pid || s.StartTime != cur.StartTime) return; // stale
                HandleExit(cur, s.Watch.TryGetExitCode());
            }
        }
        catch (Exception ex)
        {
            Log.Error(Src, "Fehler bei der Behandlung des Spielendes", ex);
        }
        Rearm(_idle ? IdlePollMs : ActivePollMs);
    }

    private sealed record ExitWaitState(int Pid, long StartTime, IGameExitWatch Watch);

    /// <summary>Fallback liveness check (only used when no exit wait is registered). Caller holds _pollGate.</summary>
    private bool IsWatchedAlive(GameProcessInfo cur)
    {
        var w = _watch;
        if (w != null)
        {
            try { return !w.HasExited; }
            catch (ObjectDisposedException) { /* closed concurrently → identity check below */ }
            catch (Exception ex) { Log.Debug(Src, "Warten auf Prozess-Handle fehlgeschlagen: " + ex.Message); }
        }
        return _probe.GetStartTime(cur.Pid) == cur.StartTime;
    }

    /// <summary>Swaps the exit watch and (un)registers the thread-pool wait. Caller holds _pollGate.</summary>
    private void ReplaceWatch(IGameExitWatch? watch, (int Pid, long StartTime) key)
    {
        try { _exitWait?.Unregister(null); } catch (Exception) { /* already gone */ }
        _exitWait = null;
        var old = _watch;
        _watch = watch;

        lock (_sync)
        {
            if (_disposed)
            {
                _watch = null;
                watch?.Dispose();
                watch = null;
            }
        }

        if (watch != null)
        {
            try
            {
                _exitWait = ThreadPool.RegisterWaitForSingleObject(watch.Handle, OnExitSignaled,
                    new ExitWaitState(key.Pid, key.StartTime, watch), Timeout.Infinite, executeOnlyOnce: true);
            }
            catch (Exception ex)
            {
                _exitWait = null; // fall back to checking the handle once per second
                Log.Warn(Src, "Warten auf das Spielende nicht registrierbar – prüfe stattdessen jede Sekunde", ex);
            }
        }
        // RegisteredWaitHandle holds its own reference on the SafeWaitHandle, so disposing after Unregister is safe.
        try { old?.Dispose(); } catch (Exception) { /* ignore */ }
    }

    // ================================================================== helpers
    private List<string> ConfiguredNames()
    {
        var names = new List<string>();
        foreach (var configured in _cfg.GameProcessNames ?? new List<string>())
        {
            if (string.IsNullOrWhiteSpace(configured)) continue;
            string n = BoosterConfig.StripExe(configured.Trim());
            if (!names.Contains(n, StringComparer.OrdinalIgnoreCase)) names.Add(n);
        }
        return names;
    }

    private IEnumerable<string> ExpectedExeNames() => ConfiguredNames().Select(GameInstallValidator.NormalizeExeName);

    private bool IsDisposed()
    {
        lock (_sync) return _disposed;
    }

    private void Raise(Action<GameProcessInfo>? handler, GameProcessInfo info)
    {
        if (handler == null || IsDisposed()) return;
        foreach (Action<GameProcessInfo> h in handler.GetInvocationList())
        {
            try { h(info); }
            catch (Exception ex) { Log.Error(Src, "Event-Handler hat eine Ausnahme ausgelöst", ex); }
        }
    }

    /// <summary>Full Win32 image path via QueryFullProcessImageNameW, null when not permitted / gone.</summary>
    internal static string? TryGetImagePath(int pid)
    {
        try
        {
            using var h = GameDetectorNative.OpenProcess(GameDetectorNative.PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
            if (h.IsInvalid) return null;
            string? path = GameDetectorNative.QueryImagePath(h, out int err);
            if (path == null) Log.Debug(Src, $"QueryFullProcessImageName für PID {pid} fehlgeschlagen (Win32 {err})");
            return path;
        }
        catch (Exception ex)
        {
            Log.Debug(Src, $"Programmpfad von PID {pid} nicht lesbar: {ex.Message}");
            return null;
        }
    }

    /// <summary>True while the process described by <paramref name="game"/> is still running.</summary>
    internal static bool IsProcessAlive(GameProcessInfo game)
    {
        if (game.StartTime != 0) return ProcessIdentity.IsSameProcess(game.Pid, game.StartTime);

        // Start time was not readable: fall back to pid + name.
        try
        {
            using var p = Process.GetProcessById(game.Pid);
            if (!string.Equals(p.ProcessName, game.Name, StringComparison.OrdinalIgnoreCase)) return false;
            try { return !p.HasExited; }
            catch { return true; } // access denied but the pid exists with the same name
        }
        catch (ArgumentException) { return false; }   // no such process
        catch (InvalidOperationException) { return false; }
        catch { return true; }
    }

    public void Dispose()
    {
        Timer? timer;
        lock (_sync)
        {
            if (_disposed) return;
            _disposed = true;
            timer = _timer;
            _timer = null;
        }
        try { timer?.Dispose(); } catch { /* ignore */ }
        // Not under _pollGate on purpose: a subscriber blocking on the UI thread must never deadlock Dispose. Concurrent
        // poll/exit code sees _disposed and tolerates the closed handle.
        try { Interlocked.Exchange(ref _exitWait, null)?.Unregister(null); } catch { /* ignore */ }
        try { Interlocked.Exchange(ref _watch, null)?.Dispose(); } catch { /* ignore */ }
        GameStarted = null;
        GameStageChanged = null;
        GameExited = null;
    }

    internal static class GameDetectorNative
    {
        public const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;
        public const uint SYNCHRONIZE = 0x00100000;
        public const uint GW_OWNER = 4;
        private const int ERROR_INSUFFICIENT_BUFFER = 122;

        public delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern SafeProcessHandle OpenProcess(uint dwDesiredAccess, bool bInheritHandle, int dwProcessId);

        [DllImport("kernel32.dll", SetLastError = true, EntryPoint = "OpenProcess")]
        public static extern SafeWaitHandle OpenProcessForWait(uint dwDesiredAccess, bool bInheritHandle, int dwProcessId);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool GetExitCodeProcess(SafeWaitHandle hProcess, out uint lpExitCode);

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode, EntryPoint = "QueryFullProcessImageNameW")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern unsafe bool QueryFullProcessImageName(SafeProcessHandle hProcess, uint dwFlags,
            char* lpExeName, ref uint lpdwSize);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

        [DllImport("user32.dll")]
        public static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool IsWindowVisible(IntPtr hWnd);

        [DllImport("user32.dll")]
        public static extern IntPtr GetWindow(IntPtr hWnd, uint uCmd);

        [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "GetClassNameW")]
        public static extern int GetClassName(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);

        /// <summary>Image path of an open process (long-path capable, 1 024-char stack buffer first).</summary>
        public static unsafe string? QueryImagePath(SafeProcessHandle h, out int error)
        {
            error = 0;
            char* small = stackalloc char[1024];
            uint size = 1024;
            if (QueryFullProcessImageName(h, 0, small, ref size))
                return size == 0 ? null : new string(small, 0, (int)size);
            error = Marshal.GetLastWin32Error();
            if (error != ERROR_INSUFFICIENT_BUFFER) return null;

            var large = new char[32768];
            size = (uint)large.Length;
            fixed (char* p = large)
            {
                if (!QueryFullProcessImageName(h, 0, p, ref size)) { error = Marshal.GetLastWin32Error(); return null; }
            }
            error = 0;
            return size == 0 ? null : new string(large, 0, (int)size);
        }
    }
}

// =====================================================================================
//  OS abstraction (faked in tests)
// =====================================================================================

/// <summary>Exit notification of one process: a waitable handle plus its exit code.</summary>
internal interface IGameExitWatch : IDisposable
{
    WaitHandle Handle { get; }
    bool HasExited { get; }
    /// <summary>Exit code once exited, null while running or when unreadable.</summary>
    int? TryGetExitCode();
}

internal interface IGameProcessProbe
{
    /// <summary>Pids of processes with this image name (without ".exe"). Never throws.</summary>
    IReadOnlyList<int> FindProcessIds(string processName);
    /// <summary>Creation FILETIME, 0 when not queryable.</summary>
    long GetStartTime(int pid);
    string? GetImagePath(int pid);
    GameFileMetadata? ReadMetadata(string imagePath);
    /// <summary>Best visible, unowned top-level window of the process ("UnrealWindow" preferred), null if none.</summary>
    GameWindowInfo? FindGameWindow(int pid);
    /// <summary>SYNCHRONIZE handle of the process, null when not openable.</summary>
    IGameExitWatch? OpenExitWatch(int pid);
    IReadOnlyList<CrashReporterProcess> FindCrashReporters();
    /// <summary>3D engine utilization of the process in %, null when unavailable. May block for <paramref name="interval"/>.</summary>
    double? SampleRenderActivity(int pid, TimeSpan interval);
    IReadOnlyList<string> FindKnownInstalls(string? expectedExeName);
}

/// <summary>Real implementation: documented Win32/.NET APIs only, no elevation required.</summary>
internal sealed class WindowsGameProcessProbe : IGameProcessProbe
{
    private const string Src = "GameDetector";

    public IReadOnlyList<int> FindProcessIds(string processName)
    {
        var ids = new List<int>();
        Process[] procs;
        try { procs = Process.GetProcessesByName(processName); }
        catch (Exception ex)
        {
            Log.Debug(Src, $"Prozessliste für '{processName}' nicht lesbar: {ex.Message}");
            return ids;
        }
        foreach (var p in procs)
        {
            try { ids.Add(p.Id); }
            catch (Exception) { /* gone */ }
            finally { p.Dispose(); }
        }
        return ids;
    }

    public long GetStartTime(int pid)
    {
        try { return ProcessIdentity.GetStartTime(pid); }
        catch (Exception) { return 0; }
    }

    public string? GetImagePath(int pid) => GameDetector.TryGetImagePath(pid);

    public GameFileMetadata? ReadMetadata(string imagePath) => GameFileMetadata.TryRead(imagePath);

    public GameWindowInfo? FindGameWindow(int pid)
    {
        GameWindowInfo? unreal = null, other = null;
        var sb = new StringBuilder(256);
        GameDetector.GameDetectorNative.EnumWindowsProc cb = (hwnd, _) =>
        {
            try
            {
                GameDetector.GameDetectorNative.GetWindowThreadProcessId(hwnd, out uint owner);
                if (owner != (uint)pid) return true;
                if (!GameDetector.GameDetectorNative.IsWindowVisible(hwnd)) return true;   // minimised windows stay WS_VISIBLE
                if (GameDetector.GameDetectorNative.GetWindow(hwnd, GameDetector.GameDetectorNative.GW_OWNER) != IntPtr.Zero) return true;
                sb.Clear();
                int len = GameDetector.GameDetectorNative.GetClassName(hwnd, sb, sb.Capacity);
                var info = new GameWindowInfo(hwnd, len > 0 ? sb.ToString() : "");
                if (info.IsUnrealWindow) { unreal = info; return false; }
                if (!info.IsSplash && other is null) other = info;
            }
            catch (Exception) { /* skip this window */ }
            return true;
        };
        try
        {
            GameDetector.GameDetectorNative.EnumWindows(cb, IntPtr.Zero);
        }
        catch (Exception ex)
        {
            Log.Debug(Src, "EnumWindows fehlgeschlagen: " + ex.Message);
        }
        GC.KeepAlive(cb);
        return unreal ?? other;
    }

    public IGameExitWatch? OpenExitWatch(int pid)
    {
        try
        {
            var h = GameDetector.GameDetectorNative.OpenProcessForWait(
                GameDetector.GameDetectorNative.SYNCHRONIZE | GameDetector.GameDetectorNative.PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
            if (h.IsInvalid)
            {
                int err = Marshal.GetLastWin32Error();
                h.Dispose();
                Log.Debug(Src, $"OpenProcess(SYNCHRONIZE) für PID {pid} fehlgeschlagen (Win32 {err}).");
                return null;
            }
            return new ProcessExitWatch(h);
        }
        catch (Exception ex)
        {
            Log.Debug(Src, $"Prozess-Handle für PID {pid} nicht verfügbar: {ex.Message}");
            return null;
        }
    }

    public IReadOnlyList<CrashReporterProcess> FindCrashReporters()
    {
        var list = new List<CrashReporterProcess>();
        foreach (var name in CrashReporterPolicy.ProcessNames)
            foreach (int pid in FindProcessIds(name))
                list.Add(new CrashReporterProcess(pid, GetStartTime(pid), name));
        return list;
    }

    public double? SampleRenderActivity(int pid, TimeSpan interval)
    {
        try
        {
            var byLuid = ZenkaiBooster.Gpu.GpuPdh.SampleProcess3DByLuid(pid, interval);
            return byLuid is null ? null : byLuid.Values.Sum();
        }
        catch (Exception ex)
        {
            Log.Debug(Src, "PDH-Abfrage der Render-Aktivität fehlgeschlagen: " + ex.Message);
            return null;
        }
    }

    public IReadOnlyList<string> FindKnownInstalls(string? expectedExeName) => SteamLibraryLocator.FindKnownInstalls(expectedExeName);

    /// <summary>Owns a process handle opened with SYNCHRONIZE | PROCESS_QUERY_LIMITED_INFORMATION.</summary>
    private sealed class ProcessExitWatch : IGameExitWatch
    {
        private readonly ProcessWaitHandle _handle;

        public ProcessExitWatch(SafeWaitHandle h) => _handle = new ProcessWaitHandle(h);

        public WaitHandle Handle => _handle;

        public bool HasExited => _handle.WaitOne(0);

        public int? TryGetExitCode()
        {
            try
            {
                if (!_handle.WaitOne(0)) return null;
                return GameDetector.GameDetectorNative.GetExitCodeProcess(_handle.SafeWaitHandle, out uint code)
                    ? unchecked((int)code)
                    : null;
            }
            catch (Exception) { return null; }
        }

        public void Dispose() => _handle.Dispose();

        private sealed class ProcessWaitHandle : WaitHandle
        {
            public ProcessWaitHandle(SafeWaitHandle handle) => SafeWaitHandle = handle;
        }
    }
}
