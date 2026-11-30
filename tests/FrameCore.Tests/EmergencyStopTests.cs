using System.Text;
using FrameCore.Core;
using FrameCore.ViewModels;

namespace FrameCore.Tests;

/// <summary>Global emergency stop: trigger rules (one per boost, start cancellation, no re-activation) and the config key
/// that stays compatible with versions ≤ 2.6.</summary>
public class EmergencyStopTests
{
    [Fact]
    public void Only_the_first_press_of_a_boost_counts()
    {
        var gate = new EmergencyStopGate();
        gate.OnBoostStarting(manual: true);
        Assert.Equal(EmergencyAction.Stop, gate.Trigger(boosting: true, restoring: false, starting: false));
        Assert.Equal(EmergencyAction.Ignore, gate.Trigger(boosting: true, restoring: false, starting: false));
        Assert.Equal(EmergencyAction.Ignore, gate.Trigger(boosting: true, restoring: true, starting: false));
        Assert.True(gate.Requested);
        Assert.True(gate.OnBoostEnded());          // ended by emergency stop → reported once
        Assert.False(gate.OnBoostEnded());
    }

    [Fact]
    public void Concurrent_presses_stop_exactly_once()
    {
        var gate = new EmergencyStopGate();
        gate.OnBoostStarting(manual: true);
        int stops = 0;
        Parallel.For(0, 64, _ =>
        {
            if (gate.Trigger(boosting: true, restoring: false, starting: false) != EmergencyAction.Ignore)
                Interlocked.Increment(ref stops);
        });
        Assert.Equal(1, stops);
    }

    [Fact]
    public void Nothing_happens_without_a_boost_or_during_a_restore()
    {
        var gate = new EmergencyStopGate();
        Assert.Equal(EmergencyAction.Ignore, gate.Trigger(boosting: false, restoring: false, starting: false));
        Assert.Equal(EmergencyAction.Ignore, gate.Trigger(boosting: true, restoring: true, starting: false));
        Assert.False(gate.Requested);
        Assert.False(gate.AutoBoostSuspended);
        // after a regular STOP the next boost can be stopped again
        Assert.False(gate.OnBoostEnded());
        Assert.Equal(EmergencyAction.Stop, gate.Trigger(boosting: true, restoring: false, starting: false));
    }

    [Fact]
    public void A_press_during_the_start_cancels_the_start()
    {
        var gate = new EmergencyStopGate();
        gate.OnBoostStarting(manual: false);
        Assert.Equal(EmergencyAction.CancelStart, gate.Trigger(boosting: true, restoring: false, starting: true));
        Assert.Equal(EmergencyAction.Ignore, gate.Trigger(boosting: true, restoring: false, starting: false));
    }

    [Fact]
    public void After_an_emergency_stop_only_a_manual_start_re_enables_the_automatic_boost()
    {
        var gate = new EmergencyStopGate();
        gate.OnBoostStarting(manual: true);
        gate.Trigger(boosting: true, restoring: false, starting: false);
        gate.OnBoostEnded();
        Assert.True(gate.AutoBoostSuspended);
        gate.OnBoostStarting(manual: false);        // automatic start (auto-boost / elevated relaunch)
        Assert.True(gate.AutoBoostSuspended);
        gate.OnBoostEnded();
        gate.OnBoostStarting(manual: true);         // START by hand
        Assert.False(gate.AutoBoostSuspended);
    }

    [Fact]
    public void The_emergency_key_keeps_its_config_name_for_up_and_downgrades()
    {
        // 2.6 wrote "EliteEmergencyHotkey" – 2.7 reads it as the emergency stop of the whole boost and writes the same name
        var cfg = BoosterConfig.FromJson("""{ "Settings": { "EliteEmergencyHotkey": "Ctrl+Shift+F9" } }""")!;
        Assert.Equal("Ctrl+Shift+F9", cfg.Settings.EmergencyStopHotkey);
        string json = cfg.ToJson();
        Assert.Contains("\"EliteEmergencyHotkey\":", json);
        Assert.Equal("Ctrl+Shift+F9", BoosterConfig.FromJson(json)!.Settings.EmergencyStopHotkey);
        Assert.DoesNotContain("EmergencyStopHotkey", json);
        Assert.Equal("Ctrl+Shift+F12", new AppSettings().EmergencyStopHotkey);
    }

    [Fact]
    public void No_user_facing_text_still_describes_an_elite_only_emergency_stop()
    {
        var root = Path.Combine(RepoPaths.Root, "src", "FrameCore");
        var offenders = Directory.EnumerateFiles(root, "*.*", SearchOption.AllDirectories)
            .Where(f => f.EndsWith(".cs") || f.EndsWith(".xaml"))
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}") && !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}"))
            .SelectMany(f => File.ReadLines(f, Encoding.UTF8).Select((l, i) => (f, i, l)))
            .Where(x => x.l.Contains("Elite-Notabschaltung") || x.l.Contains("ELITE-Notabschaltung") || x.l.Contains("ELITE-NOTABSCHALTUNG")
                        || x.l.Contains("Notabschaltung für ELITE") || x.l.Contains("Elite-Modus sofort"))
            .Select(x => $"{Path.GetFileName(x.f)}:{x.i + 1}")
            .ToList();
        Assert.Empty(offenders);
    }
}
