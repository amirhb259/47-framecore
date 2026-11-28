using System.Globalization;
using ZenkaiBooster.Core;

namespace ZenkaiBooster.Gpu;

/// <summary>
/// Derived GPU limit indicators for vendor libraries that report sensor values but no throttle reasons (AMD ADLX).
/// Pure and deterministic – unit-testable. The result is always marked <see cref="GpuThrottleInfo.Derived"/> so the UI and
/// the bottleneck report never present it as a reason the driver reported.
/// <list type="bullet">
/// <item>Thermal: edge or hotspot temperature within <see cref="ThermalMarginC"/> of the maximum ADLX reports for that
/// sensor (GetGPU…TemperatureRange). Without a reported maximum: never (no hard-coded per-GPU limit).</item>
/// <item>Power: power at ≥ <see cref="PowerLimitFraction"/> of the reported power range maximum while the GPU is loaded.</item>
/// <item>Idle: utilization below <see cref="IdleUtilizationPercent"/>.</item>
/// </list>
/// A clock clearly below the highest clock observed under load this session (the ADLX clock range is the overclocking range,
/// not the boost clock) is only mentioned in <see cref="GpuThrottleInfo.Detail"/> – ADLX does not
/// say why, so no cause is claimed.
/// </summary>
public static class GpuLimitInference
{
    public const double ThermalMarginC = 3;
    public const double PowerLimitFraction = 0.97;
    public const double LoadedUtilizationPercent = 80;
    public const double IdleUtilizationPercent = 10;
    public const double ClockShortfallFraction = 0.85;

    private static readonly CultureInfo De = CultureInfo.GetCultureInfo("de-DE");

    public static GpuThrottleInfo? FromSensors(string source, double? utilization, double? clockMhz, double? observedPeakClockMhz,
        double? temperatureC, double? temperatureMaxC, double? hotspotC, double? hotspotMaxC, double? powerW, double? powerMaxW)
    {
        bool anyReference = temperatureMaxC.HasValue || hotspotMaxC.HasValue || powerMaxW.HasValue;
        if (!anyReference) return null; // nothing to compare against – report "unavailable", not "no throttling"

        var notes = new List<string>(3);
        bool thermal = false;
        if (hotspotC is { } hs && hotspotMaxC is { } hsMax && hs >= hsMax - ThermalMarginC)
        {
            thermal = true;
            notes.Add($"Hotspot {F0(hs)} °C von max. {F0(hsMax)} °C");
        }
        if (temperatureC is { } t && temperatureMaxC is { } tMax && t >= tMax - ThermalMarginC)
        {
            thermal = true;
            notes.Add($"Temperatur {F0(t)} °C von max. {F0(tMax)} °C");
        }

        bool loaded = utilization is >= LoadedUtilizationPercent;
        bool power = false;
        if (loaded && powerW is { } p && powerMaxW is { } pMax && pMax > 0 && p >= pMax * PowerLimitFraction)
        {
            power = true;
            notes.Add($"Leistung {F0(p)} W von max. {F0(pMax)} W");
        }

        if (loaded && !thermal && !power && clockMhz is { } c && observedPeakClockMhz is { } cMax && c < cMax * ClockShortfallFraction)
            notes.Add($"Takt {F0(c)} MHz unter Volllast deutlich unter dem beobachteten Höchsttakt {F0(cMax)} MHz – Ursache von ADLX nicht gemeldet");

        bool idle = utilization is < IdleUtilizationPercent;
        return new GpuThrottleInfo(source, thermal, power, false, idle, 0)
        {
            Derived = true,
            Detail = notes.Count > 0 ? string.Join("; ", notes) : null,
        };
    }

    private static string F0(double v) => v.ToString("0", De);
}
