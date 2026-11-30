// =====================================================================================
//  Driver-level FPS limiter ("smart FPS limiter") – public surface, factory, NullLimiter and shared helpers.
//  Backends: FrameLimiter.Amd.cs (ADLX Frame Rate Target Control, global), FrameLimiter.Nvidia.cs (NVAPI DRS
//  "Frame Rate Limiter", application profile or global profile), FrameLimiter.Intel.cs (IGCL CTL_3D_FEATURE_FRAME_LIMIT,
//  global). Only the frame-rate cap is ever changed – no graphics-quality setting, no injection, nothing else in the
//  driver. Every change is journaled write-ahead (original value) and reverted by an idempotent, never-throwing restore
//  handler that works in a fresh process (watchdog / reboot recovery) from the journal entry alone.
//  Public members never throw; nothing happens at type load – native libraries are loaded on first use.
// =====================================================================================
using System.Globalization;
using System.IO;
using ZenkaiBooster.Core;

namespace ZenkaiBooster.Gpu;

public enum LimiterVendor { None, Amd, Nvidia, Intel }

/// <summary>Supported=false → Reason (German, user-facing) says why.</summary>
public sealed record LimiterCapability(LimiterVendor Vendor, bool Supported, string? Reason, int MinFps, int MaxFps, bool PerApplication)
{
    /// <summary>
    /// True/false when the vendor API states whether a change reaches a running game without restart (IGCL
    /// CTL_3D_FEATURE_MISC_FLAG_LIVE_CHANGE); null = not reported. Whether it really does is decided by the caller's measurement.
    /// </summary>
    public bool? ReportedLiveChange { get; init; }

    internal static LimiterCapability Unsupported(LimiterVendor vendor, string reason) => new(vendor, false, reason, 0, 0, false);
}

/// <summary>A frame-rate cap that is already configured in the driver (user's own), Active=false when none.</summary>
public sealed record ExistingDriverLimit(bool Active, int? Fps, string Source);

/// <summary>Variable refresh state if the vendor API reports it reliably; null = unknown (never guess).</summary>
public interface IFrameLimiter
{
    LimiterCapability Probe(GpuAdapter? gameAdapter, string gameExeName);
    ExistingDriverLimit? ReadExisting(GpuAdapter? gameAdapter, string gameExeName);
    bool? ReadVrrEnabled(GpuAdapter? gameAdapter);
    /// <summary>Journals write-ahead, applies, verifies by read-back. False + no lingering change on failure.</summary>
    bool Apply(int fps, GpuAdapter? gameAdapter, string gameExeName, IChangeJournal journal, out IReadOnlyList<string> entryIds);
    IEnumerable<IRestoreHandler> CreateRestoreHandlers();
}

public static class FrameLimiterFactory
{
    private const string Src = "FrameLimiter";

    /// <summary>Picks the backend for the adapter that renders the game (vendor from GpuAdapter); NullLimiter with a German reason otherwise.</summary>
    public static IFrameLimiter Create(BoosterConfig cfg, GpuAdapter? gameAdapter)
    {
        try
        {
            if (gameAdapter == null)
                return new NullFrameLimiter("Die Grafikkarte, auf der das Spiel läuft, ist noch nicht bekannt – kein Treiber-FPS-Limit möglich.");
            switch (gameAdapter.VendorId)
            {
                case Dxgi.VendorAmd: return new AmdFrameLimiter();
                case Dxgi.VendorNvidia: return new NvidiaFrameLimiter();
                case Dxgi.VendorIntel: return new IntelFrameLimiter();
                default:
                    return new NullFrameLimiter(
                        $"Für „{gameAdapter.Name}“ (Hersteller 0x{gameAdapter.VendorId:X4}) gibt es keine unterstützte Treiber-Schnittstelle für ein FPS-Limit.");
            }
        }
        catch (Exception ex)
        {
            Log.Warn(Src, "FPS-Limiter konnte nicht erstellt werden", ex);
            return new NullFrameLimiter("Das Treiber-FPS-Limit ist wegen eines internen Fehlers nicht verfügbar.");
        }
    }

    /// <summary>All backends' restore handlers (for RestoreHandlerRegistry – must work without any initialization).</summary>
    public static IEnumerable<IRestoreHandler> CreateAllRestoreHandlers() => new IRestoreHandler[]
    {
        new AdlxFrtcRestoreHandler(),
        new NvDrsFrameLimitRestoreHandler(),
        new IgclFrameLimitRestoreHandler(),
    };
}

/// <summary>No usable driver interface: Probe says why, nothing is ever changed.</summary>
public sealed class NullFrameLimiter : IFrameLimiter
{
    public NullFrameLimiter(string reason)
    {
        Reason = string.IsNullOrWhiteSpace(reason) ? "Kein Treiber-FPS-Limit verfügbar." : reason;
    }

    public string Reason { get; }

    public LimiterCapability Probe(GpuAdapter? gameAdapter, string gameExeName) => LimiterCapability.Unsupported(LimiterVendor.None, Reason);
    public ExistingDriverLimit? ReadExisting(GpuAdapter? gameAdapter, string gameExeName) => null;
    public bool? ReadVrrEnabled(GpuAdapter? gameAdapter) => null;

    public bool Apply(int fps, GpuAdapter? gameAdapter, string gameExeName, IChangeJournal journal, out IReadOnlyList<string> entryIds)
    {
        entryIds = Array.Empty<string>();
        return false;
    }

    public IEnumerable<IRestoreHandler> CreateRestoreHandlers() => Array.Empty<IRestoreHandler>();
}

/// <summary>Shared journal / validation helpers of the limiter backends.</summary>
internal static class FrameLimiterShared
{
    private const string Src = "FrameLimiter";

    /// <summary>Upper bound for any fps value accepted from a journal entry (all vendors' ranges lie below).</summary>
    public const int AbsoluteMaxFps = 1023;

    public static string Str(int v) => v.ToString(CultureInfo.InvariantCulture);
    public static string Str(uint v) => v.ToString(CultureInfo.InvariantCulture);
    public static string Str(bool v) => v ? "true" : "false";

    public static bool TryInt(string s, out int v) => int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out v);
    public static bool TryUInt(string s, out uint v) => uint.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out v);

    /// <summary>Strict "true"/"false" (case-insensitive); anything else is invalid.</summary>
    public static bool TryBool(string s, out bool v) => bool.TryParse(s, out v);

    /// <summary>
    /// Plain executable file name ("game.exe") from a name or a path; null when it is not a sane exe name. Only the file
    /// name is ever handed to a driver API or stored in the journal.
    /// </summary>
    public static string? NormalizeExeName(string? exe)
    {
        if (string.IsNullOrWhiteSpace(exe)) return null;
        string name;
        try { name = Path.GetFileName(exe.Trim()); }
        catch (ArgumentException) { return null; }
        if (name.Length is < 5 or > 120) return null;
        if (!name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) return null;
        if (name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) return null;
        foreach (char c in name)
            if (c < 0x20 || c > 0x7E) return null; // ASCII only (IGCL takes char*, NVAPI UTF-16 – keep both unambiguous)
        return name;
    }

    /// <summary>
    /// Records the entry (write-ahead). Null when it could not be persisted – the caller must then not change anything.
    /// </summary>
    public static JournalEntry? Record(IChangeJournal journal, string kind, string description, IDictionary<string, string> data)
    {
        try { return journal.Record(kind, description, data); }
        catch (Exception ex)
        {
            Log.Error(Src, $"Journal-Eintrag ({kind}) fehlgeschlagen – keine Änderung am Treiber", ex);
            return null;
        }
    }

    /// <summary>
    /// After a failed apply: reverts whatever may have reached the driver through the kind's restore handler and drops the
    /// entry only when that succeeded; otherwise the entry stays for the regular restore (session end / watchdog).
    /// </summary>
    public static void RollBack(IChangeJournal journal, JournalEntry entry, IRestoreHandler handler)
    {
        bool restored;
        try { restored = handler.Restore(entry); }
        catch (Exception ex) { Log.Warn(Src, "Rücknahme nach fehlgeschlagenem FPS-Limit warf eine Ausnahme", ex); restored = false; }
        if (!restored)
        {
            Log.Warn(Src, $"Rücknahme von {entry.Kind} nicht bestätigt – Journal-Eintrag {entry.Id} bleibt für die spätere Wiederherstellung erhalten");
            return;
        }
        try { journal.Remove(entry.Id); }
        catch (Exception ex) { Log.Warn(Src, "Journal-Eintrag konnte nicht entfernt werden", ex); }
    }
}
