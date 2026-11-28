using ZenkaiBooster.Core;
using ZenkaiBooster.Monitoring;

namespace ZenkaiBooster.Overlay;

/// <summary>
/// What the overlay shows in one refresh. Null = value not available (shown as "—", never estimated).
/// <see cref="IsSample"/> marks fixed example values for the layout preview; they are always labelled as such.
/// </summary>
public sealed record OverlayData(
    double? Fps,
    double? AverageFps,
    double? OnePercentLow,
    double? PointOnePercentLow,
    double? FrameTimeMs,
    IReadOnlyList<double> FrameTimes,
    double? CpuPercent,
    double? GpuPercent,
    double? CpuTemperatureC,
    double? GpuTemperatureC,
    double? CpuClockMhz,
    double? GpuClockMhz,
    double? RamUsedGb,
    double? RamTotalGb,
    double? VramUsedGb,
    double? VramTotalGb,
    bool BoostActive,
    bool IsStale,
    bool IsSample,
    bool? FrameGeneration)
{
    public static OverlayData Empty { get; } = new(null, null, null, null, null, Array.Empty<double>(), null, null, null, null,
        null, null, null, null, null, null, false, false, false, null);

    /// <summary>Fixed example values for the editor preview only (labelled "Beispielwerte" wherever shown).</summary>
    public static OverlayData Sample { get; } = new(144, 139, 101, 88, 6.94, BuildSampleFrames(), 37, 96, 64, 67, 4850, 2610,
        12.4, 31.9, 9.1, 16.0, true, false, true, null);

    private static double[] BuildSampleFrames()
    {
        var f = new double[120];
        for (int i = 0; i < f.Length; i++)
            f[i] = 6.9 + 0.35 * Math.Sin(i * 0.37) + 0.2 * Math.Sin(i * 1.7) + (i % 47 == 23 ? 4.5 : 0);
        return f;
    }
}

/// <summary>
/// Turns the shared measurements of the running boost session (the same <see cref="MetricsSnapshot"/> the dashboard uses)
/// into <see cref="OverlayData"/>. It performs no hardware polling of its own except two cheap, optional reads that the
/// session does not provide – physical memory (GlobalMemoryStatusEx) and the ACPI thermal zone – and only while the
/// corresponding value is enabled and the overlay is visible.
/// </summary>
public sealed class OverlayDataSource : IDisposable
{
    private readonly Func<MetricsSnapshot?> _snapshot;
    private readonly Func<bool> _boostActive;
    private readonly Func<TimeSpan> _staleAfter;
    private MetricsSnapshot? _lastSeen;
    private double _fpsSeconds, _frameSeconds;   // time-weighted session average
    private DateTime _lastAvgTime;
    private ThermalZoneReader? _thermal;
    private bool _thermalFailed;

    public OverlayDataSource(Func<MetricsSnapshot?> snapshot, Func<bool> boostActive, Func<TimeSpan> staleAfter)
    {
        _snapshot = snapshot;
        _boostActive = boostActive;
        _staleAfter = staleAfter;
    }

    /// <summary>Starts a new average (new boost session).</summary>
    public void ResetSession()
    {
        _lastSeen = null;
        _fpsSeconds = _frameSeconds = 0;
        _lastAvgTime = default;
    }

    public OverlayData Read(OverlaySettings settings, bool? frameGeneration)
    {
        var s = _snapshot();
        bool boost = _boostActive();
        if (s is null)
        {
            double? used = null, totalRam = null;
            if (settings.Shows(OverlayMetric.RamUsage))
            {
                used = ReadRam(out double t0);
                totalRam = t0 > 0 ? t0 : null;
            }
            return OverlayData.Empty with { BoostActive = boost, FrameGeneration = frameGeneration, RamUsedGb = used, RamTotalGb = totalRam };
        }

        var f = s.Frames;
        if (!ReferenceEquals(s, _lastSeen))
        {
            // Time-weighted average over the session: each snapshot's FPS counts for the time since the previous one.
            if (f is not null && f.Fps > 0 && _lastAvgTime != default)
            {
                double dt = (s.Time - _lastAvgTime).TotalSeconds;
                if (dt > 0 && dt < 10)
                {
                    _fpsSeconds += f.Fps * dt;
                    _frameSeconds += dt;
                }
            }
            _lastAvgTime = s.Time;
            _lastSeen = s;
        }

        // Snapshots carry local time (BoostSession uses DateTime.Now).
        bool stale = DateTime.Now - s.Time > _staleAfter();
        var g = s.Gpu is { Available: true } gpu ? gpu : null;
        var c = s.Cpu;
        double? ramUsed = null, ramTotal = null;
        if (settings.Shows(OverlayMetric.RamUsage))
        {
            ramUsed = ReadRam(out double total);
            ramTotal = total > 0 ? total : null;
        }

        return new OverlayData(
            f?.Fps,
            _frameSeconds >= 1 ? _fpsSeconds / _frameSeconds : null,
            f?.OnePercentLowFps,
            f?.PointOnePercentLowFps,
            f?.AvgFrameTimeMs,
            f?.RecentFrameTimesMs ?? (IReadOnlyList<double>)Array.Empty<double>(),
            c?.TotalPercent,
            g?.UtilizationPercent,
            settings.Shows(OverlayMetric.CpuTemperature) ? ReadThermalZone() : null,
            g?.TemperatureC,
            c?.EffectiveClockMhz is double mhz && mhz > 0 ? mhz : null,
            g?.ClockMhz,
            ramUsed,
            ramTotal,
            g?.VramUsedMb / 1024.0,
            g?.VramTotalMb / 1024.0,
            boost,
            stale,
            false,
            frameGeneration);
    }

    private static double? ReadRam(out double totalGb)
    {
        totalGb = 0;
        var st = new OverlayNative.MEMORYSTATUSEX { dwLength = (uint)System.Runtime.InteropServices.Marshal.SizeOf<OverlayNative.MEMORYSTATUSEX>() };
        if (!OverlayNative.GlobalMemoryStatusEx(ref st) || st.ullTotalPhys == 0) return null;
        totalGb = st.ullTotalPhys / 1073741824.0;
        return (st.ullTotalPhys - st.ullAvailPhys) / 1073741824.0;
    }

    private double? ReadThermalZone()
    {
        if (_thermalFailed) return null;
        _thermal ??= ThermalZoneReader.TryCreate();
        if (_thermal is null) { _thermalFailed = true; return null; }
        return _thermal.Read();
    }

    public void Dispose()
    {
        _thermal?.Dispose();
        _thermal = null;
    }

    /// <summary>
    /// ACPI thermal zones (<c>\Thermal Zone Information(*)\High Precision Temperature</c>, tenths of a kelvin). On many
    /// notebooks this follows the CPU package; many desktop boards expose no zone at all – then the value stays empty.
    /// </summary>
    private sealed class ThermalZoneReader : IDisposable
    {
        private readonly PdhQuery _query;
        private readonly IntPtr _counter;

        private ThermalZoneReader(PdhQuery query, IntPtr counter)
        {
            _query = query;
            _counter = counter;
        }

        public static ThermalZoneReader? TryCreate()
        {
            var q = PdhQuery.TryOpen();
            if (q is null) return null;
            IntPtr c = q.AddCounter(@"\Thermal Zone Information(*)\High Precision Temperature");
            if (c == IntPtr.Zero)
            {
                q.Dispose();
                Log.Info("Overlay", "Keine ACPI-Thermalzone verfügbar – CPU-Temperatur wird nicht angezeigt.");
                return null;
            }
            return new ThermalZoneReader(q, c);
        }

        public double? Read()
        {
            if (!_query.Collect()) return null;
            double? max = null;
            foreach (var item in _query.GetArray(_counter))
            {
                if (!item.IsValid || item.Value <= 0) continue;
                double c = item.Value / 10.0 - 273.15;
                if (c is > 0 and < 125) max = max is double m ? Math.Max(m, c) : c;
            }
            return max;
        }

        public void Dispose() => _query.Dispose();
    }
}
