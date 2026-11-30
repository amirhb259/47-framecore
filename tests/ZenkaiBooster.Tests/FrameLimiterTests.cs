using System.Runtime.InteropServices;
using ZenkaiBooster.Core;
using ZenkaiBooster.Engine;
using ZenkaiBooster.Gpu;

namespace ZenkaiBooster.Tests;

/// <summary>
/// Driver FPS limiter: pure parts only (journal payloads, replay guards, restore handlers without a driver, factory,
/// native layouts). Nothing here changes a driver setting – handlers either reject the entry or see "no driver" through
/// their test seam before any native call.
/// </summary>
public class FrameLimiterTests
{
    private static readonly GpuAdapter Amd = new("AMD Radeon RX 7800 XT", 0x1234, Dxgi.VendorAmd, 0x747E, 16UL << 30, false);
    private static readonly GpuAdapter Nvidia = new("NVIDIA GeForce RTX 4070", 0x2345, Dxgi.VendorNvidia, 0x2786, 12UL << 30, false);
    private static readonly GpuAdapter Intel = new("Intel Arc A770", 0x3456, Dxgi.VendorIntel, 0x56A0, 16UL << 30, false);
    private static readonly GpuAdapter Unknown = new("Microsoft Basic Render Driver", 0x4567, 0x1414, 0x008C, 0, false);

    private static JournalEntry Entry(string kind, IDictionary<string, string> data) =>
        new() { Kind = kind, Data = new Dictionary<string, string>(data) };

    private static JournalEntry Entry(string kind, params (string Key, string Value)[] data) =>
        new() { Kind = kind, Data = data.ToDictionary(d => d.Key, d => d.Value) };

    /// <summary>Records through the real ChangeJournal and reads the entry back from a fresh instance (= watchdog process).</summary>
    private static JournalEntry PersistAndReload(string kind, IDictionary<string, string> data)
    {
        using var dir = new TempDir();
        string path = dir.File("journal.json");
        var j1 = new ChangeJournal(path);
        var e = j1.Record(kind, "test", data);
        var j2 = new ChangeJournal(path);
        return Assert.Single(j2.Entries, x => x.Id == e.Id);
    }

    // ------------------------------------------------------------------ journal payload round-trips

    [Fact]
    public void Adlx_frtc_payload_round_trips_through_the_journal()
    {
        var d = new AdlxFrtcJournalData(1, 7, 0x747E, "AMD Radeon RX 7800 XT", WasEnabled: true, OriginalFps: 141, AppliedFps: 117);
        var back = AdlxFrtcJournalData.TryParse(PersistAndReload(ChangeKinds.AdlxFrtc, d.ToData()), out string? reason);
        Assert.Null(reason);
        Assert.Equal(d, back);

        var noFps = d with { WasEnabled = false, OriginalFps = null, UniqueId = null };
        Assert.Equal(noFps, AdlxFrtcJournalData.TryParse(PersistAndReload(ChangeKinds.AdlxFrtc, noFps.ToData()), out _));
    }

    [Fact]
    public void Nvidia_drs_payload_round_trips_through_the_journal()
    {
        var app = new NvDrsJournalData("Counter-Strike 2", AppScope: true, "cs2.exe", Existed: true, OriginalValue: 240, AppliedValue: 160);
        Assert.Equal(app, NvDrsJournalData.TryParse(PersistAndReload(ChangeKinds.NvDrsFrameLimit, app.ToData()), out _));

        var global = new NvDrsJournalData("Base Profile", AppScope: false, "game.exe", Existed: false, OriginalValue: 0, AppliedValue: 90);
        var back = NvDrsJournalData.TryParse(PersistAndReload(ChangeKinds.NvDrsFrameLimit, global.ToData()), out string? reason);
        Assert.Null(reason);
        Assert.Equal(global, back);
    }

    [Fact]
    public void Igcl_payload_round_trips_through_the_journal()
    {
        var d = new IgclFrameLimitJournalData(0x56A0, "Intel Arc A770", 0x1_0000_ABCDL, WasEnabled: false, OriginalValue: 0, AppliedFps: 120);
        Assert.Equal(d, IgclFrameLimitJournalData.TryParse(PersistAndReload(ChangeKinds.IgclFrameLimit, d.ToData()), out _));

        var on = d with { WasEnabled = true, OriginalValue = 144 };
        Assert.Equal(on, IgclFrameLimitJournalData.TryParse(PersistAndReload(ChangeKinds.IgclFrameLimit, on.ToData()), out _));
    }

    // ------------------------------------------------------------------ replay guards

    [Theory]
    [InlineData("wasEnabled", "1")]
    [InlineData("wasEnabled", "")]
    [InlineData("gpuIndex", "99")]
    [InlineData("originalFps", "0")]
    [InlineData("originalFps", "5000")]
    [InlineData("deviceId", "xyz")]
    public void Tampered_adlx_entries_are_rejected(string key, string value)
    {
        var data = new AdlxFrtcJournalData(0, 1, 0x747E, "GPU", true, 60, 50).ToData();
        data[key] = value;
        Assert.Null(AdlxFrtcJournalData.TryParse(Entry(ChangeKinds.AdlxFrtc, data), out string? reason));
        Assert.False(string.IsNullOrEmpty(reason));
    }

    [Theory]
    [InlineData("profileName", "")]
    [InlineData("scope", "machine")]
    [InlineData("existed", "yes")]
    [InlineData("originalValue", "1024")]
    [InlineData("originalValue", "-1")]
    [InlineData("appName", "C:\\Games\\game.exe")]
    [InlineData("appName", "game.bat")]
    public void Tampered_nvidia_entries_are_rejected(string key, string value)
    {
        var data = new NvDrsJournalData("Base Profile", false, "game.exe", false, 0, 60).ToData();
        data[key] = value;
        Assert.Null(NvDrsJournalData.TryParse(Entry(ChangeKinds.NvDrsFrameLimit, data), out string? reason));
        Assert.False(string.IsNullOrEmpty(reason));
    }

    [Theory]
    [InlineData("deviceId", "0")]
    [InlineData("deviceId", "")]
    [InlineData("wasEnabled", "on")]
    [InlineData("originalValue", "2000")]
    [InlineData("originalValue", "-5")]
    public void Tampered_igcl_entries_are_rejected(string key, string value)
    {
        var data = new IgclFrameLimitJournalData(0x56A0, "Intel Arc", 0, false, 0, 60).ToData();
        data[key] = value;
        Assert.Null(IgclFrameLimitJournalData.TryParse(Entry(ChangeKinds.IgclFrameLimit, data), out string? reason));
        Assert.False(string.IsNullOrEmpty(reason));
    }

    [Fact]
    public void Igcl_entry_with_an_active_limit_of_zero_is_rejected()
    {
        var data = new IgclFrameLimitJournalData(0x56A0, "Intel Arc", 0, true, 0, 60).ToData();
        Assert.Null(IgclFrameLimitJournalData.TryParse(Entry(ChangeKinds.IgclFrameLimit, data), out _));
    }

    [Theory]
    [InlineData("game.exe", "game.exe")]
    [InlineData(@"C:\Games\Nanos World\NanosWorld.exe", "NanosWorld.exe")]
    [InlineData("  cs2.exe ", "cs2.exe")]
    [InlineData("game", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    [InlineData("spiel\u00e4.exe", null)]
    public void Exe_names_are_normalized_to_plain_ascii_file_names(string? input, string? expected)
    {
        Assert.Equal(expected, FrameLimiterShared.NormalizeExeName(input));
    }

    // ------------------------------------------------------------------ restore handlers without a driver

    public static IEnumerable<object[]> HandlersWithoutDriver()
    {
        yield return new object[]
        {
            new AdlxFrtcRestoreHandler(() => false),
            Entry(ChangeKinds.AdlxFrtc, new AdlxFrtcJournalData(0, 1, 0x747E, "GPU", true, 60, 50).ToData()),
        };
        yield return new object[]
        {
            new NvDrsFrameLimitRestoreHandler(() => false),
            Entry(ChangeKinds.NvDrsFrameLimit, new NvDrsJournalData("Base Profile", false, "game.exe", true, 120, 60).ToData()),
        };
        yield return new object[]
        {
            new IgclFrameLimitRestoreHandler(() => false),
            Entry(ChangeKinds.IgclFrameLimit, new IgclFrameLimitJournalData(0x56A0, "Intel Arc", 0, true, 144, 60).ToData()),
        };
    }

    [Theory]
    [MemberData(nameof(HandlersWithoutDriver))]
    public void Valid_entry_with_driver_removed_is_finished_without_throwing(IRestoreHandler handler, JournalEntry entry)
    {
        // Driver uninstalled: the setting no longer exists – the entry must be dropped (true), not retried forever.
        Assert.True(handler.Restore(entry));
        Assert.True(handler.Restore(entry)); // idempotent
    }

    [Fact]
    public void Tampered_entries_are_dropped_by_the_real_handlers_before_any_native_call()
    {
        var handlers = FrameLimiterFactory.CreateAllRestoreHandlers().ToDictionary(h => h.Kind);
        Assert.True(handlers[ChangeKinds.AdlxFrtc].Restore(Entry(ChangeKinds.AdlxFrtc, ("wasEnabled", "maybe"))));
        Assert.True(handlers[ChangeKinds.NvDrsFrameLimit].Restore(Entry(ChangeKinds.NvDrsFrameLimit, ("profileName", "x"), ("scope", "evil"))));
        Assert.True(handlers[ChangeKinds.IgclFrameLimit].Restore(Entry(ChangeKinds.IgclFrameLimit)));
    }

    [Fact]
    public void Handlers_never_throw_on_an_empty_entry()
    {
        foreach (var h in FrameLimiterFactory.CreateAllRestoreHandlers())
        {
            var ex = Record.Exception(() => h.Restore(new JournalEntry { Kind = h.Kind }));
            Assert.Null(ex);
        }
    }

    // ------------------------------------------------------------------ factory / registry

    [Fact]
    public void Factory_picks_the_null_limiter_for_an_unknown_vendor_or_unknown_adapter()
    {
        foreach (var adapter in new[] { Unknown, null })
        {
            var limiter = FrameLimiterFactory.Create(new BoosterConfig(), adapter);
            var nul = Assert.IsType<NullFrameLimiter>(limiter);
            var cap = limiter.Probe(adapter, "game.exe");
            Assert.False(cap.Supported);
            Assert.Equal(LimiterVendor.None, cap.Vendor);
            Assert.False(string.IsNullOrWhiteSpace(cap.Reason));
            Assert.Equal(nul.Reason, cap.Reason);
            Assert.Null(limiter.ReadExisting(adapter, "game.exe"));
            Assert.Null(limiter.ReadVrrEnabled(adapter));
            Assert.Empty(limiter.CreateRestoreHandlers());
        }
    }

    [Fact]
    public void Null_limiter_apply_changes_nothing()
    {
        using var dir = new TempDir();
        var journal = new ChangeJournal(dir.File("journal.json"));
        var limiter = FrameLimiterFactory.Create(new BoosterConfig(), Unknown);
        Assert.False(limiter.Apply(60, Unknown, "game.exe", journal, out var ids));
        Assert.Empty(ids);
        Assert.Empty(journal.Entries);
    }

    [Fact]
    public void Factory_picks_the_backend_by_vendor()
    {
        var cfg = new BoosterConfig();
        Assert.IsType<AmdFrameLimiter>(FrameLimiterFactory.Create(cfg, Amd));
        Assert.IsType<NvidiaFrameLimiter>(FrameLimiterFactory.Create(cfg, Nvidia));
        Assert.IsType<IntelFrameLimiter>(FrameLimiterFactory.Create(cfg, Intel));
    }

    [Fact]
    public void Backends_refuse_an_adapter_of_another_vendor_without_journaling()
    {
        using var dir = new TempDir();
        var journal = new ChangeJournal(dir.File("journal.json"));
        var pairs = new (IFrameLimiter Limiter, GpuAdapter Wrong)[]
        {
            (new AmdFrameLimiter(), Nvidia), (new NvidiaFrameLimiter(), Intel), (new IntelFrameLimiter(), Amd),
        };
        foreach (var (limiter, wrong) in pairs)
        {
            var cap = limiter.Probe(wrong, "game.exe");
            Assert.False(cap.Supported);
            Assert.False(string.IsNullOrWhiteSpace(cap.Reason));
            Assert.False(limiter.Apply(60, wrong, "game.exe", journal, out var ids));
            Assert.Empty(ids);
            Assert.Null(limiter.ReadVrrEnabled(wrong));
        }
        Assert.Empty(journal.Entries);
    }

    [Fact]
    public void Probe_never_throws_on_this_machine()
    {
        // Read-only: on a machine with the vendor's driver this talks to it, otherwise reports why it cannot.
        foreach (var adapter in new[] { Amd, Nvidia, Intel })
        {
            var limiter = FrameLimiterFactory.Create(new BoosterConfig(), adapter);
            LimiterCapability? cap = null;
            Assert.Null(Record.Exception(() => cap = limiter.Probe(adapter, "zenkai-test-does-not-exist.exe")));
            Assert.NotNull(cap);
            if (!cap!.Supported) Assert.False(string.IsNullOrWhiteSpace(cap.Reason));
            else Assert.True(cap.MinFps >= 1 && cap.MaxFps >= cap.MinFps);
        }
    }

    [Fact]
    public void Every_limiter_kind_has_exactly_one_restore_handler_in_the_registry()
    {
        var kinds = RestoreHandlerRegistry.CreateAll(new BoosterConfig()).Select(h => h.Kind).ToList();
        Assert.Single(kinds, k => k == ChangeKinds.AdlxFrtc);
        Assert.Single(kinds, k => k == ChangeKinds.NvDrsFrameLimit);
        Assert.Single(kinds, k => k == ChangeKinds.IgclFrameLimit);

        var all = FrameLimiterFactory.CreateAllRestoreHandlers().Select(h => h.Kind).ToList();
        Assert.Equal(all.Count, all.Distinct().Count());
        Assert.Equal(new[] { ChangeKinds.AdlxFrtc }, new AmdFrameLimiter().CreateRestoreHandlers().Select(h => h.Kind));
        Assert.Equal(new[] { ChangeKinds.NvDrsFrameLimit }, new NvidiaFrameLimiter().CreateRestoreHandlers().Select(h => h.Kind));
        Assert.Equal(new[] { ChangeKinds.IgclFrameLimit }, new IntelFrameLimiter().CreateRestoreHandlers().Select(h => h.Kind));
    }

    // ------------------------------------------------------------------ native layouts (header numbers)

    [Fact]
    public unsafe void Nvapi_structures_match_nvapi_h()
    {
        Assert.Equal(NvapiLayout.SettingSize, sizeof(NvapiLayout.DrsSetting));
        Assert.Equal(12320, sizeof(NvapiLayout.DrsSetting));
        Assert.Equal(8220, (int)Marshal.OffsetOf<NvapiLayout.DrsSetting>(nameof(NvapiLayout.DrsSetting.CurrentU32)));
        Assert.Equal(0x13020u, NvapiLayout.MakeVersion(NvapiLayout.SettingSize, 1));
        Assert.Equal(NvapiLayout.ApplicationSizes[^1], sizeof(NvapiLayout.DrsApplicationV4));
        Assert.Equal(NvapiLayout.ProfileSize, sizeof(NvapiLayout.DrsProfile));
        Assert.Equal(0x10835002u, NvidiaFrameLimiter.FrlFpsId);
    }

    [Fact]
    public void Igcl_structures_match_igcl_api_h()
    {
        Assert.True(IgclLimiterLayout.LayoutsMatch());
        Assert.Equal(56, Marshal.SizeOf<IgclLimiterLayout.FeatureGetSet>());
        Assert.Equal(72, Marshal.SizeOf<IgclLimiterLayout.FeatureDetails>());
        Assert.Equal(24, Marshal.SizeOf<IgclLimiterLayout.FeatureCaps>());
        Assert.Equal(2, IgclLimiterLayout.FeatureFrameLimit);
    }

    [Fact]
    public void Adlx_frtc_slots_match_i3dsettings_h()
    {
        Assert.Equal((3, 4, 5, 6, 7, 8),
            (AdlxLimiterVtbl.Frtc_IsSupported, AdlxLimiterVtbl.Frtc_IsEnabled, AdlxLimiterVtbl.Frtc_GetFPSRange,
             AdlxLimiterVtbl.Frtc_GetFPS, AdlxLimiterVtbl.Frtc_SetEnabled, AdlxLimiterVtbl.Frtc_SetFPS));
        // must agree with the read-only slots Adlx.cs already uses
        Assert.Equal(AdlxVtbl.Frtc_IsSupported, AdlxLimiterVtbl.Frtc_IsSupported);
        Assert.Equal(AdlxVtbl.Frtc_IsEnabled, AdlxLimiterVtbl.Frtc_IsEnabled);
        Assert.Equal(AdlxVtbl.Frtc_GetFPS, AdlxLimiterVtbl.Frtc_GetFPS);
        Assert.Equal(12, Marshal.SizeOf<AdlxIntRange>());
    }

    [Fact]
    public void Journaled_adlx_gpu_is_re_identified_by_identity_not_index()
    {
        var gpus = new[]
        {
            new AdlxGpuInfo(0, "AMD Radeon(TM) Graphics", 0x1002, 0x164E, 11, AdlxGpuType.Integrated, 512, ""),
            new AdlxGpuInfo(1, "AMD Radeon RX 7800 XT", 0x1002, 0x747E, 22, AdlxGpuType.Discrete, 16384, ""),
        };
        Assert.Equal(1, AdlxGpuMatch.ResolveJournaled(gpus, 0, 22, 0x747E));   // order changed
        Assert.Equal(-1, AdlxGpuMatch.ResolveJournaled(gpus, 1, 99, 0x1234));  // GPU gone
        Assert.Equal(1, AdlxGpuMatch.ResolveJournaled(gpus, 1, null, 0));       // no identity: trust the index
        Assert.Equal(1, AdlxGpuMatch.Resolve(gpus, Amd));
        Assert.Equal(-1, AdlxGpuMatch.Resolve(gpus, Nvidia));
    }

    [Fact]
    public void Journaled_intel_gpu_is_re_identified_by_luid_or_unique_device_id()
    {
        var gpus = new[]
        {
            new IgclGpuInfo(0, "Intel UHD Graphics", 0x8086, 0x4680, 0x111),
            new IgclGpuInfo(1, "Intel Arc A770", 0x8086, 0x56A0, 0x222),
        };
        Assert.Equal(1, IgclGpuMatch.ResolveJournaled(gpus, 0x56A0, 0x999, "Intel Arc A770")); // LUID changed after reboot
        Assert.Equal(1, IgclGpuMatch.ResolveJournaled(gpus, 0x56A0, 0x222, "x"));
        Assert.Equal(-1, IgclGpuMatch.ResolveJournaled(gpus, 0x5690, 0x222, "Intel Arc A770")); // LUID reused by another device
    }
}
