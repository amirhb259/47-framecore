// =====================================================================================
//  GPU module facade: DXGI adapter list, game-adapter detection (PDH), telemetry (ADLX for AMD, NVML for
//  NVIDIA, PDH fallback for everything else incl. Intel), Radeon Chill handling (journaled), Windows per-app GPU
//  preference and restore handlers.
//  Public methods never throw.
// =====================================================================================
using System.Globalization;
using ZenkaiBooster.Core;

namespace ZenkaiBooster.Gpu;

public sealed class GpuManager : IDisposable
{
    private const string Src = "GPU";
    private const double MiB = 1024.0 * 1024.0;
    private static readonly TimeSpan AdapterCacheTtl = TimeSpan.FromSeconds(15);

    private readonly BoosterConfig _cfg;
    private readonly object _lock = new();
    private AdlxSession? _adlx;
    private NvmlSession? _nvml;
    private bool _nvmlTried;
    private IgclSession? _igcl;
    private bool _igclTried;
    private double _peakLoadedClockMhz; // highest GPU clock seen at >= 80 % load (reference for the clock-shortfall note)

    private double? TrackPeakClock(double? util, double? clock)
    {
        if (util is >= GpuLimitInference.LoadedUtilizationPercent && clock is { } c && c > _peakLoadedClockMhz) _peakLoadedClockMhz = c;
        return _peakLoadedClockMhz > 0 ? _peakLoadedClockMhz : null;
    }
    private readonly HashSet<string> _loggedNvmlMatch = new(StringComparer.Ordinal);
    private PdhGpuSampler? _pdh;
    private List<GpuAdapter>? _adapterCache;
    private DateTime _adapterCacheUtc;
    private readonly HashSet<long> _loggedTypeOverrides = new();
    // Last ADLX index resolution (ReadTelemetry runs every second with the same adapter; avoids LINQ per call).
    private GpuAdapter? _resolvedAdapter;
    private int _resolvedIndex = -1;
    private bool _hasResolved;
    private bool _disposed;

    public GpuManager(BoosterConfig cfg)
    {
        _cfg = cfg ?? new BoosterConfig();
    }

    /// <summary>True when ADLX is initialized and lists at least one AMD GPU.</summary>
    public bool AdlxAvailable
    {
        get { lock (_lock) return !_disposed && _adlx is { IsOpen: true } && _adlx.Gpus.Count > 0; }
    }

    /// <summary>True when NVML is initialized and lists at least one NVIDIA GPU.</summary>
    public bool NvmlAvailable
    {
        get { lock (_lock) return !_disposed && _nvml is { IsOpen: true } && _nvml.Gpus.Count > 0; }
    }

    /// <summary>
    /// Initializes ADLX (shared per process) and NVML. Never throws; failures leave AdlxAvailable / NvmlAvailable = false
    /// (PDH fallback).
    /// </summary>
    public void Initialize()
    {
        InitializeNvml();
        lock (_lock)
        {
            if (_disposed || _adlx is { IsOpen: true }) return;
            try
            {
                var session = AdlxSession.Open(out string? error);
                if (session == null)
                {
                    Log.Info(Src, $"ADLX nicht verfügbar ({error}) – GPU-Werte über PDH (eingeschränkt)");
                    return;
                }
                _adlx = session;
                _hasResolved = false;
                _adapterCache = null; // re-enumerate so IsIntegrated comes from ADLX's GPU type from now on
                var names = string.Join(", ", session.Gpus.Select(g => $"{g.Name} [{g.Type}]"));
                Log.Info(Src, $"ADLX verfügbar: {names}");
            }
            catch (Exception ex)
            {
                _adlx = null;
                Log.Warn(Src, "ADLX-Initialisierung fehlgeschlagen – PDH-Fallback", ex);
            }
        }
    }

    /// <summary>One NVML attempt per GpuManager (nvml.dll missing = no NVIDIA driver; not retried every second).</summary>
    private void InitializeNvml()
    {
        lock (_lock)
        {
            if (_disposed || _nvmlTried) return;
            _nvmlTried = true;
            try
            {
                var session = NvmlSession.Open(out string? error);
                if (session == null)
                {
                    Log.Info(Src, $"NVML nicht verfügbar ({error}) – NVIDIA-Werte (falls vorhanden) über PDH (eingeschränkt)");
                    return;
                }
                _nvml = session;
                Log.Info(Src, "NVML verfügbar: " + string.Join(", ", session.Gpus.Select(g => g.Name)));
            }
            catch (Exception ex)
            {
                _nvml = null;
                Log.Warn(Src, "NVML-Initialisierung fehlgeschlagen – PDH-Fallback", ex);
            }
        }
    }

    // ---------------------------------------------------------------- adapters
    public IReadOnlyList<GpuAdapter> EnumerateAdapters()
    {
        try
        {
            var list = Dxgi.EnumerateAdapters();
            lock (_lock)
            {
                ApplyAdlxGpuTypes(list);
                _adapterCache = list;
                _adapterCacheUtc = DateTime.UtcNow;
            }
            return list;
        }
        catch (Exception ex)
        {
            Log.Warn(Src, "Grafikadapter konnten nicht ermittelt werden", ex);
            return Array.Empty<GpuAdapter>();
        }
    }

    /// <summary>
    /// Replaces DXGI's heuristic IsIntegrated with ADLX's authoritative IADLXGPU::Type for AMD adapters that ADLX knows
    /// (matched by vendor + device id; an APU's iGPU and a dGPU never share a device id). Caller holds _lock.
    /// Adapters ADLX does not describe unambiguously keep the heuristic value.
    /// </summary>
    private void ApplyAdlxGpuTypes(List<GpuAdapter> adapters)
    {
        if (_disposed || _adlx is not { IsOpen: true } || _adlx.Gpus.Count == 0) return;
        for (int i = 0; i < adapters.Count; i++)
        {
            var a = adapters[i];
            if (a.VendorId != Dxgi.VendorAmd) continue;
            var types = _adlx.Gpus
                .Where(g => g.DeviceId == a.DeviceId && (g.VendorId == 0 || g.VendorId == Dxgi.VendorAmd))
                .Select(g => g.Type)
                .Where(t => t is AdlxGpuType.Integrated or AdlxGpuType.Discrete)
                .Distinct()
                .ToList();
            if (types.Count != 1) continue; // no match or contradictory → keep heuristic
            bool integrated = types[0] == AdlxGpuType.Integrated;
            if (integrated == a.IsIntegrated) continue;
            if (_loggedTypeOverrides.Add(a.Luid))
                Log.Info(Src, $"Grafikadapter „{a.Name}“ laut ADLX {(integrated ? "integriert" : "dediziert")} " +
                          $"(DXGI-Heuristik: {(a.IsIntegrated ? "integriert" : "dediziert")}, {a.DedicatedVideoMemoryBytes / MiB:0} MB)");
            adapters[i] = a with { IsIntegrated = integrated };
        }
    }

    private List<GpuAdapter> GetAdaptersCached()
    {
        lock (_lock)
        {
            if (_adapterCache != null && DateTime.UtcNow - _adapterCacheUtc < AdapterCacheTtl) return _adapterCache;
        }
        return EnumerateAdapters().ToList();
    }

    /// <summary>
    /// True when at least one dedicated GPU exists (ADLX-corrected adapter list), false when all adapters are integrated,
    /// null when no adapter is known. Never throws.
    /// </summary>
    public bool? HasDedicatedAdapter()
    {
        try
        {
            var adapters = GetAdaptersCached();
            return adapters.Count == 0 ? null : adapters.Any(a => !a.IsIntegrated);
        }
        catch (Exception ex)
        {
            Log.Debug(Src, "Adapterliste nicht verfügbar: " + ex.Message);
            return null;
        }
    }

    /// <summary>Discrete adapter with the most dedicated VRAM, otherwise the first adapter.</summary>
    private static GpuAdapter? PickPrimaryAdapter(IReadOnlyList<GpuAdapter> adapters) =>
        adapters.Where(a => !a.IsIntegrated).OrderByDescending(a => a.DedicatedVideoMemoryBytes).FirstOrDefault()
        ?? adapters.FirstOrDefault();

    /// <summary>
    /// Finds the adapter the game renders on: PDH "GPU Engine" 3D utilization of the process sampled twice ~1 s apart,
    /// grouped by adapter LUID. Blocks ~1 s. Null if unknown (e.g. no D3D device yet).
    /// </summary>
    public GpuAdapter? DetectGameAdapter(int pid)
    {
        try
        {
            if (pid <= 0) return null;
            var byLuid = GpuPdh.SampleProcess3DByLuid(pid, TimeSpan.FromSeconds(1));
            if (byLuid == null || byLuid.Count == 0)
            {
                Log.Info(Src, $"Kein GPU-3D-Zähler für PID {pid} gefunden – Spiel-GPU unbekannt");
                return null;
            }
            var adapters = EnumerateAdapters();
            GpuAdapter? Lookup(long luid) => adapters.FirstOrDefault(a => a.Luid == luid);

            // highest utilization wins; on a tie (e.g. all 0) prefer a known, non-integrated adapter
            var ranked = byLuid
                .Select(kv => (Luid: kv.Key, Util: kv.Value, Adapter: Lookup(kv.Key)))
                .OrderByDescending(x => Math.Round(x.Util, 2))
                .ThenBy(x => x.Adapter == null ? 1 : 0)
                .ThenBy(x => x.Adapter?.IsIntegrated == true ? 1 : 0)
                .ToList();
            var best = ranked.FirstOrDefault(x => x.Adapter != null);
            string detail = string.Join(", ", ranked.Select(x =>
                $"{Dxgi.FormatLuid(x.Luid)}={x.Util.ToString("0.0", CultureInfo.InvariantCulture)}% ({x.Adapter?.Name ?? "?"})"));
            if (best.Adapter == null)
            {
                Log.Warn(Src, $"Spiel-GPU (PID {pid}) keinem DXGI-Adapter zuordenbar: {detail}");
                return null;
            }
            Log.Info(Src, $"Spiel-GPU (PID {pid}): {best.Adapter.Name}{(best.Adapter.IsIntegrated ? " [iGPU]" : "")} – {detail}");
            return best.Adapter;
        }
        catch (Exception ex)
        {
            Log.Warn(Src, $"Spiel-GPU für PID {pid} konnte nicht ermittelt werden", ex);
            return null;
        }
    }

    // ---------------------------------------------------------------- ADLX ↔ DXGI mapping (caller holds _lock)
    private int ResolveAdlxIndex(GpuAdapter? adapter)
    {
        if (_hasResolved && Equals(_resolvedAdapter, adapter)) return _resolvedIndex;
        int index = ResolveAdlxIndexCore(adapter);
        _resolvedAdapter = adapter;
        _resolvedIndex = index;
        _hasResolved = true;
        return index;
    }

    private int ResolveAdlxIndexCore(GpuAdapter? adapter)
    {
        if (_adlx == null) return -1;
        var gpus = _adlx.Gpus;
        if (gpus.Count == 0) return -1;
        if (adapter == null) return _adlx.FindDiscreteIndex();
        if (adapter.VendorId != Dxgi.VendorAmd) return -1;

        var wantType = adapter.IsIntegrated ? AdlxGpuType.Integrated : AdlxGpuType.Discrete;
        var byDevice = gpus.Where(g => g.DeviceId == adapter.DeviceId && (g.VendorId == 0 || g.VendorId == Dxgi.VendorAmd)).ToList();
        if (byDevice.Count > 0)
            return (byDevice.FirstOrDefault(g => g.Type == wantType)
                    ?? byDevice.FirstOrDefault(g => NameEquals(g.Name, adapter.Name))
                    ?? byDevice[0]).Index;

        var byName = gpus.FirstOrDefault(g => NameEquals(g.Name, adapter.Name));
        if (byName != null) return byName.Index;
        var byType = gpus.FirstOrDefault(g => g.Type == wantType);
        return byType?.Index ?? -1;
    }

    private static GpuAdapter? MatchDxgi(AdlxGpuInfo gpu, IReadOnlyList<GpuAdapter> adapters)
    {
        bool integrated = gpu.Type == AdlxGpuType.Integrated;
        var byDevice = adapters.Where(a => a.VendorId == Dxgi.VendorAmd && a.DeviceId == gpu.DeviceId).ToList();
        return byDevice.FirstOrDefault(a => a.IsIntegrated == integrated)
               ?? byDevice.FirstOrDefault()
               ?? adapters.FirstOrDefault(a => NameEquals(a.Name, gpu.Name));
    }

    private static bool NameEquals(string a, string b) =>
        string.Equals(a.Trim(), b.Trim(), StringComparison.OrdinalIgnoreCase);

    // ---------------------------------------------------------------- telemetry
    /// <summary>
    /// Telemetry of the game's adapter (unknown → the primary adapter: dedicated GPU with the most VRAM). Source by vendor:
    /// AMD → ADLX, NVIDIA → NVML, everything else (Intel, or when the vendor library is missing) → PDH (utilization and
    /// VRAM only). Values a source cannot deliver stay null. Never throws.
    /// </summary>
    public GpuTelemetry ReadTelemetry(GpuAdapter? gameAdapter)
    {
        try
        {
            var adapters = GetAdaptersCached();
            lock (_lock)
            {
                if (_disposed) return GpuTelemetry.None;
                // Unknown game adapter → the primary GPU. (Before, ADLX's discrete-or-largest AMD GPU was used, which on a
                // Ryzen-APU + NVIDIA laptop is the iGPU.) Without any known adapter ADLX still picks its discrete GPU.
                var target = gameAdapter ?? PickPrimaryAdapter(adapters);

                // ---- AMD: ADLX
                int idx = _adlx is { IsOpen: true } && (target == null || target.VendorId == Dxgi.VendorAmd)
                    ? ResolveAdlxIndex(target) : -1;
                AdlxFeatureState? chill = null, frtc = null;
                if (idx >= 0)
                {
                    var info = _adlx!.Gpus[idx];
                    var m = _adlx.ReadMetrics(idx);
                    chill = _adlx.GetChill(idx);
                    frtc = _adlx.GetFrtc(idx);
                    if (m != null)
                    {
                        double? util = m.UsagePercent, vramUsed = m.VramUsedMb;
                        double? vramTotal = info.TotalVramMb > 0 ? info.TotalVramMb : null;
                        if (util == null || vramUsed == null)
                        {
                            var dxgi = target ?? MatchDxgi(info, adapters);
                            if (dxgi != null && SamplePdh(dxgi.Luid, out var pUtil, out var pVram))
                            {
                                util ??= pUtil;
                                vramUsed ??= pVram;
                            }
                            if (vramTotal == null && dxgi != null && dxgi.DedicatedVideoMemoryBytes > 0)
                                vramTotal = dxgi.DedicatedVideoMemoryBytes / MiB;
                        }
                        return new GpuTelemetry(true, "ADLX", info.Name, util, m.ClockMhz, m.VramClockMhz, m.TemperatureC,
                            m.HotspotC, m.PowerW, vramUsed, vramTotal, ChillFlag(chill), FrtcFlag(frtc), frtc?.Fps)
                        {
                            // ADLX has no throttle-reason API: derived from the sensor values vs. the ranges ADLX reports.
                            Throttle = GpuLimitInference.FromSensors("ADLX", util, m.ClockMhz, TrackPeakClock(util, m.ClockMhz), m.TemperatureC,
                                m.TemperatureMaxC, m.HotspotC, m.HotspotMaxC, m.PowerW, m.PowerMaxW),
                            FanRpm = m.FanRpm,
                            VoltageMv = m.VoltageMv,
                        };
                    }
                }

                if (target == null) return GpuTelemetry.None;

                // ---- NVIDIA: NVML
                if (target.VendorId == Dxgi.VendorNvidia && _nvml is { IsOpen: true })
                {
                    var nv = ReadNvml(target);
                    if (nv != null) return nv;
                }

                // ---- Intel: IGCL (direct throttle reasons); PDH fills what IGCL leaves open
                if (target.VendorId == Dxgi.VendorIntel)
                {
                    var ig = ReadIgcl(target);
                    if (ig != null) return ig;
                }

                // ---- PDH fallback (Intel/other GPU, vendor library missing or its metrics failed)
                if (!SamplePdh(target.Luid, out var utilPdh, out var vramPdh) && chill == null && frtc == null)
                    return GpuTelemetry.None;
                double? total = target.DedicatedVideoMemoryBytes > 0 ? target.DedicatedVideoMemoryBytes / MiB : null;
                return new GpuTelemetry(true, "PDH", target.Name, utilPdh, null, null, null, null, null, vramPdh, total,
                    ChillFlag(chill), FrtcFlag(frtc), frtc?.Fps);
            }
        }
        catch (Exception ex)
        {
            Log.Warn(Src, "GPU-Telemetrie konnte nicht gelesen werden", ex);
            return GpuTelemetry.None;
        }
    }

    /// <summary>NVML telemetry for an NVIDIA adapter (caller holds _lock). Null when no NVML device matches or reading fails.</summary>
    private GpuTelemetry? ReadNvml(GpuAdapter target)
    {
        int n = NvmlSession.Match(_nvml!.Gpus, target);
        if (n < 0)
        {
            if (_loggedNvmlMatch.Add("none:" + target.Luid))
                Log.Info(Src, $"NVML: kein Gerät passt zu „{target.Name}“ – PDH-Fallback");
            return null;
        }
        if (_nvml.Gpus.Count(g => g.DeviceId == target.DeviceId) > 1 && _loggedNvmlMatch.Add("multi:" + target.Luid))
            Log.Info(Src, $"NVML: mehrere gleiche GPUs „{target.Name}“ – Zuordnung zum Spieladapter nicht eindeutig, erste wird gemessen");

        var m = _nvml.ReadMetrics(n);
        if (m == null) return null;
        double? util = m.UtilizationPercent, vramUsed = m.VramUsedMb;
        if ((util == null || vramUsed == null) && SamplePdh(target.Luid, out var pUtil, out var pVram))
        {
            util ??= pUtil;
            vramUsed ??= pVram;
        }
        double? vramTotal = m.VramTotalMb ?? (target.DedicatedVideoMemoryBytes > 0 ? target.DedicatedVideoMemoryBytes / MiB : null);
        return new GpuTelemetry(true, "NVML", target.Name, util, m.ClockMhz, m.MemoryClockMhz, m.TemperatureC,
            null, m.PowerW, vramUsed, vramTotal, null, null, null)
        {
            // One extra NVML call per sample (no allocation besides the record); null on drivers without the export.
            Throttle = _nvml.ReadThrottle(n)
        };
    }

    /// <summary>IGCL telemetry for an Intel adapter (caller holds _lock). Opened lazily once; null = not available.</summary>
    private GpuTelemetry? ReadIgcl(GpuAdapter target)
    {
        if (!_igclTried)
        {
            _igclTried = true;
            if (IgclSession.IsLibraryPresent())
            {
                _igcl = IgclSession.Open(out string? error);
                Log.Info(Src, _igcl != null
                    ? "IGCL verfügbar: " + string.Join(", ", _igcl.Gpus.Select(g => g.Name))
                    : $"IGCL nicht verfügbar ({error}) – Intel-Werte über PDH (eingeschränkt)");
            }
            else Log.Info(Src, "ControlLib.dll fehlt – Intel-Werte über PDH (eingeschränkt)");
        }
        if (_igcl is not { IsOpen: true }) return null;
        int idx = _igcl.Match(target);
        if (idx < 0) return null;
        var m = _igcl.Read(idx);
        if (m == null) return null;
        double? util = m.UtilizationPercent, vramUsed = null;
        if (SamplePdh(target.Luid, out var pUtil, out var pVram)) { util ??= pUtil; vramUsed = pVram; }
        double? total = target.DedicatedVideoMemoryBytes > 0 ? target.DedicatedVideoMemoryBytes / MiB : null;
        return new GpuTelemetry(true, "IGCL", target.Name, util, m.ClockMhz, null, m.TemperatureC, null, m.PowerW,
            vramUsed, total, null, null, null) { Throttle = m.Throttle };
    }

    private static bool? ChillFlag(AdlxFeatureState? s) => s == null ? null : s.Value.Supported && s.Value.Enabled;
    private static bool? FrtcFlag(AdlxFeatureState? s) => s == null ? null : s.Value.Supported && s.Value.Enabled;

    /// <summary>PDH sample for one adapter (caller holds _lock). Utilization = summed 3D engine load capped at 100.</summary>
    private bool SamplePdh(long luid, out double? utilization, out double? vramUsedMb)
    {
        utilization = null; vramUsedMb = null;
        _pdh ??= new PdhGpuSampler();
        if (!_pdh.TrySample(out var util, out var mem)) return false;
        if (util.TryGetValue(luid, out var u)) utilization = Math.Clamp(u, 0, 100);
        else if (util.Count > 0) utilization = 0; // counters valid but adapter idle (no 3D instances)
        if (mem.TryGetValue(luid, out var b)) vramUsedMb = b / MiB;
        return utilization != null || vramUsedMb != null;
    }

    // ---------------------------------------------------------------- driver settings
    /// <summary>
    /// Disables Radeon Chill on the discrete AMD GPU if configured, supported and enabled (journaled AdlxChill).
    /// Returns true when nothing had to be done or the change was applied; false on failure.
    /// </summary>
    public bool ApplyDriverSettings(IChangeJournal journal) => ApplyDriverSettings(journal, null);

    /// <summary>
    /// As <see cref="ApplyDriverSettings(IChangeJournal)"/>, but targets the AMD GPU that renders the game
    /// (<paramref name="gameAdapter"/>, same mapping as the telemetry/preflight). Unknown adapter → the primary adapter
    /// (dedicated GPU with the most VRAM), or ADLX's discrete GPU when no adapter is listed. Game (or primary GPU) on a
    /// non-AMD GPU → Chill is left alone (it cannot limit that game) – e.g. on a Ryzen-APU + NVIDIA laptop the iGPU's
    /// Chill setting is never changed.
    /// </summary>
    public bool ApplyDriverSettings(IChangeJournal journal, GpuAdapter? gameAdapter)
    {
        try
        {
            if (!_cfg.DisableRadeonChill) { Log.Info(Src, "Radeon Chill: laut Konfiguration unverändert"); return true; }
            if (journal == null) { Log.Warn(Src, "ApplyDriverSettings ohne Journal aufgerufen"); return false; }
            GpuAdapter? primary = gameAdapter == null ? PickPrimaryAdapter(GetAdaptersCached()) : null;
            if (primary != null && primary.VendorId != Dxgi.VendorAmd)
            {
                Log.Info(Src, $"Radeon Chill: Spiel-GPU noch unbekannt, primäre GPU „{primary.Name}“ ist keine AMD-GPU – unverändert");
                return true;
            }
            gameAdapter ??= primary;

            lock (_lock)
            {
                if (_disposed) return false;
                if (_adlx is not { IsOpen: true } || _adlx.Gpus.Count == 0)
                {
                    Log.Info(Src, "Radeon Chill: ADLX nicht verfügbar – übersprungen");
                    return true;
                }
                int idx = gameAdapter == null ? _adlx.FindDiscreteIndex() : ResolveAdlxIndex(gameAdapter);
                if (idx < 0 || idx >= _adlx.Gpus.Count)
                {
                    Log.Info(Src, gameAdapter == null
                        ? "Radeon Chill: keine diskrete AMD-GPU gefunden – unverändert"
                        : $"Radeon Chill: Spiel rendert auf „{gameAdapter.Name}“ (keine AMD-GPU in ADLX) – unverändert");
                    return true;
                }
                var info = _adlx.Gpus[idx];

                var state = _adlx.GetChill(idx);
                if (state == null) { Log.Warn(Src, $"Radeon-Chill-Status von {info.Name} nicht lesbar"); return false; }
                if (!state.Value.Supported) { Log.Info(Src, $"Radeon Chill wird von {info.Name} nicht unterstützt"); return true; }
                if (!state.Value.Enabled) { Log.Info(Src, $"Radeon Chill ist auf {info.Name} bereits deaktiviert"); return true; }

                var data = new Dictionary<string, string>
                {
                    ["gpuIndex"] = idx.ToString(CultureInfo.InvariantCulture),
                    ["wasEnabled"] = "true",
                    ["uniqueId"] = info.UniqueId.ToString(CultureInfo.InvariantCulture),
                    ["deviceId"] = info.DeviceId.ToString("X4", CultureInfo.InvariantCulture),
                    ["gpuName"] = info.Name,
                };
                JournalEntry entry;
                try { entry = journal.Record(ChangeKinds.AdlxChill, $"Radeon Chill deaktiviert ({info.Name})", data); }
                catch (Exception ex) { Log.Error(Src, "Journal-Eintrag für Radeon Chill fehlgeschlagen – keine Änderung", ex); return false; }

                if (_adlx.SetChill(idx, false))
                {
                    Log.Info(Src, $"Radeon Chill auf {info.Name} deaktiviert");
                    return true;
                }
                // the call may have taken effect even though verification failed – keep the entry in that case
                var after = _adlx.GetChill(idx);
                if (after is { Supported: true, Enabled: false })
                {
                    Log.Info(Src, $"Radeon Chill auf {info.Name} deaktiviert (verzögert bestätigt)");
                    return true;
                }
                try { journal.Remove(entry.Id); } catch (Exception ex) { Log.Warn(Src, "Journal-Eintrag konnte nicht entfernt werden", ex); }
                Log.Warn(Src, $"Radeon Chill auf {info.Name} konnte nicht deaktiviert werden");
                return false;
            }
        }
        catch (Exception ex)
        {
            Log.Error(Src, "Treibereinstellungen konnten nicht angewendet werden", ex);
            return false;
        }
    }

    // ---------------------------------------------------------------- Windows per-app GPU preference
    public GpuPreference GetGpuPreference(string exePath)
    {
        try { return GpuPreferenceStore.Get(exePath); }
        catch (Exception ex) { Log.Warn(Src, "GPU-Präferenz konnte nicht gelesen werden", ex); return GpuPreference.NotSet; }
    }

    public bool SetHighPerformancePreference(string exePath)
    {
        try { return GpuPreferenceStore.SetHighPerformance(exePath); }
        catch (Exception ex) { Log.Error(Src, "GPU-Präferenz konnte nicht gesetzt werden", ex); return false; }
    }

    public bool RevertGpuPreference(string exePath)
    {
        try { return GpuPreferenceStore.Revert(exePath); }
        catch (Exception ex) { Log.Error(Src, "GPU-Präferenz konnte nicht zurückgesetzt werden", ex); return false; }
    }

    /// <summary>Restores every backed-up GPU preference (all programs) – for the uninstaller's "--restore-all".</summary>
    public bool RevertAllGpuPreferences()
    {
        try { return GpuPreferenceStore.RevertAll(); }
        catch (Exception ex) { Log.Error(Src, "GPU-Präferenzen konnten nicht zurückgesetzt werden", ex); return false; }
    }

    // ---------------------------------------------------------------- restore
    /// <summary>AdlxChill (initializes ADLX lazily, also in the watchdog process) and generic RegistryValue.</summary>
    public IEnumerable<IRestoreHandler> CreateRestoreHandlers() =>
        new IRestoreHandler[] { new AdlxChillRestoreHandler(), new RegistryValueRestoreHandler() };

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
            _hasResolved = false;
            try { _pdh?.Dispose(); } catch (Exception ex) { Log.Warn(Src, "PDH-Abfrage konnte nicht geschlossen werden", ex); }
            _pdh = null;
            try { _nvml?.Dispose(); } catch (Exception ex) { Log.Warn(Src, "NVML konnte nicht freigegeben werden", ex); }
            _nvml = null;
            try { _igcl?.Dispose(); } catch (Exception ex) { Log.Warn(Src, "IGCL konnte nicht freigegeben werden", ex); }
            _igcl = null;
            try { _adlx?.Dispose(); } catch (Exception ex) { Log.Warn(Src, "ADLX konnte nicht freigegeben werden", ex); }
            _adlx = null;
        }
    }
}
