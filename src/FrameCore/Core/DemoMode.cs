namespace FrameCore.Core;

/// <summary>
/// Screenshot / documentation mode (DEBUG builds only): the app shows neutral demo data and reads nothing that identifies
/// the user or the PC – no game detection (real PIDs, paths), no hardware detection (CPU/GPU names), no update check, no
/// live sensor values. Enabled with <c>--demo</c>, <c>ZB_DEMO=1</c> or automatically by the design preview
/// (<c>ZB_UI_PREVIEW</c>). Release builds never enter it, so it cannot hide real data from a user.
/// </summary>
public static class DemoMode
{
#if DEBUG
    public static bool IsActive { get; } =
        Environment.GetEnvironmentVariable("ZB_DEMO") == "1" ||
        !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("ZB_UI_PREVIEW")) ||
        Environment.GetCommandLineArgs().Any(a => string.Equals(a, "--demo", StringComparison.OrdinalIgnoreCase));
#else
    public static bool IsActive => false;
#endif

#if DEBUG
    // Neutral placeholders – the same everywhere (dashboard, overlay, system profile, findings, onboarding screenshots).
    // Debug builds only: a Release build contains no simulated hardware or performance data at all.
    public const string GpuName = "Dedizierte Grafikkarte (Demo)";
    public const string CpuName = "8-Core Prozessor (Demo)";
    /// <summary>Placeholder process id (not a real process).</summary>
    public const int GamePid = 1234;
    public const string GameExePath = @"C:\Spiele\nanos world\NanosWorld\Binaries\Win64\NanosWorld-Win64-Shipping.exe";

    public static IReadOnlyList<string> HardwareLines { get; } = new[]
    {
        $"CPU: {CpuName} · 8 Kerne / 16 Threads",
        "RAM: 32 GB · DDR5 · Dual-Channel (Demo)",
        $"GPU: {GpuName} · 16 GB VRAM",
        "Systemlaufwerk: NVMe-SSD (Demo)",
        "System: Windows 11 · Desktop · Netzbetrieb"
    };

    public static IReadOnlyList<string> TierReasons { get; } = new[]
    {
        "Grafikkarte mit 16 GB VRAM", "8 Leistungskerne", "32 GB Arbeitsspeicher"
    };
#endif
}
