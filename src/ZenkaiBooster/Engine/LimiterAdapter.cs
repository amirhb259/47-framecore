using ZenkaiBooster.Adaptive;
using ZenkaiBooster.Core;
using ZenkaiBooster.Gpu;

namespace ZenkaiBooster.Engine;

/// <summary>
/// Bridges the vendor frame-limiter backends (<see cref="FrameLimiterFactory"/>: AMD ADLX FRTC, NVIDIA NVAPI DRS, Intel IGCL)
/// to the engine's <see cref="ILimiterControl"/>. Driver queries (capability, existing user cap, VRR) are cached for
/// <see cref="CacheTtl"/> – the engine and the dashboard read them often, the driver should not be asked every second.
/// Never throws.
/// </summary>
internal sealed class LimiterAdapter : ILimiterControl
{
    private const string Src = "Limiter";
    private static readonly TimeSpan CacheTtl = TimeSpan.FromSeconds(30);

    private readonly IFrameLimiter _backend;
    private readonly GpuAdapter _adapter;
    private readonly string _exe;
    private readonly object _sync = new();
    private DateTime _readUtc = DateTime.MinValue;
    private LimiterCapability? _cap;
    private ExistingDriverLimit? _existing;
    private bool? _vrr;

    private LimiterAdapter(IFrameLimiter backend, GpuAdapter adapter, string exe)
    {
        _backend = backend;
        _adapter = adapter;
        _exe = exe;
    }

    public static ILimiterControl Create(BoosterConfig cfg, GpuAdapter adapter, string gameExeName) =>
        new LimiterAdapter(FrameLimiterFactory.Create(cfg, adapter), adapter, gameExeName);

    public static IEnumerable<IRestoreHandler> RestoreHandlers() => FrameLimiterFactory.CreateAllRestoreHandlers();

    private void Refresh(bool force = false)
    {
        lock (_sync)
        {
            if (!force && DateTime.UtcNow - _readUtc < CacheTtl && _cap != null) return;
            _readUtc = DateTime.UtcNow;
            try
            {
                _cap = _backend.Probe(_adapter, _exe);
                _existing = _cap.Supported ? _backend.ReadExisting(_adapter, _exe) : null;
                _vrr = _backend.ReadVrrEnabled(_adapter);
            }
            catch (Exception ex)
            {
                Log.Warn(Src, "Frame-Limiter konnte nicht abgefragt werden", ex);
                _cap = LimiterCapability.Unsupported(LimiterVendor.None, "Treiberabfrage fehlgeschlagen (Details im Log).");
                _existing = null;
                _vrr = null;
            }
        }
    }

    public string Name
    {
        get
        {
            Refresh();
            return _cap?.Vendor switch
            {
                LimiterVendor.Amd => "AMD Frame Rate Target Control (ADLX)",
                LimiterVendor.Nvidia => "NVIDIA Max Frame Rate (NVAPI)",
                LimiterVendor.Intel => "Intel Frame Limiter (IGCL)",
                _ => "Treiber"
            };
        }
    }

    public bool Supported { get { Refresh(); return _cap?.Supported == true; } }
    public string? UnsupportedReason { get { Refresh(); return _cap?.Reason; } }
    public int MinFps { get { Refresh(); return _cap?.MinFps ?? 0; } }
    public int MaxFps { get { Refresh(); return _cap?.MaxFps ?? 0; } }
    public int? ExistingCapFps { get { Refresh(); return _existing is { Active: true } e ? e.Fps ?? 0 : null; } }
    public bool? VrrEnabled { get { Refresh(); return _vrr; } }

    public bool Apply(int fps, IChangeJournal journal, out IReadOnlyList<string> entryIds)
    {
        entryIds = Array.Empty<string>();
        try
        {
            Refresh(force: true); // never write over a cap the user set in the meantime
            if (_cap is not { Supported: true } || _existing is { Active: true }) return false;
            bool ok = _backend.Apply(fps, _adapter, _exe, journal, out entryIds);
            Log.Info(Src, ok ? $"Bildratenlimit {fps} FPS gesetzt ({Name})." : $"Bildratenlimit {fps} FPS konnte nicht gesetzt werden ({Name}).");
            return ok;
        }
        catch (Exception ex)
        {
            Log.Warn(Src, "Bildratenlimit konnte nicht gesetzt werden", ex);
            return false;
        }
    }
}
