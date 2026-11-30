using System.Globalization;
using System.IO;
using Microsoft.Diagnostics.Tracing;
using Microsoft.Diagnostics.Tracing.Parsers;
using Microsoft.Diagnostics.Tracing.Parsers.Kernel;
using Microsoft.Diagnostics.Tracing.Session;
using FrameCore.Core;
using FrameCore.Optimization;

namespace FrameCore.Adaptive;

/// <summary>
/// Kernel scheduler analysis via ETW (CSwitch, ReadyThread, DPC, ISR, Process/Thread rundown).
/// <para>Duty-cycled: no kernel session exists between captures. Every <see cref="CaptureAsync"/> creates a private
/// real-time session (<see cref="SessionName"/>, Windows 8+ system-logger mode – TraceEvent sets
/// EVENT_TRACE_SYSTEM_LOGGER_MODE automatically for any session not named "NT Kernel Logger"), aggregates the window
/// on a dedicated thread with allocation-free per-event handlers and stops the session again. So the per-event cost
/// (CSwitch alone can be 50–150k events/s) is only paid during the capture window.</para>
/// <para>Fallback: if the private system-logger session cannot be created (e.g. all system-logger slots in use), the
/// global "NT Kernel Logger" is used – but only when no other program is using it (never stopped/stolen). An owner
/// marker file allows a later instance to clean up a logger orphaned by a crash.</para>
/// Driver attribution of DPC/ISR routines: <c>EnumDeviceDrivers</c>; where kernel addresses are restricted
/// (Windows 11 24H2+ without SeDebugPrivilege) the ImageLoad rundown of one capture every 10 min is used instead.
/// Requires administrator rights. Public members never throw.
/// </summary>
public sealed class KernelSchedulerMonitor : IDisposable
{
    private const string Src = "KernelETW";
    public const string SessionName = "47FrameCore-Kernel";

    /// <summary>Standard capture window (constant, independent of the configuration).</summary>
    public static readonly TimeSpan DefaultWindow = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan MinWindow = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan MaxWindow = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan DriverMapLifetime = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan ProcessingJoinTimeout = TimeSpan.FromSeconds(5);

    private const KernelTraceEventParser.Keywords BaseKeywords =
        KernelTraceEventParser.Keywords.ContextSwitch | KernelTraceEventParser.Keywords.Dispatcher |
        KernelTraceEventParser.Keywords.DeferedProcedureCalls | KernelTraceEventParser.Keywords.Interrupt |
        KernelTraceEventParser.Keywords.Process | KernelTraceEventParser.Keywords.Thread;

    private static string KernelLoggerMarkerPath => Path.Combine(AppPaths.DataDir, "kernel-logger.owner");

    private readonly object _lifecycle = new();
    private readonly SemaphoreSlim _captureGate = new(1, 1);
    private CancellationTokenSource _stopCts = new();
    private volatile bool _running;
    private volatile int _gamePid;
    private volatile string? _lastError;
    private volatile bool _disposed;

    private DriverMap? _driverMap;              // guarded by _captureGate
    private long _driverMapTicks;

    public KernelSchedulerMonitor(BoosterConfig cfg)
    {
        // The capture window is a constant by design (not configurable); cfg is taken for symmetry with the other monitors.
        ArgumentNullException.ThrowIfNull(cfg);
    }

    public bool IsRunning => _running;
    public string? LastError => _lastError;

    /// <summary>
    /// Prepares the analysis for the game: checks the prerequisites (administrator, Windows 10+), removes a session
    /// left behind by a crashed earlier run and makes one short probe capture so that a missing ETW permission or
    /// exhausted logger slots are reported here. Returns false with <see cref="LastError"/> on failure.
    /// </summary>
    public bool Start(int gamePid)
    {
        try
        {
            lock (_lifecycle)
            {
                if (_disposed) { _lastError = "Kernel-Analyse wurde bereits freigegeben."; return false; }
                if (gamePid <= 0) { _lastError = "Ungültige Prozess-ID."; return false; }
                if (!Elevation.IsElevated)
                {
                    _lastError = "Kernel-Analyse (ETW) benötigt Administratorrechte.";
                    Log.Warn(Src, _lastError);
                    return false;
                }
                if (Environment.OSVersion.Version.Major < 10)
                {
                    _lastError = "Kernel-Analyse benötigt Windows 10 oder neuer.";
                    Log.Warn(Src, _lastError);
                    return false;
                }

                if (_stopCts.IsCancellationRequested)
                {
                    _stopCts.Dispose();
                    _stopCts = new CancellationTokenSource();
                }
                StopStaleSessions();
                _gamePid = gamePid;
                _running = true;
                _lastError = null;
            }

            // Probe: creating the kernel session is what fails without SeSystemProfilePrivilege / free logger slots.
            string? probeError = Probe();
            if (probeError != null)
            {
                lock (_lifecycle)
                {
                    _running = false;
                    _lastError = probeError;
                }
                Log.Warn(Src, $"Kernel-Analyse nicht verfügbar: {probeError}");
                return false;
            }
            Log.Info(Src, $"Kernel-Scheduler-Analyse bereit (PID {gamePid}, Fenster {DefaultWindow.TotalSeconds:0} s, duty-cycled).");
            return true;
        }
        catch (Exception ex)
        {
            _running = false;
            _lastError = "Kernel-Analyse konnte nicht vorbereitet werden: " + ex.Message;
            Log.Error(Src, _lastError, ex);
            return false;
        }
    }

    /// <summary>Ends the analysis; a capture in progress is aborted and its session stopped. Never throws.</summary>
    public void Stop()
    {
        try
        {
            lock (_lifecycle)
            {
                if (!_running) return;
                _running = false;
                try { _stopCts.Cancel(); } catch (Exception ex) { Log.Debug(Src, "Abbruch der Erfassung meldete: " + ex.Message); }
            }
            // Wait until a running capture has stopped its session (bounded).
            if (_captureGate.Wait(TimeSpan.FromSeconds(8)))
                _captureGate.Release();
            else
                Log.Warn(Src, "Laufende Kernel-Erfassung hat sich nicht rechtzeitig beendet.");
            Log.Info(Src, "Kernel-Scheduler-Analyse beendet.");
        }
        catch (Exception ex)
        {
            Log.Warn(Src, "Kernel-Analyse konnte nicht sauber beendet werden", ex);
        }
    }

    /// <summary>
    /// Captures one analysis window (clamped to 0,5–10 s). Kernel providers are active for this window only.
    /// Returns <c>Available=false</c> with an error text when no data could be captured. Never throws
    /// (cancellation → unavailable result with "abgebrochen").
    /// </summary>
    public async Task<SchedulerStats> CaptureAsync(TimeSpan window, CancellationToken ct)
    {
        if (!_running) return Unavailable(_lastError ?? "Kernel-Analyse ist nicht gestartet.");
        if (window < MinWindow) window = MinWindow;
        if (window > MaxWindow) window = MaxWindow;

        try { await _captureGate.WaitAsync(ct).ConfigureAwait(false); }
        catch (OperationCanceledException) { return Unavailable("Erfassung abgebrochen."); }
        catch (ObjectDisposedException) { return Unavailable("Kernel-Analyse wurde freigegeben."); }

        try
        {
            if (!_running) return Unavailable(_lastError ?? "Kernel-Analyse ist nicht gestartet.");
            CancellationToken stopToken;
            lock (_lifecycle) stopToken = _stopCts.Token;
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, stopToken);
            var token = linked.Token;
            int pid = _gamePid;
            // Dedicated thread: the capture blocks for the whole window.
            return await Task.Factory.StartNew(() => CaptureCore(window, pid, token), CancellationToken.None,
                TaskCreationOptions.LongRunning, TaskScheduler.Default).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Log.Error(Src, "Kernel-Erfassung fehlgeschlagen", ex);
            return Unavailable("Kernel-Erfassung fehlgeschlagen: " + ex.Message);
        }
        finally
        {
            try { _captureGate.Release(); } catch (ObjectDisposedException) { /* disposed meanwhile */ }
        }
    }

    // =====================================================================================================
    // capture
    // =====================================================================================================
    private SchedulerStats CaptureCore(TimeSpan window, int gamePid, CancellationToken token)
    {
        bool needImages = !EnsureDriverMap();
        var keywords = BaseKeywords | (needImages ? KernelTraceEventParser.Keywords.ImageLoad : KernelTraceEventParser.Keywords.None);
        var agg = new SchedulerWindowAggregator(gamePid, Environment.ProcessorCount);
        var adapter = new EtwAdapter(agg, collectImages: needImages);
        agg.SeedGameThreads(OptimizationNative.GetThreadIds(gamePid, out _));

        TraceEventSession? session = null;
        Thread? thread = null;
        bool usedKernelLogger = false;
        bool processed = false;
        int eventsLost = 0;
        try
        {
            session = CreateSession(keywords, out usedKernelLogger);
            var source = session.Source;
            adapter.Attach(source.Kernel);

            thread = new Thread(() =>
            {
                try { source.Process(); }
                catch (Exception ex) { adapter.ProcessingError = ex; }
            })
            {
                IsBackground = true,
                Name = "FrameCore ETW Kernel"
            };
            thread.Start();

            token.WaitHandle.WaitOne(window);
            try { session.Flush(); } catch (Exception ex) { Log.Debug(Src, "ETW-Flush: " + ex.Message); }
        }
        catch (UnauthorizedAccessException ex)
        {
            Log.Warn(Src, "Kernel-ETW: Zugriff verweigert", ex);
            return Unavailable("Zugriff auf Kernel-ETW verweigert – Administratorrechte erforderlich.");
        }
        catch (Exception ex)
        {
            Log.Warn(Src, "Kernel-ETW-Sitzung konnte nicht erstellt werden", ex);
            return Unavailable(ex.Message);
        }
        finally
        {
            if (session != null)
            {
                try { eventsLost = session.EventsLost; } catch { /* statistics only */ }
                // Stop first (ProcessTrace then returns after delivering the remaining buffers), then join, then dispose.
                try { session.Stop(noThrow: true); } catch (Exception ex) { Log.Debug(Src, "ETW-Stop: " + ex.Message); }
                if (thread != null)
                {
                    processed = thread.Join(ProcessingJoinTimeout);
                    if (!processed) Log.Warn(Src, "ETW-Verarbeitungsthread hat sich nicht rechtzeitig beendet.");
                }
                try { session.Dispose(); } catch (Exception ex) { Log.Debug(Src, "ETW-Dispose: " + ex.Message); }
            }
            if (usedKernelLogger) DeleteKernelLoggerMarker();
        }

        if (!processed)
            return Unavailable("Kernel-Ereignisverarbeitung hängt – Fenster verworfen.");
        if (adapter.ProcessingError is { } perr)
        {
            Log.Warn(Src, "Fehler bei der Verarbeitung der Kernel-Ereignisse", perr);
            return Unavailable("Fehler bei der Verarbeitung der Kernel-Ereignisse: " + perr.Message);
        }
        if (token.IsCancellationRequested && !agg.HasUsableWindow)
            return Unavailable("Erfassung abgebrochen.");
        if (eventsLost > 0)
            Log.Debug(Src, $"ETW: {eventsLost} Kernel-Ereignisse verloren (Fenster {window.TotalSeconds:0.#} s).");

        if (needImages)
        {
            var fromEtw = DriverMap.Create(agg.KernelImages.GroupBy(i => i.Base).Select(g => g.First()).ToList());
            if (fromEtw != null)
            {
                _driverMap = fromEtw;
                _driverMapTicks = Environment.TickCount64;
                Log.Debug(Src, $"Treiberzuordnung aus ETW-Image-Rundown: {fromEtw.Count} Kernel-Module.");
            }
        }

        try
        {
            DriverMap? map = _driverMap;
            return agg.BuildStats(map != null ? map.Resolve : null, eventsLost, Environment.ProcessorCount);
        }
        catch (Exception ex)
        {
            Log.Error(Src, "Auswertung des Kernel-Fensters fehlgeschlagen", ex);
            return Unavailable("Auswertung fehlgeschlagen: " + ex.Message);
        }
    }

    /// <summary>Short session start/stop to validate permission and logger availability. Null = OK.</summary>
    private string? Probe()
    {
        TraceEventSession? s = null;
        bool usedKernelLogger = false;
        try
        {
            s = CreateSession(KernelTraceEventParser.Keywords.Process, out usedKernelLogger);
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return "Zugriff auf Kernel-ETW verweigert – Administratorrechte erforderlich.";
        }
        catch (Exception ex)
        {
            return ex.Message;
        }
        finally
        {
            if (s != null)
            {
                try { s.Stop(noThrow: true); } catch { /* best effort */ }
                try { s.Dispose(); } catch { /* best effort */ }
            }
            if (usedKernelLogger) DeleteKernelLoggerMarker();
        }
    }

    private static TraceEventSession CreateSession(KernelTraceEventParser.Keywords keywords, out bool usedKernelLogger)
    {
        usedKernelLogger = false;
        Exception first;
        try
        {
            return OpenSession(SessionName, keywords);
        }
        catch (UnauthorizedAccessException) { throw; }
        catch (Exception ex) { first = ex; }

        // Private system-logger session failed (logger slots exhausted, older OS behaviour …) → the global kernel logger,
        // but only if nobody else is using it: stopping another tool's trace (WPR, PresentMon, Process Monitor …) is not OK.
        string kernelName = KernelTraceEventParser.KernelSessionName;
        bool inUse;
        try { inUse = TraceEventSession.GetActiveSessionNames().Any(n => string.Equals(n, kernelName, StringComparison.OrdinalIgnoreCase)); }
        catch { inUse = true; }
        if (inUse)
            throw new InvalidOperationException(
                $"Kernel-ETW-Sitzung konnte nicht erstellt werden ({first.Message}); die globale Kernel-Sitzung „{kernelName}“ wird bereits von einem anderen Programm verwendet.",
                first);

        Log.Info(Src, $"Private Kernel-Sitzung nicht möglich ({first.Message}) – verwende „{kernelName}“.");
        WriteKernelLoggerMarker();
        try
        {
            var s = OpenSession(kernelName, keywords);
            usedKernelLogger = true;
            CompleteKernelLoggerMarker();
            return s;
        }
        catch
        {
            DeleteKernelLoggerMarker();
            throw;
        }
    }

    private static TraceEventSession OpenSession(string name, KernelTraceEventParser.Keywords keywords)
    {
        // Create: an existing session with the same name (orphan of a crashed run) is stopped and recreated.
        var s = new TraceEventSession(name, TraceEventSessionOptions.Create)
        {
            StopOnDispose = true,
            BufferSizeMB = 32,      // ~4 s of a 150k CSwitch/s worst case – the consumer normally keeps up easily
            BufferQuantumKB = 128
        };
        try
        {
            s.EnableKernelProvider(keywords);
            return s;
        }
        catch
        {
            try { s.Dispose(); } catch { /* ignore */ }
            throw;
        }
    }

    // =====================================================================================================
    // stale sessions
    // =====================================================================================================
    /// <summary>
    /// Stops the private kernel session if a crashed run left it behind, and the global "NT Kernel Logger" only when a
    /// marker proves that a no longer running instance of this app started it. Used at start and by "--restore-all".
    /// Never throws.
    /// </summary>
    public static void StopStaleSessions()
    {
        try
        {
            using var stale = TraceEventSession.GetActiveSession(SessionName);
            if (stale != null)
            {
                stale.Stop(noThrow: true);
                Log.Info(Src, $"Verwaiste ETW-Sitzung '{SessionName}' beendet.");
            }
        }
        catch (Exception ex)
        {
            Log.Debug(Src, "Prüfung auf verwaiste Kernel-Sitzung fehlgeschlagen: " + ex.Message);
        }

        try
        {
            string path = KernelLoggerMarkerPath;
            if (!File.Exists(path)) return;
            var info = new FileInfo(path);
            if ((info.Attributes & FileAttributes.ReparsePoint) != 0 || info.Length > 512)
            {
                Log.Warn(Src, "NT-Kernel-Logger-Marker ist keine gewöhnliche kleine Datei – wird ignoriert und entfernt.");
                DeleteKernelLoggerMarker();
                return;
            }

            bool parsed = KernelLoggerOwnership.TryParse(File.ReadAllText(path), out var marker);
            bool ownerAlive = parsed && ProcessIdentity.IsSameProcess(marker.Pid, marker.ProcessStart);
            bool queryFailed = !KernelLoggerOwnership.TryQueryKernelLogger(KernelTraceEventParser.KernelSessionName, out var running);
            var action = KernelLoggerOwnership.Decide(parsed, marker, ownerAlive, KernelLoggerOwnership.CurrentBootUtc(),
                queryFailed, running);

            switch (action)
            {
                case KernelLoggerStaleAction.StopAndDelete:
                    using (var kernel = TraceEventSession.GetActiveSession(KernelTraceEventParser.KernelSessionName))
                    {
                        if (kernel != null)
                        {
                            kernel.Stop(noThrow: true);
                            Log.Info(Src, "Von einem abgestürzten Lauf hinterlassenen NT Kernel Logger beendet.");
                        }
                    }
                    DeleteKernelLoggerMarker();
                    break;
                case KernelLoggerStaleAction.DeleteMarker:
                    if (running != null)
                        Log.Info(Src, "Laufender NT Kernel Logger gehört nachweislich nicht zu dieser App – bleibt unangetastet.");
                    DeleteKernelLoggerMarker();
                    break;
                default:
                    break; // owner alive, or the logger could not be queried – decide on a later run
            }
        }
        catch (Exception ex)
        {
            Log.Debug(Src, "Prüfung des NT-Kernel-Logger-Markers fehlgeschlagen: " + ex.Message);
        }
    }

    /// <summary>
    /// Write-ahead part of the marker, before the session is created: owner process and boot, logger thread still unknown.
    /// Such a marker alone never makes a later run stop a logger (see <see cref="KernelLoggerOwnership.Decide"/>).
    /// </summary>
    private static void WriteKernelLoggerMarker() => WriteMarker(0, 0);

    /// <summary>Completes the marker with the logger thread of the session just started (its identity proof).</summary>
    private static void CompleteKernelLoggerMarker()
    {
        if (KernelLoggerOwnership.TryQueryKernelLogger(KernelTraceEventParser.KernelSessionName, out var running) &&
            running is { } r && r.ThreadCreation != 0)
            WriteMarker(r.ThreadId, r.ThreadCreation);
        else
            Log.Debug(Src, "Logger-Thread des NT Kernel Loggers nicht ermittelbar – nach einem Absturz wird er nicht automatisch beendet.");
    }

    private static void WriteMarker(ulong loggerThreadId, long loggerThreadCreation)
    {
        try
        {
            int pid = Environment.ProcessId;
            var marker = new KernelLoggerMarker(pid, ProcessIdentity.GetStartTime(pid), KernelLoggerOwnership.CurrentBootUtc().Ticks,
                loggerThreadId, loggerThreadCreation);
            string path = KernelLoggerMarkerPath;
            using var pin = DataDirGuard.Pin(Path.GetDirectoryName(path)!)
                            ?? throw new IOException("Datenordner ist kein gewöhnlicher Ordner.");
            using var fs = DataDirGuard.OpenWrite(pin, path, FileMode.Create, FileShare.Read);
            byte[] bytes = System.Text.Encoding.ASCII.GetBytes(KernelLoggerOwnership.Format(marker));
            fs.Write(bytes, 0, bytes.Length);
        }
        catch (Exception ex)
        {
            Log.Debug(Src, "NT-Kernel-Logger-Marker nicht schreibbar: " + ex.Message);
        }
    }

    private static void DeleteKernelLoggerMarker()
    {
        try
        {
            string path = KernelLoggerMarkerPath;
            using var pin = DataDirGuard.Pin(Path.GetDirectoryName(path)!);
            if (pin != null) File.Delete(path);
        }
        catch (Exception ex) { Log.Debug(Src, "NT-Kernel-Logger-Marker nicht löschbar: " + ex.Message); }
    }

    // =====================================================================================================
    // driver attribution
    // =====================================================================================================
    /// <summary>True when a usable driver map exists (fresh enough). Tries EnumDeviceDrivers first.</summary>
    private bool EnsureDriverMap()
    {
        if (_driverMap != null && Environment.TickCount64 - _driverMapTicks < (long)DriverMapLifetime.TotalMilliseconds)
            return true;
        var map = DriverMap.FromEnumDeviceDrivers();
        if (map == null) return false;
        _driverMap = map;
        _driverMapTicks = Environment.TickCount64;
        Log.Debug(Src, $"Treiberzuordnung über EnumDeviceDrivers: {map.Count} Kernel-Module.");
        return true;
    }

    internal static SchedulerStats Unavailable(string error) => new(
        DateTime.UtcNow, 0, false, error, 0, 0, 0, 0, 0, 0,
        Array.Empty<ContentionSample>(), Array.Empty<DriverLatency>());

    public void Dispose()
    {
        if (_disposed) return;
        Stop();
        lock (_lifecycle)
        {
            _disposed = true;
            try { _stopCts.Dispose(); } catch { /* ignore */ }
        }
    }

    // =====================================================================================================
    // DriverMap – kernel module address ranges
    // =====================================================================================================
    internal sealed class DriverMap
    {
        private const ulong KernelSpaceStart = 0xFFFF_8000_0000_0000UL;
        private const ulong MaxUnknownModuleSize = 64UL * 1024 * 1024;

        private readonly ulong[] _bases;
        private readonly ulong[] _sizes;     // 0 = unknown (EnumDeviceDrivers)
        private readonly string[] _names;

        private DriverMap(List<(ulong Base, ulong Size, string Name)> modules)
        {
            modules.Sort((a, b) => a.Base.CompareTo(b.Base));
            _bases = modules.Select(m => m.Base).ToArray();
            _sizes = modules.Select(m => m.Size).ToArray();
            _names = modules.Select(m => m.Name).ToArray();
        }

        public int Count => _bases.Length;

        public static DriverMap? Create(List<(ulong Base, ulong Size, string Name)> modules) =>
            modules.Count >= 5 ? new DriverMap(modules) : null;

        /// <summary>Module containing the address, null if unknown.</summary>
        public string? Resolve(ulong address)
        {
            int idx = Array.BinarySearch(_bases, address);
            if (idx < 0) idx = ~idx - 1;
            if (idx < 0) return null;
            ulong offset = address - _bases[idx];
            ulong size = _sizes[idx];
            if (size > 0 ? offset >= size : offset >= MaxUnknownModuleSize) return null;
            return _names[idx];
        }

        public static DriverMap? FromEnumDeviceDrivers()
        {
            try
            {
                if (!AdaptiveNative.EnumDeviceDrivers(null, 0, out uint needed) || needed == 0) return null;
                var bases = new IntPtr[needed / (uint)IntPtr.Size + 16];
                if (!AdaptiveNative.EnumDeviceDrivers(bases, (uint)(bases.Length * IntPtr.Size), out uint got)) return null;
                int n = (int)Math.Min(got / (uint)IntPtr.Size, (uint)bases.Length);
                var modules = new List<(ulong, ulong, string)>(n);
                var buf = new char[260];
                for (int i = 0; i < n; i++)
                {
                    ulong b = unchecked((ulong)bases[i].ToInt64());
                    // Restricted callers get zero/user-range addresses (KASLR protection) → unusable.
                    if (b < KernelSpaceStart) continue;
                    uint len = AdaptiveNative.GetDeviceDriverBaseName(bases[i], buf, (uint)buf.Length);
                    if (len == 0) continue;
                    modules.Add((b, 0UL, new string(buf, 0, (int)Math.Min(len, (uint)buf.Length))));
                }
                return Create(modules);
            }
            catch (Exception ex)
            {
                Log.Debug(Src, "EnumDeviceDrivers fehlgeschlagen: " + ex.Message);
                return null;
            }
        }

        public static bool IsKernelAddress(ulong address) => address >= KernelSpaceStart;
    }

    // =====================================================================================================
    // EtwAdapter – forwards TraceEvent kernel events to the aggregator (ETW processing thread)
    // =====================================================================================================
    private sealed class EtwAdapter
    {
        private readonly SchedulerWindowAggregator _agg;
        private readonly bool _collectImages;

        public Exception? ProcessingError;

        public EtwAdapter(SchedulerWindowAggregator agg, bool collectImages)
        {
            _agg = agg;
            _collectImages = collectImages;
        }

        public void Attach(KernelTraceEventParser k)
        {
            k.ThreadCSwitch += OnCSwitch;
            k.DispatcherReadyThread += OnReady;
            k.PerfInfoDPC += OnDpc;
            k.PerfInfoThreadedDPC += OnDpc;
            k.PerfInfoTimerDPC += OnDpc;
            k.PerfInfoISR += OnIsr;
            k.ThreadStart += OnThreadStart;
            k.ThreadDCStart += OnThreadStart;
            k.ThreadStop += OnThreadStop;
            k.ThreadDCStop += OnThreadStop;
            k.ProcessStart += OnProcess;
            k.ProcessDCStart += OnProcess;
            k.ProcessStop += OnProcess;
            k.ProcessDCStop += OnProcess;
            if (_collectImages)
            {
                k.ImageLoad += OnImage;
                k.ImageDCStart += OnImage;
            }
        }

        // Only payload fields are read; CSwitchTraceData.NewProcessID etc. are avoided on purpose (per-event state lookups).
        private void OnCSwitch(CSwitchTraceData d) =>
            _agg.OnContextSwitch(d.ProcessorNumber, d.TimeStampRelativeMSec, d.OldThreadID, d.NewThreadID, (int)d.OldThreadState);

        private void OnReady(DispatcherReadyThreadTraceData d) => _agg.OnReadyThread(d.TimeStampRelativeMSec, d.AwakenedThreadID);

        private void OnDpc(DPCTraceData d) => _agg.OnInterrupt(d.ProcessorNumber, d.Routine, d.ElapsedTimeMSec, isr: false);

        private void OnIsr(ISRTraceData d) => _agg.OnInterrupt(d.ProcessorNumber, d.Routine, d.ElapsedTimeMSec, isr: true);

        private void OnThreadStart(ThreadTraceData d) => _agg.OnThreadStart(d.ThreadID, d.ProcessID);

        private void OnThreadStop(ThreadTraceData d) => _agg.OnThreadEnd(d.ThreadID, d.ProcessID);

        private void OnProcess(ProcessTraceData d) => _agg.OnProcess(d.ProcessID, d.ImageFileName);

        private void OnImage(ImageLoadTraceData d)
        {
            ulong b = d.ImageBase;
            if (!DriverMap.IsKernelAddress(b)) return; // user-mode DLLs: no string allocation
            _agg.OnKernelImage(b, (ulong)Math.Max(0, d.ImageSize), d.FileName);
        }
    }
}
