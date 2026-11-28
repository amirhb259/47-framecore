// =====================================================================================
//  Hardware detection facade. All sources are documented Windows APIs:
//    CPU      registry HKLM\HARDWARE\DESCRIPTION\System\CentralProcessor\0, GetLogicalProcessorInformationEx
//    RAM      GlobalMemoryStatusEx, GetPhysicallyInstalledSystemMemory, SMBIOS type 17 (GetSystemFirmwareTable 'RSMB')
//    Storage  IOCTL_STORAGE_QUERY_PROPERTY (seek penalty, bus type) – access 0, no admin rights needed
//    Platform SMBIOS type 1/3 (chassis), GetSystemPowerStatus (battery, AC/DC)
//    GPU      DXGI adapter list
//    OS       RtlGetVersion, registry UBR/DisplayVersion
//  Every public member is thread-safe and never throws; unknown values stay null/Unknown.
// =====================================================================================
using System.Globalization;
using Microsoft.Win32;
using ZenkaiBooster.Core;
using ZenkaiBooster.Gpu;
using static ZenkaiBooster.Hardware.HardwareNative;

namespace ZenkaiBooster.Hardware;

public static class HardwareDetector
{
    private const string Src = "Hardware";
    private const long GiB = 1024L * 1024 * 1024;
    private const long MiB = 1024L * 1024;
    private static readonly CultureInfo De = CultureInfo.GetCultureInfo("de-DE");

    private static readonly object Sync = new();
    private static HardwareProfile? _current;

    /// <summary>
    /// The hardware profile of this PC, detected on first access (~50–200 ms, call off the UI thread the first time) and
    /// cached afterwards. Never null, never throws. The power state inside is a snapshot – use <see cref="ReadPowerSource"/>
    /// for the live value.
    /// </summary>
    public static HardwareProfile Current
    {
        get
        {
            var c = Volatile.Read(ref _current);
            if (c != null) return c;
            lock (Sync)
            {
                if (_current == null)
                {
                    _current = Detect();
                    foreach (var line in _current.SummaryLines) Log.Info(Src, line);
                }
                return _current;
            }
        }
    }

    /// <summary>Detects everything again (e.g. after a GPU/driver change) and replaces <see cref="Current"/>. Never throws.</summary>
    public static HardwareProfile Refresh()
    {
        var p = Detect();
        lock (Sync) _current = p;
        return p;
    }

    /// <summary>Live AC/battery state (GetSystemPowerStatus). Never throws.</summary>
    public static PowerSourceInfo ReadPowerSource()
    {
        try
        {
            if (!GetSystemPowerStatus(out var s)) return PowerSourceInfo.Unknown;
            PowerSource src = s.ACLineStatus switch { 0 => PowerSource.Battery, 1 => PowerSource.Ac, _ => PowerSource.Unknown };
            bool? hasBattery = s.BatteryFlag == 255 ? null : (s.BatteryFlag & 128) == 0;
            int? pct = hasBattery == true && s.BatteryLifePercent <= 100 ? s.BatteryLifePercent : null;
            bool? saver = s.SystemStatusFlag switch { 0 => false, 1 => true, _ => null };
            return new PowerSourceInfo(src, hasBattery, pct, saver);
        }
        catch (Exception ex)
        {
            Log.Debug(Src, "Stromversorgung nicht lesbar: " + ex.Message);
            return PowerSourceInfo.Unknown;
        }
    }

    /// <summary>Storage medium (NVMe / SATA-SSD / HDD …) of the drive that holds <paramref name="path"/>. Never throws.</summary>
    public static StorageInfo GetStorageForPath(string? path) => StorageProbe.Probe(path);

    /// <summary>Processor cores and L3 domains (GetLogicalProcessorInformationEx), null when unavailable. Never throws.</summary>
    public static CpuTopologyFacts? ReadCpuTopology() => CpuTopologyReader.Read();

    // =====================================================================================================
    // detection
    // =====================================================================================================
    private static HardwareProfile Detect()
    {
        CpuInfo cpu = Safe("CPU", ReadCpu, CpuInfo.Unknown);
        SmbiosData? smbios = Safe("SMBIOS", ReadSmbios, null);
        RamInfo ram = Safe("RAM", () => ReadRam(smbios), RamInfo.Unknown);
        StorageInfo sys = Safe("Systemlaufwerk", () => StorageProbe.Probe(Environment.GetFolderPath(Environment.SpecialFolder.Windows)),
            StorageInfo.Unknown(null));
        PlatformInfo platform = Safe("Plattform", () => ReadPlatform(smbios),
            new PlatformInfo(FormFactor.Unknown, null, null, null, PowerSourceInfo.Unknown));
        IReadOnlyList<GpuInfo> gpus = Safe("GPU", ReadGpus, Array.Empty<GpuInfo>());
        OsInfo os = Safe("Windows-Version", ReadOs, OsInfo.Unknown);

        var (tier, reasons) = Safe("Leistungsklasse", () => ClassifyTier(cpu, ram, gpus), (PerformanceTier.Unknown, (IReadOnlyList<string>)Array.Empty<string>()));
        var profile = new HardwareProfile(DateTime.UtcNow, cpu, ram, sys, platform, gpus, os, tier, reasons, Array.Empty<string>());
        var lines = Safe("Zusammenfassung", () => BuildSummary(profile), (IReadOnlyList<string>)Array.Empty<string>());
        return profile with { SummaryLines = lines };
    }

    private static T Safe<T>(string what, Func<T> f, T fallback)
    {
        try { return f(); }
        catch (Exception ex)
        {
            Log.Warn(Src, $"Hardware-Erkennung ({what}) fehlgeschlagen", ex);
            return fallback;
        }
    }

    // ---------------------------------------------------------------- CPU
    private static CpuInfo ReadCpu()
    {
        string? brand = null, vendorId = null;
        int? mhz = null;
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\CentralProcessor\0");
            brand = (key?.GetValue("ProcessorNameString") as string)?.Trim();
            vendorId = (key?.GetValue("VendorIdentifier") as string)?.Trim();
            if (key?.GetValue("~MHz") is int m && m > 0) mhz = m;
        }
        catch (Exception ex) { Log.Debug(Src, "CPU-Registry nicht lesbar: " + ex.Message); }
        if (string.IsNullOrWhiteSpace(brand)) brand = null;
        if (string.IsNullOrWhiteSpace(vendorId)) vendorId = null;

        CpuVendor vendor = vendorId switch
        {
            "AuthenticAMD" => CpuVendor.Amd,
            "GenuineIntel" => CpuVendor.Intel,
            null => brand switch
            {
                null => CpuVendor.Unknown,
                _ when brand.Contains("AMD", StringComparison.OrdinalIgnoreCase) => CpuVendor.Amd,
                _ when brand.Contains("Intel", StringComparison.OrdinalIgnoreCase) => CpuVendor.Intel,
                _ => CpuVendor.Other
            },
            _ => CpuVendor.Other
        };

        CpuTopologyFacts? topo = CpuTopologyReader.Read();
        if (topo == null)
        {
            return CpuInfo.Unknown with
            {
                Vendor = vendor, VendorIdentifier = vendorId, BrandString = brand, NominalClockMhz = mhz,
                LogicalProcessors = Environment.ProcessorCount
            };
        }
        return BuildCpuInfo(vendor, vendorId, brand, mhz, topo);
    }

    internal static CpuInfo BuildCpuInfo(CpuVendor vendor, string? vendorId, string? brand, int? mhz, CpuTopologyFacts topo)
    {
        bool hybrid = topo.IsHybrid;
        int pCores = topo.PhysicalCores, eCores = 0;
        if (hybrid)
        {
            byte max = topo.Cores.Max(c => c.EfficiencyClass), min = topo.Cores.Min(c => c.EfficiencyClass);
            pCores = topo.Cores.Count(c => c.EfficiencyClass == max);
            eCores = topo.Cores.Count(c => c.EfficiencyClass == min);
        }
        return new CpuInfo(vendor, vendorId, brand, mhz, topo.LogicalProcessors, topo.PhysicalCores, topo.Smt, hybrid,
            pCores, eCores, topo.L3Domains, CpuTopologyReader.HasAsymmetricL3(topo.L3Domains),
            CpuTopologyReader.DetectX3D(topo.L3Domains, hybrid));
    }

    // ---------------------------------------------------------------- SMBIOS / RAM / platform
    private static SmbiosData? ReadSmbios()
    {
        uint size = GetSystemFirmwareTable(RSMB, 0, null, 0);
        if (size == 0 || size > 16 * 1024 * 1024) return null;
        var buf = new byte[size];
        uint got = GetSystemFirmwareTable(RSMB, 0, buf, size);
        if (got == 0 || got > size) return null;
        return SmbiosParser.Parse(buf.AsSpan(0, (int)got));
    }

    private static RamInfo ReadRam(SmbiosData? smbios)
    {
        long? visible = null, installed = null;
        var ms = new MEMORYSTATUSEX { dwLength = (uint)System.Runtime.InteropServices.Marshal.SizeOf<MEMORYSTATUSEX>() };
        if (GlobalMemoryStatusEx(ref ms) && ms.ullTotalPhys > 0) visible = (long)ms.ullTotalPhys;
        if (GetPhysicallyInstalledSystemMemory(out ulong kb) && kb > 0) installed = (long)kb * 1024;

        IReadOnlyList<MemoryModule>? modules = smbios?.Modules;
        if (modules is { Count: 0 }) modules = null; // a table without populated type-17 entries tells nothing
        string? type = modules?.Where(m => m.MemoryType != null).GroupBy(m => m.MemoryType)
            .OrderByDescending(g => g.Count()).Select(g => g.Key).FirstOrDefault();
        int? configured = modules?.Where(m => m.ConfiguredSpeedMts is > 0).Select(m => m.ConfiguredSpeedMts).Min();
        int? channels = modules is null ? null : SmbiosParser.GuessChannels(modules);
        return new RamInfo(visible, installed, modules, type, configured, channels);
    }

    private static PlatformInfo ReadPlatform(SmbiosData? smbios)
    {
        PowerSourceInfo power = ReadPowerSource();
        return new PlatformInfo(DecideFormFactor(smbios?.ChassisType, power.HasBattery), smbios?.ChassisType,
            smbios?.SystemManufacturer, smbios?.SystemProduct, power);
    }

    /// <summary>Chassis type first (portable vs desktop types); when it says nothing, a system battery means laptop.</summary>
    internal static FormFactor DecideFormFactor(int? chassisType, bool? hasBattery) =>
        SmbiosParser.IsPortableChassis(chassisType) switch
        {
            true => FormFactor.Laptop,
            false => FormFactor.Desktop,
            null => hasBattery switch { true => FormFactor.Laptop, false => FormFactor.Desktop, null => FormFactor.Unknown }
        };

    // ---------------------------------------------------------------- GPU / OS
    private static IReadOnlyList<GpuInfo> ReadGpus() =>
        Dxgi.EnumerateAdapters()
            .GroupBy(a => a.Luid).Select(g => g.First())
            .Select(a => new GpuInfo(a.Name, VendorOf(a.VendorId), a.VendorId, a.DeviceId, a.Luid, a.IsIntegrated, a.DedicatedVideoMemoryBytes))
            .ToList();

    internal static GpuVendor VendorOf(uint pciVendorId) => pciVendorId switch
    {
        Dxgi.VendorAmd => GpuVendor.Amd,
        Dxgi.VendorNvidia => GpuVendor.Nvidia,
        Dxgi.VendorIntel => GpuVendor.Intel,
        0 => GpuVendor.Unknown,
        _ => GpuVendor.Other
    };

    private static OsInfo ReadOs()
    {
        var v = new OSVERSIONINFOEXW { dwOSVersionInfoSize = (uint)System.Runtime.InteropServices.Marshal.SizeOf<OSVERSIONINFOEXW>(), szCSDVersion = "" };
        int? major = null, minor = null, build = null;
        if (RtlGetVersion(ref v) == 0)
        {
            major = (int)v.dwMajorVersion;
            minor = (int)v.dwMinorVersion;
            build = (int)v.dwBuildNumber;
        }
        int? ubr = null;
        string? display = null;
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion");
            if (key?.GetValue("UBR") is int u && u >= 0) ubr = u;
            display = (key?.GetValue("DisplayVersion") as string ?? key?.GetValue("ReleaseId") as string)?.Trim();
            if (string.IsNullOrEmpty(display)) display = null;
        }
        catch (Exception ex) { Log.Debug(Src, "Windows-Version (Registry) nicht lesbar: " + ex.Message); }
        bool? win11 = major is null || build is null ? null : major == 10 && build >= 22000;
        return new OsInfo(major, minor, build, ubr, win11, display);
    }

    // =====================================================================================================
    // performance tier (pure)
    // =====================================================================================================
    /// <summary>
    /// Coarse performance class from measured facts only (documented heuristic, not a benchmark):
    /// <list type="bullet">
    /// <item><b>Low</b> when any known fact says so: only integrated graphics, a dedicated GPU with &lt; 4 GB VRAM,
    /// &lt; 12 GB installed RAM, or &lt; 4 performance cores (P-cores on hybrid CPUs, otherwise all cores).</item>
    /// <item><b>High</b> when all of: dedicated GPU with ≥ 10 GB VRAM (VRAM is the only GPU class indicator DXGI reports),
    /// ≥ 6 performance cores, ≥ 16 GB installed RAM (must be known).</item>
    /// <item><b>Mid</b> otherwise; <b>Unknown</b> when GPU list or core count is unknown and no Low criterion applies.</item>
    /// </list>
    /// </summary>
    public static (PerformanceTier Tier, IReadOnlyList<string> Reasons) ClassifyTier(CpuInfo cpu, RamInfo ram, IReadOnlyList<GpuInfo> gpus)
    {
        cpu ??= CpuInfo.Unknown;
        ram ??= RamInfo.Unknown;
        gpus ??= Array.Empty<GpuInfo>();

        long? ramBytes = ram.InstalledOrModuleBytes;
        int? perfCores = cpu.PerformanceCores ?? cpu.PhysicalCores;
        GpuInfo? dgpu = gpus.Where(g => !g.IsIntegrated).OrderByDescending(g => g.DedicatedVideoMemoryBytes).FirstOrDefault();
        bool gpuKnown = gpus.Count > 0;

        var low = new List<string>();
        if (gpuKnown && dgpu == null) low.Add("nur integrierte Grafik");
        if (dgpu != null && dgpu.DedicatedVideoMemoryBytes < 4UL * GiB)
            low.Add($"Grafikkarte mit {Vram(dgpu.DedicatedVideoMemoryBytes)} VRAM (< 4 GB)");
        if (ramBytes is { } r && r < 12 * GiB) low.Add($"{Gb(r)} Arbeitsspeicher (< 12 GB)");
        if (perfCores is { } pc && pc < 4) low.Add($"{pc} Leistungskern(e) (< 4)");
        if (low.Count > 0) return (PerformanceTier.Low, low);

        if (!gpuKnown || perfCores is null)
            return (PerformanceTier.Unknown, new[] { "Grafikkarte oder Kernzahl nicht ermittelbar" });

        // DXGI reports e.g. 10 GB cards as 10 239 MB → small tolerance below the nominal size.
        bool bigGpu = dgpu!.DedicatedVideoMemoryBytes >= (ulong)(9.5 * GiB);
        bool manyCores = perfCores >= 6;
        bool enoughRam = ramBytes is >= (long)(15.5 * GiB);
        var reasons = new List<string>
        {
            $"Grafikkarte mit {Vram(dgpu.DedicatedVideoMemoryBytes)} VRAM",
            $"{perfCores} Leistungskerne",
            ramBytes is { } rb ? $"{Gb(rb)} Arbeitsspeicher" : "Arbeitsspeicher unbekannt"
        };
        return (bigGpu && manyCores && enoughRam ? PerformanceTier.High : PerformanceTier.Mid, reasons);
    }

    // =====================================================================================================
    // summary (German)
    // =====================================================================================================
    internal static IReadOnlyList<string> BuildSummary(HardwareProfile p)
    {
        var lines = new List<string> { CpuLine(p.Cpu), RamLine(p.Memory) };
        if (p.Gpus.Count == 0) lines.Add("GPU: keine Grafikkarte erkannt");
        foreach (var g in p.Gpus)
        {
            string kind = g.IsIntegrated ? "integriert" : "dediziert";
            string vram = !g.IsIntegrated && g.DedicatedVideoMemoryBytes > 0 ? $" · {Vram(g.DedicatedVideoMemoryBytes)} VRAM" : "";
            lines.Add($"GPU: {g.Name} · {kind}{vram}");
        }
        lines.Add("Systemlaufwerk: " + StorageText(p.SystemDrive));
        lines.Add(SystemLine(p.Os, p.Platform));
        lines.Add("Leistungsklasse: " + TierText(p.Tier) + (p.TierReasons.Count > 0 ? $" ({string.Join(", ", p.TierReasons)})" : ""));
        return lines;
    }

    private static string CpuLine(CpuInfo c)
    {
        var parts = new List<string> { "CPU: " + (c.BrandString ?? VendorText(c.Vendor)) };
        if (c.PhysicalCores is { } cores && c.LogicalProcessors is { } lp)
        {
            string split = c.IsHybrid == true && c.PerformanceCores is { } pc && c.EfficiencyCores is { } ec
                ? $" ({pc} P + {ec} E)" : "";
            parts.Add($"{cores} Kerne{split} / {lp} Threads");
        }
        else if (c.LogicalProcessors is { } lpOnly)
        {
            parts.Add($"{lpOnly} logische Prozessoren");
        }
        if (c.L3Domains.Count > 0)
        {
            var sizes = c.L3Domains.Select(d => d.SizeBytes).ToList();
            string sizeText = sizes.Distinct().Count() == 1
                ? (sizes.Count == 1 ? Mb(sizes[0]) : "je " + Mb(sizes[0]))
                : sizes.Count <= 4 ? string.Join(" + ", sizes.Select(Mb)) : $"{Mb(sizes.Min())}–{Mb(sizes.Max())}";
            string x3d = c.IsX3D == true ? ", X3D" : "";
            parts.Add($"{c.L3Domains.Count} L3-{(c.L3Domains.Count == 1 ? "Domäne" : "Domänen")} ({sizeText}{x3d})");
        }
        return string.Join(" · ", parts);
    }

    private static string RamLine(RamInfo r)
    {
        var parts = new List<string>();
        if (r.InstalledOrModuleBytes is { } installed) parts.Add("RAM: " + Gb(installed));
        else if (r.TotalVisibleBytes is { } visible) parts.Add($"RAM: {Gb(visible)} nutzbar");
        else parts.Add("RAM: unbekannt");
        if (r.Modules is { Count: > 0 } m) parts.Add(m.Count == 1 ? "1 Modul" : $"{m.Count} Module");
        if (r.MemoryType != null) parts.Add(r.MemoryType);
        if (r.ConfiguredSpeedMts is { } s) parts.Add($"{s.ToString(CultureInfo.InvariantCulture)} MT/s");
        if (r.ChannelGuess is { } ch)
            parts.Add((ch switch { 1 => "Single-Channel", 2 => "Dual-Channel", 4 => "Quad-Channel", _ => $"{ch} Kanäle" }) + " (geschätzt)");
        return string.Join(" · ", parts);
    }

    internal static string StorageText(StorageInfo s)
    {
        if (s.IsNetwork) return "Netzwerklaufwerk";
        string kind = s.Kind switch
        {
            StorageKind.Nvme => "NVMe-SSD",
            StorageKind.SataSsd => "SATA-SSD",
            StorageKind.Ssd => s.BusType != null ? $"SSD ({s.BusType})" : "SSD",
            StorageKind.Hdd => s.BusType != null && s.BusType != "SATA" && s.BusType != "ATA" ? $"HDD ({s.BusType})" : "HDD",
            _ => s.BusType != null ? $"unbekannt ({s.BusType})" : "unbekannt"
        };
        return s.Model != null ? $"{kind} ({s.Model})" : kind;
    }

    private static string SystemLine(OsInfo os, PlatformInfo pf)
    {
        var parts = new List<string>();
        if (os.Build is { } b)
        {
            string name = os.IsWindows11 == true ? "Windows 11" : os.Major == 10 ? "Windows 10" : $"Windows {os.Major}.{os.Minor}";
            string disp = os.DisplayVersion != null ? " " + os.DisplayVersion : "";
            parts.Add($"System: {name}{disp} (Build {b}{(os.Revision is { } u ? "." + u : "")})");
        }
        else parts.Add("System: Windows-Version unbekannt");
        parts.Add(pf.FormFactor switch { FormFactor.Laptop => "Laptop", FormFactor.Desktop => "Desktop", _ => "Bauform unbekannt" });
        parts.Add(PowerText(pf.Power));
        return string.Join(" · ", parts);
    }

    public static string PowerText(PowerSourceInfo p) => p.Source switch
    {
        PowerSource.Ac => "Netzbetrieb",
        PowerSource.Battery => "Akkubetrieb" + (p.BatteryPercent is { } pct ? $" ({pct} %)" : "") + (p.BatterySaver == true ? ", Energiesparen aktiv" : ""),
        _ => "Stromversorgung unbekannt"
    };

    public static string TierText(PerformanceTier t) => t switch
    {
        PerformanceTier.Low => "Einstieg",
        PerformanceTier.Mid => "Mittelklasse",
        PerformanceTier.High => "Oberklasse",
        _ => "unbekannt"
    };

    private static string VendorText(CpuVendor v) => v switch
    {
        CpuVendor.Amd => "AMD (Modell unbekannt)",
        CpuVendor.Intel => "Intel (Modell unbekannt)",
        _ => "unbekannt"
    };

    /// <summary>Binary gigabytes, German format ("16 GB", "15,4 GB").</summary>
    internal static string Gb(long bytes) => (bytes / (double)GiB).ToString(bytes % GiB == 0 ? "0" : "0.#", De) + " GB";

    internal static string Gb(ulong bytes) => Gb((long)Math.Min(bytes, long.MaxValue));

    internal static string Mb(long bytes) => (bytes / (double)MiB).ToString("0.#", De) + " MB";

    /// <summary>
    /// VRAM as DXGI reports it, rounded to whole GB from 4 GB on (DXGI lists a "16 GB" card as ~15.8 GB because the driver
    /// reserves a little); smaller values keep one decimal.
    /// </summary>
    internal static string Vram(ulong bytes)
    {
        double gb = bytes / (double)GiB;
        return gb >= 4 ? Math.Round(gb).ToString("0", De) + " GB" : gb.ToString("0.#", De) + " GB";
    }
}
