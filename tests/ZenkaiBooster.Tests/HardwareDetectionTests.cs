using System.Buffers.Binary;
using System.Text;
using ZenkaiBooster.Core;
using ZenkaiBooster.Gpu;
using ZenkaiBooster.Hardware;
using ZenkaiBooster.Monitoring;
using ZenkaiBooster.Optimization;

namespace ZenkaiBooster.Tests;

/// <summary>Parsers and pure decisions of the hardware detection, fed with synthetic firmware/API data.</summary>
public class HardwareDetectionTests
{
    private const long MiB = 1024L * 1024;
    private const long GiB = 1024L * MiB;

    // ------------------------------------------------------------------ GetLogicalProcessorInformationEx

    private static byte[] CoreRecord(byte efficiencyClass, bool smt, ulong mask, ushort group = 0)
    {
        var r = new byte[48];
        BinaryPrimitives.WriteInt32LittleEndian(r, 0);          // RelationProcessorCore
        BinaryPrimitives.WriteUInt32LittleEndian(r.AsSpan(4), (uint)r.Length);
        r[8] = smt ? (byte)1 : (byte)0;
        r[9] = efficiencyClass;
        BinaryPrimitives.WriteUInt16LittleEndian(r.AsSpan(30), 1);
        BinaryPrimitives.WriteUInt64LittleEndian(r.AsSpan(32), mask);
        BinaryPrimitives.WriteUInt16LittleEndian(r.AsSpan(40), group);
        return r;
    }

    private static byte[] CacheRecord(byte level, uint size, ulong mask, ushort groupCount = 1, int type = 0)
    {
        var r = new byte[56];
        BinaryPrimitives.WriteInt32LittleEndian(r, 2);          // RelationCache
        BinaryPrimitives.WriteUInt32LittleEndian(r.AsSpan(4), (uint)r.Length);
        r[8] = level;
        BinaryPrimitives.WriteUInt32LittleEndian(r.AsSpan(12), size);
        BinaryPrimitives.WriteInt32LittleEndian(r.AsSpan(16), type);
        BinaryPrimitives.WriteUInt16LittleEndian(r.AsSpan(38), groupCount);
        BinaryPrimitives.WriteUInt64LittleEndian(r.AsSpan(40), mask);
        return r;
    }

    [Fact]
    public void Processor_topology_parser_reads_cores_smt_hybrid_and_l3_domains()
    {
        // 2 SMT P-cores (class 1) + 2 E-cores (class 0); L2 per core is ignored; two L3 domains listed out of order.
        byte[] buf = new[]
        {
            CoreRecord(1, true, 0b0000_0011), CoreRecord(1, true, 0b0000_1100),
            CoreRecord(0, false, 0b0001_0000), CoreRecord(0, false, 0b0010_0000),
            CacheRecord(2, 2 * 1024 * 1024, 0b0000_0011),
            CacheRecord(3, 8 * 1024 * 1024, 0b0011_0000, groupCount: 0), // GroupCount 0 = older Windows → one mask
            CacheRecord(3, 16 * 1024 * 1024, 0b0000_1111),
            CacheRecord(3, 1024, 0b1, type: 1), // instruction cache → ignored
        }.SelectMany(b => b).ToArray();

        var facts = CpuTopologyReader.Parse(buf);
        Assert.NotNull(facts);
        Assert.Equal(4, facts!.PhysicalCores);
        Assert.Equal(6, facts.LogicalProcessors);
        Assert.True(facts.Smt);
        Assert.True(facts.IsHybrid);
        Assert.Equal(2, facts.L3Domains.Count);
        Assert.Equal(16 * MiB, facts.L3Domains[0].SizeBytes);   // ordered by first logical processor
        Assert.Equal(8 * MiB, facts.L3Domains[1].SizeBytes);
        Assert.True(facts.L3Domains[1].Contains(0, 5));
        Assert.False(facts.L3Domains[1].Contains(0, 3));

        var cpu = HardwareDetector.BuildCpuInfo(CpuVendor.Intel, "GenuineIntel", "Test CPU", null, facts);
        Assert.Equal(2, cpu.PerformanceCores);
        Assert.Equal(2, cpu.EfficiencyCores);
        Assert.Null(cpu.CcdCount); // CCDs only for AMD
        Assert.False(cpu.IsX3D);   // hybrid 16 + 8 MB is not 3D V-Cache
    }

    [Fact]
    public void Truncated_or_empty_topology_buffers_never_throw()
    {
        Assert.Null(CpuTopologyReader.Parse(ReadOnlySpan<byte>.Empty));
        Assert.Null(CpuTopologyReader.Parse(new byte[] { 0, 0, 0, 0, 200, 0, 0, 0, 1, 2, 3 }));
        var one = CoreRecord(0, false, 1);
        Assert.Equal(1, CpuTopologyReader.Parse(one.Concat(new byte[5]).ToArray())!.PhysicalCores);
    }

    private static IReadOnlyList<L3CacheDomain> L3(params long[] mb) =>
        mb.Select((m, i) => new L3CacheDomain(i, m * MiB, new[] { new ProcessorGroupMask(0, 0xFFUL << (8 * i)) })).ToList();

    [Theory]
    [InlineData(new long[] { 96 }, false, true)]        // single-CCD X3D
    [InlineData(new long[] { 96, 32 }, false, true)]    // dual-CCD X3D
    [InlineData(new long[] { 32 }, false, false)]
    [InlineData(new long[] { 32, 32 }, false, false)]   // symmetric dual-CCD
    [InlineData(new long[] { 16, 8 }, true, false)]     // hybrid with different CCX sizes
    [InlineData(new long[] { 16, 8 }, false, false)]    // asymmetric but small → not V-Cache
    [InlineData(new long[] { 36 }, true, false)]        // hybrid with one shared L3
    public void X3D_is_detected_from_cache_sizes_only(long[] mb, bool hybrid, bool expected)
    {
        Assert.Equal(expected, CpuTopologyReader.DetectX3D(L3(mb), hybrid));
    }

    [Fact]
    public void X3D_is_unknown_without_cache_topology()
    {
        Assert.Null(CpuTopologyReader.DetectX3D(Array.Empty<L3CacheDomain>(), false));
        Assert.Null(CpuTopologyReader.HasAsymmetricL3(Array.Empty<L3CacheDomain>()));
        Assert.True(CpuTopologyReader.HasAsymmetricL3(L3(96, 32)));
    }

    // ------------------------------------------------------------------ SMBIOS

    private sealed class Smbios
    {
        private readonly List<byte> _table = new();

        public Smbios Add(byte type, byte[] formattedTail, params string[] strings)
        {
            int len = 4 + formattedTail.Length;
            _table.Add(type);
            _table.Add((byte)len);
            _table.Add(0); _table.Add(0);
            _table.AddRange(formattedTail);
            if (strings.Length == 0) { _table.Add(0); _table.Add(0); }
            else
            {
                foreach (var s in strings) { _table.AddRange(Encoding.ASCII.GetBytes(s)); _table.Add(0); }
                _table.Add(0);
            }
            return this;
        }

        public byte[] Raw()
        {
            var raw = new byte[8 + _table.Count];
            raw[1] = 3; raw[2] = 4;
            BinaryPrimitives.WriteUInt32LittleEndian(raw.AsSpan(4), (uint)_table.Count);
            _table.CopyTo(raw, 8);
            return raw;
        }
    }

    /// <summary>Type 17 formatted area (length 0x28) without the 4-byte header.</summary>
    private static byte[] MemoryDevice(ushort size, uint extendedMb, byte memType, ushort speed, ushort configured)
    {
        var f = new byte[0x28 - 4];
        void W16(int off, ushort v) => BinaryPrimitives.WriteUInt16LittleEndian(f.AsSpan(off - 4), v);
        W16(0x0C, size);
        f[0x10 - 4] = 1; // device locator → string 1
        f[0x11 - 4] = 2; // bank locator → string 2
        f[0x12 - 4] = memType;
        W16(0x15, speed);
        f[0x17 - 4] = 3; // manufacturer
        f[0x1A - 4] = 4; // part number
        BinaryPrimitives.WriteUInt32LittleEndian(f.AsSpan(0x1C - 4), extendedMb);
        W16(0x20, configured);
        return f;
    }

    [Fact]
    public void Smbios_parser_reads_modules_speed_type_chassis_and_guesses_channels()
    {
        var chassis = new byte[0x0D - 4];
        chassis[0x05 - 4] = 0x0A; // Notebook
        byte[] raw = new Smbios()
            .Add(1, new byte[] { 1, 2, 0, 0 }, "Default string", "Model X")
            .Add(3, chassis)
            .Add(17, MemoryDevice(0x4000, 0, 0x22, 5600, 5200), "DIMM_A1", "P0 CHANNEL A", "Vendor", "PART-1")
            .Add(17, MemoryDevice(0, 0, 0x22, 0, 0), "DIMM_A2", "P0 CHANNEL A")              // empty slot
            .Add(17, MemoryDevice(0x7FFF, 32768, 0x22, 6000, 6000), "DIMM_B1", "P0 CHANNEL B", "Vendor", "PART-2")
            .Add(127, Array.Empty<byte>())
            .Raw();

        var data = SmbiosParser.Parse(raw);
        Assert.NotNull(data);
        Assert.Equal(10, data!.ChassisType);
        Assert.Null(data.SystemManufacturer); // firmware placeholder dropped
        Assert.Equal("Model X", data.SystemProduct);
        Assert.Equal(2, data.Modules.Count);
        Assert.Equal(16 * GiB, data.Modules[0].SizeBytes);
        Assert.Equal(32 * GiB, data.Modules[1].SizeBytes);
        Assert.All(data.Modules, m => Assert.Equal("DDR5", m.MemoryType));
        Assert.Equal(5600, data.Modules[0].SpeedMts);
        Assert.Equal(5200, data.Modules[0].ConfiguredSpeedMts);
        Assert.Equal("PART-2", data.Modules[1].PartNumber);
        Assert.Equal(2, SmbiosParser.GuessChannels(data.Modules));
    }

    [Fact]
    public void Smbios_parser_survives_garbage()
    {
        Assert.Null(SmbiosParser.Parse(new byte[] { 1, 2, 3 }));
        var raw = new byte[8 + 6];
        BinaryPrimitives.WriteUInt32LittleEndian(raw.AsSpan(4), 6);
        raw[8] = 17; raw[9] = 200; // length beyond the table
        var data = SmbiosParser.Parse(raw);
        Assert.NotNull(data);
        Assert.Empty(data!.Modules);
    }

    [Fact]
    public void Channel_guess_needs_usable_locators()
    {
        MemoryModule M(string? dev, string? bank) => new(dev, bank, 8 * GiB, null, null, null, null, null);
        Assert.Equal(1, SmbiosParser.GuessChannels(new[] { M("DIMM 0", "BANK 0") }));
        Assert.Null(SmbiosParser.GuessChannels(new[] { M("DIMM 0", "BANK 0"), M("DIMM 1", "BANK 1") }));
        Assert.Equal(2, SmbiosParser.GuessChannels(new[] { M("ChannelA-DIMM0", "BANK 0"), M("ChannelB-DIMM0", "BANK 2") }));
        Assert.Equal(1, SmbiosParser.GuessChannels(new[] { M("A1", null), M("A2", null) }));
        Assert.Null(SmbiosParser.GuessChannels(Array.Empty<MemoryModule>()));
    }

    [Theory]
    [InlineData(9, null, FormFactor.Laptop)]
    [InlineData(10, false, FormFactor.Laptop)]
    [InlineData(31, null, FormFactor.Laptop)]
    [InlineData(3, true, FormFactor.Desktop)]   // desktop chassis with a UPS reported as battery
    [InlineData(35, null, FormFactor.Desktop)]
    [InlineData(2, true, FormFactor.Laptop)]    // chassis "Unknown" → battery decides
    [InlineData(null, false, FormFactor.Desktop)]
    [InlineData(null, null, FormFactor.Unknown)]
    public void Form_factor_from_chassis_then_battery(int? chassis, bool? battery, FormFactor expected)
    {
        Assert.Equal(expected, HardwareDetector.DecideFormFactor(chassis, battery));
    }

    // ------------------------------------------------------------------ storage

    [Theory]
    [InlineData(17, null, StorageKind.Nvme)]
    [InlineData(17, false, StorageKind.Nvme)]
    [InlineData(11, false, StorageKind.SataSsd)]
    [InlineData(3, false, StorageKind.SataSsd)]
    [InlineData(11, true, StorageKind.Hdd)]
    [InlineData(7, true, StorageKind.Hdd)]
    [InlineData(7, false, StorageKind.Ssd)]
    [InlineData(8, false, StorageKind.Ssd)]
    [InlineData(11, null, StorageKind.Unknown)]
    [InlineData(null, null, StorageKind.Unknown)]
    public void Storage_kind_from_bus_type_and_seek_penalty(int? bus, bool? seekPenalty, StorageKind expected)
    {
        Assert.Equal(expected, StorageProbe.Classify(bus, seekPenalty));
    }

    [Fact]
    public void Storage_probe_never_throws_on_odd_paths()
    {
        Assert.Equal(StorageKind.Unknown, HardwareDetector.GetStorageForPath(null).Kind);
        Assert.Equal(StorageKind.Unknown, HardwareDetector.GetStorageForPath("").Kind);
        Assert.True(HardwareDetector.GetStorageForPath(@"\\server\share\game.exe").IsNetwork);
        _ = HardwareDetector.GetStorageForPath("Q:\\gibt\\es\\nicht.exe\0");
        _ = HardwareDetector.GetStorageForPath(Path.GetTempPath());
    }

    // ------------------------------------------------------------------ tier

    private static CpuInfo Cpu(int cores, int? pCores = null, int eCores = 0) =>
        CpuInfo.Unknown with
        {
            PhysicalCores = cores, LogicalProcessors = cores * 2, PerformanceCores = pCores ?? cores, EfficiencyCores = eCores,
            IsHybrid = eCores > 0
        };

    private static RamInfo Ram(long gb) => RamInfo.Unknown with { InstalledBytes = gb * GiB };

    private static GpuInfo Gpu(bool integrated, double vramGb) =>
        new(integrated ? "iGPU" : "dGPU", GpuVendor.Other, 0x1234, 1, 1, integrated, (ulong)(vramGb * GiB));

    [Fact]
    public void Tier_heuristic_uses_measured_facts_only()
    {
        Assert.Equal(PerformanceTier.High, HardwareDetector.ClassifyTier(Cpu(8), Ram(32), new[] { Gpu(false, 16) }).Tier);
        Assert.Equal(PerformanceTier.High, HardwareDetector.ClassifyTier(Cpu(6), Ram(16), new[] { Gpu(true, 0.5), Gpu(false, 9.99) }).Tier);
        Assert.Equal(PerformanceTier.Mid, HardwareDetector.ClassifyTier(Cpu(6), Ram(16), new[] { Gpu(false, 8) }).Tier);
        Assert.Equal(PerformanceTier.Mid, HardwareDetector.ClassifyTier(Cpu(8), RamInfo.Unknown, new[] { Gpu(false, 16) }).Tier);
        Assert.Equal(PerformanceTier.Low, HardwareDetector.ClassifyTier(Cpu(8), Ram(32), new[] { Gpu(true, 0.5) }).Tier);
        Assert.Equal(PerformanceTier.Low, HardwareDetector.ClassifyTier(Cpu(8), Ram(8), new[] { Gpu(false, 16) }).Tier);
        Assert.Equal(PerformanceTier.Low, HardwareDetector.ClassifyTier(Cpu(8), Ram(16), new[] { Gpu(false, 2) }).Tier);
        Assert.Equal(PerformanceTier.Low, HardwareDetector.ClassifyTier(Cpu(10, pCores: 2, eCores: 8), Ram(16), new[] { Gpu(false, 8) }).Tier);
        Assert.Equal(PerformanceTier.Unknown, HardwareDetector.ClassifyTier(Cpu(8), Ram(32), Array.Empty<GpuInfo>()).Tier);
        Assert.Equal(PerformanceTier.Unknown, HardwareDetector.ClassifyTier(CpuInfo.Unknown, Ram(32), new[] { Gpu(false, 16) }).Tier);
        Assert.NotEmpty(HardwareDetector.ClassifyTier(Cpu(8), Ram(32), new[] { Gpu(false, 16) }).Reasons);
    }

    // ------------------------------------------------------------------ live detection (no values asserted)

    [Fact]
    public void Live_detection_never_throws_and_produces_a_german_summary()
    {
        HardwareProfile p = HardwareDetector.Current;
        Assert.NotNull(p);
        Assert.Same(p, HardwareDetector.Current);
        Assert.Contains(p.SummaryLines, l => l.StartsWith("CPU: ", StringComparison.Ordinal));
        Assert.Contains(p.SummaryLines, l => l.StartsWith("RAM: ", StringComparison.Ordinal));
        Assert.Contains(p.SummaryLines, l => l.StartsWith("Leistungsklasse: ", StringComparison.Ordinal));
        Assert.NotNull(HardwareDetector.ReadPowerSource());
        Assert.NotNull(HardwareDetector.Refresh());
    }

    // ------------------------------------------------------------------ NVML matching

    [Fact]
    public void Nvml_device_is_matched_by_pci_device_id_then_name()
    {
        var gpus = new[]
        {
            new NvmlGpuInfo(0, "NVIDIA Model A", (0x2000u << 16) | 0x10DE, 0, null),
            new NvmlGpuInfo(1, "NVIDIA Model B", (0x2100u << 16) | 0x10DE, 0, null),
        };
        GpuAdapter Adapter(string name, uint vendor, uint device) => new(name, 1, vendor, device, 8UL << 30, false);

        Assert.Equal(1, NvmlSession.Match(gpus, Adapter("NVIDIA Model B", 0x10DE, 0x2100)));
        Assert.Equal(0, NvmlSession.Match(gpus, Adapter("anders geschrieben", 0x10DE, 0x2000)));
        Assert.Equal(1, NvmlSession.Match(gpus, Adapter("NVIDIA Model B", 0x10DE, 0x9999)));
        Assert.Equal(-1, NvmlSession.Match(gpus, Adapter("NVIDIA Model C", 0x10DE, 0x9999)));
        Assert.Equal(-1, NvmlSession.Match(gpus, Adapter("NVIDIA Model A", 0x1002, 0x2000))); // not an NVIDIA adapter
        Assert.Equal(-1, NvmlSession.Match(Array.Empty<NvmlGpuInfo>(), Adapter("NVIDIA Model A", 0x10DE, 0x2000)));

        var twins = new[]
        {
            new NvmlGpuInfo(0, "NVIDIA Twin", (0x2000u << 16) | 0x10DE, 0, null),
            new NvmlGpuInfo(1, "NVIDIA Twin", (0x2000u << 16) | 0x10DE, 0, null),
        };
        Assert.Equal(0, NvmlSession.Match(twins, Adapter("NVIDIA Twin", 0x10DE, 0x2000)));
    }

    // ------------------------------------------------------------------ iGPU-only PCs / never-touch list

    [Fact]
    public void Igpu_without_a_dedicated_gpu_is_not_a_wrong_gpu_verdict()
    {
        var frames = new FrameStats(60, 16.7, 50, 45, 30, 600, Array.Empty<double>());
        var igpu = new GpuAdapter("Integrated GPU", 2, 0x8086, 0x1, 128UL << 20, true);
        var (verdict, _) = BottleneckAnalyzer.Analyze(frames, null, GpuTelemetry.None with { Available = true, UtilizationPercent = 99 },
            igpu, dedicatedGpuPresent: false);
        Assert.Equal(Bottleneck.GpuBound, verdict);
        Assert.Equal(Bottleneck.WrongGpu, BottleneckAnalyzer.Analyze(frames, null, null, igpu).Verdict);
    }

    [Theory]
    [InlineData("NVDisplay.Container.exe")]
    [InlineData("nvcontainer")]
    [InlineData("NVIDIA app.exe")]
    [InlineData("NVIDIA Overlay")]
    [InlineData("nvsphelper64.exe")]
    [InlineData("igfxEM.exe")]
    [InlineData("IGCCTray")]
    [InlineData("IntelGraphicsSoftware")]
    [InlineData("RadeonSoftware.exe")]
    public void Gpu_driver_helpers_of_every_vendor_are_never_touched(string process)
    {
        Assert.True(RestoreGuards.IsBuiltInNeverTouch(process));
        Assert.True(new BoosterConfig().IsNeverTouch(process));
    }
}
