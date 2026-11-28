using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using ZenkaiBooster.Core;

namespace ZenkaiBooster.Engine;

/// <summary>
/// Detects the configured game process(es). Events are raised on thread-pool threads – subscribers must marshal to
/// the UI themselves. GameStarted and GameExited are serialized and strictly alternate.
/// </summary>
/// <remarks>
/// Self-load: while searching, a poll every second costs one EnumProcesses call (~0.02 ms) plus a name query for
/// processes that started since the last poll; a full <see cref="Process.GetProcessesByName(string)"/> scan (~1 ms) runs
/// only every <see cref="GameProcessScanner.FullScanEveryPolls"/> polls as a safety net. While the game runs there is
/// no polling at all: its exit is signalled by a thread-pool wait on a SYNCHRONIZE handle (immune to pid reuse).
/// </remarks>
public sealed class GameDetector : IGameDetector
{
    private const string Src = "GameDetector";
    private const int PollIntervalMs = 1000;

    private readonly BoosterConfig _cfg;
    private readonly object _sync = new();       // lifecycle (timer, disposed)
    private readonly object _pollGate = new();   // serializes polling and exit handling → events never interleave
    private readonly GameProcessScanner _scanner = new();
    private Timer? _timer;
    private bool _disposed;

    private volatile GameProcessInfo? _current;
    private ProcessExitWaitHandle? _currentHandle;   // SYNCHRONIZE handle of the current game (guarded by _pollGate)
    private RegisteredWaitHandle? _exitWait;         // thread-pool wait on _currentHandle (guarded by _pollGate)
    private (int Pid, long StartTime) _lastExited;   // never re-detect a process that was just reported as exited

    public GameDetector(BoosterConfig cfg)
    {
        _cfg = cfg ?? throw new ArgumentNullException(nameof(cfg));
    }

    public GameProcessInfo? Current => _current;

    public event Action<GameProcessInfo>? GameStarted;
    public event Action<GameProcessInfo>? GameExited;

    public void Start()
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
            Log.Info(Src, $"Suche gestartet nach: {string.Join(", ", _cfg.GameProcessNames)}");
        }
    }

    private void OnTick(object? state)
    {
        bool rearm = true;
        try
        {
            lock (_pollGate)
            {
                Poll();
                // While the exit wait is registered, the exit callback resumes polling – no wake-ups during gaming.
                rearm = _exitWait == null;
            }
        }
        catch (Exception ex)
        {
            Log.Error(Src, "Fehler bei der Prozesssuche", ex);
        }
        finally
        {
            if (rearm) Rearm(PollIntervalMs);
        }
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

    /// <summary>Caller holds _pollGate.</summary>
    private void Poll()
    {
        var cur = _current;
        if (cur != null)
        {
            if (_exitWait != null || IsCurrentAlive(cur)) return;
            HandleExit(cur);
        }

        var names = ConfiguredNames();
        if (names.Count == 0) return;
        var found = _scanner.Scan(names, info => info.Pid == _lastExited.Pid && info.StartTime == _lastExited.StartTime);
        if (found == null) return;

        var handle = OpenForExitWait(found, out bool alreadyExited, out bool recycled);
        if (alreadyExited || recycled)
        {
            // A process that has exited but is still referenced by another handle (Steam, crash handler) remains
            // enumerable for a moment – it is not a running game.
            handle?.Dispose();
            Log.Debug(Src, $"PID {found.Pid} übersprungen ({(alreadyExited ? "bereits beendet" : "PID neu vergeben")})");
            return;
        }

        _current = found;
        ReplaceHandle(handle);
        Log.Info(Src, $"Spiel gefunden: {found.Name} (PID {found.Pid}), Pfad: {found.ImagePath ?? "<nicht lesbar>"}");
        Raise(GameStarted, found);
    }

    private List<string> ConfiguredNames()
    {
        var names = new List<string>(_cfg.GameProcessNames.Count);
        foreach (var configured in _cfg.GameProcessNames)
        {
            if (string.IsNullOrWhiteSpace(configured)) continue;
            names.Add(BoosterConfig.StripExe(configured.Trim()));
        }
        return names;
    }

    /// <summary>Caller holds _pollGate.</summary>
    private void HandleExit(GameProcessInfo cur)
    {
        _current = null;
        _lastExited = (cur.Pid, cur.StartTime);
        ReplaceHandle(null);
        Log.Info(Src, $"Spiel beendet: {cur.Name} (PID {cur.Pid})");
        // The pid snapshot is stale after a (long) game session without polling → the next search is a full scan.
        _scanner.Invalidate();
        Raise(GameExited, cur);
    }

    /// <summary>Thread-pool callback of the registered exit wait.</summary>
    private void OnExitSignaled(object? state, bool timedOut)
    {
        try
        {
            lock (_pollGate)
            {
                lock (_sync) { if (_disposed) return; }
                var cur = _current;
                if (cur == null || !ReferenceEquals(cur, state)) return; // stale registration
                HandleExit(cur);
            }
        }
        catch (Exception ex)
        {
            Log.Error(Src, "Fehler bei der Behandlung des Spielendes", ex);
        }
        Rearm(PollIntervalMs);
    }

    private void Raise(Action<GameProcessInfo>? handler, GameProcessInfo info)
    {
        if (handler == null) return;
        lock (_sync)
        {
            if (_disposed) return;
        }
        foreach (Action<GameProcessInfo> h in handler.GetInvocationList())
        {
            try { h(info); }
            catch (Exception ex) { Log.Error(Src, "Event-Handler hat eine Ausnahme ausgelöst", ex); }
        }
    }

    /// <summary>Swaps the exit handle and (un)registers the thread-pool wait. Caller holds _pollGate.</summary>
    private void ReplaceHandle(ProcessExitWaitHandle? handle)
    {
        _exitWait?.Unregister(null);
        _exitWait = null;
        var old = _currentHandle;
        _currentHandle = handle;

        lock (_sync)
        {
            if (_disposed)
            {
                // Dispose ran concurrently – do not keep (or register) the new handle.
                _currentHandle = null;
                handle?.Dispose();
                handle = null;
            }
        }

        if (handle != null && _current is { } cur)
        {
            try
            {
                _exitWait = ThreadPool.RegisterWaitForSingleObject(handle, OnExitSignaled, cur, Timeout.Infinite, executeOnlyOnce: true);
            }
            catch (Exception ex)
            {
                _exitWait = null; // fall back to polling the handle once per second
                Log.Warn(Src, "Warten auf das Spielende nicht registrierbar – prüfe stattdessen jede Sekunde", ex);
            }
        }
        // RegisteredWaitHandle holds its own reference on the SafeWaitHandle, so disposing after Unregister is safe.
        old?.Dispose();
    }

    /// <summary>
    /// Opens the game with SYNCHRONIZE (exit wait). Null when not permitted – then liveness falls back to the
    /// pid + start-time identity check every second.
    /// </summary>
    private static ProcessExitWaitHandle? OpenForExitWait(GameProcessInfo game, out bool alreadyExited, out bool recycled)
    {
        alreadyExited = false;
        recycled = false;
        var h = GameDetectorNative.OpenProcessForWait(
            GameDetectorNative.SYNCHRONIZE | GameDetectorNative.PROCESS_QUERY_LIMITED_INFORMATION, false, game.Pid);
        if (h.IsInvalid)
        {
            int err = Marshal.GetLastWin32Error();
            h.Dispose();
            Log.Debug(Src, $"OpenProcess(SYNCHRONIZE) für PID {game.Pid} fehlgeschlagen (Win32 {err}) – nutze Identitätsprüfung.");
            if (game.StartTime != 0 && !ProcessIdentity.IsSameProcess(game.Pid, game.StartTime)) recycled = true;
            return null;
        }
        var handle = new ProcessExitWaitHandle(h);
        try
        {
            // Guard against the pid having been recycled between enumeration and OpenProcess.
            if (game.StartTime != 0 && !ProcessIdentity.IsSameProcess(game.Pid, game.StartTime)) recycled = true;
            else if (handle.WaitOne(0)) alreadyExited = true;
        }
        catch (Exception ex)
        {
            Log.Debug(Src, $"Prozessstatus von PID {game.Pid} nicht prüfbar: {ex.Message}");
        }
        if (recycled || alreadyExited) { handle.Dispose(); return null; }
        return handle;
    }

    /// <summary>Fallback liveness check (only used when no exit wait could be registered). Caller holds _pollGate.</summary>
    private bool IsCurrentAlive(GameProcessInfo cur)
    {
        var h = _currentHandle;
        if (h != null)
        {
            try { return !h.WaitOne(0); }
            catch (ObjectDisposedException) { /* closed concurrently → identity check below */ }
            catch (Exception ex) { Log.Debug(Src, "Warten auf Prozess-Handle fehlgeschlagen: " + ex.Message); }
        }
        return IsProcessAlive(cur);
    }

    /// <summary>Full Win32 image path via QueryFullProcessImageNameW, null when not permitted / gone.</summary>
    internal static string? TryGetImagePath(int pid)
    {
        using var h = GameDetectorNative.OpenProcess(GameDetectorNative.PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (h.IsInvalid) return null;
        string? path = GameDetectorNative.QueryImagePath(h, out int err);
        if (path == null) Log.Debug(Src, $"QueryFullProcessImageName für PID {pid} fehlgeschlagen (Win32 {err})");
        return path;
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

    /// <summary>
    /// One full scan for the configured names (no incremental state), most recently started instance wins.
    /// Exposed for diagnostics and tests.
    /// </summary>
    internal static GameProcessInfo? FindRunning(IReadOnlyList<string> processNames) =>
        GameProcessScanner.FullScan(processNames, null);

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
        // poll/exit code sees _disposed and tolerates the closed handle (ObjectDisposedException is caught).
        try { Interlocked.Exchange(ref _exitWait, null)?.Unregister(null); } catch { /* ignore */ }
        try { Interlocked.Exchange(ref _currentHandle, null)?.Dispose(); } catch { /* ignore */ }
        GameStarted = null;
        GameExited = null;
    }

    /// <summary>WaitHandle over a process handle opened with SYNCHRONIZE (owns the handle).</summary>
    private sealed class ProcessExitWaitHandle : WaitHandle
    {
        public ProcessExitWaitHandle(SafeWaitHandle handle) => SafeWaitHandle = handle;
    }

    internal static class GameDetectorNative
    {
        public const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;
        public const uint SYNCHRONIZE = 0x00100000;
        private const int ERROR_INSUFFICIENT_BUFFER = 122;

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern SafeProcessHandle OpenProcess(uint dwDesiredAccess, bool bInheritHandle, int dwProcessId);

        [DllImport("kernel32.dll", SetLastError = true, EntryPoint = "OpenProcess")]
        public static extern SafeWaitHandle OpenProcessForWait(uint dwDesiredAccess, bool bInheritHandle, int dwProcessId);

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode, EntryPoint = "QueryFullProcessImageNameW")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern unsafe bool QueryFullProcessImageName(SafeProcessHandle hProcess, uint dwFlags,
            char* lpExeName, ref uint lpdwSize);

        [DllImport("kernel32.dll", SetLastError = true, EntryPoint = "K32EnumProcesses")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool EnumProcesses([Out] uint[] lpidProcess, uint cb, out uint lpcbNeeded);

        /// <summary>
        /// Image path of an open process (long-path capable). Tries a 1 024-char stack buffer first, so the common case
        /// does not allocate a 64 KB buffer as v1 did on every call.
        /// </summary>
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

/// <summary>
/// Incremental process scanner: <c>EnumProcesses</c> (pids only, ~20 µs) every poll and a name check only for pids that
/// were not present at the previous poll; every <see cref="FullScanEveryPolls"/> polls (and on the first poll) a full
/// <see cref="Process.GetProcessesByName(string)"/> scan catches anything the incremental path cannot see (process not
/// openable for a name query, pid recycled between two polls). Not thread-safe – the detector serializes calls.
/// </summary>
internal sealed class GameProcessScanner
{
    private const string Src = "GameDetector";
    public const int FullScanEveryPolls = 15;

    private HashSet<int> _known = new();
    private HashSet<int> _next = new();
    private uint[] _pidBuffer = new uint[1024];
    private bool _haveSnapshot;
    private int _pollsSinceFullScan;

    /// <summary>Forces a full scan on the next <see cref="Scan"/>.</summary>
    public void Invalidate() => _haveSnapshot = false;

    /// <summary>Returns the most recently started matching process (or null). <paramref name="skip"/> excludes candidates.</summary>
    public GameProcessInfo? Scan(IReadOnlyList<string> names, Func<GameProcessInfo, bool>? skip)
    {
        if (!_haveSnapshot || _pollsSinceFullScan >= FullScanEveryPolls)
        {
            // Snapshot BEFORE the full scan: a process starting in between is then "new" at the next incremental poll.
            _haveSnapshot = TakeSnapshot(_known);
            _pollsSinceFullScan = 0;
            return FullScan(names, skip);
        }

        _pollsSinceFullScan++;
        if (!TakeSnapshot(_next))
        {
            _haveSnapshot = false; // next poll does a full scan
            return null;
        }

        GameProcessInfo? best = null;
        foreach (int pid in _next)
        {
            if (_known.Contains(pid) || pid <= 4) continue; // 0 = Idle, 4 = System
            var info = TryMatch(pid, names);
            if (info == null || skip?.Invoke(info) == true) continue;
            if (best == null || info.StartTime > best.StartTime) best = info;
        }
        (_known, _next) = (_next, _known);
        return best;
    }

    /// <summary>Name check of one new pid via its image path (no Process object, no full process list).</summary>
    private static GameProcessInfo? TryMatch(int pid, IReadOnlyList<string> names)
    {
        using var h = GameDetector.GameDetectorNative.OpenProcess(GameDetector.GameDetectorNative.PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (h.IsInvalid) return null; // protected/other session – covered by the periodic full scan
        string? path = GameDetector.GameDetectorNative.QueryImagePath(h, out _);
        if (string.IsNullOrEmpty(path)) return null;

        ReadOnlySpan<char> file = path.AsSpan(path.LastIndexOf('\\') + 1);
        if (file.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) file = file[..^4];
        foreach (var name in names)
        {
            if (!file.Equals(name, StringComparison.OrdinalIgnoreCase)) continue;
            long start = ProcessIdentity.GetStartTime(pid);
            return new GameProcessInfo(pid, file.ToString(), path, start);
        }
        return null;
    }

    /// <summary>Full scan via Process.GetProcessesByName (the v1 method), most recently started instance wins.</summary>
    internal static GameProcessInfo? FullScan(IReadOnlyList<string> names, Func<GameProcessInfo, bool>? skip)
    {
        GameProcessInfo? best = null;
        foreach (var name in names)
        {
            Process[] procs;
            try { procs = Process.GetProcessesByName(name); }
            catch (Exception ex)
            {
                Log.Warn(Src, $"Prozessliste für '{name}' nicht lesbar", ex);
                continue;
            }

            foreach (var p in procs)
            {
                try
                {
                    int pid = p.Id;
                    long start = ProcessIdentity.GetStartTime(pid);
                    string procName;
                    try { procName = p.ProcessName; } catch { procName = name; }

                    var info = new GameProcessInfo(pid, procName, GameDetector.TryGetImagePath(pid), start);
                    if (skip?.Invoke(info) == true) continue;
                    // Several instances (rare): prefer the most recently started one.
                    if (best == null || info.StartTime > best.StartTime) best = info;
                }
                catch (Exception ex)
                {
                    Log.Debug(Src, $"Prozess übersprungen: {ex.Message}");
                }
                finally
                {
                    p.Dispose();
                }
            }
        }
        return best;
    }

    private bool TakeSnapshot(HashSet<int> target)
    {
        target.Clear();
        try
        {
            for (int attempt = 0; attempt < 4; attempt++)
            {
                uint cb = (uint)(_pidBuffer.Length * sizeof(uint));
                if (!GameDetector.GameDetectorNative.EnumProcesses(_pidBuffer, cb, out uint needed))
                {
                    Log.Debug(Src, $"EnumProcesses fehlgeschlagen (Win32 {Marshal.GetLastWin32Error()})");
                    return false;
                }
                if (needed < cb) // buffer was large enough (needed == cb may mean truncated)
                {
                    int count = (int)(needed / sizeof(uint));
                    for (int i = 0; i < count; i++) target.Add((int)_pidBuffer[i]);
                    return true;
                }
                _pidBuffer = new uint[_pidBuffer.Length * 2];
            }
            return false;
        }
        catch (Exception ex)
        {
            Log.Debug(Src, "Prozess-ID-Liste nicht lesbar: " + ex.Message);
            return false;
        }
    }
}
