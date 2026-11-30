using System.Buffers;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Principal;
using Microsoft.Diagnostics.Tracing;
using Microsoft.Diagnostics.Tracing.Session;
using FrameCore.Core;

namespace FrameCore.Monitoring;

/// <summary>
/// Frame-time capture via a real-time ETW session on Microsoft-Windows-DXGI (same method as PresentMon's
/// "MsBetweenPresents"): the delta between consecutive Present_Start events (id 42) of the game's swap chain.
/// Requires administrator rights. Frame storage is a bounded, lock-protected ring buffer; the statistics math lives in
/// <see cref="FrameStatistics"/>.
/// </summary>
/// <remarks>
/// Cost while gaming (measured with synthetic presents): ~65 ns per Present_Start in <c>OnPresent</c>, GetStats over a
/// 5 s window at 240 FPS ≈ 0.1 ms. The ETW session itself is PID-filtered in the kernel, so other processes' presents
/// never reach this process.
/// </remarks>
public sealed class FrameMonitor : IDisposable
{
    private const string Src = "FrameMonitor";
    /// <summary>Name of the real-time ETW session (also used by <see cref="EtwSessionCleanup"/>).</summary>
    public const string SessionName = "47FrameCore-Frames";

    private static readonly Guid DxgiProvider = new("CA11C036-0102-4A2D-A6AD-F03CFED5D3C9");
    private const int PresentStartEventId = 42;
    // Keyword "Events" (0x1) plus the Analytic channel bit – the superset PresentMon enables.
    private const ulong DxgiKeywords = 0x8000000000000001UL;
    private const uint DXGI_PRESENT_TEST = 0x00000001;
    /// <summary>DXGI_PRESENT_ALLOW_TEARING (dxgi1_5.h) – only valid on flip-model swap chains with tearing support.</summary>
    private const uint DXGI_PRESENT_ALLOW_TEARING = 0x00000200;

    // present parameters of the primary swap chain since the last GetPresentInfo (guarded by _frames)
    private int _presentCount, _presentsVsync, _presentsTearing, _lastSyncInterval = -1;

    /// <summary>
    /// Present parameters of the measured swap chain since the previous call (counters are reset): share of presents with
    /// SyncInterval ≥ 1 (VSync) and with DXGI_PRESENT_ALLOW_TEARING. Null when no present was seen.
    /// </summary>
    public PresentParameters? TakePresentParameters()
    {
        lock (_frames)
        {
            if (_presentCount == 0) return null;
            var p = new PresentParameters(_presentCount, (double)_presentsVsync / _presentCount,
                (double)_presentsTearing / _presentCount, _lastSyncInterval);
            _presentCount = _presentsVsync = _presentsTearing = 0;
            return p;
        }
    }

    private const int Capacity = 20000;          // ~20 s at 1000 FPS, longer at lower rates
    private const int RecentCount = FrameStatistics.DefaultRecentCount;
    private const double SwapChainElectionMs = 2000;   // re-elect the dominant swap chain every 2 s
    private const double SwapChainExpiryMs = 5000;
    // A present interval longer than this is a pause/discontinuity (minimized, alt-tab, loading screen), not a frame.
    // It is not stored; the next interval starts cleanly because LastPresentMs is already advanced. Example: a 30 s
    // pause followed by 100 FPS would otherwise store one 30000 ms "frame" and report 501*1000/35000 = 14.3 FPS and a
    // 1% low of ~0.17 FPS for the following 5 s.
    private const double PauseThresholdMs = 1000;
    // Even 1000 FPS produce < 100 KB/s of DXGI events (flushed every second): 4 MB of ETW buffers is > 40x headroom
    // while keeping the kernel buffer memory small (v1 reserved 16 MB).
    private const int EtwBufferSizeMb = 4;

    private readonly object _lifecycle = new();   // Start/Stop serialization
    private readonly object _frames = new();      // ring buffer + per-swap-chain state

    // ring buffer (guarded by _frames)
    private readonly double[] _ts = new double[Capacity];   // event time, ms relative to session start
    private readonly double[] _ms = new double[Capacity];   // frame time in ms
    private int _head;    // next write index
    private int _count;
    private long _lastFrameReceivedTicks;   // Stopwatch ticks when the newest frame arrived

    // swap-chain tracking (guarded by _frames; only touched by the processing thread and Reset)
    private readonly Dictionary<ulong, SwapChainState> _swapChains = new();
    private ulong _primarySwapChain;
    private bool _hasPrimary;
    private double _electionStartMs = double.NaN;

    private volatile TraceEventSession? _session;   // read by the processing thread
    private Thread? _thread;
    private volatile int _pid;
    private volatile bool _running;
    private volatile string? _lastError;
    private int _eventErrors;
    private bool _disposed;

    private sealed class SwapChainState
    {
        public double LastPresentMs = double.NaN;
        public double LastSeenMs;
        public int PresentsInElection;
    }

    public FrameMonitor() { }

    public bool IsRunning => _running;
    public string? LastError => _lastError;

    public bool Start(int pid)
    {
        lock (_lifecycle)
        {
            if (_disposed) { _lastError = "Frame-Monitor wurde bereits freigegeben."; return false; }
            if (_running && _pid == pid) return true;
            StopCore();
            // Remove a session left behind by a crashed/killed earlier run before anything else (never throws).
            StopStaleSession();

            if (pid <= 0) { _lastError = "Ungültige Prozess-ID."; return false; }
            if (!IsElevated())
            {
                _lastError = "Frame-Messung (ETW) benötigt Administratorrechte.";
                Log.Warn(Src, _lastError);
                return false;
            }

            ResetBuffer();
            _pid = pid;
            _lastError = null;
            Interlocked.Exchange(ref _eventErrors, 0);

            TraceEventSession? session = null;
            try
            {
                session = new TraceEventSession(SessionName) { StopOnDispose = true, BufferSizeMB = EtwBufferSizeMb };
                EnableDxgi(session, pid);
                session.Source.AllEvents += OnEvent;

                var thread = new Thread(() => ProcessLoop(session))
                {
                    IsBackground = true,
                    Name = "FrameCore ETW Frames",
                    // Above normal so buffers are drained promptly even while the (prioritized) game saturates the
                    // CPU; the thread sleeps in ProcessTrace between the 1 s buffer flushes, so this costs nothing.
                    Priority = ThreadPriority.AboveNormal
                };
                _session = session;
                _thread = thread;
                _running = true;
                thread.Start();

                Log.Info(Src, $"ETW-Frame-Messung gestartet (PID {pid}, Session '{SessionName}')");
                return true;
            }
            catch (Exception ex)
            {
                _running = false;
                _session = null;
                _thread = null;
                _lastError = ex is UnauthorizedAccessException
                    ? "Zugriff auf ETW verweigert – Administratorrechte erforderlich."
                    : $"ETW-Session konnte nicht gestartet werden: {ex.Message}";
                Log.Error(Src, _lastError, ex);
                SafeDispose(session);
                return false;
            }
        }
    }

    public void Stop()
    {
        lock (_lifecycle) StopCore();
    }

    private void StopCore()
    {
        var session = _session;
        var thread = _thread;
        _session = null;
        _thread = null;
        if (session == null && thread == null) { _running = false; return; }

        _running = false;
        if (session != null)
        {
            try
            {
                int lost = session.EventsLost;
                if (lost > 0) Log.Info(Src, $"ETW: {lost} Ereignisse verloren");
            }
            catch (Exception ex) { Log.Debug(Src, "ETW-Statistik nicht verfügbar: " + ex.Message); }
        }
        // Disposing (StopOnDispose) stops the ETW session; Source.Process() then returns.
        SafeDispose(session);
        if (thread != null && thread != Thread.CurrentThread)
        {
            if (!thread.Join(TimeSpan.FromSeconds(5)))
                Log.Warn(Src, "ETW-Verarbeitungsthread hat sich nicht innerhalb von 5 s beendet");
        }
        Log.Info(Src, "ETW-Frame-Messung beendet");
    }

    /// <summary>
    /// Statistics over the frames presented during the last <paramref name="window"/>. Null if fewer than 2 frames.
    /// Thread-safe (called by the monitoring loop and the Adaptive Core Engine). Working buffers come from the
    /// ArrayPool, so these per-second calls do not allocate large arrays (a 15 s window at 1000 FPS would otherwise be
    /// a 120 KB large-object-heap array per call).
    /// </summary>
    public FrameStats? GetStats(TimeSpan window)
    {
        double[]? frames = null;
        try
        {
            double windowMs = window.TotalMilliseconds;
            if (!(windowMs > 0)) return null;

            Span<double> recent = stackalloc double[RecentCount];
            int n, r;
            double clippedSum;
            lock (_frames)
            {
                if (_count < 2) return null;
                int newest = (_head - 1 + Capacity) % Capacity;
                // Estimate "now" on the event clock: newest event time + wall time since it arrived. When the game stops
                // presenting (loading, minimized) old frames therefore age out of the window instead of lingering.
                double sinceArrivalMs = (Stopwatch.GetTimestamp() - _lastFrameReceivedTicks) * 1000.0 / Stopwatch.Frequency;
                double cutoff = _ts[newest] + Math.Max(0, sinceArrivalMs) - windowMs;

                n = 0;
                while (n < _count && _ts[(newest - n + Capacity) % Capacity] >= cutoff) n++;
                if (n < 2) return null;

                // Frames are selected by their END timestamp, but for FPS and the average only the part of each interval
                // that lies inside the window [cutoff, now] is counted. Otherwise a stall that began before the window
                // start is added with its full length and the denominator exceeds the window.
                // Example (5 s window): a 900 ms hitch ends 4.5 s ago, followed by 450 frames of 10 ms. The hitch spans
                // [now-5400, now-4500], so only 500 ms of it lie in the window.
                //   unclipped sum = 900+4500 = 5400 ms (> window!) → Fps = 451*1000/5400 = 83.5
                //   clipped sum   = 500+4500 = 5000 ms (= window)  → Fps = 451*1000/5000 = 90.2
                // The lows and MaxFrameTimeMs keep the real (unclipped) frame times so a genuine hitch below the pause
                // threshold still shows up with its full length. Pauses above PauseThresholdMs never reach the buffer.
                frames = ArrayPool<double>.Shared.Rent(n);
                clippedSum = 0;
                for (int i = 0; i < n; i++)
                {
                    int idx = (newest - (n - 1 - i) + Capacity) % Capacity;   // oldest first
                    double ms = _ms[idx];
                    double end = _ts[idx];
                    frames[i] = ms;
                    clippedSum += end - ms < cutoff ? Math.Max(0, end - cutoff) : ms;
                }

                r = Math.Min(RecentCount, _count);
                for (int i = 0; i < r; i++) recent[i] = _ms[(newest - (r - 1 - i) + Capacity) % Capacity]; // newest last
            }

            return FrameStatistics.Compute(frames.AsSpan(0, n), clippedSum, recent[..r], RecentCount);
        }
        catch (Exception ex)
        {
            Log.Warn(Src, "Frame-Statistik konnte nicht berechnet werden", ex);
            return null;
        }
        finally
        {
            if (frames != null) ArrayPool<double>.Shared.Return(frames);
        }
    }

    // ------------------------------------------------------------------ ETW
    /// <summary>
    /// Stops a leftover ETW session "47FrameCore-Frames". ETW sessions are owned by the system, not by the process
    /// that created them, so after a crash/kill (no Dispose, hence no StopOnDispose) the session keeps running with the
    /// DXGI provider enabled until reboot. Called at the start of <see cref="Start"/>; also called by the startup crash
    /// recovery and by the watchdog (via <see cref="EtwSessionCleanup"/>) after the main process died. Does nothing
    /// without administrator rights or when no such session exists. Must not be called while a FrameMonitor of this
    /// process is measuring (it would stop that live session). Never throws.
    /// </summary>
    public static void StopStaleSession() => EtwSessionCleanup.StopSession(SessionName);

    private static void EnableDxgi(TraceEventSession session, int pid)
    {
        if (TraceEventProviderOptions.FilteringSupported)
        {
            try
            {
                // Kernel-side PID filter keeps DXGI events of other processes out of the buffers.
                var opts = new TraceEventProviderOptions { ProcessIDFilter = new List<int> { pid } };
                session.EnableProvider(DxgiProvider, TraceEventLevel.Informational, DxgiKeywords, opts);
                return;
            }
            catch (Exception ex)
            {
                Log.Debug(Src, "DXGI-Provider mit PID-Filter nicht aktivierbar, ohne Filter: " + ex.Message);
            }
        }
        session.EnableProvider(DxgiProvider, TraceEventLevel.Informational, DxgiKeywords);
    }

    private void ProcessLoop(TraceEventSession session)
    {
        try
        {
            session.Source.Process(); // blocks until the session is stopped/disposed
            if (_running && ReferenceEquals(_session, session))
            {
                _lastError = "ETW-Session wurde unerwartet beendet.";
                Log.Warn(Src, _lastError);
            }
        }
        catch (Exception ex)
        {
            if (ReferenceEquals(_session, session))
            {
                _lastError = $"ETW-Verarbeitung abgebrochen: {ex.Message}";
                Log.Error(Src, _lastError, ex);
            }
        }
        finally
        {
            if (ReferenceEquals(_session, session)) _running = false;
        }
    }

    // Raw callback (no TDH parsing): ProviderGuid/ID/ProcessID/timestamp come from the event header.
    private void OnEvent(TraceEvent e)
    {
        try
        {
            if ((int)e.ID != PresentStartEventId || e.ProcessID != _pid || e.ProviderGuid != DxgiProvider) return;

            // Present_Start payload: pIDXGISwapChain (pointer), Flags (UINT32), SyncInterval (INT32)
            int ptrSize = e.PointerSize;
            if (ptrSize != 4 && ptrSize != 8) return;
            if (e.EventDataLength < ptrSize + 4) return;
            IntPtr data = e.DataStart;
            if (data == IntPtr.Zero) return;
            ulong swapChain = ptrSize == 8 ? (ulong)Marshal.ReadInt64(data) : (uint)Marshal.ReadInt32(data);
            uint flags = (uint)Marshal.ReadInt32(data, ptrSize);
            if ((flags & DXGI_PRESENT_TEST) != 0) return; // test presents do not produce a frame
            int syncInterval = e.EventDataLength >= ptrSize + 8 ? Marshal.ReadInt32(data, ptrSize + 4) : -1;

            OnPresent(swapChain, e.TimeStampRelativeMSec, flags, syncInterval);
        }
        catch (Exception ex)
        {
            // Rate-limited: a malformed event stream must not turn into hundreds of log lines per second while gaming.
            if (Interlocked.Increment(ref _eventErrors) <= 3)
                Log.Debug(Src, "DXGI-Ereignis konnte nicht gelesen werden: " + ex.Message);
        }
    }

    /// <summary>
    /// Raised (on the ETW processing thread, outside the buffer lock) for every frame of the measured swap chain that is a
    /// spike against the running typical frame time: &gt; 2× and ≥ 4 ms above it (same idea as
    /// <see cref="FrameStatistics.CountSpikes"/>, but per frame and O(1)). Handlers must only queue work – never block.
    /// </summary>
    public event Action<DateTime>? SpikeObserved;

    private double _typicalMs = double.NaN;   // EMA of frame times (spikes clipped), under _frames

    private void OnPresent(ulong swapChain, double tsMs, uint flags = 0, int syncInterval = -1)
    {
        bool spike = false;
        try
        {
            OnPresentCore(swapChain, tsMs, flags, syncInterval, ref spike);
        }
        finally
        {
            if (spike)
            {
                try { SpikeObserved?.Invoke(DateTime.Now); }
                catch { /* a subscriber must never break event processing */ }
            }
        }
    }

    private void OnPresentCore(ulong swapChain, double tsMs, uint flags, int syncInterval, ref bool spike)
    {
        lock (_frames)
        {
            if (_hasPrimary && swapChain == _primarySwapChain)
            {
                _presentCount++;
                if (syncInterval > 0) _presentsVsync++;
                if ((flags & DXGI_PRESENT_ALLOW_TEARING) != 0) _presentsTearing++;
                _lastSyncInterval = syncInterval;
            }
            if (!_swapChains.TryGetValue(swapChain, out var sc))
            {
                sc = new SwapChainState();
                _swapChains[swapChain] = sc;
            }
            double prev = sc.LastPresentMs;
            sc.LastPresentMs = tsMs;
            sc.LastSeenMs = tsMs;
            sc.PresentsInElection++;

            ElectPrimarySwapChain(tsMs, swapChain);

            if (double.IsNaN(prev) || swapChain != _primarySwapChain) return;
            double frameMs = tsMs - prev;
            if (!(frameMs > 0)) return;
            if (frameMs > PauseThresholdMs) return; // pause/discontinuity, not a frame (see PauseThresholdMs)

            _ts[_head] = tsMs;
            _ms[_head] = frameMs;
            _head = (_head + 1) % Capacity;
            if (_count < Capacity) _count++;
            _lastFrameReceivedTicks = Stopwatch.GetTimestamp();

            if (double.IsNaN(_typicalMs)) _typicalMs = frameMs;
            spike = frameMs > 2 * _typicalMs && frameMs - _typicalMs >= 4;
            _typicalMs += (Math.Min(frameMs, 3 * _typicalMs) - _typicalMs) * 0.05;
        }
    }

    /// <summary>
    /// Games occasionally own several swap chains (launcher/UI windows). Only the one with the most presents in
    /// the last election period is measured, otherwise interleaved presents would halve the frame times.
    /// </summary>
    private void ElectPrimarySwapChain(double nowMs, ulong current)
    {
        if (!_hasPrimary)
        {
            _primarySwapChain = current;
            _hasPrimary = true;
            _electionStartMs = nowMs;
            return;
        }
        if (double.IsNaN(_electionStartMs)) _electionStartMs = nowMs;
        if (nowMs - _electionStartMs < SwapChainElectionMs) return;

        ulong best = _primarySwapChain;
        int bestCount = _swapChains.TryGetValue(best, out var cur) ? cur.PresentsInElection : -1;
        List<ulong>? expired = null;
        foreach (var (key, state) in _swapChains)
        {
            if (nowMs - state.LastSeenMs > SwapChainExpiryMs) (expired ??= new()).Add(key);
            else if (state.PresentsInElection > bestCount) { best = key; bestCount = state.PresentsInElection; }
            state.PresentsInElection = 0;
        }
        if (expired != null)
            foreach (var key in expired) _swapChains.Remove(key);

        if (best != _primarySwapChain)
        {
            Log.Debug(Src, $"Gemessene Swapchain gewechselt: 0x{_primarySwapChain:X} → 0x{best:X}");
            _primarySwapChain = best;
        }
        _electionStartMs = nowMs;
    }

    private void ResetBuffer()
    {
        lock (_frames)
        {
            _head = 0;
            _count = 0;
            _lastFrameReceivedTicks = 0;
            _swapChains.Clear();
            _hasPrimary = false;
            _primarySwapChain = 0;
            _electionStartMs = double.NaN;
        }
    }

    private static bool IsElevated()
    {
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch (Exception ex)
        {
            Log.Warn(Src, "Elevationsstatus konnte nicht ermittelt werden", ex);
            return false;
        }
    }

    private static void SafeDispose(TraceEventSession? session)
    {
        if (session == null) return;
        try { session.Dispose(); }
        catch (Exception ex) { Log.Debug(Src, "ETW-Session-Dispose: " + ex.Message); }
    }

    public void Dispose()
    {
        lock (_lifecycle)
        {
            if (_disposed) return;
            StopCore();
            _disposed = true;
        }
    }
}
