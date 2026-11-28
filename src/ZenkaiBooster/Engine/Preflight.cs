using System.ComponentModel;
using System.Diagnostics;
using ZenkaiBooster.Core;
using ZenkaiBooster.Gpu;
using ZenkaiBooster.Optimization;
using System.IO;

namespace ZenkaiBooster.Engine;

/// <summary>Read-only diagnostics shown before the boost starts. Takes ~1–2 s (GPU detection samples PDH) – call off the UI thread.</summary>
public static class Preflight
{
    private const string Src = "Preflight";
    public const string FixGpuPreference = "gpu-pref";

    public static IReadOnlyList<DiagnosticFinding> Run(GameProcessInfo game, GpuManager gpu, BoosterConfig cfg)
    {
        var findings = new List<DiagnosticFinding>();
        if (game == null || gpu == null || cfg == null)
        {
            findings.Add(new DiagnosticFinding("preflight-error", FindingSeverity.Warning, "Diagnose nicht möglich",
                "Interner Fehler: unvollständige Parameter für die Vorabprüfung.", null));
            return findings;
        }

        // ---- elevation
        Guard(findings, "elevation", () =>
        {
            if (!Elevation.IsElevated)
            {
                findings.Add(new DiagnosticFinding("elevation", FindingSeverity.Info, "Administratorrechte erforderlich",
                    "Für den Boost wird das Programm nach eurer Zustimmung mit Administratorrechten neu gestartet.", null));
            }
        });

        // ---- image path (needed for the GPU preference)
        string? imagePath = null;
        Guard(findings, "image-path", () =>
        {
            imagePath = ResolveImagePath(game);
            if (imagePath == null)
            {
                findings.Add(new DiagnosticFinding("image-path", FindingSeverity.Info, "Spielpfad nicht ermittelbar",
                    "Windows verweigert den Zugriff auf den Programmpfad (geschützter Prozess). Die GPU-Präferenz kann " +
                    "deshalb nicht geprüft werden. Abhilfe: Booster mit Administratorrechten starten oder unter " +
                    "Einstellungen → System → Anzeige → Grafik die NanosWorld-Win64-Shipping.exe manuell auf " +
                    "„Hohe Leistung“ setzen.", null));
            }
        });

        // ---- GPU adapter of the game + Windows GPU preference
        GpuAdapter? gameAdapter = null;
        Guard(findings, "gpu-adapter", () =>
        {
            var adapters = gpu.EnumerateAdapters() ?? Array.Empty<GpuAdapter>();
            int adapterCount = adapters.Select(a => a.Luid).Distinct().Count();
            gameAdapter = gpu.DetectGameAdapter(game.Pid);

            GpuPreference? pref = null;
            if (imagePath != null) pref = gpu.GetGpuPreference(imagePath);
            string? fix = imagePath != null ? FixGpuPreference : null;
            bool criticalShown = false;

            if (gameAdapter == null)
            {
                findings.Add(new DiagnosticFinding("gpu-adapter", FindingSeverity.Info, "Grafikkarte des Spiels noch unbekannt",
                    "Das Spiel erzeugt noch keine 3D-Last (z. B. im Ladebildschirm). Die Prüfung wird während des Boosts wiederholt.",
                    null));
            }
            else if (gameAdapter.IsIntegrated)
            {
                criticalShown = true;
                string detail = $"nanos world rendert auf „{gameAdapter.Name}“ (integrierte Grafik) statt auf der dedizierten " +
                                "Grafikkarte. Das kostet massiv FPS. ";
                detail += pref == GpuPreference.HighPerformance
                    ? "Die GPU-Präferenz steht bereits auf „Hohe Leistung“ – bitte das Spiel neu starten. Falls es weiterhin " +
                      "auf der iGPU läuft: Monitor am Anschluss der Grafikkarte (nicht am Mainboard) anschließen."
                    : fix != null
                        ? "„Beheben“ setzt die Windows-GPU-Präferenz auf „Hohe Leistung“ (wirkt nach einem Neustart des Spiels). " +
                          "Prüft außerdem, ob der Monitor an der Grafikkarte und nicht am Mainboard angeschlossen ist."
                        : "Setzt unter Einstellungen → System → Anzeige → Grafik das Spiel auf „Hohe Leistung“ und startet es neu.";
                findings.Add(new DiagnosticFinding("gpu-adapter", FindingSeverity.Critical, "Spiel läuft auf der iGPU",
                    detail, fix));
            }
            else
            {
                findings.Add(new DiagnosticFinding("gpu-adapter", FindingSeverity.Ok, "Richtige Grafikkarte",
                    $"nanos world rendert auf „{gameAdapter.Name}“ ({gameAdapter.DedicatedVideoMemoryBytes / (1024 * 1024)} MB VRAM).",
                    null));
            }

            if (adapterCount > 1 && pref != null && !criticalShown)
            {
                if (pref == GpuPreference.HighPerformance)
                {
                    findings.Add(new DiagnosticFinding("gpu-preference", FindingSeverity.Ok, "GPU-Präferenz: Hohe Leistung",
                        "Windows weist dem Spiel die leistungsstärkste Grafikkarte zu.", null));
                }
                else
                {
                    findings.Add(new DiagnosticFinding("gpu-preference", FindingSeverity.Warning, "GPU-Präferenz nicht auf „Hohe Leistung“",
                        $"Es sind {adapterCount} Grafikadapter vorhanden (inkl. iGPU), die Windows-Grafikeinstellung für das Spiel ist " +
                        $"„{PreferenceText(pref.Value)}“. Windows könnte die iGPU wählen. „Beheben“ setzt „Hohe Leistung“ " +
                        "(wirkt nach einem Neustart des Spiels).", fix));
                }
            }
        });

        // ---- power plan
        Guard(findings, "power-plan", () =>
        {
            Guid? scheme = PowerManager.GetActiveScheme();
            if (scheme == null)
            {
                findings.Add(new DiagnosticFinding("power-plan", FindingSeverity.Info, "Energiesparplan unbekannt",
                    "Der aktive Energiesparplan konnte nicht gelesen werden.", null));
                return;
            }
            string name = PowerManager.GetSchemeName(scheme.Value);
            if (string.IsNullOrWhiteSpace(name)) name = scheme.Value.ToString();

            // Same rule as PowerManager.SwitchToHighPerformance, so the preview never promises a switch that is not made.
            // v2: the plan is no longer switched blindly at session start – the Adaptive Core Engine tries it as an
            // experiment and keeps it only when it measurably helps.
            bool isFast = PowerManager.IsAlreadyHighPerformance(scheme.Value);
            var plan = isFast ? default : PowerManager.Plan(cfg);
            string missing = cfg.SwitchToHighPerformancePlan && plan.HighPerformanceExists == false
                ? "Der Energiesparplan „Höchstleistung“ ist auf diesem System nicht vorhanden – es wird nicht umgeschaltet. "
                : "";
            string detail;
            if (isFast)
                detail = "Bereits ein Hochleistungsplan aktiv.";
            else if (!cfg.SwitchToHighPerformancePlan && !cfg.ForceMinProcessorState100)
                detail = "Änderungen am Energiesparplan sind in der Konfiguration deaktiviert.";
            else if (!cfg.EnableAdaptive)
                detail = "Der Adaptive Core ist deaktiviert – der Energiesparplan bleibt während des Boosts unverändert.";
            else if (plan.SwitchScheme)
                detail = "Der Adaptive Core testet während des Boosts „Höchstleistung“ und behält ihn nur bei messbarem " +
                         "Vorteil; nach dem Boost wird der ursprüngliche Plan wiederhergestellt.";
            else if (plan.ProcessorStates)
                detail = missing + "Der Adaptive Core testet während des Boosts minimalen/maximalen Prozessorzustand 100 % " +
                         "(Netzbetrieb) im aktiven Plan und behält das nur bei messbarem Vorteil; nach dem Boost werden die " +
                         "ursprünglichen Werte wiederhergestellt.";
            else
                detail = missing + "Am aktiven Energiesparplan wird nichts geändert.";
            findings.Add(new DiagnosticFinding("power-plan", isFast ? FindingSeverity.Ok : FindingSeverity.Info,
                $"Aktiver Energiesparplan: {name}", detail, null));
        });

        // ---- AMD driver settings (Chill / FRTC) via ADLX telemetry
        Guard(findings, "adlx", () =>
        {
            if (!gpu.AdlxAvailable)
            {
                findings.Add(new DiagnosticFinding("adlx", FindingSeverity.Info, "AMD ADLX nicht verfügbar",
                    "Radeon-Treibereinstellungen (Chill, FPS-Limit) können nicht geprüft oder angepasst werden. " +
                    "GPU-Werte werden über die Windows-Leistungsindikatoren gelesen (ohne Takt/Temperatur).", null));
                return;
            }

            var t = gpu.ReadTelemetry(gameAdapter) ?? GpuTelemetry.None;
            if (t.ChillEnabled == true)
            {
                findings.Add(new DiagnosticFinding("radeon-chill", FindingSeverity.Info, "Radeon Chill aktiv",
                    cfg.DisableRadeonChill
                        ? "Chill senkt die FPS dynamisch. Wird während des Boosts deaktiviert und danach wieder eingeschaltet."
                        : "Chill senkt die FPS dynamisch. Das Deaktivieren ist in der Konfiguration ausgeschaltet – ggf. in AMD Adrenalin abschalten.",
                    null));
            }
            if (t.FrtcEnabled == true)
            {
                string cap = t.FrtcMaxFps is int fps and > 0 ? fps.ToString() : "?";
                findings.Add(new DiagnosticFinding("frtc", FindingSeverity.Warning, $"FPS-Limit im Treiber aktiv: {cap}",
                    "Frame Rate Target Control (AMD Adrenalin) begrenzt die Bildrate. Der Booster ändert diese Einstellung nicht – " +
                    "bei Bedarf in AMD Adrenalin → Gaming → Grafik deaktivieren oder erhöhen.", null));
            }
        });

        return findings;
    }

    public static bool ExecuteFix(string fixActionId, GameProcessInfo game, GpuManager gpu)
    {
        try
        {
            if (game == null || gpu == null) return false;
            switch (fixActionId)
            {
                case FixGpuPreference:
                    string? path = ResolveImagePath(game);
                    if (path == null)
                    {
                        Log.Warn(Src, "GPU-Präferenz kann nicht gesetzt werden: Spielpfad unbekannt.");
                        return false;
                    }
                    bool ok = gpu.SetHighPerformancePreference(path);
                    if (ok) Log.Info(Src, $"GPU-Präferenz „Hohe Leistung“ gesetzt für {path} (wirkt nach Neustart des Spiels).");
                    else Log.Warn(Src, $"GPU-Präferenz konnte nicht gesetzt werden für {path}.");
                    return ok;
                default:
                    Log.Warn(Src, $"Unbekannte Fix-Aktion: '{fixActionId}'");
                    return false;
            }
        }
        catch (Exception ex)
        {
            Log.Error(Src, $"Fix-Aktion '{fixActionId}' fehlgeschlagen", ex);
            return false;
        }
    }

    /// <summary>
    /// The single image-path resolver used by Run (to decide whether the "gpu-pref" fix is offered) and by ExecuteFix /
    /// the UI (to apply it), so an offered fix is always executable with the same path:
    /// detector value → fresh QueryFullProcessImageName with PROCESS_QUERY_LIMITED_INFORMATION (we might be elevated
    /// now, or the detector's single attempt failed transiently) → Process.MainModule. Null when protected or gone.
    /// </summary>
    public static string? ResolveImagePath(GameProcessInfo game)
    {
        if (game == null) return null;
        if (!string.IsNullOrWhiteSpace(game.ImagePath)) return game.ImagePath;
        if (!GameDetector.IsProcessAlive(game)) return null;

        string? path = GameDetector.TryGetImagePath(game.Pid);
        // Guard against pid reuse between the liveness check and the query.
        if (!string.IsNullOrWhiteSpace(path) && GameDetector.IsProcessAlive(game)) return path;

        try
        {
            using var p = Process.GetProcessById(game.Pid);
            path = p.MainModule?.FileName;
            // Guard against pid reuse between the checks.
            if (!string.IsNullOrWhiteSpace(path) && GameDetector.IsProcessAlive(game)) return path;
        }
        catch (Win32Exception ex)
        {
            Log.Debug(Src, $"MainModule für PID {game.Pid} nicht lesbar (Win32 {ex.NativeErrorCode}).");
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or NotSupportedException)
        {
            Log.Debug(Src, $"MainModule für PID {game.Pid} nicht verfügbar: {ex.Message}");
        }
        return null;
    }

    private static string PreferenceText(GpuPreference p) => p switch
    {
        GpuPreference.HighPerformance => "Hohe Leistung",
        GpuPreference.PowerSaving => "Energiesparmodus",
        GpuPreference.LetWindowsDecide => "Windows entscheiden lassen",
        _ => "nicht festgelegt"
    };

    private static void Guard(List<DiagnosticFinding> findings, string id, Action check)
    {
        try { check(); }
        catch (Exception ex)
        {
            Log.Warn(Src, $"Prüfung '{id}' fehlgeschlagen", ex);
            findings.Add(new DiagnosticFinding(id + "-error", FindingSeverity.Info, "Prüfung nicht möglich",
                $"Die Prüfung „{id}“ ist fehlgeschlagen: {ex.Message}", null));
        }
    }
}
