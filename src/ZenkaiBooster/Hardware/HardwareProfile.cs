// =====================================================================================
//  Hardware profile: immutable facts about the PC the booster runs on. Every value is measured through a documented
//  Windows API (see HardwareDetector); anything that cannot be determined is null / Unknown – never guessed.
// =====================================================================================
namespace ZenkaiBooster.Hardware;

public enum CpuVendor { Unknown, Amd, Intel, Other }

public enum GpuVendor { Unknown, Amd, Nvidia, Intel, Other }

/// <summary>Storage medium of a volume. <see cref="Ssd"/> = solid state on a bus other than NVMe/SATA (USB, RAID, …).</summary>
public enum StorageKind { Unknown, Nvme, SataSsd, Ssd, Hdd }

public enum FormFactor { Unknown, Desktop, Laptop }

public enum PowerSource { Unknown, Ac, Battery }

/// <summary>Coarse performance class from measured facts (<see cref="HardwareDetector.ClassifyTier"/>).</summary>
public enum PerformanceTier { Unknown, Low, Mid, High }

/// <summary>Logical processors of one processor group as an affinity mask (GROUP_AFFINITY).</summary>
public readonly record struct ProcessorGroupMask(ushort Group, ulong Mask)
{
    public int Count => System.Numerics.BitOperations.PopCount(Mask);

    public bool Contains(ushort group, int logicalProcessorIndex) =>
        group == Group && logicalProcessorIndex is >= 0 and < 64 && (Mask & (1UL << logicalProcessorIndex)) != 0;
}

/// <summary>
/// One last-level (L3) cache domain: the logical processors sharing one L3 cache. On AMD Zen one domain is one CCD/CCX,
/// on current Intel desktop/mobile CPUs the whole package shares one L3.
/// </summary>
public sealed record L3CacheDomain(int Index, long SizeBytes, IReadOnlyList<ProcessorGroupMask> Processors)
{
    public int LogicalProcessorCount => Processors.Sum(p => p.Count);

    public bool Contains(ushort group, int logicalProcessorIndex) =>
        Processors.Any(p => p.Contains(group, logicalProcessorIndex));
}

/// <summary>One physical core (RelationProcessorCore).</summary>
public sealed record CpuCore(byte EfficiencyClass, bool Smt, IReadOnlyList<ProcessorGroupMask> Processors)
{
    public int LogicalProcessorCount => Processors.Sum(p => p.Count);
}

/// <summary>Raw processor topology from GetLogicalProcessorInformationEx (cores + L3 caches).</summary>
public sealed record CpuTopologyFacts(IReadOnlyList<CpuCore> Cores, IReadOnlyList<L3CacheDomain> L3Domains)
{
    public int PhysicalCores => Cores.Count;
    public int LogicalProcessors => Cores.Sum(c => c.LogicalProcessorCount);
    public bool Smt => Cores.Any(c => c.Smt);
    public bool IsHybrid => Cores.Select(c => c.EfficiencyClass).Distinct().Count() > 1;
}

/// <param name="VendorIdentifier">CPUID vendor string from the registry, e.g. "AuthenticAMD" / "GenuineIntel".</param>
/// <param name="BrandString">ProcessorNameString from the registry (trimmed).</param>
/// <param name="NominalClockMhz">"~MHz" registry value (nominal clock reported by the firmware).</param>
/// <param name="PerformanceCores">Hybrid CPUs: cores of the highest EfficiencyClass; otherwise all cores.</param>
/// <param name="EfficiencyCores">Hybrid CPUs: cores of the lowest EfficiencyClass; 0 on non-hybrid CPUs.</param>
/// <param name="L3Domains">Empty when the cache topology could not be read.</param>
/// <param name="HasAsymmetricL3">At least two L3 domains with different sizes.</param>
/// <param name="IsX3D">
/// 3D V-Cache detected from cache sizes: an L3 domain ≥ 96 MB, or (non-hybrid) asymmetric L3 domains where the larger is
/// ≥ 64 MB and at least twice the smaller (dual-CCD X3D). Null when the cache topology is unknown.
/// </param>
public sealed record CpuInfo(
    CpuVendor Vendor,
    string? VendorIdentifier,
    string? BrandString,
    int? NominalClockMhz,
    int? LogicalProcessors,
    int? PhysicalCores,
    bool? Smt,
    bool? IsHybrid,
    int? PerformanceCores,
    int? EfficiencyCores,
    IReadOnlyList<L3CacheDomain> L3Domains,
    bool? HasAsymmetricL3,
    bool? IsX3D)
{
    /// <summary>Number of L3 domains, null when unknown.</summary>
    public int? L3DomainCount => L3Domains.Count > 0 ? L3Domains.Count : null;

    /// <summary>AMD only: CCD/CCX count (= L3 domains). Null for other vendors or when unknown.</summary>
    public int? CcdCount => Vendor == CpuVendor.Amd ? L3DomainCount : null;

    public static CpuInfo Unknown { get; } =
        new(CpuVendor.Unknown, null, null, null, null, null, null, null, null, null, Array.Empty<L3CacheDomain>(), null, null);
}

/// <summary>One installed memory module (SMBIOS type 17).</summary>
/// <param name="SpeedMts">Maximum rated speed in MT/s.</param>
/// <param name="ConfiguredSpeedMts">Speed the memory controller actually runs, in MT/s.</param>
/// <param name="MemoryType">"DDR4", "DDR5", "LPDDR5" …, null when unknown.</param>
public sealed record MemoryModule(
    string? DeviceLocator,
    string? BankLocator,
    long SizeBytes,
    int? SpeedMts,
    int? ConfiguredSpeedMts,
    string? MemoryType,
    string? Manufacturer,
    string? PartNumber);

/// <param name="TotalVisibleBytes">Physical memory usable by Windows (GlobalMemoryStatusEx).</param>
/// <param name="InstalledBytes">Installed memory (GetPhysicallyInstalledSystemMemory, from the firmware tables).</param>
/// <param name="Modules">Populated modules from SMBIOS; null when the SMBIOS table could not be read.</param>
/// <param name="ConfiguredSpeedMts">Lowest configured speed across the modules (the speed the system runs).</param>
/// <param name="ChannelGuess">
/// Guessed number of memory channels in use, from the module count and the channel letters in the SMBIOS locator strings.
/// A guess – firmware strings are not standardized. Null when no reasonable guess is possible.
/// </param>
public sealed record RamInfo(
    long? TotalVisibleBytes,
    long? InstalledBytes,
    IReadOnlyList<MemoryModule>? Modules,
    string? MemoryType,
    int? ConfiguredSpeedMts,
    int? ChannelGuess)
{
    /// <summary>Best known installed size: firmware value, else the module sum. Null when neither is known.</summary>
    public long? InstalledOrModuleBytes =>
        InstalledBytes is > 0 ? InstalledBytes
        : Modules is { Count: > 0 } m ? m.Sum(x => x.SizeBytes)
        : null;

    public static RamInfo Unknown { get; } = new(null, null, null, null, null, null);
}

/// <param name="Path">The path that was queried (null for the system drive query when unknown).</param>
/// <param name="BusType">STORAGE_BUS_TYPE as text ("NVMe", "SATA", "USB", "RAID" …), null when unknown.</param>
/// <param name="SeekPenalty">DEVICE_SEEK_PENALTY_DESCRIPTOR.IncursSeekPenalty (true = rotating disk).</param>
/// <param name="Model">Product id of the disk (STORAGE_DEVICE_DESCRIPTOR), null when unknown.</param>
/// <param name="IsNetwork">The path is on a network share (no local medium to classify).</param>
public sealed record StorageInfo(string? Path, StorageKind Kind, string? BusType, bool? SeekPenalty, string? Model, bool IsNetwork)
{
    public static StorageInfo Unknown(string? path) => new(path, StorageKind.Unknown, null, null, null, false);
}

/// <param name="BatteryPercent">0–100, null when unknown or no battery.</param>
/// <param name="BatterySaver">Windows battery saver active (SYSTEM_POWER_STATUS.SystemStatusFlag).</param>
public sealed record PowerSourceInfo(PowerSource Source, bool? HasBattery, int? BatteryPercent, bool? BatterySaver)
{
    public static PowerSourceInfo Unknown { get; } = new(PowerSource.Unknown, null, null, null);
}

/// <param name="ChassisType">SMBIOS type 3 chassis type (low 7 bits), null when unavailable.</param>
public sealed record PlatformInfo(FormFactor FormFactor, int? ChassisType, string? Manufacturer, string? Model, PowerSourceInfo Power);

/// <param name="IsIntegrated">DXGI heuristic (dedicated memory / known iGPU names; GpuManager refines AMD via ADLX).</param>
public sealed record GpuInfo(string Name, GpuVendor Vendor, uint VendorId, uint DeviceId, long Luid, bool IsIntegrated,
    ulong DedicatedVideoMemoryBytes);

/// <param name="Revision">Update build revision (UBR) from the registry.</param>
/// <param name="DisplayVersion">"23H2", "24H2" … from the registry.</param>
public sealed record OsInfo(int? Major, int? Minor, int? Build, int? Revision, bool? IsWindows11, string? DisplayVersion)
{
    public static OsInfo Unknown { get; } = new(null, null, null, null, null, null);
}

/// <summary>Everything the booster knows about this PC. Immutable; obtain via <see cref="HardwareDetector.Current"/>.</summary>
/// <param name="SystemDrive">Storage medium of the Windows drive.</param>
/// <param name="TierReasons">German, one line per criterion that decided the tier.</param>
/// <param name="SummaryLines">German summary for the UI, one line per component.</param>
public sealed record HardwareProfile(
    DateTime DetectedUtc,
    CpuInfo Cpu,
    RamInfo Memory,
    StorageInfo SystemDrive,
    PlatformInfo Platform,
    IReadOnlyList<GpuInfo> Gpus,
    OsInfo Os,
    PerformanceTier Tier,
    IReadOnlyList<string> TierReasons,
    IReadOnlyList<string> SummaryLines)
{
    /// <summary>True when at least one dedicated GPU was found, false when only integrated ones, null when no GPU is known.</summary>
    public bool? HasDedicatedGpu => Gpus.Count == 0 ? null : Gpus.Any(g => !g.IsIntegrated);

    /// <summary>True when GPUs were found and all of them are integrated.</summary>
    public bool OnlyIntegratedGpu => HasDedicatedGpu == false;
}
