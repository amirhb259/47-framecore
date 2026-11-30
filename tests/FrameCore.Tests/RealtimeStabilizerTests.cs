using FrameCore.Adaptive;
using FrameCore.Core;

namespace FrameCore.Tests;

/// <summary>
/// ELITE REALTIME STABILIZER decision logic against scripted sessions: a simulated process table (CPU / I/O rates per
/// process) and synthetic frame statistics per 1-s tick. No real process is touched.
/// </summary>
public class RealtimeStabilizerTests
{
    private const int Cpus = 16;
    private static readonly GameProcessInfo Game = new(1000, "NanosWorld-Win64-Shipping", null, 1);

    private sealed class FakeProbe : IRealtimeProbe
    {
        public readonly Dictionary<int, (string Name, double Cores, double MbPerSec, double GrowthMbPerSec)> Rates = new();
        private readonly Dictionary<int, (long Cpu, ulong Io, double Priv)> _cum = new();
        public int Snapshots;

        public void Advance(double seconds)
        {
            foreach (var (pid, r) in Rates)
            {
                var c = _cum.GetValueOrDefault(pid, (0L, 0UL, 200.0));
                _cum[pid] = (c.Item1 + (long)(r.Cores * seconds * 1e7), c.Item2 + (ulong)(r.MbPerSec * seconds * 1048576), c.Item3 + r.GrowthMbPerSec * seconds);
            }
        }

        public IReadOnlyList<ProcessCounters> Snapshot(int excludePid)
        {
            Snapshots++;
            return Rates.Where(r => r.Key != excludePid && _cum.ContainsKey(r.Key))
                .Select(r => new ProcessCounters(r.Key, 77, r.Value.Name, _cum[r.Key].Cpu, _cum[r.Key].Io, _cum[r.Key].Priv)).ToList();
        }
    }

    private sealed class FakeActuator : IRealtimeActuator
    {
        public readonly List<(RealtimeCause Cause, int Pid)> Applied = new();
        public readonly List<string> Reverted = new();
        public readonly HashSet<int> Protected = new();
        public readonly HashSet<int> ChangedByOthers = new();
        public int StateChanges;

        public bool IsEligible(int pid, GameProcessInfo game, out string name)
        {
            name = "proc" + pid;
            return !Protected.Contains(pid) && pid != game.Pid;
        }

        public bool HasPendingChanges(int pid, long start) => ChangedByOthers.Contains(pid);

        public string? Apply(RealtimeCause cause, int pid, GameProcessInfo game)
        {
            Applied.Add((cause, pid));
            return $"rt-{Applied.Count}";
        }

        public void Revert(string actionId) => Reverted.Add(actionId);
        public void OnSystemStateChanged() => StateChanges++;
    }

    private static FrameStats Stats(double fps, double p99, int spikes = 0, double maxFt = 30, int frames = -1, double spikesPerMin = 0) =>
        new(fps, 1000 / fps, fps * 0.7, fps * 0.6, maxFt, frames < 0 ? (int)fps : frames, Array.Empty<double>())
        {
            SpikeCount = spikes, P99FrameTimeMs = p99, SpikesPerMinute = spikesPerMin
        };

    /// <summary>Drives the stabilizer one tick per second.</summary>
    private sealed class Sim
    {
        public readonly FakeProbe Probe = new();
        public readonly FakeActuator Act = new();
        public readonly List<string> Notes = new();
        public readonly RealtimeStabilizer Rt;
        public DateTime Time = new(2026, 11, 30, 20, 0, 0);
        public bool Foreground = true;
        public double Background = 10, Total = 55;
        public double? DiskLatency = 2, HardFaults = 0, Dpc = 1, Vram = 60;
        public FrameStats Short = Stats(140, 9), Recent = Stats(140, 9);
        public int Spikes;
        public FrameStats Post = Stats(140, 9);

        public Sim()
        {
            Rt = new RealtimeStabilizer(Probe, Act, Notes.Add, Cpus, TimeSpan.FromSeconds(1));
            Probe.Rates[1000] = ("game", 6, 20, 0);
            Probe.Rates[2000] = ("idle-helper", 0.05, 0, 0);
            Probe.Rates[3000] = ("updater", 0.05, 0, 0);
        }

        public void Tick(int n = 1)
        {
            for (int i = 0; i < n; i++)
            {
                Time = Time.AddSeconds(1);
                Probe.Advance(1);
                Rt.Tick(new RealtimeSignals(Time, true, Foreground, Game, Stats(140, Short.P99FrameTimeMs, Spikes), Short, Recent, _ => Post,
                    Total, Background, DiskLatency, 10, HardFaults, Dpc, Vram));
            }
        }

        /// <summary>Calm baseline so the background reference exists.</summary>
        public Sim Warm() { Tick(10); return this; }

        /// <summary>Process 3000 suddenly takes 3 cores; the game stutters.</summary>
        public void CpuBurst(int pid = 3000, double cores = 3)
        {
            Probe.Rates[pid] = (Probe.Rates[pid].Name, cores, 0, 0);
            Background = 10 + cores / Cpus * 100;
            Total = 75;
            Spikes = 1;
            Short = Stats(120, 22);
        }

        public void Calm()
        {
            Spikes = 0;
            Short = Stats(138, 9.5);
            Post = Stats(138, 9.5);
        }
    }

    [Fact]
    public void Cpu_burst_of_one_process_is_throttled_within_two_ticks()
    {
        var sim = new Sim().Warm();
        sim.CpuBurst();
        sim.Tick();                       // disturbance seen, reference snapshot
        Assert.Empty(sim.Act.Applied);
        sim.Tick();                       // confirmed + culprit
        Assert.Equal(new[] { (RealtimeCause.Cpu, 3000) }, sim.Act.Applied);
        Assert.Equal(1, sim.Act.StateChanges);   // running A/B/A experiment is discarded
        Assert.True(sim.Rt.Status.LastReactionMs <= 2000);
        Assert.Contains(sim.Notes, n => n.Contains("proc3000") && n.Contains("EcoQoS"));
    }

    [Fact]
    public void Effective_action_is_kept_when_stutter_ends_while_the_culprit_keeps_running()
    {
        var sim = new Sim().Warm();
        sim.CpuBurst();
        sim.Tick(2);
        sim.Calm();                        // throttled process still uses 3 cores (idle cores), game smooth again
        sim.Tick(14);
        Assert.Empty(sim.Act.Reverted);
        Assert.Equal(1, sim.Rt.Status.Kept);
        Assert.Contains(sim.Notes, n => n.Contains("wirkt"));
    }

    [Fact]
    public void Ineffective_action_is_reverted_and_the_process_is_not_retried_during_cooldown()
    {
        var sim = new Sim().Warm();
        sim.CpuBurst();
        sim.Tick(2);
        sim.Post = Stats(120, 22, spikesPerMin: 40);   // no improvement
        sim.Tick(14);
        Assert.Single(sim.Act.Reverted);
        Assert.Equal(1, sim.Rt.Status.Reverted);
        Assert.Equal(2, sim.Act.StateChanges);           // apply + revert both discard a running A/B/A window
        sim.Tick(60);                                    // disturbance continues
        Assert.Single(sim.Act.Applied);                  // cooldown: no second try on the same process
    }

    [Fact]
    public void Culprit_that_goes_quiet_by_itself_proves_nothing_and_is_reverted()
    {
        var sim = new Sim().Warm();
        sim.CpuBurst();
        sim.Tick(2);
        sim.Probe.Rates[3000] = ("updater", 0, 0, 0);   // finished on its own
        sim.Calm();
        sim.Tick(14);
        Assert.Single(sim.Act.Reverted);
        Assert.Contains(sim.Notes, n => n.Contains("endete von selbst"));
    }

    [Fact]
    public void A_one_tick_blip_never_triggers_an_action()
    {
        var sim = new Sim().Warm();
        sim.CpuBurst();
        sim.Tick();
        sim.Calm();
        sim.Background = 10;
        sim.Tick(5);
        Assert.Empty(sim.Act.Applied);
    }

    [Fact]
    public void Two_equally_busy_processes_are_ambiguous()
    {
        var sim = new Sim().Warm();
        sim.Probe.Rates[2000] = ("idle-helper", 1.6, 0, 0);
        sim.CpuBurst(3000, 1.8);
        sim.Background += 10;
        sim.Tick(4);
        Assert.Empty(sim.Act.Applied);
    }

    [Theory]
    [InlineData(true, false)]    // DPC/ISR load at the same time
    [InlineData(false, true)]    // VRAM almost full
    public void Unfixable_or_ambiguous_signals_block_any_action(bool dpc, bool vram)
    {
        var sim = new Sim().Warm();
        if (dpc) sim.Dpc = 18;
        if (vram) sim.Vram = 97;
        sim.CpuBurst();
        sim.Tick(4);
        Assert.Empty(sim.Act.Applied);
        Assert.Single(sim.Notes);   // explained once, no repetition every tick
    }

    [Fact]
    public void No_action_while_the_game_is_in_the_background_or_loading()
    {
        var sim = new Sim().Warm();
        sim.CpuBurst();
        sim.Foreground = false;
        sim.Tick(3);
        Assert.Empty(sim.Act.Applied);
        sim.Foreground = true;
        sim.Short = Stats(120, 22, maxFt: 400);   // loading hitch in the window
        sim.Tick(3);
        Assert.Empty(sim.Act.Applied);
    }

    [Fact]
    public void Processes_changed_by_another_component_or_protected_are_left_alone()
    {
        var sim = new Sim().Warm();
        sim.Act.ChangedByOthers.Add(3000);
        sim.CpuBurst();
        sim.Tick(3);
        Assert.Empty(sim.Act.Applied);

        var sim2 = new Sim().Warm();
        sim2.Act.Protected.Add(3000);
        sim2.CpuBurst();
        sim2.Tick(3);
        Assert.Empty(sim2.Act.Applied);
    }

    [Fact]
    public void Early_frame_pacing_degradation_with_a_cpu_ramp_acts_before_a_spike_cluster()
    {
        var sim = new Sim().Warm();
        sim.CpuBurst();
        sim.Spikes = 0;                    // no spikes yet …
        sim.Short = Stats(130, 13);        // … but P99 9 → 13 ms (≥ 1.3× and ≥ +3 ms)
        sim.Tick(2);
        Assert.Single(sim.Act.Applied);
        Assert.Contains(sim.Notes, n => n.Contains("beginnende Frametime-Spitzen"));
    }

    [Fact]
    public void Disk_latency_caused_by_one_process_gets_the_disk_measure()
    {
        var sim = new Sim().Warm();
        sim.Probe.Rates[3000] = ("updater", 0.1, 80, 0);
        sim.DiskLatency = 45;
        sim.Spikes = 1;
        sim.Short = Stats(120, 22);
        sim.Tick(2);
        Assert.Equal(new[] { (RealtimeCause.Disk, 3000) }, sim.Act.Applied);
    }

    [Fact]
    public void Three_ineffective_actions_in_a_row_pause_the_layer()
    {
        var sim = new Sim().Warm();
        foreach (int pid in new[] { 4000, 5000, 6000 }) sim.Probe.Rates[pid] = ("p" + pid, 0.05, 0, 0);
        sim.Tick(1);
        void Quiet()
        {
            foreach (var k in sim.Probe.Rates.Keys.Where(k => k >= 3000).ToList()) sim.Probe.Rates[k] = (sim.Probe.Rates[k].Name, 0.05, 0, 0);
            sim.Calm();
            sim.Background = 10;
            sim.Total = 55;
            sim.Tick(12);
        }
        foreach (int pid in new[] { 3000, 4000, 5000 })
        {
            Quiet();
            sim.CpuBurst(pid);
            sim.Post = Stats(120, 22, spikesPerMin: 40);   // never better
            sim.Tick(16);
        }
        Assert.Equal(3, sim.Act.Applied.Count);
        Assert.Equal(3, sim.Act.Reverted.Count);
        Quiet();
        sim.CpuBurst(6000);
        sim.Tick(60);
        Assert.Equal(3, sim.Act.Applied.Count);   // back-off (5 min)
        Assert.Contains(sim.Notes, n => n.Contains("pausieren"));
    }

    [Fact]
    public void A_kept_action_that_no_longer_prevents_the_stutter_is_reverted_as_ineffective()
    {
        var sim = new Sim().Warm();
        sim.CpuBurst();
        sim.Tick(2);
        sim.Calm();
        sim.Tick(14);
        Assert.Equal(1, sim.Rt.Status.Kept);
        sim.Background = 10;                        // quiet phase, new reference
        sim.Tick(12);
        sim.CpuBurst(3000, 4);                      // same process, stronger burst, stutter again
        sim.Tick(3);
        Assert.Single(sim.Act.Reverted);
        Assert.Contains(sim.Notes, n => n.Contains("trotz Drosselung"));
    }

    [Fact]
    public void Probe_runs_only_while_a_disturbance_is_being_confirmed_or_verified()
    {
        var sim = new Sim().Warm();
        sim.Tick(120);
        Assert.Equal(0, sim.Probe.Snapshots);
    }
}
