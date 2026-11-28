using System.Globalization;
using System.IO;
using System.Text;
using ZenkaiBooster.Core;

namespace ZenkaiBooster.Monitoring;

/// <summary>
/// Writes one CSV row per <see cref="MetricsSnapshot"/> to <c>session-yyyyMMdd-HHmmss.csv</c>
/// (comma separated, invariant culture, RFC 4180 quoting, UTF-8 with BOM for Excel). Thread-safe; never throws.
/// </summary>
public sealed class CsvSessionLogger : IDisposable
{
    private const string Src = "CsvLog";
    private const int RetainedSessions = 50;
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    // Characters that force RFC 4180 quoting (static: no per-cell array allocation).
    private static readonly System.Buffers.SearchValues<char> QuoteTriggers = System.Buffers.SearchValues.Create(",\"\r\n");

    private static readonly string[] Header =
    {
        "time", "fps", "avg_frametime_ms", "low_1pct_fps", "low_0_1pct_fps", "max_frametime_ms", "frame_samples",
        "cpu_total_pct", "cpu_game_pct", "cpu_hottest_thread_pct", "cpu_hottest_thread_id", "cpu_background_pct",
        "cpu_clock_mhz", "cpu_per_lp_pct",
        "gpu_source", "gpu_name", "gpu_util_pct", "gpu_clock_mhz", "gpu_mem_clock_mhz", "gpu_temp_c", "gpu_hotspot_c",
        "gpu_power_w", "vram_used_mb", "vram_total_mb", "chill_enabled", "frtc_enabled", "frtc_max_fps",
        "verdict", "verdict_text"
    };

    private readonly object _sync = new();
    private StreamWriter? _writer;
    private bool _disposed;
    private bool _writeErrorLogged;

    /// <summary>Full path of the CSV file, null if it could not be created.</summary>
    public string? FilePath { get; }

    public CsvSessionLogger(string directory)
    {
        FileStream? stream = null;
        try
        {
            // Elevated: the sessions folder is user-writable – pin it (creating it if needed) against junctions and open the
            // file without following reparse points (DataDirGuard). Retention deletes run under the same pin.
            directory = Path.GetFullPath(directory);
            using var pin = DataDirGuard.Pin(directory)
                            ?? throw new IOException($"'{directory}' ist kein gewöhnlicher Ordner (Junction?) – kein Protokoll.");
            string baseName = "session-" + DateTime.Now.ToString("yyyyMMdd-HHmmss", Inv);
            string path = Path.Combine(directory, baseName + ".csv");
            for (int i = 1; File.Exists(path) && i < 100; i++)
                path = Path.Combine(directory, $"{baseName}-{i}.csv");

            stream = DataDirGuard.OpenWrite(pin, path, FileMode.CreateNew, FileShare.Read);
            _writer = new StreamWriter(stream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true)) { NewLine = "\r\n" };
            _writer.WriteLine(string.Join(",", Header));
            _writer.Flush();
            FilePath = path;
            Log.Info(Src, $"Sitzungsprotokoll: {path}");
            DeleteOldSessions(directory, path);
        }
        catch (Exception ex)
        {
            Log.Error(Src, $"CSV-Sitzungsprotokoll konnte nicht angelegt werden ({directory})", ex);
            try { if (_writer != null) _writer.Dispose(); else stream?.Dispose(); } catch { /* best-effort cleanup */ }
            _writer = null;
            FilePath = null;
        }
    }

    /// <summary>
    /// Keeps the newest <see cref="RetainedSessions"/> session files (one per boost, ~1 MB per hour of play) so the folder
    /// does not grow without bound. Only files named <c>session-yyyyMMdd-HHmmss[-n].csv</c> are touched. Never throws.
    /// </summary>
    private static void DeleteOldSessions(string directory, string current)
    {
        try
        {
            var old = new DirectoryInfo(directory).EnumerateFiles("session-*.csv")
                .Where(f => IsSessionFileName(f.Name) && !string.Equals(f.FullName, current, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(f => f.Name, StringComparer.OrdinalIgnoreCase)
                .Skip(RetainedSessions - 1)
                .ToList();
            foreach (var f in old)
            {
                try { f.Delete(); }
                catch (Exception ex) { Log.Debug(Src, $"Altes Sitzungsprotokoll {f.Name} nicht löschbar: {ex.Message}"); }
            }
            if (old.Count > 0) Log.Debug(Src, $"{old.Count} alte(s) Sitzungsprotokoll(e) gelöscht (behalten: {RetainedSessions})");
        }
        catch (Exception ex)
        {
            Log.Debug(Src, "Aufräumen alter Sitzungsprotokolle fehlgeschlagen: " + ex.Message);
        }
    }

    /// <summary>"session-" + 8 digits + "-" + 6 digits, optionally "-" + 1–2 digits, + ".csv".</summary>
    private static bool IsSessionFileName(string name)
    {
        const string prefix = "session-";
        if (!name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) || !name.EndsWith(".csv", StringComparison.OrdinalIgnoreCase))
            return false;
        var core = name.AsSpan(prefix.Length, name.Length - prefix.Length - 4);
        if (core.Length < 15 || core[8] != '-') return false;
        for (int i = 0; i < 15; i++)
            if (i != 8 && !char.IsAsciiDigit(core[i])) return false;
        if (core.Length == 15) return true;
        var suffix = core[15..];
        if (suffix.Length is < 2 or > 3 || suffix[0] != '-') return false;
        foreach (char c in suffix[1..])
            if (!char.IsAsciiDigit(c)) return false;
        return true;
    }

    public void Append(MetricsSnapshot s)
    {
        if (s == null) return;
        lock (_sync)
        {
            if (_disposed || _writer == null) return;
            try
            {
                _writer.WriteLine(FormatRow(s));
                _writer.Flush(); // crash-safe: every row is on disk immediately
            }
            catch (Exception ex)
            {
                if (!_writeErrorLogged)
                {
                    Log.Error(Src, "Schreiben ins CSV-Sitzungsprotokoll fehlgeschlagen", ex);
                    _writeErrorLogged = true;
                }
            }
        }
    }

    private static string FormatRow(MetricsSnapshot s)
    {
        var f = s.Frames;
        var c = s.Cpu;
        var g = s.Gpu;
        var cells = new string[]
        {
            s.Time.ToString("yyyy-MM-ddTHH:mm:ss.fff", Inv),
            Num(f?.Fps), Num(f?.AvgFrameTimeMs, "0.###"), Num(f?.OnePercentLowFps), Num(f?.PointOnePercentLowFps),
            Num(f?.MaxFrameTimeMs, "0.###"), f == null ? "" : f.SampleCount.ToString(Inv),
            Num(c?.TotalPercent), Num(c?.GameProcessPercent), Num(c?.HottestGameThreadPercent),
            c == null ? "" : c.HottestGameThreadId.ToString(Inv), Num(c?.BackgroundPercent), Num(c?.EffectiveClockMhz, "0"),
            c == null ? "" : string.Join(" ", c.PerLogicalProcessorPercent.Select(v => v.ToString("0.#", Inv))),
            g?.Source ?? "", g?.Name ?? "", Num(g?.UtilizationPercent), Num(g?.ClockMhz, "0"), Num(g?.MemoryClockMhz, "0"),
            Num(g?.TemperatureC), Num(g?.HotspotC), Num(g?.PowerW), Num(g?.VramUsedMb, "0"), Num(g?.VramTotalMb, "0"),
            Bool(g?.ChillEnabled), Bool(g?.FrtcEnabled), g?.FrtcMaxFps?.ToString(Inv) ?? "",
            s.Verdict.ToString(), s.VerdictText ?? ""
        };
        var sb = new StringBuilder(256);
        for (int i = 0; i < cells.Length; i++)
        {
            if (i > 0) sb.Append(',');
            AppendEscaped(sb, cells[i]);
        }
        return sb.ToString();
    }

    private static string Num(double? v, string format = "0.#") =>
        v is double d && double.IsFinite(d) ? d.ToString(format, Inv) : "";

    private static string Bool(bool? b) => b switch { true => "1", false => "0", null => "" };

    private static void AppendEscaped(StringBuilder sb, string value)
    {
        if (value.AsSpan().IndexOfAny(QuoteTriggers) < 0)
        {
            sb.Append(value);
            return;
        }
        sb.Append('"').Append(value.Replace("\"", "\"\"")).Append('"');
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed) return;
            _disposed = true;
            try { _writer?.Flush(); _writer?.Dispose(); }
            catch (Exception ex) { Log.Warn(Src, "CSV-Sitzungsprotokoll konnte nicht geschlossen werden", ex); }
            _writer = null;
        }
    }
}
