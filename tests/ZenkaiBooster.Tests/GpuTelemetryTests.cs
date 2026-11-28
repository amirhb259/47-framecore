using System.Runtime.InteropServices;
using ZenkaiBooster.Core;
using ZenkaiBooster.Gpu;

namespace ZenkaiBooster.Tests;

/// <summary>
/// GPU telemetry: IGCL struct layouts (must match igcl_api.h byte for byte), the derived ADLX limit indicators, and a live
/// ADLX check that only runs on machines with an AMD driver (reported as skipped elsewhere, never as passed).
/// </summary>
public class GpuTelemetryTests
{
    // ------------------------------------------------------------------ IGCL layout (offsets computed from igcl_api.h, MSVC x64)

    [Fact]
    public unsafe void Igcl_struct_sizes_match_header()
    {
        Assert.Equal(24, sizeof(IgclLayout.Item));
        Assert.Equal(56, sizeof(IgclLayout.Psu));
        Assert.Equal(1024, sizeof(IgclLayout.PowerTelemetry));
        Assert.Equal(36, sizeof(IgclLayout.InitArgs));
        Assert.Equal(320, sizeof(IgclLayout.AdapterProperties));
    }

    [Theory]
    [InlineData(nameof(IgclLayout.PowerTelemetry.TimeStamp), 8)]
    [InlineData(nameof(IgclLayout.PowerTelemetry.GpuCurrentClockFrequency), 80)]
    [InlineData(nameof(IgclLayout.PowerTelemetry.GpuCurrentTemperature), 104)]
    [InlineData(nameof(IgclLayout.PowerTelemetry.GpuPowerLimited), 200)]
    [InlineData(nameof(IgclLayout.PowerTelemetry.GpuUtilizationLimited), 204)]
    [InlineData(nameof(IgclLayout.PowerTelemetry.VramEnergyCounter), 208)]
    [InlineData(nameof(IgclLayout.PowerTelemetry.TotalCardEnergyCounter), 384)]
    [InlineData(nameof(IgclLayout.PowerTelemetry.Psu0), 408)]
    [InlineData(nameof(IgclLayout.PowerTelemetry.Fan0), 688)]
    [InlineData(nameof(IgclLayout.PowerTelemetry.GpuVrTemp), 808)]
    public void Igcl_telemetry_offsets_match_header(string field, int offset)
    {
        Assert.Equal(offset, (int)Marshal.OffsetOf<IgclLayout.PowerTelemetry>(field));
    }

    [Theory]
    [InlineData(nameof(IgclLayout.AdapterProperties.DeviceId), 8)]
    [InlineData(nameof(IgclLayout.AdapterProperties.DriverVersion), 32)]
    [InlineData(nameof(IgclLayout.AdapterProperties.PciVendorId), 64)]
    [InlineData(nameof(IgclLayout.AdapterProperties.PciDeviceId), 68)]
    [InlineData(nameof(IgclLayout.AdapterProperties.Name), 88)]
    [InlineData(nameof(IgclLayout.AdapterProperties.NumXeCores), 204)]
    public void Igcl_adapter_property_offsets_match_header(string field, int offset)
    {
        Assert.Equal(offset, (int)Marshal.OffsetOf<IgclLayout.AdapterProperties>(field));
    }

    [Fact]
    public void Igcl_item_values_follow_data_type()
    {
        var dbl = new IgclLayout.Item { Supported = 1, Type = IgclLayout.DataDouble, Value = (ulong)BitConverter.DoubleToInt64Bits(71.5) };
        var flt = new IgclLayout.Item { Supported = 1, Type = IgclLayout.DataFloat, Value = (uint)BitConverter.SingleToInt32Bits(2400f) };
        var u32 = new IgclLayout.Item { Supported = 1, Type = IgclLayout.DataUInt32, Value = 1850 };
        var off = new IgclLayout.Item { Supported = 0, Type = IgclLayout.DataUInt32, Value = 1850 };
        Assert.Equal(71.5, IgclLayout.Read(dbl));
        Assert.Equal(2400, IgclLayout.Read(flt));
        Assert.Equal(1850, IgclLayout.Read(u32));
        Assert.Null(IgclLayout.Read(off));
    }

    // ------------------------------------------------------------------ derived indicators (ADLX)

    [Fact]
    public void Hotspot_at_reported_maximum_is_derived_thermal()
    {
        var th = GpuLimitInference.FromSensors("ADLX", 99, 2400, 3000, 75, 100, 108, 110, 250, 304)!;
        Assert.True(th.Thermal);
        Assert.True(th.Derived);
        Assert.False(th.PowerCap);
        Assert.Contains("Hotspot", th.Detail);
    }

    [Fact]
    public void Board_power_at_maximum_under_load_is_derived_power_limit()
    {
        var th = GpuLimitInference.FromSensors("ADLX", 98, 2800, 3000, 65, 100, 80, 110, 300, 304)!;
        Assert.True(th.PowerCap);
        Assert.False(th.Thermal);
        Assert.True(th.Derived);
    }

    [Fact]
    public void Power_near_maximum_while_idle_is_not_a_limit()
    {
        var th = GpuLimitInference.FromSensors("ADLX", 5, 500, 3000, 40, 100, 45, 110, 300, 304)!;
        Assert.False(th.PowerCap);
        Assert.True(th.Idle);
    }

    [Fact]
    public void Clock_shortfall_is_noted_without_claiming_a_cause()
    {
        var th = GpuLimitInference.FromSensors("ADLX", 99, 2000, 3000, 70, 100, 85, 110, 200, 304)!;
        Assert.False(th.Thermal);
        Assert.False(th.PowerCap);
        Assert.Contains("Ursache von ADLX nicht gemeldet", th.Detail);
    }

    [Fact]
    public void No_reported_ranges_means_unavailable_not_unthrottled()
    {
        Assert.Null(GpuLimitInference.FromSensors("ADLX", 99, 2000, null, 90, null, 105, null, 300, null));
    }

    // ------------------------------------------------------------------ live ADLX (this machine)

    [SkippableFact]
    public void Live_adlx_reports_plausible_metrics_and_ranges()
    {
        Skip.IfNot(AdlxRuntime.IsLibraryPresent(), "Kein AMD-Treiber (amdadlx64.dll) – ADLX-Live-Prüfung nicht möglich.");
        using var session = AdlxSession.Open(out string? error);
        Skip.If(session is null, "ADLX ließ sich nicht initialisieren: " + error);
        int idx = session!.FindDiscreteIndex();
        Assert.True(idx >= 0);
        var m = session.ReadMetrics(idx);
        Assert.NotNull(m);
        Assert.NotNull(m!.TemperatureC);
        Assert.InRange(m.TemperatureC!.Value, 1, 130);
        if (m.ClockMhz is { } clock) Assert.InRange(clock, 1, 6000);
        if (m.PowerW is { } w) Assert.InRange(w, 0.1, 2000);
        // At least one reference range must be reported, otherwise the derived indicators are unavailable on this GPU.
        Assert.True(m.TemperatureMaxC.HasValue || m.HotspotMaxC.HasValue || m.PowerMaxW.HasValue || m.ClockMaxMhz.HasValue,
            "ADLX meldet keinen Messbereich (Temperatur/Hotspot/Leistung/Takt).");
        Console.WriteLine($"ADLX live: {session.Gpus[idx].Name} T={m.TemperatureC} Hotspot={m.HotspotC} P={m.PowerW} W " +
                          $"Clock={m.ClockMhz} Fan={m.FanRpm} V={m.VoltageMv} | max T={m.TemperatureMaxC} HS={m.HotspotMaxC} " +
                          $"P={m.PowerMaxW} Clock={m.ClockMaxMhz}");
    }
}
