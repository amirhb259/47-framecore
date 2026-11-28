using ZenkaiBooster.Core;
using ZenkaiBooster.Optimization;
using static ZenkaiBooster.Optimization.OptimizationNative;

namespace ZenkaiBooster.Tests;

/// <summary>
/// Journal replay guards: entries from the user-writable journal must never cause an elevated action the app itself would
/// never have performed.
/// </summary>
public class RestoreGuardsTests
{
    private static JournalEntry Entry(string kind, params (string Key, string Value)[] data)
    {
        var e = new JournalEntry { Kind = kind };
        foreach (var (k, v) in data) e.Data[k] = v;
        return e;
    }

    // ------------------------------------------------------------------ services

    [Fact]
    public void Pausable_services_are_the_compiled_defaults()
    {
        Assert.Equal(new BoosterConfig().ServicesToPause, RestoreGuards.PausableServices);
        Assert.Contains("wuauserv", RestoreGuards.PausableServices);
    }

    [Theory]
    [InlineData("wuauserv", "wuauserv")]
    [InlineData(" WUAUSERV ", "wuauserv")]
    [InlineData("bits", "BITS")]
    [InlineData("WSearch", "WSearch")]
    public void Allow_listed_services_are_accepted_with_canonical_name(string input, string expected)
    {
        Assert.True(RestoreGuards.TryGetPausableService(input, out string canonical));
        Assert.Equal(expected, canonical);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(null)]
    [InlineData("WinDefend")]
    [InlineData("TrustedInstaller")]
    [InlineData("RemoteRegistry")]
    [InlineData("wuauserv;BITS")]
    [InlineData("wuauserv\0")]
    public void Services_outside_the_allow_list_are_rejected(string? input)
    {
        Assert.False(RestoreGuards.TryGetPausableService(input, out _));
    }

    [Fact]
    public void Config_can_only_narrow_the_paused_services()
    {
        var cfg = new BoosterConfig { ServicesToPause = new() { "RemoteRegistry", "bits", "BITS", "WinDefend", "DiagTrack" } };
        Assert.Equal(new[] { "BITS", "DiagTrack" }, BackgroundManager.GetEffectiveServicesToPause(cfg));

        cfg.PauseServices = false;
        Assert.Empty(BackgroundManager.GetEffectiveServicesToPause(cfg));
    }

    [Theory]
    [InlineData(SERVICE_AUTO_START, true)]
    [InlineData(SERVICE_DEMAND_START, true)]
    [InlineData(SERVICE_DISABLED, false)]
    [InlineData(0u, false)] // boot start
    [InlineData(1u, false)] // system start
    [InlineData(99u, false)]
    public void Only_auto_or_manual_services_are_restarted(uint startType, bool expected)
    {
        Assert.Equal(expected, RestoreGuards.IsRestartableStartType(startType));
    }

    // ------------------------------------------------------------------ power scheme

    private static readonly Guid Balanced = new("381b4222-f694-41f0-9685-ff5bb260df2e");
    private static readonly Guid HighPerf = new("8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c");

    [Fact]
    public void Scheme_restore_activates_only_an_existing_scheme()
    {
        var installed = new[] { Balanced, HighPerf };
        var e = Entry(ChangeKinds.PowerScheme, ("originalScheme", Balanced.ToString("D")));

        Assert.Equal(RestoreGuards.SchemeAction.Activate, RestoreGuards.DecideSchemeRestore(e, HighPerf, installed, out var g, out _));
        Assert.Equal(Balanced, g);
        Assert.Equal(RestoreGuards.SchemeAction.AlreadyActive, RestoreGuards.DecideSchemeRestore(e, Balanced, installed, out _, out _));
    }

    [Fact]
    public void Scheme_restore_never_activates_an_arbitrary_guid()
    {
        var crafted = Entry(ChangeKinds.PowerScheme, ("originalScheme", Guid.NewGuid().ToString("D")));
        Assert.Equal(RestoreGuards.SchemeAction.Fallback,
            RestoreGuards.DecideSchemeRestore(crafted, HighPerf, new[] { Balanced, HighPerf }, out _, out _));
        // unreadable scheme list → retry later, never "just try it"
        Assert.Equal(RestoreGuards.SchemeAction.Retry, RestoreGuards.DecideSchemeRestore(crafted, HighPerf, null, out _, out _));
    }

    [Theory]
    [InlineData("")]
    [InlineData("not-a-guid")]
    [InlineData("00000000-0000-0000-0000-000000000000")]
    public void Scheme_restore_rejects_invalid_guids(string raw)
    {
        var e = Entry(ChangeKinds.PowerScheme, ("originalScheme", raw));
        Assert.Equal(RestoreGuards.SchemeAction.Reject, RestoreGuards.DecideSchemeRestore(e, HighPerf, new[] { Balanced }, out _, out _));
    }

    // ------------------------------------------------------------------ power setting

    private static JournalEntry SettingEntry(Guid scheme, Guid sub, Guid set, string ac) =>
        Entry(ChangeKinds.PowerSettingValue, ("scheme", scheme.ToString("D")), ("subgroup", sub.ToString("D")),
            ("setting", set.ToString("D")), ("acValue", ac));

    [Theory]
    [InlineData("0")]
    [InlineData("5")]
    [InlineData("100")]
    public void Processor_state_values_in_range_are_accepted(string ac)
    {
        foreach (var setting in new[] { PowerManager.ProcThrottleMin, PowerManager.ProcThrottleMax })
        {
            var e = SettingEntry(Balanced, PowerManager.SubgroupProcessor, setting, ac);
            Assert.Equal(RestoreGuards.GuardVerdict.Accept,
                RestoreGuards.CheckPowerSettingRestore(e, new[] { Balanced }, out _, out _, out _, out uint v, out _));
            Assert.Equal(uint.Parse(ac), v);
        }
    }

    [Theory]
    [InlineData("101")]
    [InlineData("4294967295")]
    [InlineData("-1")]
    [InlineData("0x10")]
    [InlineData("")]
    public void Processor_state_values_out_of_range_are_rejected(string ac)
    {
        var e = SettingEntry(Balanced, PowerManager.SubgroupProcessor, PowerManager.ProcThrottleMin, ac);
        Assert.Equal(RestoreGuards.GuardVerdict.Reject,
            RestoreGuards.CheckPowerSettingRestore(e, new[] { Balanced }, out _, out _, out _, out _, out _));
    }

    [Fact]
    public void Foreign_power_settings_are_rejected()
    {
        var otherSubgroup = new Guid("238c9fa8-0aad-41ed-83f4-97be242c8f20"); // sleep
        var otherSetting = new Guid("29f6c1db-86da-48c5-9fdb-f2b67b1f44da"); // standby timeout
        var e1 = SettingEntry(Balanced, otherSubgroup, otherSetting, "0");
        var e2 = SettingEntry(Balanced, PowerManager.SubgroupProcessor, otherSetting, "0");
        var e3 = SettingEntry(Balanced, otherSubgroup, PowerManager.ProcThrottleMin, "0");
        foreach (var e in new[] { e1, e2, e3 })
            Assert.Equal(RestoreGuards.GuardVerdict.Reject,
                RestoreGuards.CheckPowerSettingRestore(e, new[] { Balanced }, out _, out _, out _, out _, out _));
    }

    [Fact]
    public void Power_setting_requires_an_existing_scheme()
    {
        var e = SettingEntry(Guid.NewGuid(), PowerManager.SubgroupProcessor, PowerManager.ProcThrottleMin, "5");
        Assert.Equal(RestoreGuards.GuardVerdict.Reject,
            RestoreGuards.CheckPowerSettingRestore(e, new[] { Balanced }, out _, out _, out _, out _, out _));
        Assert.Equal(RestoreGuards.GuardVerdict.Retry,
            RestoreGuards.CheckPowerSettingRestore(e, null, out _, out _, out _, out _, out _));
    }

    // ------------------------------------------------------------------ process target

    [Fact]
    public void Process_target_must_be_a_user_process_in_our_session()
    {
        const int own = 1000;
        Assert.Null(RestoreGuards.CheckProcessTarget(4242, own, 1, 1, @"C:\Games\NanosWorld-Win64-Shipping.exe"));
        Assert.NotNull(RestoreGuards.CheckProcessTarget(4, own, 0, 1, @"C:\Windows\System32\ntoskrnl.exe"));
        Assert.NotNull(RestoreGuards.CheckProcessTarget(own, own, 1, 1, @"C:\Apps\47ZenkaiBooster.exe"));
        Assert.NotNull(RestoreGuards.CheckProcessTarget(4242, own, 0, 1, @"C:\Windows\System32\spoolsv.exe")); // service session
        Assert.NotNull(RestoreGuards.CheckProcessTarget(4242, own, 2, 1, @"C:\Apps\chrome.exe"));               // other user's session
        Assert.NotNull(RestoreGuards.CheckProcessTarget(4242, own, null, 1, @"C:\Apps\chrome.exe"));
        Assert.NotNull(RestoreGuards.CheckProcessTarget(4242, own, 0, 0, @"C:\Apps\chrome.exe"));               // we run in session 0
        Assert.NotNull(RestoreGuards.CheckProcessTarget(4242, own, 1, 1, null));                                // protected process
    }

    [Theory]
    [InlineData(@"C:\Windows\System32\csrss.exe")]
    [InlineData(@"C:\Windows\System32\winlogon.exe")]
    [InlineData(@"C:\Windows\System32\dwm.exe")]
    [InlineData(@"C:\Windows\explorer.exe")]
    [InlineData(@"C:\Program Files\EasyAntiCheat\EasyAntiCheat.exe")]
    [InlineData(@"C:\ProgramData\Microsoft\Windows Defender\Platform\4.18\MsMpEng.exe")]
    public void Process_target_on_the_compiled_never_touch_list_is_rejected(string path)
    {
        Assert.NotNull(RestoreGuards.CheckProcessTarget(4242, 1000, 1, 1, path));
    }

    [Fact]
    public void Compiled_never_touch_list_ignores_config()
    {
        Assert.True(RestoreGuards.IsBuiltInNeverTouch("lsass"));
        Assert.True(RestoreGuards.IsBuiltInNeverTouch("LSASS.EXE"));
        Assert.False(RestoreGuards.IsBuiltInNeverTouch("chrome"));
        Assert.False(RestoreGuards.IsBuiltInNeverTouch(""));
    }

    // ------------------------------------------------------------------ priority

    [Theory]
    // game raised by us → restore lowers
    [InlineData(NORMAL_PRIORITY_CLASS, ABOVE_NORMAL_PRIORITY_CLASS)]
    [InlineData(NORMAL_PRIORITY_CLASS, HIGH_PRIORITY_CLASS)]
    [InlineData(ABOVE_NORMAL_PRIORITY_CLASS, HIGH_PRIORITY_CLASS)]
    [InlineData(BELOW_NORMAL_PRIORITY_CLASS, NORMAL_PRIORITY_CLASS)]
    [InlineData(IDLE_PRIORITY_CLASS, ABOVE_NORMAL_PRIORITY_CLASS)]
    // contender lowered by us by one step → restore raises it back (2.1 entries: Above normal → Below normal)
    [InlineData(NORMAL_PRIORITY_CLASS, BELOW_NORMAL_PRIORITY_CLASS)]
    [InlineData(ABOVE_NORMAL_PRIORITY_CLASS, NORMAL_PRIORITY_CLASS)]
    [InlineData(ABOVE_NORMAL_PRIORITY_CLASS, BELOW_NORMAL_PRIORITY_CLASS)]
    public void Legitimate_priority_restores_are_accepted(uint original, uint current)
    {
        Assert.Equal(RestoreGuards.PriorityAction.Set, RestoreGuards.DecidePriorityRestore(original, current, out _));
    }

    [Theory]
    [InlineData(REALTIME_PRIORITY_CLASS, BELOW_NORMAL_PRIORITY_CLASS)]
    [InlineData(REALTIME_PRIORITY_CLASS, NORMAL_PRIORITY_CLASS)]
    [InlineData(HIGH_PRIORITY_CLASS, BELOW_NORMAL_PRIORITY_CLASS)]
    [InlineData(HIGH_PRIORITY_CLASS, NORMAL_PRIORITY_CLASS)]
    [InlineData(0x12345u, NORMAL_PRIORITY_CLASS)]
    [InlineData(0u, NORMAL_PRIORITY_CLASS)]
    // raises that do not undo a one-step contender demotion
    [InlineData(ABOVE_NORMAL_PRIORITY_CLASS, IDLE_PRIORITY_CLASS)]
    [InlineData(NORMAL_PRIORITY_CLASS, IDLE_PRIORITY_CLASS)]
    // lowering a process we never raised
    [InlineData(IDLE_PRIORITY_CLASS, BELOW_NORMAL_PRIORITY_CLASS)]
    [InlineData(NORMAL_PRIORITY_CLASS, REALTIME_PRIORITY_CLASS + 1)]
    public void Implausible_priority_restores_are_rejected(uint original, uint current)
    {
        Assert.Equal(RestoreGuards.PriorityAction.Reject, RestoreGuards.DecidePriorityRestore(original, current, out string reason));
        Assert.False(string.IsNullOrEmpty(reason));
    }

    [Fact]
    public void Priority_already_at_original_needs_no_change()
    {
        Assert.Equal(RestoreGuards.PriorityAction.None,
            RestoreGuards.DecidePriorityRestore(NORMAL_PRIORITY_CLASS, NORMAL_PRIORITY_CLASS, out _));
    }

    // ------------------------------------------------------------------ process power throttling

    [Fact]
    public void Throttling_restore_only_puts_back_the_execution_speed_bit()
    {
        // game High-QoS (we set control EXEC, state cleared) → back to system managed
        Assert.Equal(RestoreGuards.ThrottlingAction.Set,
            RestoreGuards.DecideThrottlingRestore(0, 0, 1, 0, out uint c, out uint s, out _));
        Assert.Equal((0u, 0u), (c, s));

        // contender EcoQoS → back to original, the timer-resolution bit of the CURRENT state is kept
        Assert.Equal(RestoreGuards.ThrottlingAction.Set,
            RestoreGuards.DecideThrottlingRestore(4, 4, 5, 5, out c, out s, out _));
        Assert.Equal((4u, 4u), (c, s));

        // journal claims other bits than are set now → they are NOT taken from the journal
        Assert.Equal(RestoreGuards.ThrottlingAction.Set,
            RestoreGuards.DecideThrottlingRestore(4, 4, 1, 1, out c, out s, out _));
        Assert.Equal((0u, 0u), (c, s));
    }

    [Fact]
    public void Throttling_restore_is_rejected_when_our_change_is_not_in_place_or_bits_unknown()
    {
        // process not under explicit EXECUTION_SPEED control → we cannot have changed it; never force EcoQoS on it
        Assert.Equal(RestoreGuards.ThrottlingAction.Reject,
            RestoreGuards.DecideThrottlingRestore(1, 1, 0, 0, out _, out _, out _));
        Assert.Equal(RestoreGuards.ThrottlingAction.Reject,
            RestoreGuards.DecideThrottlingRestore(0x8, 0, 1, 0, out _, out _, out _));
        Assert.Equal(RestoreGuards.ThrottlingAction.Reject,
            RestoreGuards.DecideThrottlingRestore(1, 0xFFFF_FFFF, 1, 1, out _, out _, out _));
    }

    [Fact]
    public void Throttling_already_at_original_needs_no_change()
    {
        Assert.Equal(RestoreGuards.ThrottlingAction.None,
            RestoreGuards.DecideThrottlingRestore(1, 1, 1, 1, out _, out _, out _));
    }

    // ------------------------------------------------------------------ CPU sets

    private static readonly uint[] SystemIds = { 256, 257, 258, 259 };

    [Fact]
    public void Cpu_sets_are_cleared_or_set_to_a_valid_original()
    {
        Assert.Equal(RestoreGuards.CpuSetAction.Clear,
            RestoreGuards.DecideCpuSetRestore("", new uint[] { 258, 259 }, SystemIds, out _, out string r1));
        Assert.Equal("", r1);

        Assert.Equal(RestoreGuards.CpuSetAction.SetOriginal,
            RestoreGuards.DecideCpuSetRestore("256,257", new uint[] { 258, 259 }, SystemIds, out uint[] ids, out _));
        Assert.Equal(new uint[] { 256, 257 }, ids);

        Assert.Equal(RestoreGuards.CpuSetAction.None,
            RestoreGuards.DecideCpuSetRestore("259,258", new uint[] { 258, 259 }, SystemIds, out _, out _));
    }

    [Theory]
    [InlineData("1,2")]          // not system CPU sets
    [InlineData("256,256")]      // duplicates
    [InlineData("256,abc")]
    [InlineData("-1")]
    [InlineData("256;257")]
    public void Untrusted_cpu_set_originals_only_clear_the_confinement(string raw)
    {
        Assert.Equal(RestoreGuards.CpuSetAction.Clear,
            RestoreGuards.DecideCpuSetRestore(raw, new uint[] { 258, 259 }, SystemIds, out uint[] ids, out string reason));
        Assert.Empty(ids);
        Assert.NotEqual("", reason);
    }

    [Fact]
    public void Cpu_sets_of_an_unconfined_process_are_never_set()
    {
        Assert.Equal(RestoreGuards.CpuSetAction.Reject,
            RestoreGuards.DecideCpuSetRestore("256", Array.Empty<uint>(), SystemIds, out _, out _));
        Assert.Equal(RestoreGuards.CpuSetAction.None,
            RestoreGuards.DecideCpuSetRestore("", Array.Empty<uint>(), SystemIds, out _, out _));
    }

    [Fact]
    public void Cpu_sets_without_system_topology_only_clear()
    {
        Assert.Equal(RestoreGuards.CpuSetAction.Clear,
            RestoreGuards.DecideCpuSetRestore("256", new uint[] { 258 }, Array.Empty<uint>(), out _, out _));
    }

    // ------------------------------------------------------------------ GPU

    [Fact]
    public void Chill_restore_only_reenables()
    {
        Assert.Null(RestoreGuards.CheckChillEntry(Entry(ChangeKinds.AdlxChill, ("gpuIndex", "0"), ("wasEnabled", "true"))));
        Assert.Null(RestoreGuards.CheckChillEntry(Entry(ChangeKinds.AdlxChill, ("wasEnabled", "True"))));
        Assert.NotNull(RestoreGuards.CheckChillEntry(Entry(ChangeKinds.AdlxChill, ("wasEnabled", "false"))));
        Assert.NotNull(RestoreGuards.CheckChillEntry(Entry(ChangeKinds.AdlxChill, ("wasEnabled", "1"))));
        Assert.NotNull(RestoreGuards.CheckChillEntry(Entry(ChangeKinds.AdlxChill)));
    }

    [Theory]
    [InlineData(@"C:\Games\NanosWorld\NanosWorld.exe", "GpuPreference=2;", true)]
    [InlineData(@"C:\Games\Game.exe", "GpuPreference=0;AutoHDREnable=1;", true)]
    [InlineData(@"C:\Games\Game.exe", "", true)]
    [InlineData(@"Game.exe", "GpuPreference=2;", false)]
    [InlineData(@"C:\Games\Game.exe", "GpuPreference=2;\"&calc", false)]
    [InlineData(@"C:\Games\Game.exe", "no-pair", false)]
    [InlineData("", "GpuPreference=2;", false)]
    public void Gpu_preference_values_are_validated(string name, string data, bool ok)
    {
        Assert.Equal(ok, RestoreGuards.CheckGpuPreferenceValue(name, data) is null);
    }
}
