namespace ZenkaiBooster.Core;

// Background-management settings added in 2.2 (contender monitor). Own partial file so Contracts.cs stays the shared
// contract surface.
public sealed partial class BoosterConfig
{
    /// <summary>
    /// Allows the contender actions to lower the memory priority of measured background processes
    /// (SetProcessInformation / ProcessMemoryPriority, Normal → Low, journaled and restored exactly). Their pages are then
    /// trimmed from the standby list before the game's. Only takes effect together with
    /// <see cref="DeprioritizeBackgroundProcesses"/>.
    /// </summary>
    public bool LowerBackgroundMemoryPriority { get; set; } = true;
}
