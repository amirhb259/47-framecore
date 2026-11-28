using ZenkaiBooster.Core;

namespace ZenkaiBooster.Adaptive;

/// <summary>
/// Contender actions the Adaptive Core Engine needs for the RAM / storage bottlenecks, implemented on top of the
/// background manager (adapter in <c>BoostSession</c>). Every change must be journaled write-ahead and restored by a
/// handler that <c>RestoreHandlerRegistry.CreateAll</c> collects (session end, crash recovery, watchdog), exactly like the
/// existing EcoQoS / CPU-set changes. Implementations never throw and never touch protected, never-touch or game
/// processes (same eligibility rules as <see cref="IsEligibleContender"/>).
/// </summary>
public interface IContenderActions
{
    /// <summary>Same rules as for the CPU contenders (not the game, not protected, not in NeverTouchProcesses, …).</summary>
    bool IsEligibleContender(int pid, GameProcessInfo game, out string name);

    /// <summary>EcoQoS + lower priority class for the given processes (journaled). Returns the number of changed processes.</summary>
    int ApplyEcoQos(IEnumerable<int> pids, GameProcessInfo game, IChangeJournal journal, out IReadOnlyList<string> entryIds);

    /// <summary>True when <see cref="LowerMemoryPriority"/> is implemented by the backing manager on this build/OS.</summary>
    bool SupportsMemoryPriority { get; }

    /// <summary>
    /// Sets MEMORY_PRIORITY_LOW (SetProcessInformation, ProcessMemoryPriority) for the given processes; the original value
    /// (GetProcessInformation) is journaled first and restored on revert. Pages of these processes are then repurposed before
    /// the game's when RAM is short – nothing is trimmed or "cleaned". Returns the number of changed processes (0 when not
    /// supported, protected, already low, or exited).
    /// </summary>
    int LowerMemoryPriority(IEnumerable<int> pids, GameProcessInfo game, IChangeJournal journal, out IReadOnlyList<string> entryIds);
}
